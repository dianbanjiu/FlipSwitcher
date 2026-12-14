using System;
using System.Threading.Tasks;
using System.Windows;
using FlipSwitcher.Services;
using FlipSwitcher.Views;

namespace FlipSwitcher;

public partial class App : Application
{
    private TrayIconService? _trayIconService;
    private static readonly SingleInstanceService InstanceGuard = new("FlipSwitcher_SingleInstance_Mutex");

    internal static bool TryRestart(Func<bool> start)
    {
        try
        {
            bool started = InstanceGuard.TryRestart(start);
            // If another instance won the handoff, this instance must exit even if
            // our launch failed. Callers may continue only while ownership is restored.
            return started || !InstanceGuard.IsOwned;
        }
        finally
        {
            if (!InstanceGuard.IsOwned) Current.Shutdown();
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Check if another instance is already running
        if (!InstanceGuard.TryAcquire())
        {
            // Another instance is already running, exit directly
            Shutdown();
            return;
        }

        base.OnStartup(e);

        // Check if we need to restart with or without admin privileges
        var settings = SettingsService.Instance.Settings;
        bool isAdmin = AdminService.IsRunningAsAdmin();

        if (settings.RunAsAdmin && !isAdmin)
        {
            // Setting says run as admin, but we're not admin - try to elevate
            if (TryRestart(AdminService.RestartAsAdmin))
            {
                Shutdown();
                return;
            }
            // If elevation failed (user cancelled UAC), continue running as normal user
            // but update the setting to reflect reality
            settings.RunAsAdmin = false;
            SettingsService.Instance.Save();
        }
        else if (!settings.RunAsAdmin && isAdmin)
        {
            // Setting says run as normal user, but we're admin - restart as normal user
            if (TryRestart(AdminService.RestartAsNormalUser))
            {
                Shutdown();
                return;
            }
        }

        // Update startup registration to ensure it matches current admin state.
        // Done off the UI/startup thread because admin startup uses Task Scheduler (schtasks
        // child process, up to several seconds). Cold start should never block on this.
        if (settings.StartWithWindows)
        {
            _ = Task.Run(StartupService.UpdateStartupRegistration);
        }

        // Initialize language service
        LanguageService.Instance.Initialize();

        // Initialize theme service and apply theme
        if (settings.FollowSystemTheme)
        {
            ThemeService.Instance.StartFollowingSystemTheme();
        }
        else
        {
            ThemeService.Instance.ApplyTheme(settings.Theme);
        }

        // Apply font setting
        if (!string.IsNullOrWhiteSpace(settings.FontFamily))
        {
            FontService.Instance.ApplyFont(settings.FontFamily);
        }

        // Initialize services
        _trayIconService = new TrayIconService();

        // Check for updates on startup (delayed to avoid blocking)
        if (settings.CheckForUpdates)
        {
            const int UpdateCheckDelayMs = 3000;
            _ = Task.Run(async () =>
            {
                await Task.Delay(UpdateCheckDelayMs);
                await CheckForUpdatesAsync();
            });
        }

        // Set up global exception handling
        DispatcherUnhandledException += (s, args) =>
        {
            // Do not swallow critical exceptions that may cause data corruption
            if (args.Exception is OutOfMemoryException or StackOverflowException or AccessViolationException)
                return;

            try
            {
                var message = string.Format(LanguageService.GetString("MsgErrorOccurred"), args.Exception.Message);
                FluentDialog.Show(message, LanguageService.GetString("MsgErrorTitle"),
                    FluentDialogButton.OK, FluentDialogIcon.Error);
            }
            catch
            {
                // If showing the dialog itself fails, do not swallow the exception
                return;
            }
            args.Handled = true;
        };
    }

    private async Task CheckForUpdatesAsync()
    {
        var check = await UpdateService.Instance.CheckForUpdatesAsync();
        if (check.Status == UpdateCheckStatus.UpdateAvailable && check.Update is { } updateInfo)
        {
            Dispatcher.Invoke(() =>
            {
                // Check if settings window is open, if so set its dialog flag
                var settingsWindow = FindOpenSettingsWindow();
                if (settingsWindow != null)
                {
                    settingsWindow.SetShowingDialog(true);
                }

                var message = string.Format(
                    LanguageService.GetString("MsgUpdateAvailable"),
                    updateInfo.Version);
                var result = FluentDialog.Show(
                    message,
                    LanguageService.GetString("MsgUpdateAvailableTitle"),
                    FluentDialogButton.YesNo,
                    FluentDialogIcon.Information,
                    settingsWindow);

                if (settingsWindow != null)
                {
                    settingsWindow.SetShowingDialog(false);
                }

                if (result == FluentDialogResult.Yes)
                {
                    UpdateService.Instance.OpenDownloadPage(updateInfo.DownloadUrl);
                }
            });
        }
    }

    private Views.SettingsWindow? FindOpenSettingsWindow()
    {
        foreach (Window window in Windows)
        {
            if (window is Views.SettingsWindow settingsWindow && settingsWindow.IsLoaded)
            {
                return settingsWindow;
            }
        }
        return null;
    }


    protected override void OnExit(ExitEventArgs e)
    {
        _trayIconService?.Dispose();
        UpdateService.Instance.Dispose();
        ThemeService.Instance.Dispose();
        InstanceGuard.Dispose();
        // Do not delay shutdown indefinitely if storage is unavailable.
        DiagnosticLog.Current?.CompleteAsync().Wait(TimeSpan.FromMilliseconds(200));
        base.OnExit(e);
    }
}
