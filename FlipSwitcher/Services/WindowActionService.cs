using System;
using System.Diagnostics;
using FlipSwitcher.Core;
using FlipSwitcher.Models;

namespace FlipSwitcher.Services;

internal static class WindowActionService
{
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
    internal static CloseResult RequestClose(AppWindow window, out IntPtr target)
    {
        target = window.Handle;
        try
        {
            if (!window.HasCurrentOwner()) return CloseResult.Unavailable;
            // GW_ENABLEDPOPUP can also return a non-modal helper such as Terminal's
            // PseudoConsoleWindow. Only a disabled owner needs modal redirection.
            var popup = NativeMethods.IsWindowEnabled(window.Handle)
                ? IntPtr.Zero
                : NativeMethods.GetWindow(window.Handle, NativeMethods.GW_ENABLEDPOPUP);
            bool hasModalPopup =
                popup != IntPtr.Zero &&
                popup != window.Handle &&
                NativeMethods.IsWindowVisible(popup);

            if (hasModalPopup) target = popup;
            if (!NativeMethods.PostMessage(target, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
            {
                int error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
                DiagnosticLog.Current?.Record(DiagnosticEvent.ClosePostFailed, error);
                return error == 5 ? CloseResult.RequiresAdministrator : CloseResult.Failed;
            }
            return hasModalPopup ? CloseResult.PopupPosted : CloseResult.Posted;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current?.Record(DiagnosticEvent.ClosePostFailed, ex.HResult);
            return CloseResult.Failed;
        }
    }

    internal static bool StopProcess(AppWindow window)
    {
        try
        {
            using var process = Process.GetProcessById((int)window.ProcessId);
            return ProcessIdentity.TryStop(window, process, static target => target.Kill(entireProcessTree: true));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current?.Record(DiagnosticEvent.StopProcessFailed, ex.HResult);
            return false;
        }
    }
}
