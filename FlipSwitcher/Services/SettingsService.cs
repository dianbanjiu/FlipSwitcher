using System;
using System.IO;
using System.Text.Json;

namespace FlipSwitcher.Services;

/// <summary>
/// Service for managing application settings
/// </summary>
public class SettingsService
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "FlipSwitcher",
        "settings.json");

    private static SettingsService? _instance;
    public static SettingsService Instance => _instance ??= new SettingsService();

    public AppSettings Settings { get; private set; }

    public event EventHandler? SettingsChanged;

    private SettingsService()
    {
        Settings = Load();
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current?.Record(DiagnosticEvent.SettingsReadFailed, ex.HResult);
        }
        return new AppSettings();
    }

    public void Save() => TrySave();

    public bool TrySave(bool notify = true)
    {
        try
        {
            var directory = Path.GetDirectoryName(SettingsPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true });

            // Atomic write: write to temp file first, then replace target to prevent data loss on crash
            var tempPath = SettingsPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, SettingsPath, overwrite: true);

            if (notify) SettingsChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current?.Record(DiagnosticEvent.SettingsWriteFailed, ex.HResult);
            return false;
        }
    }
}

/// <summary>
/// Application settings model
/// </summary>
public class AppSettings
{
    /// <summary>
    /// Use Alt+Tab as the activation hotkey (replaces system Alt+Tab)
    /// </summary>
    public bool UseAltTab { get; set; } = true;

    /// <summary>
    /// Use Alt+Space as the activation hotkey
    /// </summary>
    public bool UseAltSpace { get; set; } = false;

    internal (bool AltSpace, bool AltTab) Hotkeys
    {
        get => (UseAltSpace, UseAltTab);
        set => (UseAltSpace, UseAltTab) = value;
    }

    /// <summary>
    /// Start with Windows
    /// </summary>
    public bool StartWithWindows { get; set; } = false;

    public bool PendingStartupElevation { get; set; }

    /// <summary>
    /// Hide window when focus is lost
    /// </summary>
    public bool HideOnFocusLost { get; set; } = true;

    public AppTheme Theme { get; set; } = AppTheme.Dark;

    /// <summary>
    /// Run as Administrator (requires restart)
    /// </summary>
    public bool RunAsAdmin { get; set; } = false;

    public AppLanguage Language { get; set; } = AppLanguage.English;

    /// <summary>
    /// Check for updates automatically on startup
    /// </summary>
    public bool CheckForUpdates { get; set; } = false;

    /// <summary>
    /// Font family name (empty string means use default)
    /// </summary>
    public string FontFamily { get; set; } = string.Empty;

    /// <summary>
    /// Enable pinyin search for Chinese characters
    /// </summary>
    public bool EnablePinyinSearch { get; set; } = false;

    /// <summary>
    /// Show which monitor each window is on
    /// </summary>
    public bool ShowMonitorInfo { get; set; } = false;

    /// <summary>
    /// Follow system theme (automatically switch between light/dark based on Windows theme)
    /// </summary>
    public bool FollowSystemTheme { get; set; } = false;

    /// <summary>
    /// Open search mode directly when activation hotkey is pressed
    /// </summary>
    public bool OpenSearchOnActivation { get; set; } = false;

    /// <summary>
    /// Show window on the screen where the mouse cursor is located
    /// </summary>
    public bool ShowOnMouseScreen { get; set; } = false;
}

