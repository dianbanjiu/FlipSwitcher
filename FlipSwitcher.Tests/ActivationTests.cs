using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Interop;
using FlipSwitcher.Models;
using FlipSwitcher.Services;
using FlipSwitcher.ViewModels;

internal static partial class Program
{
    private static void KeepsRejectedActivationVisible(bool duplicate)
    {
        int limit = duplicate ? 1 : WindowActivationService.MaxConcurrentActivations;
        var rows = new List<AppWindow>();
        for (int i = 1; i <= limit + 1; i++) rows.Add(Window(i, $"Editor {i}"));
        using var release = new ManualResetEventSlim();
        using var started = new CountdownEvent(limit);
        using var finished = new CountdownEvent(limit);
        int hidden = 0, busy = 0, extra = 0, wrongOrder = 0;
        int uiThread = Environment.CurrentManagedThreadId;
        using var vm = new MainViewModel(() => rows, window =>
        {
            int index = rows.IndexOf(window);
            if (index >= limit || started.IsSet)
            {
                Interlocked.Increment(ref extra);
                return;
            }
            if (Volatile.Read(ref hidden) <= index || Environment.CurrentManagedThreadId == uiThread)
                Interlocked.Increment(ref wrongOrder);
            started.Signal();
            release.Wait(Timeout);
            finished.Signal();
        });
        vm.WindowActivated += (_, _) =>
        {
            Assert(Environment.CurrentManagedThreadId == uiThread, "Hide requested off the dispatcher");
            Interlocked.Increment(ref hidden);
        };
        vm.ActivationBusy += (_, _) => busy++;
        vm.RefreshWindows();
        try
        {
            for (int i = 0; i < limit; i++) vm.SwitchToWindowCommand.Execute(rows[i]);
            Assert(started.Wait(Timeout), "Activation workers did not start");
            vm.SearchText = "Editor";
            vm.SelectedWindow = duplicate ? rows[0] : rows[limit];
            var target = vm.SelectedWindow;
            vm.ActivateSelected();
            Assert(hidden == limit, "Rejected request hid the switcher");
            Assert(busy == 1, "Expected one busy notification for the rejected request");
            Assert(vm.SelectedWindow == target && vm.SearchText == "Editor", "Lost selection or search");
        }
        finally
        {
            release.Set();
            Assert(finished.Wait(Timeout), "Workers did not finish");
        }
        Assert(extra == 0 && wrongOrder == 0, "Unexpected worker or activation before hide");
    }

    private static void ReleasesAfterAcceptanceFailure()
    {
        var service = new WindowActivationService();
        var failure = new InvalidOperationException("Simulated UI failure");
        try
        {
            service.TryActivate((IntPtr)1, () => { }, () => throw failure);
            throw new Exception("Expected callback failure");
        }
        catch (InvalidOperationException ex) when (ReferenceEquals(ex, failure)) { }
        Complete(service.TryActivate((IntPtr)1, () => { })!);
    }

    private static void ChangesActivationPopup(bool opening)
    {
        using var root = new HwndSource(new HwndSourceParameters("Activation owner") { WindowStyle = 0 });
        using var popup = new HwndSource(new HwndSourceParameters("Activation popup")
        {
            WindowStyle = unchecked((int)0x80000000),
            ParentWindow = root.Handle
        });
        var row = ActivationRow(root);
        var old = opening ? root.Handle : popup.Handle;
        var current = opening ? popup.Handle : root.Handle;
        if (!opening) popup.Dispose();
        Assert(WindowActivationService.RevalidateActivationTarget(row, old, _ => current) == current,
            "Stable new target was dropped");
    }

    private static AppWindow ActivationRow(HwndSource source, long offset = 0)
    {
        uint pid = (uint)Environment.ProcessId;
        var created = ProcessIdentity.ReadCreationTime(pid) ?? throw new Exception("Could not identify test process");
        return new AppWindow(source.Handle, "Test", "Test", pid, "test", false, false,
            processCreationTime: created + offset);
    }

    private static void RejectsUnstablePopup()
    {
        using var root = new HwndSource(new HwndSourceParameters("Rapid popup changes") { WindowStyle = 0 });
        var row = ActivationRow(root);
        int calls = 0;
        var result = WindowActivationService.RevalidateActivationTarget(row, root.Handle, _ => (IntPtr)(++calls));
        Assert(result == IntPtr.Zero && calls == 2, "Unstable target should stop after one recheck");
    }

    private static void RejectsReusedPopupOwner()
    {
        using var root = new HwndSource(new HwndSourceParameters("Stale owner") { WindowStyle = 0 });
        var stale = ActivationRow(root, 1);
        Assert(WindowActivationService.RevalidateActivationTarget(stale, (IntPtr)1, _ => root.Handle) == IntPtr.Zero,
            "Retargeted a different process instance");
        var live = ActivationRow(root);
        var handle = root.Handle;
        root.Dispose();
        Assert(WindowActivationService.RevalidateActivationTarget(live, handle, _ => handle) == IntPtr.Zero,
            "Destroyed window accepted");
    }
}
