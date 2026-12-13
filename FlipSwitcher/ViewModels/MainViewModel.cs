using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FlipSwitcher.Models;
using FlipSwitcher.Services;

namespace FlipSwitcher.ViewModels;

/// <summary>
/// ViewModel for the main window switcher.
/// </summary>
/// <remarks>
/// Performance notes (rev 2):
/// <list type="bullet">
///   <item><c>_windows</c> is now a plain <see cref="List{T}"/> — it is never bound to the UI,
///         only used as the source for filtering. <c>FilteredWindows</c> is the only
///         <see cref="ObservableCollection{T}"/> in this VM.</item>
///   <item><see cref="SearchText"/> setter no longer filters synchronously. Instead it kicks
///         off a <see cref="DispatcherTimer"/> that coalesces rapid key strokes into a single
///         filter pass.</item>
///   <item><see cref="UpdateFilteredWindows"/> reworked: in the common case the order matches
///         the previous list (we just diff in place); otherwise we Clear + AddRange. This
///         avoids the O(n²) Insert/RemoveAt notification storm of the previous diff.</item>
/// </list>
/// </remarks>
public class MainViewModel : ObservableObject, IDisposable
{
    private readonly Func<List<AppWindow>> _enumerateWindows;
    private readonly Action<AppWindow> _activateWindow;
    private readonly Func<AppWindow, bool> _stopProcess;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private int _refreshVersion;
    private int _pendingNavigation;
    private bool _disposed;
    private readonly DispatcherTimer _closeCheckTimer;
    private readonly Dictionary<AppWindow, (IntPtr Target, long Started)> _pendingClose = new();
    private readonly TimeProvider _clock;
    internal static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(2);
    internal bool IsCheckingClosures => _closeCheckTimer.IsEnabled;
    internal bool IsClosing(AppWindow window) => _pendingClose.ContainsKey(window);
    private string _searchText = string.Empty;
    private readonly WindowActivationService _activationService = new();
    private AppWindow? _selectedWindow;
    private List<AppWindow> _windows = new();
    private ObservableCollection<AppWindow> _filteredWindows = new();
    private bool _isGroupedByProcess;
    private string? _groupedProcessName;
    private AppWindow? _lastSelectedWindowBeforeGrouping;

    // Debounce timer for SearchText. Idle filter passes are cheap on small lists, but
    // typing 5 characters quickly on a list with pinyin enabled used to trigger 5 full
    // pinyin computations — this collapses to one.
    private readonly DispatcherTimer _searchDebounceTimer;
    private const int SearchDebounceMs = 30;

    public bool ShowMonitorInfo => SettingsService.Instance.Settings.ShowMonitorInfo;

    public MainViewModel() : this(new WindowService().GetWindows)
    {
    }

    internal MainViewModel(Func<List<AppWindow>> enumerateWindows, Action<AppWindow>? activateWindow = null,
        Func<AppWindow, bool>? stopProcess = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _enumerateWindows = enumerateWindows;
        _activateWindow = activateWindow ?? (window => window.Activate());
        _stopProcess = stopProcess ?? StopProcess;

        SwitchToWindowCommand = new RelayCommand<AppWindow>(SwitchToWindow);
        RefreshWindowsCommand = new AsyncRelayCommand(() => RefreshWindowsAsync());
        MoveSelectionUpCommand = new RelayCommand(MoveSelectionUp);
        MoveSelectionDownCommand = new RelayCommand(MoveSelectionDown);
        ActivateSelectedCommand = new RelayCommand(ActivateSelected);

        _searchDebounceTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(SearchDebounceMs)
        };
        _searchDebounceTimer.Tick += SearchDebounceTimer_Tick;
        _closeCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _closeCheckTimer.Tick += CloseCheckTimer_Tick;

        SettingsService.Instance.SettingsChanged += OnSettingsChanged;
    }

    private void SearchDebounceTimer_Tick(object? sender, EventArgs e)
    {
        _searchDebounceTimer.Stop();
        FilterWindows();
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(ShowMonitorInfo));

    public void Dispose()
    {
        _disposed = true;
        EndSession();
        SettingsService.Instance.SettingsChanged -= OnSettingsChanged;
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Tick -= SearchDebounceTimer_Tick;
        _closeCheckTimer.Tick -= CloseCheckTimer_Tick;
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText != value)
            {
                bool wasActive = IsSearchActive;
                _searchText = value;
                OnPropertyChanged();
                if (wasActive != IsSearchActive)
                    OnPropertyChanged(nameof(IsSearchActive));

                // Coalesce rapid keystrokes into a single filter pass.
                _searchDebounceTimer.Stop();
                _searchDebounceTimer.Start();
            }
        }
    }

    public AppWindow? SelectedWindow
    {
        get => _selectedWindow;
        set
        {
            if (_selectedWindow != value)
            {
                if (_selectedWindow != null)
                    _selectedWindow.IsSelected = false;

                _selectedWindow = value;

                if (_selectedWindow != null)
                    _selectedWindow.IsSelected = true;

                OnPropertyChanged();
            }
        }
    }

    public ObservableCollection<AppWindow> FilteredWindows
    {
        get => _filteredWindows;
        set
        {
            _filteredWindows = value;
            OnPropertyChanged();
        }
    }

    public int WindowCount => FilteredWindows.Count;
    public bool HasWindows => FilteredWindows.Count > 0;
    /// <summary>
    /// True whenever the list is empty for any reason. The empty-state panel uses this for
    /// visibility, and switches its caption based on <see cref="IsSearchActive"/> so that
    /// "no matches for search" and "no switchable windows at all" stay distinguishable.
    /// (Pre-rev: this used to require <c>!string.IsNullOrEmpty(SearchText)</c>, which left
    /// the middle of the window blank — neither list nor empty-state — when the OS truly had
    /// no enumerable windows. That blank gap looked like a hung loading screen.)
    /// </summary>
    public bool NoWindowsFound => !IsRefreshing && FilteredWindows.Count == 0;
    public bool IsSearchActive => !string.IsNullOrEmpty(SearchText);

    public ICommand SwitchToWindowCommand { get; }
    public ICommand RefreshWindowsCommand { get; }
    public ICommand MoveSelectionUpCommand { get; }
    public ICommand MoveSelectionDownCommand { get; }
    public ICommand ActivateSelectedCommand { get; }

    public event EventHandler? WindowActivated;

    /// <summary>
    /// Update <see cref="_filteredWindows"/> in place with minimal collection-changed notifications.
    /// </summary>
    private void UpdateFilteredWindows(IReadOnlyList<AppWindow> newList)
    {
        int oldCount = _filteredWindows.Count;
        int newCount = newList.Count;

        if (newCount == 0)
        {
            if (oldCount > 0) _filteredWindows.Clear();
            return;
        }

        // Trim excess.
        while (_filteredWindows.Count > newCount)
            _filteredWindows.RemoveAt(_filteredWindows.Count - 1);

        // Replace mismatches in place.
        int common = Math.Min(_filteredWindows.Count, newCount);
        for (int i = 0; i < common; i++)
        {
            if (!ReferenceEquals(_filteredWindows[i], newList[i]))
                _filteredWindows[i] = newList[i];
        }

        // Append new tail.
        for (int i = _filteredWindows.Count; i < newCount; i++)
            _filteredWindows.Add(newList[i]);
    }

    private void NotifyWindowCountChanged()
    {
        OnPropertyChanged(nameof(WindowCount));
        OnPropertyChanged(nameof(HasWindows));
        OnPropertyChanged(nameof(NoWindowsFound));
    }

    private void ExitGroupingMode()
    {
        _isGroupedByProcess = false;
        _groupedProcessName = null;
        _lastSelectedWindowBeforeGrouping = null;
    }

    private void SelectWindowAfterRemoval(int currentIndex)
    {
        if (FilteredWindows.Count > 0)
        {
            var newIndex = Math.Clamp(currentIndex, 0, FilteredWindows.Count - 1);
            SelectedWindow = FilteredWindows[newIndex];
        }
        else if (_isGroupedByProcess)
        {
            ExitGroupingMode();
            FilterWindows();
            SelectedWindow = FilteredWindows.Count > 0 ? FilteredWindows[0] : null;
        }
        else
        {
            SelectedWindow = null;
        }
    }

    /// <summary>
    /// Refresh the window list.
    /// </summary>
    /// <param name="selectSecondWindow">If true, select the second window (Alt+Tab behavior).</param>
    public void RefreshWindows(bool selectSecondWindow = false)
    {
        // Retained for callers that need a synchronous refresh; never overlap enumeration.
        if (!_refreshGate.Wait(0))
            throw new InvalidOperationException("An asynchronous refresh is already running.");
        EndSession();
        try
        {
            _windows = _enumerateWindows();
            ApplyRefreshedWindows(selectSecondWindow);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private bool _isRefreshing;
    public bool IsListInteractive => !IsRefreshing;
    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (SetProperty(ref _isRefreshing, value))
            {
                OnPropertyChanged(nameof(IsListInteractive));
                OnPropertyChanged(nameof(NoWindowsFound));
            }
        }
    }

    public void EndSession()
    {
        _refreshVersion++;
        IsRefreshing = false;
        _pendingNavigation = 0;
        _searchDebounceTimer.Stop();
        _closeCheckTimer.Stop();
        _pendingClose.Clear();
    }

    public async Task RefreshWindowsAsync(bool selectSecondWindow = false)
    {
        int version = ++_refreshVersion;
        IsRefreshing = true;
        _pendingNavigation = 0;
        _searchDebounceTimer.Stop();
        SelectedWindow = null;
        // Keep recycled containers until the current session has a replacement snapshot.
        _closeCheckTimer.Stop();
        _pendingClose.Clear();
        try
        {
            // Serializes the mutable native enumeration buffers, including older sessions.
            await _refreshGate.WaitAsync();
            List<AppWindow> windows;
            try
            {
                if (_disposed || version != _refreshVersion) return;
                windows = await Task.Run(_enumerateWindows);
            }
            finally
            {
                _refreshGate.Release();
            }
            if (_disposed || version != _refreshVersion) return;
            _windows = windows;
            _searchDebounceTimer.Stop();
            ApplyRefreshedWindows(selectSecondWindow && !IsSearchActive);
            if (FilteredWindows.Count > 0 && SelectedWindow != null)
            {
                int count = FilteredWindows.Count;
                int index = FilteredWindows.IndexOf(SelectedWindow);
                index = ((index + _pendingNavigation) % count + count) % count;
                SelectedWindow = FilteredWindows[index];
            }
        }
        catch
        {
            if (version == _refreshVersion)
            {
                _windows = new List<AppWindow>();
                UpdateFilteredWindows(_windows);
                NotifyWindowCountChanged();
            }
            throw;
        }
        finally
        {
            if (version == _refreshVersion)
            {
                IsRefreshing = false;
                _pendingNavigation = 0;
            }
        }
    }

    public void FlushPendingSearch()
    {
        if (!_searchDebounceTimer.IsEnabled) return;
        _searchDebounceTimer.Stop();
        FilterWindows();
    }

    private void ApplyRefreshedWindows(bool selectSecondWindow)
    {
        if (_isGroupedByProcess && !_windows.Any(window => window.ProcessName == _groupedProcessName))
            ExitGroupingMode();
        FilterWindows(selectSecondWindow);
    }

    private void FilterWindows()
    {
        if (!IsRefreshing) FilterWindows(selectSecondWindow: false, preferred: SelectedWindow);
    }

    private void FilterWindows(bool selectSecondWindow, AppWindow? preferred = null)
    {
        IReadOnlyList<AppWindow> filtered = _windows;
        bool search = !string.IsNullOrWhiteSpace(SearchText);
        if (search || _isGroupedByProcess)
        {
            var matches = new List<AppWindow>(_windows.Count);
            foreach (var window in _windows)
            {
                if (_isGroupedByProcess && window.ProcessName != _groupedProcessName) continue;
                if (!search || window.MatchesFilter(SearchText)) matches.Add(window);
            }
            filtered = matches;
        }

        UpdateFilteredWindows(filtered);
        NotifyWindowCountChanged();

        // ListBox can clear its two-way selection during collection updates.
        // Use the reference captured before the diff, never the old row index.
        if (preferred != null && _filteredWindows.Contains(preferred))
        {
            SelectedWindow = preferred;
        }
        else if (_filteredWindows.Count > 0)
        {
            var index = selectSecondWindow && _filteredWindows.Count > 1 ? 1 : 0;
            SelectedWindow = _filteredWindows[index];
        }
        else
        {
            SelectedWindow = null;
        }
    }

    public void MoveSelectionUp()
    {
        if (IsRefreshing)
        {
            _pendingNavigation--;
            return;
        }
        FlushPendingSearch();
        if (FilteredWindows.Count == 0) return;

        var currentIndex = SelectedWindow != null
            ? FilteredWindows.IndexOf(SelectedWindow)
            : 0;

        var newIndex = currentIndex > 0 ? currentIndex - 1 : FilteredWindows.Count - 1;
        SelectedWindow = FilteredWindows[newIndex];
    }

    public void MoveSelectionDown()
    {
        if (IsRefreshing)
        {
            _pendingNavigation++;
            return;
        }
        FlushPendingSearch();
        if (FilteredWindows.Count == 0) return;

        var currentIndex = SelectedWindow != null
            ? FilteredWindows.IndexOf(SelectedWindow)
            : -1;

        var newIndex = currentIndex < FilteredWindows.Count - 1 ? currentIndex + 1 : 0;
        SelectedWindow = FilteredWindows[newIndex];
    }

    public void ActivateSelected()
    {
        FlushPendingSearch();
        if (SelectedWindow != null)
        {
            SwitchToWindow(SelectedWindow);
        }
    }

    public CloseResult CloseSelectedWindow() => CloseWindow(SelectedWindow);

    // Never redirect an explicit action to the fallback selected by a pending search.
    private bool IsCurrentResult([NotNullWhen(true)] AppWindow? target)
    {
        if (IsRefreshing) return false;
        FlushPendingSearch();
        return target != null && FilteredWindows.Contains(target);
    }

    public CloseResult CloseWindow(AppWindow? window)
    {
        if (!IsCurrentResult(window)) return CloseResult.Unavailable;
        if (IsClosing(window)) return CloseResult.AlreadyPending;
        if (window.IsElevated && !AdminService.IsRunningAsAdmin())
            return CloseResult.RequiresAdministrator;

        var result = window.RequestClose(out var target);
        if (result is CloseResult.Posted or CloseResult.PopupPosted)
        {
            _pendingClose.Add(window, (target, _clock.GetTimestamp()));
            _closeCheckTimer.Start();
        }
        return result;
    }

    private void CloseCheckTimer_Tick(object? sender, EventArgs e) => CheckPendingClosures();

    internal void CheckPendingClosures()
    {
        foreach (var (window, request) in _pendingClose.ToArray())
        {
            // A hidden tray window leaves the list. A minimized window remains visible to Win32.
            bool visible = window.IsStillOpen && Core.NativeMethods.IsWindowVisible(window.Handle);
            if (visible && Core.NativeMethods.IsWindowVisible(request.Target) &&
                _clock.GetElapsedTime(request.Started) < CloseTimeout)
                continue;

            _pendingClose.Remove(window);
            // A cancelled request or a dismissed modal must leave its visible owner in place.
            if (visible) continue;
            int index = FilteredWindows.IndexOf(window);
            bool wasSelected = ReferenceEquals(SelectedWindow, window);
            _windows.Remove(window);
            FilteredWindows.Remove(window);
            if (wasSelected) SelectWindowAfterRemoval(index);
            NotifyWindowCountChanged();
        }
        if (_pendingClose.Count == 0) _closeCheckTimer.Stop();
    }

    /// <summary>
    /// Kill the process of the currently selected window.
    /// </summary>
    public void StopSelectedProcess()
    {
        var target = SelectedWindow;
        if (!IsCurrentResult(target)) return;

        var targetProcessId = target.ProcessId;
        var currentIndex = FilteredWindows.IndexOf(target);
        if (!_stopProcess(target)) return;

        // Remove all windows belonging to the killed process.
        for (int i = _windows.Count - 1; i >= 0; i--)
        {
            if (_windows[i].ProcessId == targetProcessId)
                _windows.RemoveAt(i);
        }
        for (int i = FilteredWindows.Count - 1; i >= 0; i--)
        {
            if (FilteredWindows[i].ProcessId == targetProcessId)
                FilteredWindows.RemoveAt(i);
        }

        NotifyWindowCountChanged();
        SelectWindowAfterRemoval(currentIndex);
    }

    private static bool StopProcess(AppWindow window)
    {
        try
        {
            using var process = Process.GetProcessById((int)window.ProcessId);
            return ProcessIdentity.TryStop(window, process, static target => target.Kill(entireProcessTree: true));
        }
        catch
        {
            return false;
        }
    }

    internal bool TrySelectResult([NotNullWhen(true)] AppWindow? window)
    {
        if (!IsCurrentResult(window)) return false;
        SelectedWindow = window;
        return true;
    }

    private void SwitchToWindow(AppWindow? window)
    {
        if (!TrySelectResult(window) || IsClosing(window)) return;

        // Hide the switcher immediately so the UI stays responsive even when
        // activation is skipped. This also resets the hotkey's ignore-Alt-release flag.
        WindowActivated?.Invoke(this, EventArgs.Empty);
        _ = _activationService.TryActivate(window.Handle, () => _activateWindow(window));
    }

    public void ClearSearch()
    {
        // Stop debounce timer — we're clearing synchronously.
        _searchDebounceTimer.Stop();
        if (_searchText != string.Empty)
        {
            _searchText = string.Empty;
            OnPropertyChanged(nameof(SearchText));
            OnPropertyChanged(nameof(IsSearchActive));
            // Don't call FilterWindows here — RefreshWindows will do it.
        }
    }

    /// <summary>
    /// Group windows by the process of the currently selected window (Right arrow key).
    /// </summary>
    public void GroupByProcess()
    {
        FlushPendingSearch();
        if (IsRefreshing || SelectedWindow == null || FilteredWindows.Count == 0)
            return;

        _lastSelectedWindowBeforeGrouping = SelectedWindow;
        _groupedProcessName = SelectedWindow.ProcessName;
        _isGroupedByProcess = true;

        var groupedWindows = new List<AppWindow>();
        for (int i = 0; i < FilteredWindows.Count; i++)
        {
            if (FilteredWindows[i].ProcessName == _groupedProcessName)
                groupedWindows.Add(FilteredWindows[i]);
        }

        UpdateFilteredWindows(groupedWindows);
        NotifyWindowCountChanged();

        if (FilteredWindows.Count > 0)
        {
            SelectedWindow = FilteredWindows[0];
        }
    }

    /// <summary>
    /// Return to the full list and navigate to the previously selected process (Left arrow key).
    /// </summary>
    public void UngroupFromProcess()
    {
        if (IsRefreshing || !_isGroupedByProcess)
            return;

        _isGroupedByProcess = false;
        var processNameToFind = _groupedProcessName;
        _groupedProcessName = null;

        FilterWindows();

        if (processNameToFind != null && FilteredWindows.Count > 0)
        {
            var targetWindow = FilteredWindows.FirstOrDefault(w => w.ProcessName == processNameToFind);

            if (targetWindow != null)
            {
                SelectedWindow = targetWindow;
            }
            else
            {
                SelectedWindow = FilteredWindows[0];
            }
        }
        else if (FilteredWindows.Count > 0)
        {
            SelectedWindow = FilteredWindows[0];
        }

        _lastSelectedWindowBeforeGrouping = null;
    }

    /// <summary>
    /// Reset grouping state (called after window activation).
    /// </summary>
    public void ResetGrouping()
    {
        if (_isGroupedByProcess)
        {
            ExitGroupingMode();
        }
    }
}
