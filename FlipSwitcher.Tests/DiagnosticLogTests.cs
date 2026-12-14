using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using FlipSwitcher.Services;

internal static partial class Program
{
    private static void RequiresDiagnosticOptIn()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Assert(DiagnosticLog.Create(null, path) == null && DiagnosticLog.Create("0", path) == null &&
            DiagnosticLog.Create("true", path) == null && !Directory.Exists(path), "Unexpected diagnostic output");
    }

    private static void RotatesDiagnostics()
    {
        var root = Directory.CreateTempSubdirectory("FlipSwitcher-");
        var folder = Path.Combine(root.FullName, "FlipSwitcher");
        var path = Path.Combine(folder, "diagnostics.log");
        const int limit = 256;
        try
        {
            var log = DiagnosticLog.Create("1", root.FullName, limit)!;
            for (int i = 0; i < 40; i++)
                log.Record(DiagnosticEvent.ClosePostFailed, 5);
            log.Record(DiagnosticEvent.EnumerateWindows, started: Stopwatch.GetTimestamp());
            Complete(log.CompleteAsync());
            Assert(Directory.GetFiles(folder).Length == 2, "Unexpected log retention");
            foreach (string file in new[] { path, path + ".1" })
            {
                Assert(new FileInfo(file).Length <= limit, "Exceeded log limit");
                foreach (string line in File.ReadLines(file))
                    Assert(Regex.IsMatch(line, @"^[\dT.:+\-]+ (ClosePostFailed error=5 elapsed_ms=|EnumerateWindows error= elapsed_ms=\d+\.\d{3})$"),
                        "Unexpected diagnostic fields");
            }
            Assert(File.ReadAllText(path).Contains("EnumerateWindows"), "Writer failed to flush the last event");
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".1");
            if (Directory.Exists(folder)) Directory.Delete(folder);
            root.Delete();
        }
    }

    private static void ToleratesDiagnosticFailure()
    {
        string file = Path.GetTempFileName();
        try
        {
            var log = DiagnosticLog.Create("1", file)!;
            log.Record(DiagnosticEvent.ActivationBusy);
            Complete(log.CompleteAsync());
            log.Record(DiagnosticEvent.SettingsReadFailed);
            Assert(new FileInfo(file).Length == 0, "Failed logger modified an unrelated file");
        }
        finally
        {
            File.Delete(file);
        }
    }
}
