using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Threading;
using FlipSwitcher.Core;
using FlipSwitcher.Models;
using FlipSwitcher.ViewModels;

internal static partial class Program
{
    private static void KeepsMatchingSelection()
    {
        var selected = Window(3, "Match B");
        using var vm = new MainViewModel(() => new() { Window(1, "Other"), Window(2, "Match A"), selected });
        var list = new ListBox { ItemsSource = vm.FilteredWindows };
        list.SetBinding(ListBox.SelectedItemProperty, new Binding(nameof(vm.SelectedWindow))
        {
            Source = vm, Mode = BindingMode.TwoWay
        });
        vm.RefreshWindows();
        vm.SelectedWindow = selected;
        vm.SearchText = "Match";
        PumpUntil(() => vm.WindowCount == 2);
        Assert(vm.SelectedWindow == selected && selected.IsSelected && list.SelectedItem == selected,
            "Timer replaced a matching selection");
    }

    private static void ClicksMatchingRow()
    {
        var clicked = Window(2, "Match B");
        var activated = new TaskCompletionSource<AppWindow>();
        using var vm = new MainViewModel(() => new() { Window(1, "Match A"), clicked, Window(3, "Other") },
            w => activated.TrySetResult(w));
        vm.RefreshWindows();
        vm.SearchText = "Match";
        vm.SwitchToWindowCommand.Execute(clicked);
        Assert(activated.Task.Wait(Timeout) && activated.Task.Result == clicked && vm.WindowCount == 2,
            "Clicked row was replaced or search was skipped");
    }

    private static void RejectsFilteredClick()
    {
        var clicked = Window(2, "Other");
        using var vm = new MainViewModel(() => new() { Window(1, "Match"), clicked }, _ => { });
        vm.RefreshWindows();
        bool hidden = false;
        vm.WindowActivated += (_, _) => hidden = true;
        vm.SearchText = "Match";
        vm.SwitchToWindowCommand.Execute(clicked);
        Assert(!hidden && vm.WindowCount == 1, "Filtered click triggered activation");
    }

    private static void ChecksSearchClose(bool keep, bool click = false)
    {
        using var first = new HwndSource(new HwndSourceParameters("First") { WindowStyle = 0 });
        using var second = new HwndSource(new HwndSourceParameters("Second") { WindowStyle = 0 });
        var closed = new List<IntPtr>();
        IntPtr Capture(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == NativeMethods.WM_CLOSE) { closed.Add(hwnd); handled = true; }
            return IntPtr.Zero;
        }
        first.AddHook(Capture);
        second.AddHook(Capture);
        AppWindow Row(IntPtr h, string title) => new(h, title, "Test", (uint)Environment.ProcessId, "test", false, false);
        var selected = Row(second.Handle, "Report B");
        using var vm = new MainViewModel(() => new() { Row(first.Handle, "Report A"), selected });
        vm.RefreshWindows(true);
        vm.SearchText = keep ? "Report" : "Report A";
        if (click) vm.CloseWindow(selected);
        else vm.CloseSelectedWindow();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        Assert(keep ? closed.Count == 1 && closed[0] == second.Handle : closed.Count == 0,
            "Unexpected WM_CLOSE recipient");
    }

    private static void ChecksSearchStop(bool keep)
    {
        var selected = Window(2, "Report B", pid: 2);
        AppWindow? stopped = null;
        using var vm = new MainViewModel(() => new() { Window(1, "Report A"), selected },
            stopProcess: window => { stopped = window; return false; });
        vm.RefreshWindows(true);
        vm.SearchText = keep ? "Report" : "Report A";
        vm.StopSelectedProcess();
        Assert(stopped == (keep ? selected : null), "Unexpected process target");
    }

    private static void NoActionsOnEmptySearch()
    {
        bool acted = false;
        using var vm = new MainViewModel(() => new() { Window(1) }, _ => { },
            _ => { acted = true; return false; });
        vm.WindowActivated += (_, _) => acted = true;
        vm.RefreshWindows();
        vm.SearchText = "missing";
        vm.StopSelectedProcess();
        vm.CloseSelectedWindow();
        vm.ActivateSelected();
        Assert(!acted && vm.WindowCount == 0 && vm.SelectedWindow == null, "Empty search retained a target");
    }

    private static void ConfirmsLatestEdit()
    {
        var activated = new TaskCompletionSource<AppWindow>();
        using var vm = new MainViewModel(() => new() { Window(1, "Alpha"), Window(2, "Beta") },
            w => activated.TrySetResult(w));
        vm.RefreshWindows();
        vm.SearchText = "Alpha";
        vm.SearchText = "nothing";
        vm.SearchText = "Beta";
        vm.ActivateSelected();
        Assert(activated.Task.Wait(Timeout) && activated.Task.Result.Title == "Beta", "Stale confirmation");
    }

    private static void NavigatesFromGroupMatch()
    {
        using var vm = new MainViewModel(() => new()
        {
            Window(1, "Match A"), Window(2, "Match B"), Window(3, "Match C"), Window(4, "Match D", "browser")
        });
        vm.RefreshWindows();
        vm.GroupByProcess();
        vm.MoveSelectionDown();
        vm.SearchText = "Match";
        vm.MoveSelectionDown();
        Assert(vm.WindowCount == 3 && vm.SelectedWindow?.Title == "Match C", "Navigation restarted at first row");
    }
}
