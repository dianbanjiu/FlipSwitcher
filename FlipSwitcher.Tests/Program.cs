using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using System.Windows.Interop;
using FlipSwitcher.Models;
using FlipSwitcher.ViewModels;
using FlipSwitcher.Core;
using FlipSwitcher.Services;

internal static partial class Program
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [STAThread]
    private static int Main(string[] args)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        if (args is ["--benchmark"])
        {
            PumpTask(BenchmarkRefreshAsync());
            return 0;
        }
        var tests = new (string Name, Action Run)[]
        {
            ("Hotkey snapshots isolate unrelated settings and update both preferences", ChecksHotkeySnapshot),
            ("Installed font names are cached across requests", CachesFontNames),
            ("Startup modes map both preferences", MapsStartupModes),
            ("Startup queries preserve inconclusive results", QueriesStartupRegistration),
            ("Startup reconciliation skips matching and unknown states", ChecksStartupReconciliation),
            ("Startup changes register before cleanup", ChangesStartupMode),
            ("Failed startup changes preserve the previous registration", KeepsStartupRegistration),
            ("Disabling startup removes both registrations without a path", DisablesStartup),
            ("Startup skips unrelated and inaccessible entries", ProtectsUnrelatedStartup),
            ("Startup validates task ownership, path, and elevation", ChecksTaskDefinition),
            ("Startup migration waits for the correct privileges", PlansStartupHandoff),
            ("Startup handoff respects entries disabled by Windows", RespectsDisabledStartup),
            ("Startup changes invalidate queries and serialize writes", SerializesStartupOperations),
            ("Startup query exceptions preserve settings and release the queue", RecoversAfterStartupFailure),
            ("Startup timeouts retain exclusive access until completion", TimesOutStartupOperations),
            ("Position uses configured window dimensions at target DPI", CentersAtTargetDpi),
            ("Position respects negative monitor coordinates and taskbars", CentersWithinWorkArea),
            ("Filtering preserves order, identity and the process group", FiltersSnapshots),
            ("Pinyin matching honors the search setting", FiltersPinyin),
            ("Navigation wraps and handles missing selections", WrapsSelection),
            ("List updates keep the bound collection and support empty results", UpdatesBoundRows),
            ("Closed windows skip background icon lookup", SkipsClosedWindowIcons),
            ("Diagnostics require explicit opt-in", RequiresDiagnosticOptIn),
            ("Diagnostics rotate and retain only structured fields", RotatesDiagnostics),
            ("Unwritable diagnostics do not interrupt the application", ToleratesDiagnosticFailure),
            ("Elevation is captured before binding", CapturesElevation),
            ("Warm refresh updates only changed rows", UpdatesChangedRows),
            ("Pending refresh cannot act on retained rows", ProtectsRetainedRows),
            ("Icon requests share work and respect capacity", BoundsIconLoads),
            ("Failed icon load can retry", RetriesIconLoad),
            ("Icon pruning respects process lifetime", PrunesIconCache),
            ("Window actions reject stale process identities", ChecksProcessIdentity),
            ("Missing creation time permits activation only", ChecksUnknownIdentity),
            ("Blocked A remains deduplicated after B completes", DeduplicatesBlockedWindow),
            ("Full activation capacity keeps the switcher open", () => KeepsRejectedActivationVisible(false)),
            ("Duplicate activation keeps the switcher open", () => KeepsRejectedActivationVisible(true)),
            ("Failed acceptance releases activation capacity", ReleasesAfterAcceptanceFailure),
            ("Popup opening during activation redirects focus", () => ChangesActivationPopup(true)),
            ("Popup closing during activation restores root target", () => ChangesActivationPopup(false)),
            ("Unstable popups stop after one recheck", RejectsUnstablePopup),
            ("Popup changes cannot bypass process validation", RejectsReusedPopupOwner),
            ("Capacity is bounded and recovers without queued requests", BoundsConcurrentActivations),
            ("Failed activation releases its handle", ReleasesAfterFailure),
            ("Concurrent requests for one HWND start one activation", DeduplicatesConcurrentRequests),
            ("Old refresh cannot overwrite a reopened session", RejectsStaleRefresh),
            ("Navigation during refresh is replayed against fresh windows", PreservesPendingNavigation),
            ("Closing a session rejects its pending refresh", CancelsSession),
            ("Failed enumeration releases refresh gate", RecoversAfterRefreshFailure),
            ("Superseded queued refresh is skipped", SkipsSupersededRefresh),
            ("Search typed during enumeration selects the first match", SearchesDuringRefresh),
            ("Immediate search confirmation uses current text", FlushesSearch),
            ("Search keeps the active process group", SearchesWithinGroup),
            ("Debounced search keeps a matching selection", KeepsMatchingSelection),
            ("Mouse activation honors the clicked match", ClicksMatchingRow),
            ("Mouse activation rejects a filtered row", RejectsFilteredClick),
            ("Alt+W keeps the target across search", () => ChecksSearchClose(true)),
            ("Alt+W never closes a replacement result", () => ChecksSearchClose(false)),
            ("Mouse close rejects a filtered row", () => ChecksSearchClose(false, click: true)),
            ("Alt+D keeps the target across search", () => ChecksSearchStop(true)),
            ("Alt+D never stops a replacement result", () => ChecksSearchStop(false)),
            ("Empty results cannot trigger actions", NoActionsOnEmptySearch),
            ("Immediate confirmation uses the last search edit", ConfirmsLatestEdit),
            ("Group navigation starts at the retained match", NavigatesFromGroupMatch),
            ("Cache reuse checks PID and monitor changes", InvalidatesWindowCache),
            ("Monitor snapshot is independent of enumeration buffers", CopiesMonitorSnapshot),
            ("Cancelled close stays listed until HWND is destroyed", ConfirmsWindowClosure),
            ("Close to tray removes a hidden window with a live HWND", ClosesToTray),
            ("Repeated close sends one request", DeduplicatesClose),
            ("Confirmation cannot reactivate a closing window", AvoidsClosingTarget),
            ("Pending close does not block a different target", AllowsDifferentTarget),
            ("Refresh rejects close without replay", RejectsCloseDuringRefresh),
            ("Cancelled close expires and permits retry", ExpiresCancelledClose),
            ("Ending a session stops pending checks", EndsCloseTracking),
            ("Elevated close reports missing privileges", ReportsClosePrivileges),
            ("Enabled owner receives close despite a helper popup", () => ChecksCloseTarget(false)),
            ("Disabled owner redirects close to the modal popup", () => ChecksCloseTarget(true)),
            ("Failed close does not remove a window", RetainsFailedClose),
            ("Non-owner mutex disposal is safe", DisposesNonOwner),
            ("Failed restart restores mutex ownership", RestoresMutexAfterFailedRestart),
            ("Throwing restart restores mutex ownership", RestoresMutexAfterThrow),
            ("Successful restart hands off mutex ownership", HandsOffMutex),
            ("New release returns update details", ReturnsAvailableUpdate),
            ("Current and older releases return up-to-date", ReturnsUpToDate),
            ("Invalid release metadata returns failure", RejectsInvalidRelease),
            ("HTTP failures and timeouts do not report up-to-date", ReportsUpdateFailures),
            ("Update checks can retry after failure", RetriesUpdateCheck),
            ("Concurrent update check returns busy without another request", ReportsConcurrentUpdateCheck),
            ("Holding Alt+W dispatches once per key press", SuppressesCloseRepeats)
        };
        int failures = 0;
        foreach (var test in tests)
        {
            try
            {
                test.Run();
                Console.WriteLine($"PASS: {test.Name}");
            }
            catch (Exception ex)
            {
                failures++;
                Console.Error.WriteLine($"FAIL: {test.Name}: {ex}");
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static void DeduplicatesBlockedWindow()
    {
        var service = new WindowActivationService();
        using var release = new ManualResetEventSlim();
        var a = service.TryActivate((IntPtr)1, () => Assert(release.Wait(Timeout), "A timed out"))!;
        try
        {
            Assert(service.TryActivate((IntPtr)1, () => { }) == null, "Duplicate A accepted");
            Complete(service.TryActivate((IntPtr)2, () =>
            {
                Assert(!Thread.CurrentThread.IsThreadPoolThread, "Activation uses shared pool");
                Assert(Thread.CurrentThread.IsBackground, "Worker prevents process exit");
            })!);
            for (int i = 0; i < 20; i++)
            {
                Assert(service.TryActivate((IntPtr)1, () => { }) == null, "B completion forgot A");
            }
        }
        finally
        {
            release.Set();
            Complete(a);
        }
        Complete(service.TryActivate((IntPtr)1, () => { })!);
    }

    private static void BoundsConcurrentActivations()
    {
        var service = new WindowActivationService();
        using var release = new ManualResetEventSlim();
        var running = new List<Task>();
        int rejectedRuns = 0;
        try
        {
            for (int i = 1; i <= WindowActivationService.MaxConcurrentActivations; i++)
            {
                var task = service.TryActivate((IntPtr)i,
                    () => Assert(release.Wait(Timeout), "Worker timed out"));
                Assert(task != null, "Rejected within capacity");
                running.Add(task!);
            }
            Assert(service.TryActivate((IntPtr)100, () => Interlocked.Increment(ref rejectedRuns)) == null,
                "Exceeded capacity");
        }
        finally
        {
            release.Set();
            Complete(Task.WhenAll(running));
        }
        Assert(rejectedRuns == 0, "Rejected request executed");
        Complete(service.TryActivate((IntPtr)100, () => { })!);
    }

    private static void ReleasesAfterFailure()
    {
        var service = new WindowActivationService();
        var failure = new InvalidOperationException("Simulated activation failure");
        var task = service.TryActivate((IntPtr)1, () => throw failure)!;
        try
        {
            Complete(task);
            throw new Exception("Expected activation failure");
        }
        catch (InvalidOperationException ex) when (ReferenceEquals(ex, failure))
        {
        }
        Complete(service.TryActivate((IntPtr)1, () => { })!);
    }

    private static void DeduplicatesConcurrentRequests()
    {
        var service = new WindowActivationService();
        using var release = new ManualResetEventSlim();
        var requests = new Task?[32];
        try
        {
            Parallel.For(0, requests.Length, i =>
            {
                requests[i] = service.TryActivate((IntPtr)1,
                    () => Assert(release.Wait(Timeout), "Worker timed out"));
            });
            int accepted = 0;
            foreach (var request in requests)
            {
                if (request != null) accepted++;
            }
            Assert(accepted == 1, $"Accepted {accepted} requests for one HWND");
        }
        finally
        {
            release.Set();
            foreach (var request in requests)
            {
                if (request != null) Complete(request);
            }
        }
    }

    private static AppWindow Window(int handle, string title = "Editor", string process = "editor",
        uint pid = 1, int monitor = 1) =>
        new((IntPtr)handle, title, "TestWindow", pid, process, false, false, monitorNumber: monitor);

    private static void PumpUntil(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + Timeout;
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1) };
        timer.Tick += (_, _) =>
        {
            if (predicate() || DateTime.UtcNow >= deadline) frame.Continue = false;
        };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Assert(predicate(), "Dispatcher operation timed out");
    }

    private static void PumpTask(Task task)
    {
        PumpUntil(() => task.IsCompleted);
        task.GetAwaiter().GetResult();
    }

    private static void RejectsStaleRefresh()
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        int calls = 0;
        int active = 0;
        using var vm = new MainViewModel(() =>
        {
            Assert(Interlocked.Increment(ref active) == 1, "Concurrent native enumeration");
            try
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    entered.Set();
                    Assert(release.Wait(Timeout), "Enumeration timed out");
                    return new List<AppWindow> { Window(1, "Old") };
                }
                return new List<AppWindow> { Window(2, "New") };
            }
            finally { Interlocked.Decrement(ref active); }
        });
        var old = vm.RefreshWindowsAsync();
        try
        {
            Assert(entered.Wait(Timeout), "Enumeration did not start");
            vm.EndSession();
            var current = vm.RefreshWindowsAsync();
            release.Set();
            PumpTask(Task.WhenAll(old, current));
            Assert(vm.SelectedWindow?.Title == "New", "Old result replaced current session");
            Assert(calls == 2, "New session was dropped");
        }
        finally { release.Set(); PumpTask(old); }
    }

    private static void PreservesPendingNavigation()
    {
        using var release = new ManualResetEventSlim();
        using var vm = new MainViewModel(() =>
        {
            Assert(release.Wait(Timeout), "Enumeration timed out");
            return new List<AppWindow> { Window(1), Window(2), Window(3) };
        });
        var refresh = vm.RefreshWindowsAsync(selectSecondWindow: true);
        try
        {
            Assert(vm.IsRefreshing && vm.SelectedWindow == null, "Stale selection remained actionable");
            vm.MoveSelectionDown();
            vm.MoveSelectionDown();
            vm.MoveSelectionUp();
            release.Set();
            PumpTask(refresh);
            Assert(vm.SelectedWindow?.Handle == (IntPtr)3, "Navigation was lost during refresh");
        }
        finally { release.Set(); PumpTask(refresh); }
    }

    private static void CancelsSession()
    {
        using var release = new ManualResetEventSlim();
        using var vm = new MainViewModel(() =>
        {
            Assert(release.Wait(Timeout), "Enumeration timed out");
            return new List<AppWindow> { Window(1) };
        });
        var task = vm.RefreshWindowsAsync();
        vm.EndSession();
        release.Set();
        PumpTask(task);
        Assert(vm.SelectedWindow == null && vm.WindowCount == 0, "Hidden session applied results");
    }

    private static void RecoversAfterRefreshFailure()
    {
        int calls = 0;
        var failure = new InvalidOperationException("Enumeration failed");
        using var vm = new MainViewModel(() =>
        {
            if (++calls == 2) throw failure;
            return new List<AppWindow> { Window(1) };
        });
        vm.RefreshWindows();
        try { PumpTask(vm.RefreshWindowsAsync()); }
        catch (InvalidOperationException ex) when (ReferenceEquals(ex, failure)) { }
        Assert(!vm.IsRefreshing && vm.WindowCount == 0 && vm.SelectedWindow == null,
            "Failure exposed the previous snapshot");
        PumpTask(vm.RefreshWindowsAsync());
        Assert(vm.WindowCount == 1, "Failure retained enumeration gate");
    }

    private static void SkipsSupersededRefresh()
    {
        using var release = new ManualResetEventSlim();
        int calls = 0;
        using var vm = new MainViewModel(() =>
        {
            Interlocked.Increment(ref calls);
            Assert(release.Wait(Timeout), "Enumeration timed out");
            return new List<AppWindow> { Window(1), Window(2) };
        });
        var first = vm.RefreshWindowsAsync();
        var superseded = vm.RefreshWindowsAsync(selectSecondWindow: true);
        var latest = vm.RefreshWindowsAsync();
        release.Set();
        PumpTask(Task.WhenAll(first, superseded, latest));
        Assert(calls == 2, "Superseded request performed unnecessary enumeration");
        Assert(vm.SelectedWindow?.Handle == (IntPtr)1, "Latest selection mode was lost");
    }

    private static void SearchesDuringRefresh()
    {
        using var release = new ManualResetEventSlim();
        using var vm = new MainViewModel(() =>
        {
            Assert(release.Wait(Timeout), "Enumeration timed out");
            return new List<AppWindow> { Window(1, "Other"), Window(2, "Match A"), Window(3, "Match B") };
        });
        var refresh = vm.RefreshWindowsAsync(selectSecondWindow: true);
        vm.SearchText = "Match";
        release.Set();
        PumpTask(refresh);
        Assert(vm.WindowCount == 2 && vm.SelectedWindow?.Handle == (IntPtr)2,
            "Search retained Alt-Tab second-item selection");
    }

    private static void FlushesSearch()
    {
        using var activated = new ManualResetEventSlim();
        AppWindow? target = null;
        using var vm = new MainViewModel(() => new List<AppWindow> { Window(1, "Alpha"), Window(2, "Beta") },
            window => { target = window; activated.Set(); });
        vm.RefreshWindows();
        vm.SearchText = "Beta";
        vm.ActivateSelected();
        Assert(activated.Wait(Timeout) && target?.Title == "Beta", "Confirmation activated stale result");
        Assert(vm.WindowCount == 1 && vm.SelectedWindow?.Title == "Beta", "Search used stale selection");
        vm.SearchText = "Alpha";
        vm.MoveSelectionDown();
        Assert(vm.SelectedWindow?.Title == "Alpha", "Navigation did not flush search");
    }

    private static void SearchesWithinGroup()
    {
        using var vm = new MainViewModel(() => new List<AppWindow>
        {
            Window(1, "Alpha", "editor"), Window(2, "Beta", "editor"), Window(3, "Beta", "browser")
        });
        vm.RefreshWindows();
        vm.GroupByProcess();
        vm.SearchText = "Beta";
        vm.FlushPendingSearch();
        Assert(vm.WindowCount == 1 && vm.SelectedWindow?.Handle == (IntPtr)2, "Search escaped process group");
        vm.UngroupFromProcess();
        Assert(vm.WindowCount == 2, "Ungroup lost search constraint");
    }

    private static void InvalidatesWindowCache()
    {
        var window = Window(1);
        Assert(WindowService.CanReuseWindow(window, 1, "Editor", "TestWindow", "editor", false, false, 1),
            "Unchanged window did not reuse cache");
        Assert(!WindowService.CanReuseWindow(window, 2, "Editor", "TestWindow", "editor", false, false, 1),
            "Reused HWND retained old process identity");
        Assert(!WindowService.CanReuseWindow(window, 1, "Editor", "TestWindow", "editor", false, false, 2),
            "Cross-monitor move retained old monitor");
    }

    private static void CopiesMonitorSnapshot()
    {
        var monitor = NativeMethods.MonitorFromWindow(IntPtr.Zero, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var monitors = new List<IntPtr> { IntPtr.Zero, monitor };
        var window = new AppWindow(IntPtr.Zero, "Test", "TestWindow", 1, "test", false, false, monitors);
        monitors.Clear();
        Assert(window.MonitorNumber == 2, "Model retained mutable enumeration buffer");
    }

    private static void ChecksCloseTarget(bool modal)
    {
        const int disabled = 0x08000000;
        const int popupStyle = unchecked((int)0x80000000);
        using var owner = new HwndSource(new HwndSourceParameters("Close owner")
        {
            PositionX = -30000,
            PositionY = -30000,
            Width = 20,
            Height = 20,
            WindowStyle = modal ? disabled : 0
        });
        using var popup = new HwndSource(new HwndSourceParameters("Owned popup")
        {
            PositionX = -30000,
            PositionY = -30000,
            Width = 20,
            Height = 20,
            WindowStyle = popupStyle,
            ParentWindow = owner.Handle
        });
        NativeMethods.ShowWindow(owner.Handle, NativeMethods.SW_SHOWNOACTIVATE);
        NativeMethods.ShowWindow(popup.Handle, NativeMethods.SW_SHOWNOACTIVATE);
        Assert(NativeMethods.GetWindow(owner.Handle, NativeMethods.GW_ENABLEDPOPUP) == popup.Handle,
            "Expected an enabled owned popup");
        var recipients = new List<IntPtr>();
        IntPtr Capture(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == NativeMethods.WM_CLOSE)
            {
                recipients.Add(hwnd);
                handled = true;
            }
            return IntPtr.Zero;
        }
        owner.AddHook(Capture);
        popup.AddHook(Capture);
        var window = new AppWindow(owner.Handle, "Test", "TestWindow", (uint)Environment.ProcessId,
            "test", false, false);
        using var vm = new MainViewModel(() => new() { window });
        vm.RefreshWindows();
        var result = vm.CloseSelectedWindow();
        Assert(vm.CloseSelectedWindow() == CloseResult.AlreadyPending, "Duplicate popup close was accepted");
        PumpUntil(() => recipients.Count > 0);
        Assert(recipients.Count == 1 && recipients[0] == (modal ? popup.Handle : owner.Handle),
            "WM_CLOSE reached the wrong window");
        Assert(result == (modal ? CloseResult.PopupPosted : CloseResult.Posted), "Incorrect close tracking target");
        popup.Dispose();
        vm.CheckPendingClosures();
        Assert(vm.SelectedWindow == window && vm.IsClosing(window) == !modal, "Lost track of owner");
    }

    private static void ClosesToTray()
    {
        using var source = new HwndSource(new HwndSourceParameters("Close to tray")
        {
            PositionX = -30000,
            PositionY = -30000,
            Width = 20,
            Height = 20,
            WindowStyle = 0
        });
        NativeMethods.ShowWindow(source.Handle, NativeMethods.SW_SHOWNOACTIVATE);
        Assert(NativeMethods.IsWindowVisible(source.Handle), "Test window did not become visible");
        source.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == NativeMethods.WM_CLOSE)
            {
                NativeMethods.ShowWindow(hwnd, 0); // SW_HIDE
                handled = true;
            }
            return IntPtr.Zero;
        });
        var window = new AppWindow(source.Handle, "Tray", "TestWindow", (uint)Environment.ProcessId,
            "test", false, false);
        var next = Window(2);
        using var vm = new MainViewModel(() => new List<AppWindow> { window, next });
        vm.RefreshWindows();
        Assert(vm.CloseSelectedWindow() == CloseResult.Posted, "Close request rejected");
        PumpUntil(() => !NativeMethods.IsWindowVisible(source.Handle));
        vm.CheckPendingClosures();
        Assert(window.IsStillOpen && vm.WindowCount == 1 && vm.SelectedWindow == next,
            "Hidden window retained after WM_CLOSE");
    }

    private static void ConfirmsWindowClosure()
    {
        using var source = new HwndSource(new HwndSourceParameters("FlipSwitcher close regression")
        {
            PositionX = -30000,
            PositionY = -30000,
            Width = 100,
            Height = 100,
            WindowStyle = 0
        });
        NativeMethods.ShowWindow(source.Handle, NativeMethods.SW_SHOWNOACTIVATE);
        bool closeReceived = false;
        source.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (msg == NativeMethods.WM_CLOSE) { closeReceived = true; handled = true; }
            return IntPtr.Zero;
        });
        var window = new AppWindow(source.Handle, "Test", "TestWindow", (uint)Environment.ProcessId,
            "test", false, false);
        using var vm = new MainViewModel(() => new List<AppWindow> { window });
        vm.RefreshWindows();
        Assert(vm.CloseWindow(window) == CloseResult.Posted, "Close request rejected");
        PumpUntil(() => closeReceived);
        vm.CheckPendingClosures();
        Assert(vm.WindowCount == 1, "Cancelled close removed a live window");
        source.Dispose();
        vm.CheckPendingClosures();
        Assert(vm.WindowCount == 0 && vm.SelectedWindow == null, "Destroyed window remained listed");
    }

    private static void ChecksProcessIdentity()
    {
        using var source = new HwndSource(new HwndSourceParameters("Identity") { WindowStyle = 0 });
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        uint pid = (uint)process.Id;
        long creation = ProcessIdentity.ReadCreationTime(pid) ?? throw new Exception("Missing creation time");
        AppWindow Snapshot(uint owner, long time) => new(source.Handle, "Editor", "TestWindow",
            owner, "editor", false, false, monitorNumber: 1, processCreationTime: time);
        var live = Snapshot(pid, creation);
        int calls = 0;
        bool Stop(AppWindow window) => ProcessIdentity.TryStop(window, process, _ => calls++);
        Assert(live.HasCurrentOwner() && Stop(live), "Valid owner rejected");
        Assert(!WindowService.CanReuseWindow(live, pid, "Editor", "TestWindow", "editor",
            false, false, 1, creation + 1), "Reused a stale cached window");
        var reused = Snapshot(pid, creation + 1);
        Assert(!reused.HasCurrentOwner() && !Stop(reused), "Reused PID accepted");
        var wrong = Snapshot(pid + 1, creation);
        Assert(!wrong.HasCurrentOwner() && !Stop(wrong), "Wrong PID accepted");
        source.Dispose();
        Assert(!live.HasCurrentOwner() && !Stop(live) && calls == 1, "Destroyed HWND accepted");
    }

    private static void ChecksUnknownIdentity()
    {
        using var source = new HwndSource(new HwndSourceParameters("Unknown") { WindowStyle = 0 });
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var window = new AppWindow(source.Handle, "Test", "TestWindow", (uint)process.Id, "test", false, false);
        Assert(window.HasCurrentOwner(), "Protected window cannot be activated");
        Assert(!ProcessIdentity.TryStop(window, process, _ => throw new Exception("Unexpected stop")),
            "Unverified process accepted");
    }

    private static void RetainsFailedClose()
    {
        var source = new HwndSource(new HwndSourceParameters("FlipSwitcher failed close regression")
        {
            Width = 100,
            Height = 100,
            WindowStyle = 0
        });
        var window = new AppWindow(source.Handle, "Test", "TestWindow", (uint)Environment.ProcessId,
            "test", false, false);
        source.Dispose();
        using var vm = new MainViewModel(() => new List<AppWindow> { window });
        vm.RefreshWindows();
        Assert(vm.CloseWindow(window) == CloseResult.Unavailable && !vm.IsCheckingClosures,
            "Destroyed window started close tracking");
        vm.CheckPendingClosures();
        Assert(vm.WindowCount == 1, "Failed post was treated as successful closure");
    }

    private static bool AcquireOnWorker(string name) => Task.Run(() =>
    {
        using var guard = new SingleInstanceService(name);
        return guard.TryAcquire();
    }).WaitAsync(Timeout).GetAwaiter().GetResult();

    private static void DisposesNonOwner()
    {
        string name = "FlipSwitcher.Tests." + Guid.NewGuid();
        using var guard = new SingleInstanceService(name);
        Assert(guard.TryAcquire(), "Initial ownership failed");
        Assert(!AcquireOnWorker(name), "Duplicate acquired owned mutex");
        guard.Dispose();
        guard.Dispose();
        Assert(AcquireOnWorker(name), "Disposed guard retained mutex");
    }

    private static void RestoresMutexAfterFailedRestart()
    {
        string name = "FlipSwitcher.Tests." + Guid.NewGuid();
        using var guard = new SingleInstanceService(name);
        Assert(guard.TryAcquire(), "Initial ownership failed");
        Assert(!guard.TryRestart(() =>
        {
            Assert(AcquireOnWorker(name), "Mutex not released before launch");
            return false;
        }), "Failed restart reported success");
        Assert(guard.IsOwned && !AcquireOnWorker(name), "Failed launch lost protection");
    }

    private static void RestoresMutexAfterThrow()
    {
        string name = "FlipSwitcher.Tests." + Guid.NewGuid();
        using var guard = new SingleInstanceService(name);
        guard.TryAcquire();
        var failure = new InvalidOperationException("Launch failed");
        try { guard.TryRestart(() => throw failure); }
        catch (InvalidOperationException ex) when (ReferenceEquals(ex, failure)) { }
        Assert(guard.IsOwned && !AcquireOnWorker(name), "Throwing launch lost protection");
    }

    private static void HandsOffMutex()
    {
        string name = "FlipSwitcher.Tests." + Guid.NewGuid();
        using var guard = new SingleInstanceService(name);
        guard.TryAcquire();
        Assert(guard.TryRestart(() => AcquireOnWorker(name)), "New process could not acquire mutex");
        Assert(!guard.IsOwned, "Old process retained ownership");
    }

    private static void Complete(Task task) => task.WaitAsync(Timeout).GetAwaiter().GetResult();

    private static void ChecksHotkeySnapshot()
    {
        var settings = new AppSettings();
        var original = settings.Hotkeys;
        settings.EnablePinyinSearch = !settings.EnablePinyinSearch;
        Assert(settings.Hotkeys == original, "Unrelated preference changed hotkeys");
        settings.Hotkeys = (true, true);
        Assert(settings.Hotkeys != original && settings.UseAltSpace, "Alt+Space change lost");
        settings.Hotkeys = (true, false);
        Assert(settings.UseAltSpace && !settings.UseAltTab, "Alt+Tab change lost");
        var json = System.Text.Json.JsonSerializer.Serialize(settings);
        Assert(!json.Contains("Hotkeys") &&
            System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)?.Hotkeys == settings.Hotkeys,
            "Hotkey storage format changed");
    }

    private static void CachesFontNames()
    {
        var names = FontService.Instance.GetInstalledFonts();
        Assert(names.Count > 0 && ReferenceEquals(names, FontService.Instance.GetInstalledFonts()),
            "Font enumeration returned no names or repeated work");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
