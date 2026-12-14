using System;
using Microsoft.Win32;

namespace FlipSwitcher.Services;

internal sealed class RegistryStartup : IStartupRegistration
{
    private const string AppName = "FlipSwitcher";
    private const string RegistryKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    public RegistrationStatus Query()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false);
            if (key == null) return RegistrationStatus.Absent;

            var value = key.GetValue(AppName);
            return value == null ? RegistrationStatus.Absent : RegistrationStatus.Present;
        }
        catch
        {
            return RegistrationStatus.Unknown;
        }
    }

    public bool Register(string exePath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, true);
            if (key == null)
            {
                System.Diagnostics.Debug.WriteLine("Failed to open registry key for writing");
                return false;
            }

            key.SetValue(AppName, $"\"{exePath}\"");
            System.Diagnostics.Debug.WriteLine($"Added to registry: {exePath}");
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AddToRegistry failed: {ex.Message}");
            return false;
        }
    }

    public void Remove()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, true);
            key?.DeleteValue(AppName, false);
        }
        catch
        {
            // Ignore errors when removing
        }
    }
}
