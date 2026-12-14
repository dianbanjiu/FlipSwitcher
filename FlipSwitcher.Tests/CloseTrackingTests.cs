using System;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Threading;
using FlipSwitcher.Core;
using FlipSwitcher.Models;
using FlipSwitcher.Services;
using FlipSwitcher.ViewModels;

internal static partial class Program
{
    private sealed class CloseClock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    private sealed class CloseFixture : IDisposable
    {
        private readonly HwndSource _source = new(new HwndSourceParameters("Close tracking")
        {
            PositionX = -30000,
            PositionY = -30000,
            Width = 20,
            Height = 20,
            WindowStyle = 0
        });
        public readonly AppWindow Target;
        public readonly AppWindow Other = Window(2);
        public readonly MainViewModel Model;
        public readonly CloseClock Clock = new();
        public int Requests;
        public AppWindow? Activated;

        public CloseFixture()
        {
            NativeMethods.ShowWindow(_source.Handle, NativeMethods.SW_SHOWNOACTIVATE);
            _source.AddHook((IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (msg == NativeMethods.WM_CLOSE) { Requests++; handled = true; }
                return IntPtr.Zero;
            });
            Target = new AppWindow(_source.Handle, "Pending", "Test", (uint)Environment.ProcessId,
                "test", false, false);
            Model = new MainViewModel(() => new() { Target, Other }, w => Volatile.Write(ref Activated, w),
                clock: Clock);
            Model.RefreshWindows();
        }

        public void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

        public void Dispose()
        {
            Model.Dispose();
            _source.Dispose();
        }
    }

    private static void DeduplicatesClose()
    {
        using var f = new CloseFixture();
        f.Model.CloseSelectedWindow();
        f.Model.CloseWindow(f.Target);
        f.Drain();
        Assert(f.Requests == 1, "Duplicate WM_CLOSE posted");
    }

    private static void SuppressesCloseRepeats()
    {
        _ = System.Windows.Application.Current ?? new System.Windows.Application();
        using var hotkeys = new HotkeyService();
        int requests = 0;
        hotkeys.CloseWindowRequested += (_, _) => requests++;
        Assert(!hotkeys.HandleCloseKey(true), "Hidden switcher intercepted W");
        hotkeys.SetVisible(true);
        Assert(hotkeys.HandleCloseKey(true) && hotkeys.HandleCloseKey(true), "Repeated key leaked");
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert(requests == 1, "Auto-repeat dispatched another close");
        hotkeys.SetVisible(false);
        hotkeys.HandleCloseKey(false);
        hotkeys.SetVisible(true);
        hotkeys.HandleCloseKey(true);
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert(requests == 2, "New press ignored after key-up while hidden");
    }

    private static void AvoidsClosingTarget()
    {
        using var f = new CloseFixture();
        bool hideRequested = false;
        f.Model.WindowActivated += (_, _) => hideRequested = true;
        f.Model.CloseSelectedWindow();
        f.Model.ActivateSelected();
        f.Model.SwitchToWindowCommand.Execute(f.Target);
        Assert(!hideRequested, "Activation started for a closing window");
    }

    private static void AllowsDifferentTarget()
    {
        using var f = new CloseFixture();
        f.Model.CloseSelectedWindow();
        f.Model.MoveSelectionDown();
        f.Model.ActivateSelected();
        PumpUntil(() => Volatile.Read(ref f.Activated) != null);
        Assert(f.Activated == f.Other, "Close blocked unrelated selection");
    }

    private static void RejectsCloseDuringRefresh()
    {
        using var f = new CloseFixture();
        var refresh = f.Model.RefreshWindowsAsync();
        var result = f.Model.CloseWindow(f.Target);
        PumpTask(refresh);
        f.Drain();
        Assert(result == CloseResult.Unavailable && f.Requests == 0 && f.Model.SelectedWindow == f.Target,
            "Replayed or misreported a stale close");
    }

    private static void ExpiresCancelledClose()
    {
        using var f = new CloseFixture();
        f.Model.CloseSelectedWindow();
        f.Drain();
        f.Clock.Ticks = WindowCloseTracker.CloseTimeout.Ticks - 1;
        f.Model.CheckPendingClosures();
        Assert(f.Model.IsCheckingClosures && f.Model.IsClosing(f.Target), "Expired too soon");
        f.Clock.Ticks++;
        f.Model.CheckPendingClosures();
        Assert(!f.Model.IsCheckingClosures && !f.Model.IsClosing(f.Target) && f.Model.SelectedWindow == f.Target,
            "Timeout left tracking active or dropped the window");
        Assert(f.Model.CloseSelectedWindow() == CloseResult.Posted, "Retry denied");
        f.Drain();
        Assert(f.Requests == 2, "Retry did not reach target");
    }

    private static void EndsCloseTracking()
    {
        using var f = new CloseFixture();
        f.Model.CloseSelectedWindow();
        f.Model.EndSession();
        Assert(!f.Model.IsCheckingClosures && !f.Model.IsClosing(f.Target), "Pending state leaked into next session");
    }

    private static void ReportsClosePrivileges()
    {
        if (AdminService.IsRunningAsAdmin()) return;
        var window = new AppWindow(IntPtr.Zero, "Elevated", "Test", 1, "test", false, false, elevation: true);
        using var vm = new MainViewModel(() => new() { window });
        vm.RefreshWindows();
        Assert(vm.CloseSelectedWindow() == CloseResult.RequiresAdministrator && !vm.IsCheckingClosures,
            "Missing privileges treated as a successful close");
    }
}
