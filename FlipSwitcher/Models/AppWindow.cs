using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;
using FlipSwitcher.Core;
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
            _monitorNumber ??= GetMonitorNumber();
            return _monitorNumber.Value;
        }
    }

    private int GetMonitorNumber()
    {
        var hMonitor = NativeMethods.MonitorFromWindow(Handle, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (hMonitor == IntPtr.Zero) return 1;

        if (_monitors != null)
        {
            int index = _monitors.IndexOf(hMonitor);
            return index >= 0 ? index + 1 : 1;
        }

        // Fallback: enumerate independently (should not reach here normally).
        var monitors = new List<IntPtr>();
        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero,
            (IntPtr hMon, IntPtr hdc, ref NativeMethods.RECT rect, IntPtr data) =>
        {
            monitors.Add(hMon);
            return true;
        }, IntPtr.Zero);
        int idx = monitors.IndexOf(hMonitor);
        return idx >= 0 ? idx + 1 : 1;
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

            // Note: we deliberately do NOT consult the global IconCacheService here. The fast-path
            // would incorrectly hit for windows that share an executable but have distinct icons
            // (e.g. File Explorer, Control Panel and the Recycle Bin all run inside explorer.exe
            // but expose different icons via WM_GETICON). LoadIcon() consults the cache only for
            // the genuinely shared per-exe shell icon — never for per-window icons.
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
            var icon = await IconCacheService.Instance.LoadAsync(Handle, ProcessId, ProcessCreationTime, LoadIcon);
            if (icon == null) return;
            _icon = icon;
            OnPropertyChanged(nameof(Icon));
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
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

    private const uint IconTimeoutMs = 50;

    private bool IsUwpWindow => ClassName == "ApplicationFrameWindow";

    // Get icon handle via window messages (may be document-specific).
    private IntPtr GetWindowIconHandle()
    {
        // Prefer ICON_BIG, skip ICON_SMALL2 (rarely used).
        NativeMethods.SendMessageTimeout(Handle, NativeMethods.WM_GETICON, (IntPtr)NativeMethods.ICON_BIG, IntPtr.Zero,
            NativeMethods.SMTO_ABORTIFHUNG, IconTimeoutMs, out var h);
        if (h != IntPtr.Zero) return h;

        NativeMethods.SendMessageTimeout(Handle, NativeMethods.WM_GETICON, (IntPtr)NativeMethods.ICON_SMALL, IntPtr.Zero,
            NativeMethods.SMTO_ABORTIFHUNG, IconTimeoutMs, out h);
        if (h != IntPtr.Zero) return h;

        h = NativeMethods.GetClassLongPtr(Handle, NativeMethods.GCL_HICON);
        return h != IntPtr.Zero ? h : NativeMethods.GetClassLongPtr(Handle, NativeMethods.GCL_HICONSM);
    }

    /// <summary>
    /// UWP icon loading. Manifest parsing and suffix probing are cached in <see cref="IconCacheService"/>.
    /// </summary>
    private ImageSource? LoadUwpIcon()
    {
        var iconCache = IconCacheService.Instance;

        // Get the real UWP process ID (try multiple child window classes).
        uint uwpPid = ProcessId;
        string[] childClasses = ["Windows.UI.Core.CoreWindow", "Windows.UI.Composition.DesktopWindowContentBridge"];
        foreach (var cls in childClasses)
        {
            var childHwnd = NativeMethods.FindWindowEx(Handle, IntPtr.Zero, cls, null);
            if (childHwnd != IntPtr.Zero)
            {
                NativeMethods.GetWindowThreadProcessId(childHwnd, out uint childPid);
                if (childPid != 0 && childPid != ProcessId)
                {
                    uwpPid = childPid;
                    break;
                }
            }
        }

        var exePath = iconCache.GetProcessPath(uwpPid, ProcessIdentity.ReadCreationTime(uwpPid));
        if (string.IsNullOrEmpty(exePath)) return null;

        // Cache key for UWP is the app directory (manifest is per-package).
        var appDir = Path.GetDirectoryName(exePath);
        if (!string.IsNullOrEmpty(appDir))
        {
            if (iconCache.TryGetExeIcon(appDir, out var cached) && cached != null)
                return cached;

            var icon = iconCache.LoadIconFromAppxManifest(appDir);
            if (icon != null)
            {
                iconCache.SetExeIcon(appDir, icon);
                return icon;
            }
        }

        // Fallback: Shell API (cached internally against exePath).
        return iconCache.LoadIconFromShell(exePath);
    }

    private ImageSource? LoadIcon()
    {
        // The window may have disappeared while waiting for a loader slot.
        if (!IsStillOpen) return null;
        var iconCache = IconCacheService.Instance;

        // UWP apps use a dedicated path. UWP icons are package-wide so cache by app dir.
        if (IsUwpWindow)
        {
            var uwpIcon = LoadUwpIcon();
            if (uwpIcon != null) return uwpIcon;
        }

        // 1. Window icon handle (WM_GETICON / GCL_HICON).
        // This may be a per-window icon (e.g. File Explorer's folder icon vs. Control Panel's
        // gear icon — both running inside explorer.exe). NEVER write this into the per-exe cache,
        // or the icons of every window in the process get cross-contaminated.
        var iconHandle = GetWindowIconHandle();
        if (iconHandle != IntPtr.Zero)
        {
            var icon = IconCacheService.IconHandleToImageSource(iconHandle);
            if (icon != null)
                return icon;
        }

        var exePath = iconCache.GetProcessPath(ProcessId, ProcessCreationTime);
        // 2. Shell API — this returns the icon associated with the executable on disk, which
        // is genuinely shared across all windows of the same exe. Safe (and beneficial) to cache.
        if (!string.IsNullOrEmpty(exePath))
        {
            var icon = iconCache.LoadIconFromShell(exePath); // caches internally
            if (icon != null) return icon;
        }

        // 3. Extract from process module (last resort). Also exe-wide; safe to cache.
        try
        {
            if (!string.IsNullOrEmpty(exePath))
            {
                using var ico = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
                if (ico != null)
                {
                    var icon = IconCacheService.IconHandleToImageSource(ico.Handle);
                    if (icon != null)
                        iconCache.SetExeIcon(exePath, icon);
                    return icon;
                }
            }
        }
        catch { }

        return null;
    }

    // Some protected windows permit HWND queries only. Keep them switchable.
    internal bool HasCurrentOwner() =>
        IsStillOpen && (ProcessCreationTime == null ||
            ProcessIdentity.ReadCreationTime(ProcessId) == ProcessCreationTime);

    public void Activate()
    {
        var foregroundWindow = NativeMethods.GetForegroundWindow();
        uint foregroundThreadId = foregroundWindow != IntPtr.Zero
            ? NativeMethods.GetWindowThreadProcessId(foregroundWindow, out _)
            : 0;
        var currentThreadId = NativeMethods.GetCurrentThreadId();
        var targetThreadId = NativeMethods.GetWindowThreadProcessId(Handle, out uint owner);
        if (targetThreadId == 0 || owner != ProcessId || !HasCurrentOwner()) return;

        // Resolve the window that should actually receive foreground focus. When the root
        // window owns a visible popup (a modal dialog, login prompt, open/save dialog, etc.)
        // Windows treats that popup as the window the user interacts with — the real Alt-Tab
        // activates the popup, not the root. Focusing the root here would leave the dialog
        // unfocused, forcing the user to click it before typing. Mirror the OS behavior by
        // foreground-targeting the last active popup when one exists. The root Handle is still
        // used for restore/maximize below since that operates on the top-level window.
        var activationTarget = ResolveActivationTarget();

        // Avoid modifying global SPI_SETFOREGROUNDLOCKTIMEOUT to prevent permanently altering system behavior on crash.
        NativeMethods.AllowSetForegroundWindow(NativeMethods.ASFW_ANY);
        NativeMethods.LockSetForegroundWindow(NativeMethods.LSFW_UNLOCK);

        bool attachedToForeground = false;
        bool attachedToTarget = false;

        try
        {
            if (foregroundThreadId != 0 && foregroundThreadId != currentThreadId)
            {
                attachedToForeground = NativeMethods.AttachThreadInput(currentThreadId, foregroundThreadId, true);
            }

            if (targetThreadId != 0 && targetThreadId != currentThreadId && targetThreadId != foregroundThreadId)
            {
                attachedToTarget = NativeMethods.AttachThreadInput(currentThreadId, targetThreadId, true);
            }

            var placement = new NativeMethods.WINDOWPLACEMENT();
            placement.length = System.Runtime.InteropServices.Marshal.SizeOf(placement);
            NativeMethods.GetWindowPlacement(Handle, ref placement);

            bool wasMaximized = placement.showCmd == NativeMethods.SW_SHOWMAXIMIZED_PLACEMENT ||
                                NativeMethods.IsZoomed(Handle) ||
                                IsMaximized;
            bool wasMinimized = placement.showCmd == NativeMethods.SW_SHOWMINIMIZED ||
                                NativeMethods.IsIconic(Handle) ||
                                IsMinimized;

            if (!IsStillOpen) return;

            if (wasMinimized)
            {
                NativeMethods.ShowWindowAsync(Handle, wasMaximized
                    ? NativeMethods.SW_SHOWMAXIMIZED
                    : NativeMethods.SW_RESTORE);
            }
            else if (wasMaximized)
            {
                NativeMethods.ShowWindowAsync(Handle, NativeMethods.SW_SHOWMAXIMIZED);
            }

            activationTarget = RevalidateActivationTarget(activationTarget, ResolveActivationTarget);
            if (activationTarget == IntPtr.Zero) return;
            NativeMethods.BringWindowToTop(activationTarget);
            NativeMethods.SetForegroundWindow(activationTarget);

            if (!CanRetryActivation(activationTarget)) return;
            NativeMethods.keybd_event(NativeMethods.VK_ALT, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
            NativeMethods.keybd_event(NativeMethods.VK_ALT, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY | NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);

            NativeMethods.SetForegroundWindow(activationTarget);
            NativeMethods.BringWindowToTop(activationTarget);

            if (!CanRetryActivation(activationTarget)) return;
            NativeMethods.SwitchToThisWindow(activationTarget, true);

            if (!CanRetryActivation(activationTarget)) return;
            NativeMethods.SetWindowPos(activationTarget, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);
            NativeMethods.SetWindowPos(activationTarget, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);
        }
        catch
        {
            try
            {
                if (!HasCurrentOwner() || ResolveActivationTarget() != activationTarget) return;
                if (NativeMethods.IsIconic(Handle))
                {
                    NativeMethods.ShowWindowAsync(Handle, NativeMethods.SW_RESTORE);
                }
                NativeMethods.SwitchToThisWindow(activationTarget, true);
            }
            catch
            {
                // Ignore all errors in fallback.
            }
        }
        finally
        {
            if (attachedToForeground)
            {
                NativeMethods.AttachThreadInput(currentThreadId, foregroundThreadId, false);
            }
            if (attachedToTarget)
            {
                NativeMethods.AttachThreadInput(currentThreadId, targetThreadId, false);
            }
        }
    }

    /// <summary>
    /// Returns the HWND that should receive foreground focus when this entry is activated.
    /// </summary>
    /// <remarks>
    /// When the root window owns a visible popup (modal dialog, login prompt, open/save dialog,
    /// MessageBox, etc.), the OS Alt-Tab activates that popup rather than the root — that popup
    /// is what the user actually types into. <see cref="NativeMethods.GetLastActivePopup"/>
    /// returns the most recently active popup owned by <see cref="Handle"/>, or <see cref="Handle"/>
    /// itself when there is none. We only redirect when the popup is a different, visible window so
    /// hidden/stale popups never steal activation. Without this, focus lands on the parent and the
    /// user must click the dialog before it accepts keyboard input.
    /// </remarks>
    private IntPtr ResolveActivationTarget()
    {
        try
        {
            var popup = NativeMethods.GetLastActivePopup(Handle);
            if (popup != IntPtr.Zero && popup != Handle && NativeMethods.IsWindowVisible(popup))
                return popup;
        }
        catch
        {
            // Fall back to the root window on any failure.
        }
        return Handle;
    }

    private bool CanRetryActivation(IntPtr target) =>
        NativeMethods.GetForegroundWindow() != target && IsStillOpen && ResolveActivationTarget() == target;

    internal IntPtr RevalidateActivationTarget(IntPtr previous, Func<IntPtr> resolve)
    {
        if (!IsStillOpen) return IntPtr.Zero;
        var current = resolve();
        if (current == previous) return current;

        // An owned dialog may open or close while preparing the root. Confirm the
        // process identity and the new target once before moving focus.
        return HasCurrentOwner() && resolve() == current ? current : IntPtr.Zero;
    }

    public bool MatchesFilter(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return true;

        if (Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            ProcessName.Contains(filter, StringComparison.OrdinalIgnoreCase))
            return true;

        if (Services.SettingsService.Instance.Settings.EnablePinyinSearch)
        {
            // Pinyin caches live in PinyinService and are keyed by the original string,
            // so they survive across AppWindow re-instantiation (window list refresh).
            var pinyin = Services.PinyinService.Instance;
            var lowerFilter = filter.ToLowerInvariant();

            if (pinyin.GetPinyinInitials(Title).Contains(lowerFilter, StringComparison.Ordinal))
                return true;
            if (pinyin.GetFullPinyin(Title).Contains(lowerFilter, StringComparison.Ordinal))
                return true;
            if (pinyin.GetPinyinInitials(ProcessName).Contains(lowerFilter, StringComparison.Ordinal))
                return true;
            if (pinyin.GetFullPinyin(ProcessName).Contains(lowerFilter, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Close this window by sending WM_CLOSE.
    /// </summary>
    /// <remarks>
    /// Special case: when this window owns an active modal dialog (e.g. System Properties showing
    /// its "Environment Variables" dialog), the root window is <c>EnableWindow(FALSE)</c>-disabled
    /// and WM_CLOSE posted to it is silently ignored — the window would never actually close while
    /// the switcher optimistically removed it from the list. In that case we redirect WM_CLOSE to
    /// the active popup (the dialog the user actually sees) so the close takes effect.
    /// </remarks>
    internal CloseResult RequestClose(out IntPtr target)
    {
        target = Handle;
        try
        {
            if (!HasCurrentOwner()) return CloseResult.Unavailable;
            // GW_ENABLEDPOPUP can also return a non-modal helper such as Terminal's
            // PseudoConsoleWindow. Only a disabled owner needs modal redirection.
            var popup = NativeMethods.IsWindowEnabled(Handle)
                ? IntPtr.Zero
                : NativeMethods.GetWindow(Handle, NativeMethods.GW_ENABLEDPOPUP);
            bool hasModalPopup =
                popup != IntPtr.Zero &&
                popup != Handle &&
                NativeMethods.IsWindowVisible(popup);

            if (hasModalPopup) target = popup;
            if (!NativeMethods.PostMessage(target, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
                return System.Runtime.InteropServices.Marshal.GetLastWin32Error() == 5
                    ? CloseResult.RequiresAdministrator : CloseResult.Failed;
            return hasModalPopup ? CloseResult.PopupPosted : CloseResult.Posted;
        }
        catch
        {
            return CloseResult.Failed;
        }
    }

    internal bool IsStillOpen =>
        NativeMethods.GetWindowThreadProcessId(Handle, out uint processId) != 0 && processId == ProcessId;

    public event PropertyChangedEventHandler? PropertyChanged;

    protected virtual void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
