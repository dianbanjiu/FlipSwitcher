using System;
using System.Collections.ObjectModel;
using System.Windows.Interop;
using FlipSwitcher.Core;
using FlipSwitcher.Models;
using FlipSwitcher.Services;
using FlipSwitcher.ViewModels;

internal static partial class Program
{
    private static void CentersAtTargetDpi()
    {
        var area = new NativeMethods.RECT { Right = 1920, Bottom = 1040 };
        Assert(WindowPlacement.Center(area, 640, 520, 96, 96) == (640, 260), "Incorrect 100% position");
        Assert(WindowPlacement.Center(area, 640, 520, 120, 120) == (560, 195), "Incorrect 125% position");
        Assert(WindowPlacement.Center(area, 720, 400, 144, 144) == (420, 220), "Ignored custom dimensions");
        Assert(WindowPlacement.Center(area, 501, 401, 144, 192) == (584, 119), "Incorrect DPI rounding");
    }

    private static void CentersWithinWorkArea()
    {
        var left = new NativeMethods.RECT { Left = -2520, Top = -360, Right = 0, Bottom = 1080 };
        Assert(WindowPlacement.Center(left, 640, 520, 144, 144) == (-1740, -30), "Left monitor offset lost");
        var above = new NativeMethods.RECT { Left = 100, Top = -1040, Right = 2020, Bottom = 0 };
        Assert(WindowPlacement.Center(above, 640, 520, 96, 96) == (740, -780), "Top taskbar offset lost");
    }

    private static void FiltersSnapshots()
    {
        AppWindow[] rows = [Window(1, "Notes"), Window(2, "Notes", "browser"), Window(3, "Notes 2")];
        Assert(ReferenceEquals(rows, WindowFilter.Apply(rows, " ", null, false)), "Unfiltered snapshot copied");
        var matches = WindowFilter.Apply(rows, "NOtes", "editor", false);
        Assert(matches.Count == 2 && matches[0] == rows[0] && matches[1] == rows[2], "Group or order lost");
        Assert(WindowFilter.Apply(rows, "BROWSER", null, false)[0] == rows[1], "Process name match failed");
    }

    private static void FiltersPinyin()
    {
        AppWindow[] rows = [Window(1, "记事本"), Window(2, "Other", "浏览器")];
        Assert(WindowFilter.Apply(rows, "JSB", null, false).Count == 0, "Pinyin leaked into literal search");
        Assert(WindowFilter.Apply(rows, "JSB", null, true)[0] == rows[0], "Initials did not match");
        Assert(WindowFilter.Apply(rows, "JiShiBen", null, true)[0] == rows[0], "Full pinyin did not match");
        Assert(WindowFilter.Apply(rows, "llq", null, true)[0] == rows[1], "Process initials did not match");
    }

    private static void WrapsSelection()
    {
        AppWindow[] rows = [Window(1), Window(2), Window(3)];
        Assert(WindowList.Move(rows, null, 1) == rows[0], "Missing selection should start at the first row");
        Assert(WindowList.Move(rows, null, -1) == rows[2], "Reverse navigation should start at the last row");
        Assert(WindowList.Move(rows, rows[0], -4) == rows[2], "Backward wrap failed");
        Assert(WindowList.Move(rows, rows[2], 4) == rows[0], "Forward wrap failed");
        Assert(WindowList.Select(rows, Window(2), true) == rows[1], "Fallback did not respect Alt+Tab");
        Assert(WindowList.Move(Array.Empty<AppWindow>(), null, 1) == null, "Empty list retained selection");
    }

    private static void UpdatesBoundRows()
    {
        var rows = new ObservableCollection<AppWindow>();
        AppWindow[] snapshot = [Window(1), Window(2), Window(3)];
        WindowList.Update(rows, snapshot);
        WindowList.Update(rows, [snapshot[2], snapshot[0]]);
        Assert(rows.Count == 2 && rows[0] == snapshot[2] && rows[1] == snapshot[0], "Trim or reorder failed");
        int changes = 0;
        rows.CollectionChanged += (_, _) => changes++;
        WindowList.Update(rows, []);
        WindowList.Update(rows, []);
        Assert(rows.Count == 0 && changes == 1 && snapshot.Length == 3, "Redundant reset or modified snapshot");
    }

    private static void SkipsClosedWindowIcons()
    {
        using var source = new HwndSource(new HwndSourceParameters("Icon") { WindowStyle = 0 });
        var row = new AppWindow(source.Handle, "Test", "Test", (uint)Environment.ProcessId, "test", false, false);
        source.Dispose();
        var load = WindowIconService.LoadAsync(row);
        PumpTask(load);
        Assert(load.Result == null, "Loaded a process icon for a destroyed window");
    }
}
