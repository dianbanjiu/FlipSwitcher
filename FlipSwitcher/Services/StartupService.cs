namespace FlipSwitcher.Services;

internal enum StartupMode
{
    Disabled,
    Normal,
    Elevated
}

// Presence alone does not verify the command, enabled flag or run level.
internal enum RegistrationStatus
{
    Unknown,
    Absent,
    Present,
    Unconfirmed
}

internal interface IStartupRegistration
{
    RegistrationStatus Query();
    bool Register(string exePath);
    void Remove();
}

internal readonly record struct StartupState(RegistrationStatus Registry, RegistrationStatus Task)
{
    public bool? HasRegistration =>
        Registry == RegistrationStatus.Present || Task == RegistrationStatus.Present ? true :
        Registry == RegistrationStatus.Absent && Task == RegistrationStatus.Absent ? false : null;

    public bool NeedsUpdate(StartupMode mode)
    {
        if (Registry == RegistrationStatus.Unknown || Task == RegistrationStatus.Unknown)
            return false;

        // Preserve the legacy schtasks fallback for an inconclusive nonzero exit.
        return mode switch
        {
            StartupMode.Normal => Registry != RegistrationStatus.Present || Task == RegistrationStatus.Present,
            StartupMode.Elevated => Registry == RegistrationStatus.Present || Task != RegistrationStatus.Present,
            _ => false
        };
    }
}

internal sealed class StartupManager(IStartupRegistration registry, IStartupRegistration task)
{
    public static StartupMode GetMode(bool enabled, bool runAsAdmin) =>
        !enabled ? StartupMode.Disabled : runAsAdmin ? StartupMode.Elevated : StartupMode.Normal;

    public StartupState Query() => new(registry.Query(), task.Query());

    public bool? HasRegistration()
    {
        var status = registry.Query();
        if (status == RegistrationStatus.Present) return true;
        return new StartupState(status, task.Query()).HasRegistration;
    }

    public bool Apply(StartupMode mode, string? exePath)
    {
        if (mode == StartupMode.Disabled)
        {
            registry.Remove();
            task.Remove();
            return true;
        }

        if (string.IsNullOrEmpty(exePath)) return false;

        var target = mode == StartupMode.Elevated ? task : registry;
        var previous = mode == StartupMode.Elevated ? registry : task;
        if (!target.Register(exePath)) return false;
        previous.Remove();
        return true;
    }
}

public static class StartupService
{
    private static readonly StartupManager Manager = new(new RegistryStartup(), new ScheduledTaskStartup());

    public static bool? IsStartupEnabled() => Manager.HasRegistration();

    public static bool SetStartupEnabled(bool enable)
    {
        var mode = StartupManager.GetMode(enable, SettingsService.Instance.Settings.RunAsAdmin);
        return Manager.Apply(mode, ProcessHelper.GetExecutablePath());
    }

    public static void UpdateStartupRegistration()
    {
        var settings = SettingsService.Instance.Settings;
        var mode = StartupManager.GetMode(settings.StartWithWindows, settings.RunAsAdmin);
        if (mode == StartupMode.Disabled || !Manager.Query().NeedsUpdate(mode)) return;

        if (mode == StartupManager.GetMode(settings.StartWithWindows, settings.RunAsAdmin))
            Manager.Apply(mode, ProcessHelper.GetExecutablePath());
    }
}
