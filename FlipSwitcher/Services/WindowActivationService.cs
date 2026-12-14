using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FlipSwitcher.Core;
using FlipSwitcher.Models;

namespace FlipSwitcher.Services;

/// <summary>
/// Keeps blocked Win32 activations bounded and off the shared thread pool.
/// </summary>
internal sealed class WindowActivationService
{
    internal const int MaxConcurrentActivations = 4;
    private readonly object _gate = new();
    private readonly HashSet<IntPtr> _activeHandles = new();

    // A null result means duplicate or at capacity. Do not queue stale focus requests,
    // or release a handle on a timeout: the native call could still be running.
    internal Task? TryActivate(IntPtr handle, Action activate, Action? onAccepted = null)
    {
        ArgumentNullException.ThrowIfNull(activate);
        lock (_gate)
        {
            if (_activeHandles.Count >= MaxConcurrentActivations || !_activeHandles.Add(handle))
            {
                DiagnosticLog.Current?.Record(DiagnosticEvent.ActivationBusy);
                return null;
            }
        }

        try
        {
            // The caller may hide a WPF window. Run on its thread, outside the lock,
            // after reserving capacity but before the worker can change foreground focus.
            onAccepted?.Invoke();
            return Task.Factory.StartNew(() =>
            {
                try
                {
                    activate();
                }
                finally
                {
                    Release(handle);
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch
        {
            // The callback or scheduling failed before ownership passed to the worker.
            Release(handle);
            throw;
        }
    }

    private void Release(IntPtr handle)
    {
        lock (_gate)
        {
            _activeHandles.Remove(handle);
        }
    }

    internal static void Activate(AppWindow window)
    {
        var foregroundWindow = NativeMethods.GetForegroundWindow();
        uint foregroundThreadId = foregroundWindow != IntPtr.Zero
            ? NativeMethods.GetWindowThreadProcessId(foregroundWindow, out _)
            : 0;
        var currentThreadId = NativeMethods.GetCurrentThreadId();
        var targetThreadId = NativeMethods.GetWindowThreadProcessId(window.Handle, out uint owner);
        if (targetThreadId == 0 || owner != window.ProcessId || !window.HasCurrentOwner()) return;

        // Restore the root window and direct keyboard focus to its active dialog.
        var activationTarget = ResolveActivationTarget(window);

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
            NativeMethods.GetWindowPlacement(window.Handle, ref placement);

            bool wasMaximized = placement.showCmd == NativeMethods.SW_SHOWMAXIMIZED_PLACEMENT ||
                                NativeMethods.IsZoomed(window.Handle) ||
                                window.IsMaximized;
            bool wasMinimized = placement.showCmd == NativeMethods.SW_SHOWMINIMIZED ||
                                NativeMethods.IsIconic(window.Handle) ||
                                window.IsMinimized;

            if (!window.IsStillOpen) return;

            if (wasMinimized)
            {
                NativeMethods.ShowWindowAsync(window.Handle, wasMaximized
                    ? NativeMethods.SW_SHOWMAXIMIZED
                    : NativeMethods.SW_RESTORE);
            }
            else if (wasMaximized)
            {
                NativeMethods.ShowWindowAsync(window.Handle, NativeMethods.SW_SHOWMAXIMIZED);
            }

            activationTarget = RevalidateActivationTarget(window, activationTarget, ResolveActivationTarget);
            if (activationTarget == IntPtr.Zero) return;
            NativeMethods.BringWindowToTop(activationTarget);
            NativeMethods.SetForegroundWindow(activationTarget);

            if (!CanRetryActivation(window, activationTarget)) return;
            NativeMethods.keybd_event(NativeMethods.VK_ALT, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
            NativeMethods.keybd_event(NativeMethods.VK_ALT, 0, NativeMethods.KEYEVENTF_EXTENDEDKEY | NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);

            NativeMethods.SetForegroundWindow(activationTarget);
            NativeMethods.BringWindowToTop(activationTarget);

            if (!CanRetryActivation(window, activationTarget)) return;
            NativeMethods.SwitchToThisWindow(activationTarget, true);

            if (!CanRetryActivation(window, activationTarget)) return;
            NativeMethods.SetWindowPos(activationTarget, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);
            NativeMethods.SetWindowPos(activationTarget, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current?.Record(DiagnosticEvent.ActivationFailed, ex.HResult);
            try
            {
                if (!window.HasCurrentOwner() || ResolveActivationTarget(window) != activationTarget) return;
                if (NativeMethods.IsIconic(window.Handle))
                {
                    NativeMethods.ShowWindowAsync(window.Handle, NativeMethods.SW_RESTORE);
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
    /// returns the most recently active popup owned by <see cref="AppWindow.Handle"/>, or the root
    /// itself when there is none. We only redirect when the popup is a different, visible window so
    /// hidden/stale popups never steal activation. Without this, focus lands on the parent and the
    /// user must click the dialog before it accepts keyboard input.
    /// </remarks>
    private static IntPtr ResolveActivationTarget(AppWindow window)
    {
        try
        {
            var popup = NativeMethods.GetLastActivePopup(window.Handle);
            if (popup != IntPtr.Zero && popup != window.Handle && NativeMethods.IsWindowVisible(popup))
                return popup;
        }
        catch
        {
            // Fall back to the root window on any failure.
        }
        return window.Handle;
    }

    private static bool CanRetryActivation(AppWindow window, IntPtr target) =>
        NativeMethods.GetForegroundWindow() != target && window.IsStillOpen && ResolveActivationTarget(window) == target;

    internal static IntPtr RevalidateActivationTarget(AppWindow window, IntPtr previous, Func<AppWindow, IntPtr> resolve)
    {
        if (!window.IsStillOpen) return IntPtr.Zero;
        var current = resolve(window);
        if (current == previous) return current;

        // An owned dialog may open or close while preparing the root. Confirm the
        // process identity and the new target once before moving focus.
        return window.HasCurrentOwner() && resolve(window) == current ? current : IntPtr.Zero;
    }
}
