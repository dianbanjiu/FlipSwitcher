using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FlipSwitcher.Services;

// Only fixed operation names and numeric data cross the logging boundary.
internal enum DiagnosticEvent
{
    SettingsReadFailed,
    SettingsWriteFailed,
    UpdateCheckFailed,
    RegisterAltSpaceFailed,
    RegisterCtrlSpaceFailed,
    SetWindowsHookExFailed,
    EnumerateWindows,
    EnumWindowsFailed,
    InspectWindowFailed,
    LoadIconFailed,
    ActivationBusy,
    ActivationFailed,
    ClosePostFailed,
    CloseTimedOut,
    StopProcessFailed,
    GetCursorPosFailed,
    GetMonitorInfoFailed,
    GetDpiForMonitorFailed,
    SetWindowPosFailed,
    StartupQuery,
    StartupApply,
    StartupReconcile,
    StartupTaskFailed,
    StartupTimeout
}

internal sealed class DiagnosticLog
{
    private readonly record struct Entry(DateTimeOffset Time, DiagnosticEvent Operation, int? Error, double? ElapsedMs);

    private readonly Channel<Entry> _queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(128)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly Task _writer;

    internal static DiagnosticLog? Current { get; } =
        Create(Environment.GetEnvironmentVariable("FLIPSWITCHER_DIAGNOSTICS"));

    internal static void RecordLastError(DiagnosticEvent operation)
    {
        int error = Marshal.GetLastPInvokeError();
        Current?.Record(operation, error);
    }

    internal static DiagnosticLog? Create(string? setting, string? directory = null, int maxBytes = 512 * 1024)
    {
        if (setting != "1") return null;
        directory ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(directory)) return null;
        return new DiagnosticLog(Path.Combine(directory, "FlipSwitcher", "diagnostics.log"), maxBytes);
    }

    private DiagnosticLog(string path, int maxBytes)
    {
        _writer = Task.Run(() => WriteEntriesAsync(path, maxBytes));
    }

    internal void Record(DiagnosticEvent operation, int? error = null, long? started = null)
    {
        _queue.Writer.TryWrite(new Entry(DateTimeOffset.UtcNow, operation, error,
            started.HasValue ? Stopwatch.GetElapsedTime(started.Value).TotalMilliseconds : null));
    }

    internal Task CompleteAsync()
    {
        _queue.Writer.TryComplete();
        return _writer;
    }

    private async Task WriteEntriesAsync(string path, int maxBytes)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await foreach (var entry in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                var line = string.Create(CultureInfo.InvariantCulture,
                    $"{entry.Time:O} {entry.Operation} error={entry.Error} elapsed_ms={entry.ElapsedMs:F3}\n");
                var file = new FileInfo(path);
                if (file.Exists && file.Length + Encoding.UTF8.GetByteCount(line) > maxBytes)
                    File.Move(path, path + ".1", overwrite: true);
                File.AppendAllText(path, line);
            }
        }
        catch (Exception)
        {
            // Disable logging for this session if the directory is unavailable or the disk is full.
            _queue.Writer.TryComplete();
        }
    }
}
