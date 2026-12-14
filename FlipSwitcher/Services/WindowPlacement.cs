using System;
using System.Runtime.InteropServices;
using FlipSwitcher.Core;

namespace FlipSwitcher.Services;

internal static class WindowPlacement
{
    // WPF sizes are in DIPs. Monitor work areas and SetWindowPos use physical pixels.
    internal static (int X, int Y) Center(NativeMethods.RECT area, double width, double height, uint dpiX, uint dpiY)
    {
        int pixelsX = (int)Math.Round(width * dpiX / 96.0, MidpointRounding.AwayFromZero);
        int pixelsY = (int)Math.Round(height * dpiY / 96.0, MidpointRounding.AwayFromZero);
        return (area.Left + (area.Right - area.Left - pixelsX) / 2,
            area.Top + (area.Bottom - area.Top - pixelsY) / 2);
    }

    internal static bool TryCenterOnCursorMonitor(IntPtr hwnd, double width, double height)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (!NativeMethods.GetCursorPos(out var cursor))
        {
            DiagnosticLog.RecordLastError(DiagnosticEvent.GetCursorPosFailed);
            return false;
        }
        var monitor = NativeMethods.MonitorFromPoint(cursor, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            DiagnosticLog.RecordLastError(DiagnosticEvent.GetMonitorInfoFailed);
            return false;
        }

        int hr = NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY);
        if (hr != 0 || dpiX == 0 || dpiY == 0)
        {
            DiagnosticLog.Current?.Record(DiagnosticEvent.GetDpiForMonitorFailed, hr);
            dpiX = dpiY = 96;
        }

        var (x, y) = Center(info.rcWork, width, height, dpiX, dpiY);
        if (NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, x, y, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE)) return true;

        DiagnosticLog.RecordLastError(DiagnosticEvent.SetWindowPosFailed);
        return false;
    }
}
