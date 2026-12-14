using System.Collections.Generic;
using FlipSwitcher.Services;
using static FlipSwitcher.Services.RegistrationStatus;

internal static partial class Program
{
    private static void MapsStartupModes()
    {
        Assert(StartupManager.GetMode(false, false) == StartupMode.Disabled, "Disabled");
        Assert(StartupManager.GetMode(false, true) == StartupMode.Disabled, "Admin only");
        Assert(StartupManager.GetMode(true, false) == StartupMode.Normal, "Normal");
        Assert(StartupManager.GetMode(true, true) == StartupMode.Elevated, "Elevated");
    }

    private static void QueriesStartupRegistration()
    {
        var calls = new List<string>();
        var registry = new FakeStartup("registry", calls) { Status = Present };
        var task = new FakeStartup("task", calls);
        var manager = new StartupManager(registry, task);
        Assert(manager.HasRegistration() == true && calls.Count == 1, "Registry should short-circuit");
        registry.Status = Absent;
        Assert(manager.HasRegistration() == false, "Both absent");
        task.Status = Present;
        Assert(manager.HasRegistration() == true, "Task only");
        task.Status = Unconfirmed;
        Assert(manager.HasRegistration() == null, "Nonzero exit cannot prove absence");
        registry.Status = Unknown;
        task.Status = Absent;
        Assert(manager.HasRegistration() == null, "Registry read failure");
    }

    private static void ChecksStartupReconciliation()
    {
        foreach (var mode in new[] { StartupMode.Normal, StartupMode.Elevated })
        {
            var normal = mode == StartupMode.Normal;
            Assert(!new StartupState(Present, Absent).NeedsUpdate(mode) == normal, "Registry only");
            Assert(new StartupState(Absent, Present).NeedsUpdate(mode) == normal, "Task only");
            Assert(new StartupState(Present, Present).NeedsUpdate(mode), "Duplicate");
            Assert(new StartupState(Absent, Absent).NeedsUpdate(mode), "Missing");
            Assert(!new StartupState(Absent, Unknown).NeedsUpdate(mode), "Task timeout");
            Assert(!new StartupState(Unknown, Present).NeedsUpdate(mode), "Registry failure");
        }
        Assert(!new StartupState(Present, Present).NeedsUpdate(StartupMode.Disabled), "Disabled");
        Assert(!new StartupState(Present, Unconfirmed).NeedsUpdate(StartupMode.Normal), "Avoid repeated writes");
    }

    private static void ChangesStartupMode()
    {
        var calls = new List<string>();
        var manager = new StartupManager(new FakeStartup("registry", calls), new FakeStartup("task", calls));
        Assert(manager.Apply(StartupMode.Normal, "a b.exe"), "Normal registration");
        Assert(calls is ["registry:add:a b.exe", "task:remove"], "Normal order");
        calls.Clear();
        Assert(manager.Apply(StartupMode.Elevated, "a b.exe"), "Elevated registration");
        Assert(calls is ["task:add:a b.exe", "registry:remove"], "Elevated order");
    }

    private static void KeepsStartupRegistration()
    {
        var calls = new List<string>();
        var manager = new StartupManager(
            new FakeStartup("registry", calls) { Fail = true },
            new FakeStartup("task", calls) { Fail = true });
        Assert(!manager.Apply(StartupMode.Normal, null) && calls.Count == 0, "Missing path");
        Assert(!manager.Apply(StartupMode.Elevated, "app.exe"), "Task creation failed");
        Assert(!manager.Apply(StartupMode.Normal, "app.exe"), "Registry write failed");
        Assert(calls is ["task:add:app.exe", "registry:add:app.exe"], "No removal on failure");
    }

    private static void DisablesStartup()
    {
        var calls = new List<string>();
        var manager = new StartupManager(new FakeStartup("registry", calls), new FakeStartup("task", calls));
        manager.Apply(StartupMode.Disabled, null);
        Assert(calls is ["registry:remove", "task:remove"], "Clean both registrations");
    }

    private sealed class FakeStartup(string name, List<string> calls) : IStartupRegistration
    {
        public RegistrationStatus Status { get; set; } = Absent;
        public bool Fail { get; init; }

        public RegistrationStatus Query()
        {
            calls.Add(name + ":query");
            return Status;
        }

        public bool Register(string exePath)
        {
            calls.Add(name + ":add:" + exePath);
            return !Fail;
        }

        public void Remove() => calls.Add(name + ":remove");
    }
}
