using System;
using System.IO;
using Microsoft.Win32;

namespace FlipSwitcher.Services;

internal sealed class RegistryStartup : IStartupRegistration
{
    private const string Name = "FlipSwitcher";
    private const string KeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    private const string ApprovalPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    public RegistrationStatus Query()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        var value = key?.GetValue(Name);
        if (value == null) return RegistrationStatus.Absent;
        var status = Classify(value as string ?? "", Environment.ProcessPath!);
        if (status == RegistrationStatus.Foreign) return status;
        using var approvals = Registry.CurrentUser.OpenSubKey(ApprovalPath);
        return WithApproval(status, approvals?.GetValue(Name) as byte[]);
    }

    // Explorer owns this undocumented metadata. Never write it or assume unknown formats are enabled.
    internal static RegistrationStatus WithApproval(RegistrationStatus status, byte[]? approval) =>
        approval switch
        {
            null or [2 or 6, 0, 0, 0, ..] => status,
            [3 or 7, 0, 0, 0, ..] => RegistrationStatus.Disabled,
            _ => RegistrationStatus.Unknown
        };

    internal static RegistrationStatus Classify(string command, string path)
    {
        string candidate = command.Trim().Trim('"');
        if (string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase))
            return RegistrationStatus.Present;

        // Only repair a moved copy if the previous executable is demonstrably gone.
        if (!Path.IsPathFullyQualified(candidate) || candidate[1] != ':' || candidate.Contains('"') ||
            !string.Equals(Path.GetFileName(candidate), "FlipSwitcher.exe", StringComparison.OrdinalIgnoreCase))
            return RegistrationStatus.Foreign;

        try { File.GetAttributes(candidate); }
        catch (FileNotFoundException) { return RegistrationStatus.Invalid; }
        catch (DirectoryNotFoundException) { return RegistrationStatus.Invalid; }
        return RegistrationStatus.Foreign;
    }

    public bool Register()
    {
        if (Query() is RegistrationStatus.Foreign or RegistrationStatus.Unknown or RegistrationStatus.Disabled ||
            string.IsNullOrEmpty(Environment.ProcessPath)) return false;
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        key.SetValue(Name, $"\"{Environment.ProcessPath}\"");
        return true;
    }

    public bool Remove()
    {
        if (Query() is RegistrationStatus.Foreign or RegistrationStatus.Unknown) return false;
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, true);
        key?.DeleteValue(Name, false);
        return true;
    }
}
