using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows.Media;
using FlipSwitcher.Services;

namespace FlipSwitcher.Models;

public enum CloseResult
{
    Unavailable,
    AlreadyPending,
    RequiresAdministrator,
    Failed,
    Posted,
    PopupPosted
}

/// <summary>
/// Represents a window that can be switched to.
/// Icons and pinyin transliterations are resolved through global caches
/// (<see cref="IconCacheService"/>, <see cref="PinyinService"/>) so that
/// re-creating <see cref="AppWindow"/> instances on every refresh stays cheap.
/// </summary>
public class AppWindow : INotifyPropertyChanged
{
    private bool _isSelected;
    private ImageSource? _icon;
    private bool _iconLoading;
    private int? _monitorNumber;
    private readonly List<IntPtr>? _monitors;

    public IntPtr Handle { get; }
    public string Title { get; }
    public string ProcessName { get; }
    public string ClassName { get; }
    public uint ProcessId { get; }
    internal long? ProcessCreationTime { get; }
    public bool IsMinimized { get; }
    public bool IsMaximized { get; }

    public bool? Elevation { get; }
    public bool IsElevated => Elevation == true;

    /// <summary>
    /// The monitor number (1-based) where this window is located.
    /// </summary>
    public int MonitorNumber
    {
        get
        {
            _monitorNumber ??= WindowService.GetMonitorNumber(Handle, _monitors);
            return _monitorNumber.Value;
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged();
            }
        }
    }

    /// <summary>
    /// Icon for this window. Loaded asynchronously on first access; subsequent gets return
    /// the cached value on the instance. Because <see cref="Services.WindowService"/> reuses
    /// AppWindow instances across refreshes, the icon survives switcher re-opens.
    /// </summary>
    public ImageSource? Icon
    {
        get
        {
            if (_icon != null) return _icon;
            if (_iconLoading) return null;

            // Only cache the final per-window result on this instance.
            _iconLoading = true;
            _ = LoadIconAsync();
            return null;
        }
    }

    private async Task LoadIconAsync()
    {
        try
        {
            // The binding getter runs on the dispatcher. Resume there to publish the frozen result.
            var icon = await WindowIconService.LoadAsync(this);
            if (icon == null) return;
            _icon = icon;
            OnPropertyChanged(nameof(Icon));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current?.Record(DiagnosticEvent.LoadIconFailed, ex.HResult);
        }
        finally
        {
            _iconLoading = false;
        }
    }

    public string FormattedTitle => string.IsNullOrWhiteSpace(Title) ? ProcessName : Title;

    public AppWindow(IntPtr handle, string title, string className, uint processId, string processName,
        bool isMinimized, bool isMaximized,
        List<IntPtr>? monitors = null, bool? elevation = null,
        int? monitorNumber = null, long? processCreationTime = null)
    {
        Handle = handle;
        Title = title;
        ClassName = className;
        ProcessId = processId;
        ProcessCreationTime = processCreationTime;
        ProcessName = processName;
        IsMinimized = isMinimized;
        IsMaximized = isMaximized;
        _monitors = monitors == null ? null : new List<IntPtr>(monitors);
        Elevation = elevation;
        _monitorNumber = monitorNumber;
    }

    // Some protected windows permit HWND queries only. Keep them switchable.
    internal bool HasCurrentOwner() =>
        IsStillOpen && (ProcessCreationTime == null ||
            ProcessIdentity.ReadCreationTime(ProcessId) == ProcessCreationTime);

    public void Activate() => WindowActivationService.Activate(this);

    public bool MatchesFilter(string filter) =>
        WindowFilter.Matches(this, filter, SettingsService.Instance.Settings.EnablePinyinSearch);

    internal bool IsStillOpen =>
        ProcessIdentity.IsWindowOwner(Handle, ProcessId);

    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
