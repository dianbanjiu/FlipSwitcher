using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using FlipSwitcher.Core;
using FlipSwitcher.Models;
using FlipSwitcher.Services;
using FlipSwitcher.ViewModels;

namespace FlipSwitcher.Views;

/// <summary>
/// Main window with Fluent 2 design for window switching
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly HotkeyService _hotkeyService;
    private bool _isClosing;
    private bool _isAltTabMode; // Track if we're in Alt+Tab hold mode
    private int _openSession;
    private bool _confirmPending;
    private AppWindow? _pressedRow;
    private readonly System.Windows.Threading.DispatcherTimer _actionNoticeTimer = new()
    {
        Interval = TimeSpan.FromSeconds(2)
    };

    public static readonly DependencyProperty IsSearchModeProperty = DependencyProperty.Register(
        nameof(IsSearchMode),
        typeof(bool),
        typeof(MainWindow));

    public bool IsSearchMode
    {
        get => (bool)GetValue(IsSearchModeProperty);
        private set => SetValue(IsSearchModeProperty, value);
    }

    public HotkeyService HotkeyService => _hotkeyService;

    public MainWindow()
    {
        InitializeComponent();
        _actionNoticeTimer.Tick += (_, _) => ClearActionNotice();

        _viewModel = (MainViewModel)DataContext;
        _viewModel.WindowActivated += ViewModel_WindowActivated;
        _viewModel.ActivationBusy += (_, _) => ShowActionNotice("ActivationBusy");

        _hotkeyService = new HotkeyService();
        _hotkeyService.HotkeyPressed += HotkeyService_HotkeyPressed;
        _hotkeyService.NavigationRequested += HotkeyService_NavigationRequested;
        _hotkeyService.AltReleased += HotkeyService_AltReleased;
        _hotkeyService.CloseWindowRequested += HotkeyService_CloseWindowRequested;
        _hotkeyService.StopProcessRequested += HotkeyService_StopProcessRequested;
        _hotkeyService.SearchModeRequested += HotkeyService_SearchModeRequested;
        _hotkeyService.EscapePressed += HotkeyService_EscapePressed;
        _hotkeyService.SettingsRequested += HotkeyService_SettingsRequested;
        _hotkeyService.GroupByProcessRequested += HotkeyService_GroupByProcessRequested;
        _hotkeyService.UngroupFromProcessRequested += HotkeyService_UngroupFromProcessRequested;

        // Listen for settings changes
        SettingsService.Instance.SettingsChanged += OnSettingsChanged;

        // Apply theme on Windows 11
        Loaded += (s, e) => ApplyWindowEffects();

        // Prevent double-click maximize
        MouseDoubleClick += (s, e) => e.Handled = true;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // Register global hotkeys based on settings
        var settings = SettingsService.Instance.Settings;
        _hotkeyService.RegisterHotkeys(this, settings.UseAltSpace, settings.UseAltTab);

        // Update hotkey display
        UpdateHotkeyDisplay();

        // Intercept window messages to prevent double-click maximize
        var hwndSource = PresentationSource.FromVisual(this) as HwndSource;
        if (hwndSource != null)
        {
            hwndSource.AddHook(WndProc);
        }

        // Initially hide the window
        Hide();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Block double-click on title bar to prevent maximize
        if (msg == (int)NativeMethods.WM_NCLBUTTONDBLCLK)
        {
            handled = true;
            return IntPtr.Zero;
        }

        // Block SC_MAXIMIZE system command
        if (msg == (int)NativeMethods.WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == NativeMethods.SC_MAXIMIZE)
        {
            handled = true;
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        // Re-register hotkeys when settings change
        var settings = SettingsService.Instance.Settings;
        _hotkeyService.RegisterHotkeys(this, settings.UseAltSpace, settings.UseAltTab);

        // Update hotkey display
        UpdateHotkeyDisplay();
    }

    private const int DarkModeEnabled = 1;
    private const int DarkModeDisabled = 0;

    private void UpdateHotkeyDisplay()
    {
        HotkeyDisplayText.Text = _hotkeyService.CurrentHotkey;
    }

    private void ApplyWindowEffects()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var settings = SettingsService.Instance.Settings;

        try
        {
            bool isDark = settings.Theme switch
            {
                Services.AppTheme.Light => false,
                Services.AppTheme.Latte => false,
                _ => true
            };
            int darkMode = isDark ? DarkModeEnabled : DarkModeDisabled;
            NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
        }
        catch
        {
            // Fallback on older Windows versions
        }
    }

    private async void HotkeyService_HotkeyPressed(object? sender, EventArgs e)
    {
        if (IsVisible)
        {
            HideWindow();
        }
        else
        {
            // Check if this is Alt+Tab mode
            await OpenSwitcherAsync(_hotkeyService.LastActivationWasAltTab);
        }
    }

    private void HotkeyService_NavigationRequested(object? sender, NavigationEventArgs e)
    {
        if (!IsVisible) return;

        if (e.Direction == NavigationDirection.Next)
            _viewModel.MoveSelectionDown();
        else
            _viewModel.MoveSelectionUp();

        ScrollSelectedIntoView();
    }

    private void HotkeyService_AltReleased(object? sender, EventArgs e)
    {
        if (!IsVisible) return;

        // When Alt is released in Alt+Tab mode, activate the selected window
        if (_isAltTabMode)
        {
            ActivateSelectedWindow();
        }
    }

    private void ActivateSelectedWindow()
    {
        if (_viewModel.IsRefreshing)
        {
            _confirmPending = true;
            return;
        }
        _viewModel.FlushPendingSearch();
        var selectedWindow = _viewModel.SelectedWindow;
        if (selectedWindow == null || _viewModel.IsClosing(selectedWindow))
        {
            HideWindow();
            return;
        }

        // Skip activation for elevated windows when not running as admin
        if (selectedWindow.IsElevated && !AdminService.IsRunningAsAdmin())
        {
            HideWindow();
            return;
        }

        _viewModel.ActivateSelected();
    }

    private void HotkeyService_CloseWindowRequested(object? sender, EventArgs e)
    {
        if (!IsVisible) return;

        TryCloseSelectedWindow();
    }

    private void TryCloseSelectedWindow()
    {
        TryCloseWindow(_viewModel.SelectedWindow);
    }

    private void TryCloseWindow(AppWindow? window)
    {
        ClearActionNotice();
        var result = _viewModel.CloseWindow(window);
        if (result == CloseResult.RequiresAdministrator)
        {
            // Cannot close elevated window, show prompt
            FluentDialog.Show(
                LanguageService.GetString("MsgCannotCloseElevatedWindow"),
                LanguageService.GetString("AppTitle"),
                FluentDialogButton.OK,
                FluentDialogIcon.Warning,
                this);
        }
        else if (result is CloseResult.Unavailable or CloseResult.Failed)
        {
            ShowActionNotice(result == CloseResult.Unavailable ? "CloseUnavailable" : "CloseFailed");
        }
    }

    private void ShowActionNotice(string resourceKey)
    {
        // A rejected action must not be retried automatically on Alt release.
        _confirmPending = false;
        _isAltTabMode = false;
        _actionNoticeTimer.Stop();
        ActionNotice.SetResourceReference(TextBlock.TextProperty, resourceKey);
        ActionNotice.Visibility = Visibility.Visible;
        _actionNoticeTimer.Start();
    }

    private void ClearActionNotice()
    {
        _actionNoticeTimer.Stop();
        ActionNotice.Visibility = Visibility.Collapsed;
    }

    private void HotkeyService_StopProcessRequested(object? sender, EventArgs e)
    {
        if (!IsVisible) return;

        _viewModel.StopSelectedProcess();
    }

    private void HotkeyService_SearchModeRequested(object? sender, EventArgs e)
    {
        if (!IsVisible) return;

        EnterSearchMode();
    }

    private void EnterSearchMode()
    {
        _confirmPending = false;
        _isAltTabMode = false;
        IsSearchMode = true;
        _hotkeyService.SetSearchMode(true);

        ForceActivateWindow();

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            ForceActivateWindow();
            SearchBox.Focus();
            Keyboard.Focus(SearchBox);
            SearchBox.SelectAll();
        }));
    }

    private void ForceActivateWindow()
    {
        // Use the same techniques as AppWindow.Activate to force focus
        var hwnd = new WindowInteropHelper(this).Handle;

        // Simulate Alt key to allow SetForegroundWindow
        NativeMethods.keybd_event(NativeMethods.VK_ALT, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VK_ALT, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY | NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);

        NativeMethods.SetForegroundWindow(hwnd);
        NativeMethods.BringWindowToTop(hwnd);

        Activate();
        Focus();
    }

    private void HotkeyService_EscapePressed(object? sender, EventArgs e)
    {
        // Always hide window when Escape is pressed, regardless of any state
        HideWindow();
    }

    private void HotkeyService_SettingsRequested(object? sender, EventArgs e)
    {
        // Hide main window and open settings
        HideWindow();
        _hotkeyService.SetSettingsWindowOpen(true);
        var settingsWindow = new SettingsWindow(_hotkeyService);
        settingsWindow.Owner = this;
        settingsWindow.Closed += (s, args) => _hotkeyService.SetSettingsWindowOpen(false);
        settingsWindow.ShowDialog();
    }

    private void HotkeyService_GroupByProcessRequested(object? sender, EventArgs e)
    {
        if (!IsVisible) return;
        _viewModel.GroupByProcess();
        ScrollSelectedIntoView();
    }

    private void HotkeyService_UngroupFromProcessRequested(object? sender, EventArgs e)
    {
        if (!IsVisible) return;
        _viewModel.UngroupFromProcess();
        ScrollSelectedIntoView();
    }

    public async Task OpenSwitcherAsync(bool altTabMode = false)
    {
        int session = ++_openSession;
        _confirmPending = false;
        _isAltTabMode = altTabMode;
        IsSearchMode = false;
        _hotkeyService.SetSearchMode(false);
        // Reset grouping state to ensure the full list is shown
        _viewModel.ResetGrouping();
        _viewModel.ClearSearch();

        var settings = SettingsService.Instance.Settings;
        bool openSearchDirectly = settings.OpenSearchOnActivation;

        // When opening search directly, don't use Alt+Tab hold mode
        if (openSearchDirectly)
            _isAltTabMode = false;

        // Clear stale selection and mark the session as loading before accepting input.
        var refresh = _viewModel.RefreshWindowsAsync(selectSecondWindow: _isAltTabMode);
        if (SettingsService.Instance.Settings.ShowOnMouseScreen)
        {
            PositionOnMouseScreen();
        }
        else
        {
            var workArea = SystemParameters.WorkArea;
            Left = (workArea.Width - Width) / 2 + workArea.Left;
            Top = (workArea.Height - Height) / 2 + workArea.Top;
        }

        Show();
        Activate();

        // Notify hotkey service that we're visible
        _hotkeyService.SetVisible(true);

        if (openSearchDirectly)
        {
            EnterSearchMode();
        }
        else
        {
            // Focus the search box (but don't select all in Alt+Tab mode)
            SearchBox.Focus();
            if (!_isAltTabMode)
            {
                SearchBox.SelectAll();
            }
        }

        try
        {
            await refresh;
        }
        catch
        {
            if (session == _openSession) HideWindow();
            throw;
        }
        if (session != _openSession || !IsVisible || _isClosing) return;
        if (_confirmPending)
        {
            _confirmPending = false;
            ActivateSelectedWindow();
            return;
        }

        // Delay scroll execution to ensure layout is complete. Fire-and-forget: DispatcherOperation
        // is awaitable, so discard it explicitly.
        _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (session == _openSession && IsVisible) ScrollToTopThenSelected();
        }));
    }

    private void PositionOnMouseScreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        if (!NativeMethods.GetCursorPos(out var cursorPos)) return;

        var hMonitor = NativeMethods.MonitorFromPoint(cursorPos, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var monitorInfo = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(hMonitor, ref monitorInfo)) return;

        double targetDpiScale = 1.0;
        if (NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out uint _) == 0)
            targetDpiScale = dpiX / 96.0;

        int expectedWidthPx = (int)(640 * targetDpiScale);
        int expectedHeightPx = (int)(520 * targetDpiScale);

        var rc = monitorInfo.rcWork;
        int x = rc.Left + (rc.Right - rc.Left - expectedWidthPx) / 2;
        int y = rc.Top + (rc.Bottom - rc.Top - expectedHeightPx) / 2;

        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST,
            x, y, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private void HideWindow()
    {
        if (!_isClosing)
        {
            _openSession++;
            ClearActionNotice();
            _pressedRow = null;
            _confirmPending = false;
            _viewModel.EndSession();
            Hide();
            _viewModel.ClearSearch();
            _isAltTabMode = false;
            IsSearchMode = false;

            // Notify hotkey service that we're hidden
            _hotkeyService.SetVisible(false);
            _hotkeyService.SetSearchMode(false);
        }
    }

    private void Window_Deactivated(object sender, EventArgs e)
    {
        if (_confirmPending && _viewModel.IsRefreshing) return;
        // Don't hide if in Alt+Tab mode AND Alt key is still pressed (user might be holding Alt)
        if (_isAltTabMode)
        {
            // Check if Alt is still pressed - if not, we should hide
            if (IsAltKeyPressed())
            {
                return;
            }
            if (_viewModel.IsRefreshing)
            {
                _confirmPending = true;
                return;
            }
            // Alt is no longer pressed, exit Alt+Tab mode
            _isAltTabMode = false;
        }

        // Check if HideOnFocusLost setting is enabled
        if (!SettingsService.Instance.Settings.HideOnFocusLost)
        {
            // In search mode with HideOnFocusLost disabled, try to regain focus
            if (IsSearchMode)
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
                {
                    if (IsSearchMode && IsVisible)
                    {
                        ForceActivateWindow();
                        SearchBox.Focus();
                        Keyboard.Focus(SearchBox);
                    }
                }));
            }
            return;
        }

        HideWindow();
    }

    /// <summary>
    /// Check if any Alt key is currently pressed
    /// </summary>
    private bool IsAltKeyPressed()
    {
        return (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0 ||
               (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LMENU) & 0x8000) != 0 ||
               (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RMENU) & 0x8000) != 0;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                HideWindow();
                e.Handled = true;
                break;

            case Key.Enter:
                ActivateSelectedWindow();
                e.Handled = true;
                break;

            case Key.Up:
                _viewModel.MoveSelectionUp();
                ScrollSelectedIntoView();
                e.Handled = true;
                break;

            case Key.Down:
                _viewModel.MoveSelectionDown();
                ScrollSelectedIntoView();
                e.Handled = true;
                break;

            case Key.Right:
                // When search box focused: Alt+Right groups, plain Right moves cursor
                if (SearchBox.IsFocused && Keyboard.Modifiers != ModifierKeys.Alt)
                    break;
                _viewModel.GroupByProcess();
                ScrollSelectedIntoView();
                e.Handled = true;
                break;

            case Key.Left:
                // When search box focused: Alt+Left ungroups, plain Left moves cursor
                if (SearchBox.IsFocused && Keyboard.Modifiers != ModifierKeys.Alt)
                    break;
                _viewModel.UngroupFromProcess();
                ScrollSelectedIntoView();
                e.Handled = true;
                break;

            case Key.Tab:
                if (Keyboard.Modifiers == ModifierKeys.Shift)
                    _viewModel.MoveSelectionUp();
                else
                    _viewModel.MoveSelectionDown();
                ScrollSelectedIntoView();
                e.Handled = true;
                break;

            case Key.System when e.SystemKey == Key.W:
            case Key.W:
                // Alt+W to close selected window
                if (Keyboard.Modifiers == ModifierKeys.Alt)
                {
                    if (!e.IsRepeat) TryCloseSelectedWindow();
                    e.Handled = true;
                }
                break;

            case Key.D:
                // Alt+D to stop selected process
                if (Keyboard.Modifiers == ModifierKeys.Alt)
                {
                    _viewModel.StopSelectedProcess();
                    e.Handled = true;
                }
                break;

            case Key.S:
                // Alt+S to enter search mode
                if (Keyboard.Modifiers == ModifierKeys.Alt)
                {
                    EnterSearchMode();
                    e.Handled = true;
                }
                break;

            case Key.OemComma:
                // Alt+, to open settings
                if (Keyboard.Modifiers == ModifierKeys.Alt)
                {
                    HotkeyService_SettingsRequested(this, EventArgs.Empty);
                    e.Handled = true;
                }
                break;
        }
    }

    private void ScrollSelectedIntoView()
    {
        if (_viewModel.SelectedWindow != null)
        {
            WindowList.ScrollIntoView(_viewModel.SelectedWindow);
        }
    }

    /// <summary>
    /// Force scroll to top of list (used during initialization)
    /// </summary>
    private void ScrollToTopThenSelected()
    {
        if (_viewModel.FilteredWindows.Count == 0) return;

        // Get the internal ScrollViewer and force scroll to top
        var scrollViewer = GetScrollViewer(WindowList);
        if (scrollViewer != null)
        {
            scrollViewer.ScrollToTop();
        }
        else
        {
            // Fallback: scroll to first item
            WindowList.ScrollIntoView(_viewModel.FilteredWindows[0]);
        }
    }

    /// <summary>
    /// Get the internal ScrollViewer of a ListBox
    /// </summary>
    private static System.Windows.Controls.ScrollViewer? GetScrollViewer(System.Windows.DependencyObject element)
    {
        if (element is System.Windows.Controls.ScrollViewer sv)
            return sv;

        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(element, i);
            var result = GetScrollViewer(child);
            if (result != null)
                return result;
        }
        return null;
    }

    private static T? FindVisualAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element != null)
        {
            if (element is T ancestor)
                return ancestor;

            element = element switch
            {
                Visual => VisualTreeHelper.GetParent(element),
                ContentElement contentElement => ContentOperations.GetParent(contentElement)
                    ?? (contentElement as FrameworkContentElement)?.Parent,
                _ => LogicalTreeHelper.GetParent(element)
            };
        }

        return null;
    }

    private void WindowList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _pressedRow = FindVisualAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext as AppWindow;
    }

    private void WindowList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var source = e.OriginalSource as DependencyObject;
        var pressed = _pressedRow;
        _pressedRow = null;
        var button = FindVisualAncestor<ButtonBase>(source);
        var window = FindVisualAncestor<ListBoxItem>(source)?.DataContext as AppWindow;

        // A recycled container may now represent another result, including its close button.
        if (window == null || window != pressed)
        {
            if (button != null)
            {
                e.Handled = true;
                if (button.IsMouseCaptured) button.ReleaseMouseCapture();
            }
            return;
        }

        // Interactive controls inside a row own their clicks. In particular, the search-mode
        // close button must not activate the target window before its Click event runs.
        if (button != null) return;

        if (_viewModel.TrySelectResult(window))
            ActivateSelectedWindow();
    }

    private void WindowCloseButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;

        if (!IsSearchMode || sender is not FrameworkElement { DataContext: AppWindow window })
            return;

        TryCloseWindow(window);
        SearchBox.Focus();
    }

    private void ViewModel_WindowActivated(object? sender, EventArgs e)
    {
        _hotkeyService.SetIgnoreAltRelease(true);
        try
        {
            _viewModel.ResetGrouping();
            HideWindow();
        }
        finally
        {
            _hotkeyService.SetIgnoreAltRelease(false);
        }
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Prevent closing, just hide instead
        if (!_isClosing)
        {
            e.Cancel = true;
            HideWindow();
        }
        else
        {
            SettingsService.Instance.SettingsChanged -= OnSettingsChanged;
            _actionNoticeTimer.Stop();
            _viewModel.Dispose();
            base.OnClosing(e);
            _hotkeyService.Dispose();
        }
    }

    public void ForceClose()
    {
        _isClosing = true;
        Close();
    }
}
