using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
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
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private int _refreshVersion;
    private int _pendingNavigation;
    private bool _disposed;
    private readonly DispatcherTimer _closeCheckTimer;
    private readonly HashSet<AppWindow> _pendingClose = new();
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

    internal MainViewModel(Func<List<AppWindow>> enumerateWindows, Action<AppWindow>? activateWindow = null)
    {
        _enumerateWindows = enumerateWindows;
        _activateWindow = activateWindow ?? (window => window.Activate());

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
    /// <remarks>
    /// Strategy:
    /// <list type="number">
    ///   <item>Common case: items are mostly the same — perform an index-by-index Replace where
    ///         differences appear. Replace fires a single Replace notification (not Remove+Insert)
    ///         and ListBox handles it efficiently with virtualization.</item>
    ///   <item>If the size differs significantly, fall back to Clear + add-back, which is one
    ///         Reset notification — cheaper than dozens of incremental notifications.</item>
    /// </list>
    /// </remarks>
    private void UpdateFilteredWindows(IReadOnlyList<AppWindow> newList)
    {
        int oldCount = _filteredWindows.Count;
        int newCount = newList.Count;

        // Big delta — Reset is the cheapest single notification.
        if (oldCount == 0 || newCount == 0 || Math.Abs(oldCount - newCount) > newCount / 2 + 4)
        {
            _filteredWindows.Clear();
            for (int i = 0; i < newCount; i++)
                _filteredWindows.Add(newList[i]);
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
    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set
        {
            if (SetProperty(ref _isRefreshing, value))
                OnPropertyChanged(nameof(NoWindowsFound));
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
        _windows = new List<AppWindow>();
        UpdateFilteredWindows(_windows);
        NotifyWindowCountChanged();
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
        FilterWindows(selectSecondWindow: false);
    }

    private void FilterWindows(bool selectSecondWindow)
    {
        List<AppWindow> filtered;
        if (string.IsNullOrWhiteSpace(SearchText))
        {
            filtered = new List<AppWindow>(_windows);
        }
        else
        {
            filtered = new List<AppWindow>(_windows.Count);
            for (int i = 0; i < _windows.Count; i++)
            {
                if (_windows[i].MatchesFilter(SearchText))
                    filtered.Add(_windows[i]);
            }
        }

        if (_isGroupedByProcess)
            filtered.RemoveAll(window => window.ProcessName != _groupedProcessName);

        UpdateFilteredWindows(filtered);
        NotifyWindowCountChanged();

        if (_filteredWindows.Count > 0)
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

    /// <summary>
    /// Close the selected window and refresh the list.
    /// </summary>
    /// <returns>true if closed successfully, false if the window is elevated and we're not admin.</returns>
    public bool CloseSelectedWindow()
    {
        FlushPendingSearch();
        return CloseWindow(SelectedWindow);
    }

    /// <summary>
    /// Close a specific window and update the filtered list without disturbing an unrelated selection.
    /// </summary>
    /// <returns>true if the close request was handled, false if administrator privileges are required.</returns>
    public bool CloseWindow(AppWindow? windowToClose)
    {
        if (windowToClose == null) return true;

        // Check if admin privileges are required.
        if (windowToClose.IsElevated && !Services.AdminService.IsRunningAsAdmin())
        {
            return false;
        }

        // A successful post is only a request: applications may prompt or cancel closing.
        if (windowToClose.Close())
        {
            _pendingClose.Add(windowToClose);
            _closeCheckTimer.Start();
        }
        return true;
    }

    private void CloseCheckTimer_Tick(object? sender, EventArgs e) => CheckPendingClosures();

    internal void CheckPendingClosures()
    {
        foreach (var window in _pendingClose.ToArray())
        {
            if (window.IsStillOpen) continue;
            _pendingClose.Remove(window);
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
        FlushPendingSearch();
        if (SelectedWindow == null) return;

        var targetProcessId = SelectedWindow.ProcessId;
        var currentIndex = FilteredWindows.IndexOf(SelectedWindow);

        try
        {
            using var process = Process.GetProcessById((int)targetProcessId);
            if (!ProcessIdentity.TryStop(SelectedWindow, process, static target => target.Kill(entireProcessTree: true)))
                return;
        }
        catch
        {
            return;
        }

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

    private void SwitchToWindow(AppWindow? window)
    {
        if (window == null) return;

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
        if (SelectedWindow == null || FilteredWindows.Count == 0)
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
        if (!_isGroupedByProcess)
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
