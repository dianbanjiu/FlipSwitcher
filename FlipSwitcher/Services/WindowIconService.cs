using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Media;
using FlipSwitcher.Core;
using FlipSwitcher.Models;

namespace FlipSwitcher.Services;

internal static class WindowIconService
{
    internal static Task<ImageSource?> LoadAsync(AppWindow window) =>
        IconCacheService.Instance.LoadAsync(window.Handle, window.ProcessId,
            window.ProcessCreationTime, () => LoadIcon(window));

    private const uint IconTimeoutMs = 50;

    // Get icon handle via window messages (may be document-specific).
    private static IntPtr GetWindowIconHandle(AppWindow window)
    {
        // Prefer ICON_BIG, skip ICON_SMALL2 (rarely used).
        NativeMethods.SendMessageTimeout(window.Handle, NativeMethods.WM_GETICON, (IntPtr)NativeMethods.ICON_BIG, IntPtr.Zero,
            NativeMethods.SMTO_ABORTIFHUNG, IconTimeoutMs, out var h);
        if (h != IntPtr.Zero) return h;

        NativeMethods.SendMessageTimeout(window.Handle, NativeMethods.WM_GETICON, (IntPtr)NativeMethods.ICON_SMALL, IntPtr.Zero,
            NativeMethods.SMTO_ABORTIFHUNG, IconTimeoutMs, out h);
        if (h != IntPtr.Zero) return h;

        h = NativeMethods.GetClassLongPtr(window.Handle, NativeMethods.GCL_HICON);
        return h != IntPtr.Zero ? h : NativeMethods.GetClassLongPtr(window.Handle, NativeMethods.GCL_HICONSM);
    }

    /// <summary>
    /// UWP icon loading. Manifest parsing and suffix probing are cached in <see cref="IconCacheService"/>.
    /// </summary>
    private static ImageSource? LoadUwpIcon(AppWindow window)
    {
        var iconCache = IconCacheService.Instance;

        // Get the real UWP process ID (try multiple child window classes).
        uint uwpPid = window.ProcessId;
        string[] childClasses = ["Windows.UI.Core.CoreWindow", "Windows.UI.Composition.DesktopWindowContentBridge"];
        foreach (var cls in childClasses)
        {
            var childHwnd = NativeMethods.FindWindowEx(window.Handle, IntPtr.Zero, cls, null);
            if (childHwnd != IntPtr.Zero)
            {
                NativeMethods.GetWindowThreadProcessId(childHwnd, out uint childPid);
                if (childPid != 0 && childPid != window.ProcessId)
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

    private static ImageSource? LoadIcon(AppWindow window)
    {
        // The window may have disappeared while waiting for a loader slot.
        if (!window.IsStillOpen) return null;
        var iconCache = IconCacheService.Instance;

        // UWP apps use a dedicated path. UWP icons are package-wide so cache by app dir.
        if (window.ClassName == "ApplicationFrameWindow")
        {
            var uwpIcon = LoadUwpIcon(window);
            if (uwpIcon != null) return uwpIcon;
        }

        // 1. Window icon handle (WM_GETICON / GCL_HICON).
        // This may be a per-window icon (e.g. File Explorer's folder icon vs. Control Panel's
        // gear icon — both running inside explorer.exe). NEVER write this into the per-exe cache,
        // or the icons of every window in the process get cross-contaminated.
        var iconHandle = GetWindowIconHandle(window);
        if (iconHandle != IntPtr.Zero)
        {
            var icon = IconCacheService.IconHandleToImageSource(iconHandle);
            if (icon != null)
                return icon;
        }

        var exePath = iconCache.GetProcessPath(window.ProcessId, window.ProcessCreationTime);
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
}
