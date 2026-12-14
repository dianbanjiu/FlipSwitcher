using System;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using FlipSwitcher.Core;
using FlipSwitcher.Models;

namespace FlipSwitcher.Services;

internal static class ProcessIdentity
{
    internal static bool IsWindowOwner(IntPtr handle, uint pid) =>
        NativeMethods.GetWindowThreadProcessId(handle, out uint owner) != 0 && owner == pid;

    internal static long? ReadCreationTime(uint pid)
    {
        using var handle = new SafeProcessHandle(
            NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid), true);
        return handle.IsInvalid ? null : ReadCreationTime(handle);
    }

    private static long? ReadCreationTime(SafeProcessHandle handle) =>
        NativeMethods.GetProcessTimes(handle, out var creation, out _, out _, out _) ? creation : null;

    internal static bool TryStop(AppWindow window, Process process, Action<Process> stop)
    {
        // Keep the Process and its cached handle alive through the entire tree operation.
        if (window.ProcessCreationTime is not long expected || process.Id != window.ProcessId ||
            ReadCreationTime(process.SafeHandle) != expected || !window.IsStillOpen)
            return false;

        stop(process);
        return true;
    }
}
