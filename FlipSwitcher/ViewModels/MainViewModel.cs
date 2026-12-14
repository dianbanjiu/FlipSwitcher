using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
public class MainViewModel : ObservableObject, IDisposable
{
    private readonly Func<List<AppWindow>> _enumerateWindows;
    private readonly Action<AppWindow> _activateWindow;
    private readonly Func<AppWindow, bool> _stopProcess;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private int _refreshVersion;
    private int _pendingNavigation;
    private bool _disposed;
    private readonly WindowCloseTracker _closures;
    internal bool IsCheckingClosures => _closures.IsChecking;
    internal bool IsClosing(AppWindow window) => _closures.IsClosing(window);
    private string _searchText = string.Empty;
    private readonly WindowActivationService _activationService = new();
    private AppWindow? _selectedWindow;
    private List<AppWindow> _windows = new();
    private string? _groupedProcessName;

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
        _closures = new WindowCloseTracker(clock ?? TimeProvider.System, RemoveClosedWindow);
        _enumerateWindows = enumerateWindows;
        _activateWindow = activateWindow ?? (window => window.Activate());
        _stopProcess = stopProcess ?? WindowActionService.StopProcess;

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
        _closures.Dispose();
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

    public ObservableCollection<AppWindow> FilteredWindows { get; } = new();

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
    public event EventHandler? ActivationBusy;

    private void NotifyWindowCountChanged()
    {
        OnPropertyChanged(nameof(WindowCount));
        OnPropertyChanged(nameof(HasWindows));
        OnPropertyChanged(nameof(NoWindowsFound));
    }

    private void SelectWindowAfterRemoval(int currentIndex)
    {
        if (FilteredWindows.Count > 0)
        {
            var newIndex = Math.Clamp(currentIndex, 0, FilteredWindows.Count - 1);
            SelectedWindow = FilteredWindows[newIndex];
        }
        else if (_groupedProcessName != null)
        {
            ResetGrouping();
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
        _closures.Reset();
    }

    public async Task RefreshWindowsAsync(bool selectSecondWindow = false)
    {
        int version = ++_refreshVersion;
        IsRefreshing = true;
        _pendingNavigation = 0;
        _searchDebounceTimer.Stop();
        SelectedWindow = null;
        // Keep recycled containers until the current session has a replacement snapshot.
        _closures.Reset();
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
            if (_pendingNavigation != 0 && SelectedWindow != null)
                SelectedWindow = WindowList.Move(FilteredWindows, SelectedWindow, _pendingNavigation);
        }
        catch
        {
            if (version == _refreshVersion)
            {
                _windows = new List<AppWindow>();
                WindowList.Update(FilteredWindows, _windows);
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
        if (_groupedProcessName != null && !_windows.Any(window => window.ProcessName == _groupedProcessName))
            ResetGrouping();
        FilterWindows(selectSecondWindow);
    }

    private void FilterWindows()
    {
        if (!IsRefreshing) FilterWindows(selectSecondWindow: false, preferred: SelectedWindow);
    }

    private void FilterWindows(bool selectSecondWindow, AppWindow? preferred = null)
    {
        var filtered = WindowFilter.Apply(_windows, SearchText, _groupedProcessName,
            SettingsService.Instance.Settings.EnablePinyinSearch);
        WindowList.Update(FilteredWindows, filtered);
        NotifyWindowCountChanged();
        // ListBox can clear its two-way selection during the diff. Use the captured reference.
        SelectedWindow = WindowList.Select(FilteredWindows, preferred, selectSecondWindow);
    }

    public void MoveSelectionUp() => MoveSelection(-1);

    public void MoveSelectionDown() => MoveSelection(1);

    private void MoveSelection(int offset)
    {
        if (IsRefreshing)
        {
            _pendingNavigation += offset;
            return;
        }

        FlushPendingSearch();
        SelectedWindow = WindowList.Move(FilteredWindows, SelectedWindow, offset);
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

    public CloseResult CloseWindow(AppWindow? window) =>
        IsCurrentResult(window) ? _closures.Request(window) : CloseResult.Unavailable;

    internal void CheckPendingClosures() => _closures.Check();

    private void RemoveClosedWindow(AppWindow window)
    {
        int index = FilteredWindows.IndexOf(window);
        bool wasSelected = ReferenceEquals(SelectedWindow, window);
        _windows.Remove(window);
        FilteredWindows.Remove(window);
        if (wasSelected) SelectWindowAfterRemoval(index);
        NotifyWindowCountChanged();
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

    internal bool TrySelectResult([NotNullWhen(true)] AppWindow? window)
    {
        if (!IsCurrentResult(window)) return false;
        SelectedWindow = window;
        return true;
    }

    private void SwitchToWindow(AppWindow? window)
    {
        if (!TrySelectResult(window) || IsClosing(window)) return;

        var task = _activationService.TryActivate(window.Handle, () => _activateWindow(window),
            onAccepted: () => WindowActivated?.Invoke(this, EventArgs.Empty));
        if (task == null) ActivationBusy?.Invoke(this, EventArgs.Empty);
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

        _groupedProcessName = SelectedWindow.ProcessName;
        FilterWindows(selectSecondWindow: false);
    }

    public void UngroupFromProcess()
    {
        if (IsRefreshing || _groupedProcessName == null) return;

        var processName = _groupedProcessName;
        ResetGrouping();
        FilterWindows(selectSecondWindow: false);
        SelectedWindow = FilteredWindows.FirstOrDefault(w => w.ProcessName == processName) ?? SelectedWindow;
    }

    public void ResetGrouping() => _groupedProcessName = null;
}
