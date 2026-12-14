using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Navigation;
using FlipSwitcher.Core;
using FlipSwitcher.Services;

namespace FlipSwitcher.Views;

/// <summary>
/// Settings window with Fluent 2 design
/// </summary>
public partial class SettingsWindow : Window
{
    private bool _isInitializing = true;
    private bool _isClosing = false;
    private bool _isShowingDialog = false;
    private bool _isRestarting = false;
    private HotkeyService? _hotkeyService;

    /// <summary>
    /// Set whether a dialog is being shown, used to prevent the window from closing when showing a dialog
    /// </summary>
    public void SetShowingDialog(bool showing)
    {
        _isShowingDialog = showing;
    }

    public SettingsWindow()
    {
        InitializeComponent();
        LoadSettingsWithoutStartup();
        UpdateAdminStatusDisplay();
        UpdateVersionDisplay();
        _isInitializing = false;
        // Check startup status asynchronously to avoid blocking the UI
        Loaded += async (_, _) => await SyncStartupSettingAsync();
    }

    public SettingsWindow(HotkeyService? hotkeyService = null) : this()
    {
        _hotkeyService = hotkeyService;
        // If HotkeyService is not provided, try to get it from MainWindow
        if (_hotkeyService == null && Application.Current.MainWindow is MainWindow mainWindow)
        {
            _hotkeyService = mainWindow.HotkeyService;
        }
        if (_hotkeyService != null)
        {
            _hotkeyService.EscapePressed += HotkeyService_EscapePressed;
        }

        // Listen for window deactivation event
        Deactivated += SettingsWindow_Deactivated;

        // Ensure window gets focus after content is rendered (fixes first-open focus issue)
        ContentRendered += SettingsWindow_ContentRendered;
    }

    private void SettingsWindow_ContentRendered(object? sender, EventArgs e)
    {
        // Only need to handle once
        ContentRendered -= SettingsWindow_ContentRendered;

        // Force activate using same technique as MainWindow
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            ForceActivateWindow();
        }));
    }

    private void ForceActivateWindow()
    {
        var hwnd = new WindowInteropHelper(this).Handle;

        // Simulate Alt key to allow SetForegroundWindow
        NativeMethods.keybd_event(NativeMethods.VK_ALT, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
        NativeMethods.keybd_event(NativeMethods.VK_ALT, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY | NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);

        NativeMethods.SetForegroundWindow(hwnd);
        NativeMethods.BringWindowToTop(hwnd);

        Activate();
        Focus();
    }

    private void UpdateVersionDisplay()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        var versionStr = version != null ? $"{version.Major}.{version.Minor}.{version.Build}" : LanguageService.GetString("VersionPreview");
        VersionText.Text = string.Format(LanguageService.GetString("VersionFormat"), versionStr);
    }

    private string DefaultFontDisplayName => LanguageService.GetString("DefaultFontDisplay");

    private bool _fontsLoaded;
    private bool _bindingFonts;

    private void FontFamilyComboBox_DropDownOpened(object? sender, EventArgs e)
    {
        if (_fontsLoaded) return;
        BindFonts(SettingsService.Instance.Settings.FontFamily, FontService.Instance.GetInstalledFonts());
        _fontsLoaded = true;
    }

    private void BindFonts(string? selected, IReadOnlyList<string>? installed = null)
    {
        var choices = new List<string> { DefaultFontDisplayName };
        if (installed != null)
            choices.AddRange(installed);
        else if (!string.IsNullOrWhiteSpace(selected))
            choices.Add(selected);

        _bindingFonts = true;
        try
        {
            FontFamilyComboBox.ItemsSource = choices;
            FontFamilyComboBox.SelectedIndex = string.IsNullOrWhiteSpace(selected)
                ? 0 : Math.Max(0, choices.IndexOf(selected));
        }
        finally
        {
            _bindingFonts = false;
        }
    }

    private void LoadSettingsWithoutStartup()
    {
        var settings = SettingsService.Instance.Settings;
        AltSpaceCheckBox.IsChecked = settings.UseAltSpace;
        AltTabCheckBox.IsChecked = settings.UseAltTab;
        RunAsAdminCheckBox.IsChecked = settings.RunAsAdmin;

        LanguageComboBox.SelectedIndex = (int)settings.Language;

        BindFonts(settings.FontFamily);

        StartWithWindowsCheckBox.IsChecked = settings.StartWithWindows;
        HideOnFocusLostCheckBox.IsChecked = settings.HideOnFocusLost;
        PinyinSearchCheckBox.IsChecked = settings.EnablePinyinSearch;
        ShowMonitorInfoCheckBox.IsChecked = settings.ShowMonitorInfo;
        OpenSearchOnActivationCheckBox.IsChecked = settings.OpenSearchOnActivation;
        ShowOnMouseScreenCheckBox.IsChecked = settings.ShowOnMouseScreen;
        FollowSystemThemeCheckBox.IsChecked = settings.FollowSystemTheme;
        ThemeComboBox.SelectedIndex = (int)settings.Theme;
        CheckForUpdatesCheckBox.IsChecked = settings.CheckForUpdates;

        UpdateThemeControlsState();
        UpdateCurrentHotkeyDisplay();
    }

    private bool _changingStartup;

    private async Task SyncStartupSettingAsync()
    {
        var service = StartupService.Instance;
        int version = service.Version;
        var state = await service.QueryAsync();
        if (_isClosing || !IsLoaded || _changingStartup || version != service.Version) return;
        if (state.HasRegistration is not bool enabled) return;

        var settings = SettingsService.Instance.Settings;
        if (settings.StartWithWindows != enabled)
        {
            settings.StartWithWindows = enabled;
            if (!enabled) settings.PendingStartupElevation = false;
            SettingsService.Instance.TrySave(notify: false);
        }
        RefreshStartupControls();
    }

    private void RefreshStartupControls()
    {
        _isInitializing = true;
        try
        {
            var settings = SettingsService.Instance.Settings;
            StartWithWindowsCheckBox.IsChecked = settings.StartWithWindows;
            RunAsAdminCheckBox.IsChecked = settings.RunAsAdmin;
        }
        finally { _isInitializing = false; }
    }

    private void UpdateAdminStatusDisplay()
    {
        // Display the actual state of the current process
        bool isAdmin = AdminService.IsRunningAsAdmin();

        if (isAdmin)
        {
            AdminStatusBadge.Background = (Brush)FindResource("AccentDefaultBrush");
            AdminStatusText.Text = LanguageService.GetString("SettingsAdminEnabled");
            AdminStatusText.Foreground = (Brush)FindResource("TextOnAccentBrush");
        }
        else
        {
            AdminStatusBadge.Background = (Brush)FindResource("ControlDefaultBrush");
            AdminStatusText.Text = LanguageService.GetString("SettingsAdminDisabled");
            AdminStatusText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        }
    }

    private void SaveSetting<T>(Action<AppSettings, T> setter, T value, Action? afterSave = null)
    {
        if (_isInitializing) return;
        var settings = SettingsService.Instance.Settings;
        setter(settings, value);
        SettingsService.Instance.Save();
        afterSave?.Invoke();
    }

    private void LanguageComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        SaveSetting((s, v) => s.Language = (AppLanguage)v, LanguageComboBox.SelectedIndex, () =>
        {
            LanguageService.Instance.SetLanguage(SettingsService.Instance.Settings.Language);
            _fontsLoaded = false;
            BindFonts(SettingsService.Instance.Settings.FontFamily);
            UpdateAdminStatusDisplay();
        });
    }

    private async void RunAsAdminCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitializing && !_changingStartup) await ChangeStartupAsync(changeAdmin: true);
    }

    private async void StartWithWindowsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (!_isInitializing && !_changingStartup) await ChangeStartupAsync(changeAdmin: false);
    }

    private async Task ChangeStartupAsync(bool changeAdmin)
    {
        _changingStartup = true;
        StartWithWindowsCheckBox.IsEnabled = RunAsAdminCheckBox.IsEnabled = false;
        var settings = SettingsService.Instance.Settings;
        bool previousAdmin = settings.RunAsAdmin;
        bool previousStartup = settings.StartWithWindows;
        bool previousPending = settings.PendingStartupElevation;
        bool enable = StartWithWindowsCheckBox.IsChecked == true;
        bool wantAdmin = RunAsAdminCheckBox.IsChecked == true;
        bool elevated = AdminService.IsRunningAsAdmin();
        bool restart = false;
        bool refresh = false;
        try
        {
            if (changeAdmin && elevated != wantAdmin)
            {
                _isShowingDialog = true;
                restart = FluentDialog.Show(
                    LanguageService.GetString(wantAdmin ? "MsgRestartRequired" : "MsgRestartRequiredNormal"),
                    LanguageService.GetString("MsgRestartRequiredTitle"),
                    FluentDialogButton.YesNo, FluentDialogIcon.Question, this) == FluentDialogResult.Yes;
                _isShowingDialog = false;
            }

            // Keep normal startup until an elevated instance can finish the handoff.
            var plan = StartupChange.Plan(changeAdmin, enable, wantAdmin, elevated);
            var service = StartupService.Instance;
            if (plan.ApplyNow is StartupMode mode && !await service.ApplyAsync(mode))
            {
                refresh = true;
                if (IsLoaded && !_isClosing) ShowStartupErrorMessage(enable);
                return;
            }

            settings.StartWithWindows = enable;
            settings.RunAsAdmin = wantAdmin;
            settings.PendingStartupElevation = plan.PendingElevation;
            if (!SettingsService.Instance.TrySave(notify: false))
            {
                settings.StartWithWindows = previousStartup;
                settings.RunAsAdmin = previousAdmin;
                settings.PendingStartupElevation = previousPending;
                if (plan.ApplyNow.HasValue)
                    await service.ApplyAsync(StartupManager.GetMode(previousStartup, previousAdmin && !previousPending));
                refresh = true;
                if (IsLoaded && !_isClosing) ShowStartupErrorMessage(enable);
                return;
            }

            if (!restart || !IsLoaded || _isClosing) return;
            _isRestarting = true;
            if (App.TryRestart(wantAdmin ? AdminService.RestartAsAdmin : AdminService.RestartAsNormalUser))
                return;

            _isRestarting = false;
            if (wantAdmin)
            {
                settings.RunAsAdmin = previousAdmin;
                settings.PendingStartupElevation = previousPending;
                SettingsService.Instance.TrySave(notify: false);
            }
            _isShowingDialog = true;
            FluentDialog.Show(
                LanguageService.GetString("MsgRestartFailed"),
                LanguageService.GetString("MsgRestartFailedTitle"),
                FluentDialogButton.OK, FluentDialogIcon.Warning, this);
            _isShowingDialog = false;
        }
        finally
        {
            _changingStartup = false;
            if (IsLoaded && !_isClosing && !_isRestarting)
            {
                RefreshStartupControls();
                StartWithWindowsCheckBox.IsEnabled = RunAsAdminCheckBox.IsEnabled = true;
                UpdateAdminStatusDisplay();
                if (refresh) await SyncStartupSettingAsync();
            }
        }
    }

    private void ShowStartupErrorMessage(bool enable)
    {
        _isShowingDialog = true;
        var message = enable
            ? LanguageService.GetString("MsgStartupFailed")
            : LanguageService.GetString("MsgStartupDisabledFailed");
        FluentDialog.Show(
            message,
            LanguageService.GetString("AppTitle"),
            FluentDialogButton.OK,
            FluentDialogIcon.Warning,
            this);
        _isShowingDialog = false;
    }

    private void HideOnFocusLostCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        SaveSetting((s, v) => s.HideOnFocusLost = v, HideOnFocusLostCheckBox.IsChecked == true);
    }

    private void PinyinSearchCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        SaveSetting((s, v) => s.EnablePinyinSearch = v, PinyinSearchCheckBox.IsChecked == true);
    }

    private void ShowMonitorInfoCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        SaveSetting((s, v) => s.ShowMonitorInfo = v, ShowMonitorInfoCheckBox.IsChecked == true);
    }

    private void OpenSearchOnActivationCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        SaveSetting((s, v) => s.OpenSearchOnActivation = v, OpenSearchOnActivationCheckBox.IsChecked == true);
    }

    private void ShowOnMouseScreenCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        SaveSetting((s, v) => s.ShowOnMouseScreen = v, ShowOnMouseScreenCheckBox.IsChecked == true);
    }

    private void ThemeComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        SaveSetting((s, v) => s.Theme = (AppTheme)v, ThemeComboBox.SelectedIndex, () =>
        {
            ThemeService.Instance.ApplyTheme((AppTheme)ThemeComboBox.SelectedIndex);
            UpdateAdminStatusDisplay();
        });
    }

    private void FollowSystemThemeCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        bool followSystem = FollowSystemThemeCheckBox.IsChecked == true;
        var settings = SettingsService.Instance.Settings;
        settings.FollowSystemTheme = followSystem;
        SettingsService.Instance.Save();

        if (followSystem)
        {
            ThemeService.Instance.StartFollowingSystemTheme();
        }
        else
        {
            ThemeService.Instance.StopFollowingSystemTheme();
            ThemeService.Instance.ApplyTheme((AppTheme)ThemeComboBox.SelectedIndex);
        }

        UpdateThemeControlsState();
        UpdateAdminStatusDisplay();
    }

    private void UpdateThemeControlsState()
    {
        bool followSystem = FollowSystemThemeCheckBox.IsChecked == true;
        ThemeComboBox.IsEnabled = !followSystem;
    }

    private void FontFamilyComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_isInitializing || _bindingFonts) return;

        var selectedItem = FontFamilyComboBox.SelectedItem?.ToString();
        var fontFamily = (selectedItem == DefaultFontDisplayName || string.IsNullOrWhiteSpace(selectedItem))
            ? string.Empty
            : selectedItem!;

        SaveSetting((s, v) => s.FontFamily = v, fontFamily, () =>
        {
            FontService.Instance.ApplyFont(fontFamily);
        });
    }

    private void CheckForUpdatesCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        SaveSetting((s, v) => s.CheckForUpdates = v, CheckForUpdatesCheckBox.IsChecked == true);
    }

    private async void CheckForUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        SetUpdateButtonState(isChecking: true);

        try
        {
            var check = await UpdateService.Instance.CheckForUpdatesAsync();
            if (_isClosing || !IsLoaded) return;

            switch (check.Status)
            {
                case UpdateCheckStatus.UpdateAvailable when check.Update is { } updateInfo:
                    ShowUpdateAvailableDialog(updateInfo);
                    break;
                case UpdateCheckStatus.UpToDate:
                    ShowNoUpdateDialog();
                    break;
                case UpdateCheckStatus.Failed:
                    ShowUpdateStatusDialog("MsgUpdateCheckFailed", "MsgUpdateCheckFailedTitle", FluentDialogIcon.Warning);
                    break;
                case UpdateCheckStatus.AlreadyChecking:
                    ShowUpdateStatusDialog("MsgUpdateCheckInProgress", "SettingsCheckForUpdates", FluentDialogIcon.Information);
                    break;
            }
        }
        finally
        {
            SetUpdateButtonState(isChecking: false);
        }
    }

    private void SetUpdateButtonState(bool isChecking)
    {
        CheckForUpdatesButton.IsEnabled = !isChecking;
        CheckForUpdatesButton.Content = isChecking
            ? LanguageService.GetString("SettingsCheckingUpdates")
            : LanguageService.GetString("SettingsCheckForUpdates");
    }

    private void ShowUpdateStatusDialog(string messageKey, string titleKey, FluentDialogIcon icon)
    {
        _isShowingDialog = true;
        try
        {
            FluentDialog.Show(LanguageService.GetString(messageKey), LanguageService.GetString(titleKey),
                FluentDialogButton.OK, icon, this);
        }
        finally
        {
            _isShowingDialog = false;
        }
    }

    private void ShowUpdateAvailableDialog(UpdateInfo updateInfo)
    {
        var message = string.Format(
            LanguageService.GetString("MsgUpdateAvailable"),
            updateInfo.Version);
        _isShowingDialog = true;
        var result = FluentDialog.Show(
            message,
            LanguageService.GetString("MsgUpdateAvailableTitle"),
            FluentDialogButton.YesNo,
            FluentDialogIcon.Information,
            this);
        _isShowingDialog = false;

        if (result == FluentDialogResult.Yes)
        {
            UpdateService.Instance.OpenDownloadPage(updateInfo.DownloadUrl);
        }
    }

    private void ShowNoUpdateDialog()
    {
        _isShowingDialog = true;
        FluentDialog.Show(
            LanguageService.GetString("MsgNoUpdateAvailable"),
            LanguageService.GetString("MsgNoUpdateAvailableTitle"),
            FluentDialogButton.OK,
            FluentDialogIcon.Information,
            this);
        _isShowingDialog = false;
    }

    private void HotkeyCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        // Ensure at least one hotkey is selected
        if (AltSpaceCheckBox.IsChecked != true && AltTabCheckBox.IsChecked != true)
        {
            // Revert the change
            if (sender == AltSpaceCheckBox)
                AltSpaceCheckBox.IsChecked = true;
            else
                AltTabCheckBox.IsChecked = true;

            FluentDialog.Show(
                LanguageService.GetString("MsgAtLeastOneHotkey"),
                LanguageService.GetString("AppTitle"),
                FluentDialogButton.OK,
                FluentDialogIcon.Warning,
                this);
            return;
        }

        var hotkeys = (AltSpaceCheckBox.IsChecked == true, AltTabCheckBox.IsChecked == true);
        if (SettingsService.Instance.Settings.Hotkeys == hotkeys) return;
        SaveSetting((s, v) => s.Hotkeys = v, hotkeys);
        UpdateCurrentHotkeyDisplay();
    }

    private void UpdateCurrentHotkeyDisplay()
    {
        var hotkeys = new List<string>();

        if (AltSpaceCheckBox.IsChecked == true)
            hotkeys.Add(LanguageService.GetString("SettingsAltSpace"));

        if (AltTabCheckBox.IsChecked == true)
            hotkeys.Add(LanguageService.GetString("SettingsAltTab"));

        CurrentHotkeyText.Text = hotkeys.Count > 0
            ? string.Join(LanguageService.GetString("HotkeySeparator"), hotkeys)
            : LanguageService.GetString("HotkeyNone");
    }

    private void TryClose()
    {
        if (!_isClosing && !_isShowingDialog && IsLoaded)
        {
            _isClosing = true;
            Close();
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => TryClose();

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = e.Uri.AbsoluteUri,
            UseShellExecute = true
        });
        e.Handled = true;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            TryClose();
            e.Handled = true;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            TryClose();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    private void HotkeyService_EscapePressed(object? sender, EventArgs e) => TryClose();

    private void SettingsWindow_Deactivated(object? sender, EventArgs e)
    {
        if (!_isClosing && !_isShowingDialog && IsLoaded)
        {
            Dispatcher.BeginInvoke(new Action(TryClose), System.Windows.Threading.DispatcherPriority.Normal);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Deactivated -= SettingsWindow_Deactivated;
        if (_hotkeyService != null)
        {
            _hotkeyService.EscapePressed -= HotkeyService_EscapePressed;
        }
        base.OnClosed(e);
    }
}

