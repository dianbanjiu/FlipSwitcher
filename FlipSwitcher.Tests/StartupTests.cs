using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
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
        Assert(new StartupState(Absent, Unknown).HasRegistration == null, "Scheduler unavailable");
        Assert(new StartupState(Unknown, Absent).HasRegistration == null, "Registry unavailable");
        Assert(new StartupState(Present, Unknown).HasRegistration == true, "Registry present");
        Assert(new StartupState(Absent, Present).HasRegistration == true, "Task only");
        Assert(new StartupState(Absent, Disabled).HasRegistration == false, "Disabled task");
        Assert(new StartupState(Foreign, Absent).HasRegistration == false, "Unrelated entry");
    }

    private static void ChecksStartupReconciliation()
    {
        var registry = new FakeStartup();
        var task = new FakeStartup();
        var manager = new StartupManager(registry, task);
        manager.Reconcile(StartupMode.Disabled, default);
        Assert(registry.Reads + task.Reads == 0, "Disabled cold start");
        foreach (var status in new[] { Absent, Disabled, Present, Unknown, Foreign })
        {
            registry.Status = status;
            manager.Reconcile(StartupMode.Normal, default);
        }
        Assert(task.Reads == 0 && registry.Writes == 0, "Never recreate or probe other backend");
        task.Status = Invalid;
        Assert(manager.Reconcile(StartupMode.Elevated, default), "Repair stale path");
        Assert(task.Writes == 1 && task.Status == Present && registry.Reads == 5, "Repair only task");
    }

    private static void ChangesStartupMode()
    {
        var registry = new FakeStartup { Status = Present };
        var task = new FakeStartup();
        var manager = new StartupManager(registry, task);
        registry.BeforeRemove = () => Assert(task.Status == Present && task.Reads >= 2, "Verify before deleting");
        Assert(manager.Apply(StartupMode.Elevated), "Elevate");
        Assert(manager.Apply(StartupMode.Elevated) && task.Writes == 1, "No duplicate task");
        Assert(manager.Apply(StartupMode.Normal), "Demote");
        Assert(task.Status == Absent && registry.Status == Present, "Only normal registration");
    }

    private static void KeepsStartupRegistration()
    {
        var registry = new FakeStartup { Status = Present };
        var task = new FakeStartup { Fail = true };
        var manager = new StartupManager(registry, task);
        Assert(!manager.Apply(StartupMode.Elevated), "Task creation failed");
        task.Fail = false;
        task.IgnoreWrite = true;
        Assert(!manager.Apply(StartupMode.Elevated), "Task verification failed");
        Assert(registry.Writes == 0, "Original intact");
        task.IgnoreWrite = false;
        registry.Fail = true;
        Assert(!manager.Apply(StartupMode.Elevated), "Removal failed");
        Assert(registry.Status == Present && task.Status == Absent, "New task rolled back");
        registry.BeforeRemove = () => throw new UnauthorizedAccessException();
        Assert(!manager.Apply(StartupMode.Elevated), "Access denied during cleanup");
        Assert(registry.Status == Present && task.Status == Absent, "Rollback on exception");
    }

    private static void DisablesStartup()
    {
        var registry = new FakeStartup { Status = Present };
        var task = new FakeStartup { Status = Present, IgnoreWrite = true };
        var manager = new StartupManager(registry, task);
        Assert(!manager.Apply(StartupMode.Disabled), "Delete must be verified");
        task.IgnoreWrite = false;
        Assert(manager.Apply(StartupMode.Disabled), "Clean duplicate registrations");
        Assert(manager.Apply(StartupMode.Disabled), "Already absent");
        Assert(task.Writes == 2 && registry.Writes == 1, "No redundant delete");
    }

    private static void ProtectsUnrelatedStartup()
    {
        var registry = new FakeStartup { Status = Present };
        var task = new FakeStartup { Status = Foreign };
        var manager = new StartupManager(registry, task);
        Assert(!manager.Apply(StartupMode.Elevated), "Do not replace foreign task");
        task.Status = Unknown;
        Assert(!manager.Apply(StartupMode.Disabled), "Do not delete blindly");
        Assert(task.Writes + registry.Writes == 0, "No mutations");
    }

    private static void ChecksTaskDefinition()
    {
        const string sid = "S-1-5-21-1-2-3-1001";
        const string path = @"C:\Demo & Example\FlipSwitcher.exe";
        string xml = ScheduledTaskStartup.BuildDefinition(sid, path);
        RegistrationStatus Read(string text) => ScheduledTaskStartup.Classify(text, sid, path);
        Assert(Read(xml) == Present, "XML escapes executable path");
        Assert(Read(xml.Replace("HighestAvailable", "LeastPrivilege")) == Invalid, "Wrong level");
        Assert(Read(xml.Replace("<Enabled>true", "<Enabled>false")) == Disabled, "Disabled trigger");
        Assert(Read(xml.Replace(sid, "S-1-5-18")) == Foreign, "Other account");
        Assert(Read(xml.Replace("FlipSwitcher.exe", "Other.exe")) == Foreign, "Different executable");
        string legacy = xml.Replace("<Command>", "<Command>\"").Replace("</Command>", "\"</Command>")
            .Replace($"<UserId>{sid}</UserId></LogonTrigger>", "</LogonTrigger>");
        Assert(Read(legacy) == Present, "Legacy quoted command and unscoped logon trigger");
        Assert(RegistryStartup.Classify($"\"{path}\" --other", path) == Foreign, "Different arguments");
    }

    private static void PlansStartupHandoff()
    {
        Assert(StartupChange.Plan(true, true, true, false) == new StartupChange(null, true),
            "Do not migrate before elevation");
        Assert(StartupChange.Plan(true, true, false, true) == new StartupChange(StartupMode.Normal, false),
            "Clean elevated task while still elevated");
        Assert(StartupChange.Plan(false, true, true, false) == new StartupChange(StartupMode.Normal, true),
            "Provide normal registration until restart");
        Assert(StartupChange.Plan(true, false, true, false) == new StartupChange(null, false),
            "Admin-only changes leave disabled startup alone");
        Assert(StartupChange.Plan(false, false, true, false) == new StartupChange(StartupMode.Disabled, false),
            "Disable cancels pending migration");
    }

    private static void RespectsDisabledStartup()
    {
        Assert(RegistryStartup.WithApproval(Present, [3, 0, 0, 0]) == Disabled, "Disabled by Explorer");
        Assert(RegistryStartup.WithApproval(Present, [7, 0, 0, 0]) == Disabled, "Disabled approval");
        Assert(RegistryStartup.WithApproval(Present, [99]) == Unknown, "Unrecognized approval");
        var registry = new FakeStartup { Status = Disabled };
        var task = new FakeStartup();
        var manager = new StartupManager(registry, task);
        Assert(!manager.Apply(StartupMode.Elevated, pendingElevation: true), "Respect disabled Run");
        registry.Status = Absent;
        Assert(!manager.Apply(StartupMode.Elevated, pendingElevation: true), "Respect removed Run");
        registry.Status = Present;
        task.Status = Disabled;
        Assert(!manager.Apply(StartupMode.Elevated, pendingElevation: true), "Respect disabled task");
        Assert(registry.Writes + task.Writes == 0, "No implicit reactivation");
        task.Status = Absent;
        Assert(manager.Apply(StartupMode.Elevated, pendingElevation: true), "Finish handoff");
        Assert(task.Status == Present && registry.Status == Absent, "Exactly one registration");
    }

    private static void SerializesStartupOperations()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var registry = new FakeStartup();
        var task = new FakeStartup();
        var service = new StartupService(new StartupManager(registry, task), Timeout);
        registry.BeforeRead = () =>
        {
            entered.Set();
            release.Wait(Timeout);
        };
        int version = service.Version;
        var query = service.QueryAsync();
        try
        {
            Assert(entered.Wait(Timeout), "Background read");
            var apply = service.ApplyAsync(StartupMode.Normal);
            Assert(!apply.IsCompleted && version != service.Version, "Invalidate old UI query");
            release.Set();
            Complete(Task.WhenAll(query, apply));
            Assert(apply.Result && registry.Status == Present, "Serialized change");
        }
        finally { release.Set(); }
    }

    private static void RecoversAfterStartupFailure()
    {
        var registry = new FakeStartup { BeforeRead = () => throw new UnauthorizedAccessException() };
        var task = new FakeStartup();
        var service = new StartupService(new StartupManager(registry, task), Timeout);
        var query = service.QueryAsync();
        Complete(query);
        Assert(query.Result.HasRegistration == null, "Access denied must preserve settings");
        var failed = service.ApplyAsync(StartupMode.Normal);
        Complete(failed);
        Assert(!failed.Result && task.Writes + registry.Writes == 0, "No mutation after query exception");
        registry.BeforeRead = null;
        var retry = service.ApplyAsync(StartupMode.Normal);
        Complete(retry);
        Assert(retry.Result, "A failed worker releases the queue");
    }

    private static void TimesOutStartupOperations()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var registry = new FakeStartup();
        var task = new FakeStartup();
        var service = new StartupService(new StartupManager(registry, task), TimeSpan.FromMilliseconds(250));
        registry.BeforeRead = () =>
        {
            entered.Set();
            release.Wait(Timeout);
        };
        var first = service.ApplyAsync(StartupMode.Normal);
        try
        {
            Assert(entered.Wait(Timeout), "Entered query");
            Complete(first);
            var second = service.ApplyAsync(StartupMode.Elevated);
            Complete(second);
            Assert(!first.Result && !second.Result && registry.Reads == 1, "Keep gate after timeout");
        }
        finally { release.Set(); }
        var read = service.QueryAsync();
        Complete(read);
        Assert(read.Result.HasRegistration == false && registry.Writes + task.Writes == 0, "No late registration");
    }

    private sealed class FakeStartup : IStartupRegistration
    {
        public RegistrationStatus Status = Absent;
        public bool Fail;
        public bool IgnoreWrite;
        public int Reads;
        public int Writes;
        public Action? BeforeRead;
        public Action? BeforeRemove;

        public RegistrationStatus Query()
        {
            Reads++;
            BeforeRead?.Invoke();
            return Status;
        }

        public bool Register() => Write(Present);

        public bool Remove()
        {
            BeforeRemove?.Invoke();
            return Write(Absent);
        }

        private bool Write(RegistrationStatus status)
        {
            Writes++;
            if (!Fail && !IgnoreWrite) Status = status;
            return !Fail;
        }
    }
}
