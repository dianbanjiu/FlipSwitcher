using System;
using System.Diagnostics;

namespace FlipSwitcher.Services;

internal sealed class ScheduledTaskStartup : IStartupRegistration
{
    private const string AppName = "FlipSwitcher";

    public RegistrationStatus Query()
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "schtasks",
                Arguments = $"/Query /TN \"{AppName}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            const int TaskQueryTimeoutMs = 3000;
            using var process = Process.Start(startInfo);
            if (process == null) return RegistrationStatus.Unknown;
            bool exited = process.WaitForExit(TaskQueryTimeoutMs);
            if (!exited) return RegistrationStatus.Unknown;
            // schtasks cannot distinguish a missing task from access denied by exit code.
            return process.ExitCode == 0 ? RegistrationStatus.Present : RegistrationStatus.Unconfirmed;
        }
        catch
        {
            return RegistrationStatus.Unknown;
        }
    }

    public bool Register(string exePath) => SetAdminStartupEnabled(true, exePath);

    public void Remove() => SetAdminStartupEnabled(false, null);

    private static bool SetAdminStartupEnabled(bool enable, string? exePath)
    {
        try
        {
            if (enable && !string.IsNullOrEmpty(exePath))
            {
                // Create a scheduled task that runs at logon with highest privileges
                var taskXml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Start FlipSwitcher at logon with administrator privileges</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>false</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>""{exePath}""</Command>
    </Exec>
  </Actions>
</Task>";

                // Write XML to temp file
                var tempFile = System.IO.Path.GetTempFileName();
                System.IO.File.WriteAllText(tempFile, taskXml, System.Text.Encoding.Unicode);

                try
                {
                    // Use schtasks to create the task
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = "schtasks",
                        Arguments = $"/Create /TN \"{AppName}\" /XML \"{tempFile}\" /F",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };

                    const int TaskCreateTimeoutMs = 5000;
                    using var process = Process.Start(startInfo);
                    if (process == null) return false;
                    bool exited = process.WaitForExit(TaskCreateTimeoutMs);
                    return exited && process.ExitCode == 0;
                }
                finally
                {
                    try { System.IO.File.Delete(tempFile); } catch { }
                }
            }
            else
            {
                // Delete the scheduled task
                var startInfo = new ProcessStartInfo
                {
                    FileName = "schtasks",
                    Arguments = $"/Delete /TN \"{AppName}\" /F",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                const int TaskDeleteTimeoutMs = 5000;
                using var process = Process.Start(startInfo);
                process?.WaitForExit(TaskDeleteTimeoutMs);
                return true; // Deletion does not depend on exit code (non-existent task is also considered success)
            }
        }
        catch
        {
            return false;
        }
    }
}
