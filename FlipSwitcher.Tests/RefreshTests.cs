using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using FlipSwitcher.Models;
using FlipSwitcher.Services;
using FlipSwitcher.ViewModels;

internal static partial class Program
{
    private static void CapturesElevation()
    {
        uint pid = (uint)Environment.ProcessId;
        var elevation = Task.Run(() => WindowService.CheckProcessElevation(pid)).GetAwaiter().GetResult();
        Assert(elevation.HasValue, "Current token query failed");
        var window = new AppWindow(IntPtr.Zero, "Test", "Test", pid, "test", false, false,
            elevation: !elevation.GetValueOrDefault());
        Assert(window.IsElevated != elevation.GetValueOrDefault(), "Binding queried the process again");
        Assert(WindowService.CheckProcessElevation(0) == null, "Invalid PID reported normal privileges");
    }

    private static void UpdatesChangedRows()
    {
        var rows = new List<AppWindow> { Window(1), Window(2) };
        using var vm = new MainViewModel(() => new List<AppWindow>(rows));
        PumpTask(vm.RefreshWindowsAsync());
        var changes = new List<NotifyCollectionChangedAction>();
        vm.FilteredWindows.CollectionChanged += (_, e) => changes.Add(e.Action);
        PumpTask(vm.RefreshWindowsAsync(true));
        Assert(changes.Count == 0 && vm.SelectedWindow == rows[1], "Unchanged rows were rebuilt");
        rows[0] = Window(1, "Renamed");
        PumpTask(vm.RefreshWindowsAsync());
        Assert(changes is [NotifyCollectionChangedAction.Replace] && vm.SelectedWindow == rows[0],
            "One changed row should cause one replacement");
    }

    private static void ProtectsRetainedRows()
    {
        var old = Window(1);
        var fresh = Window(2);
        int calls = 0;
        using var vm = new MainViewModel(() => new List<AppWindow> { ++calls == 1 ? old : fresh });
        vm.RefreshWindows();
        bool activated = false;
        vm.WindowActivated += (_, _) => activated = true;
        var refresh = vm.RefreshWindowsAsync();
        vm.SearchText = "Editor";
        vm.FlushPendingSearch();
        vm.SwitchToWindowCommand.Execute(old);
        Assert(!activated && !vm.IsListInteractive && vm.FilteredWindows[0] == old &&
            vm.SelectedWindow == null, "Pending refresh exposed stale actions");
        PumpTask(refresh);
        Assert(vm.IsListInteractive && vm.SelectedWindow == fresh, "Fresh selection unavailable");
    }

    private static void BoundsIconLoads()
    {
        var cache = IconCacheService.Instance;
        using var full = new CountdownEvent(IconCacheService.MaxLoads);
        using var release = new ManualResetEventSlim();
        int calls = 0, running = 0, overflow = 0;
        ImageSource? Load()
        {
            if (Interlocked.Increment(ref running) > IconCacheService.MaxLoads)
                Interlocked.Increment(ref overflow);
            if (Interlocked.Increment(ref calls) <= IconCacheService.MaxLoads) full.Signal();
            release.Wait(Timeout);
            Interlocked.Decrement(ref running);
            return null;
        }
        var tasks = new List<Task>();
        try
        {
            for (int i = 1; i <= 12; i++) tasks.Add(cache.LoadAsync((IntPtr)i, 1, 1, Load));
            Assert(tasks[0] == cache.LoadAsync((IntPtr)1, 1, 1, Load), "Duplicate work scheduled");
            tasks.Add(cache.LoadAsync((IntPtr)1, 1, 2, Load));
            Assert(full.Wait(Timeout), "Icon workers failed to start");
        }
        finally
        {
            release.Set();
            Assert(Task.WaitAll(tasks.ToArray(), Timeout), "Icon work stalled");
        }
        Assert(overflow == 0 && calls == 13, "Concurrency limit or identity isolation failed");
    }

    private static void RetriesIconLoad()
    {
        var cache = IconCacheService.Instance;
        try { cache.LoadAsync((IntPtr)1, 1, 1, () => throw new FormatException()).GetAwaiter().GetResult(); }
        catch (FormatException) { }
        bool retried = false;
        cache.LoadAsync((IntPtr)1, 1, 1, () => { retried = true; return null; }).GetAwaiter().GetResult();
        Assert(retried, "Failed request remained cached");
    }

    private static void PrunesIconCache()
    {
        var cache = IconCacheService.Instance;
        uint pid = (uint)Environment.ProcessId;
        long stamp = ProcessIdentity.ReadCreationTime(pid)!.Value;
        var path = cache.GetProcessPath(pid, stamp) ?? throw new Exception("Missing test path");
        var icon = new DrawingImage();
        icon.Freeze();
        cache.SetExeIcon(path, icon);
        var visible = new HashSet<uint> { pid };
        var times = new Dictionary<uint, long?> { [pid] = stamp };
        cache.TrimProcessCache(visible, times);
        cache.TrimIconCaches();
        Assert(cache.TryGetExeIcon(path, out _), "Live icon evicted");
        times[pid] = stamp + 1;
        cache.TrimProcessCache(visible, times);
        cache.TrimIconCaches();
        Assert(!cache.TryGetExeIcon(path, out _), "Stale process path kept icon alive");
    }
}
