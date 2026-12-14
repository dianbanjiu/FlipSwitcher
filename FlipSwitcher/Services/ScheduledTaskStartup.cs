using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml.Linq;

namespace FlipSwitcher.Services;

internal sealed class ScheduledTaskStartup : IStartupRegistration
{
    private const string Name = "FlipSwitcher";
    private const string Description = "Start FlipSwitcher at logon with administrator privileges";
    private const int FileNotFound = unchecked((int)0x80070002);
    private const int PathNotFound = unchecked((int)0x80070003);
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    public RegistrationStatus Query() => WithFolder((folder, sid) => Inspect(folder, sid), RegistrationStatus.Unknown);

    public bool Register() => WithFolder((folder, sid) =>
    {
        string? path = Environment.ProcessPath;
        if (string.IsNullOrEmpty(path)) return false;
        RegistrationStatus status = Inspect(folder, sid);
        if (status is RegistrationStatus.Foreign or RegistrationStatus.Unknown) return false;
        const int create = 2, update = 4, interactiveToken = 3;
        var xml = BuildDefinition(sid, path);
        object result = folder.RegisterTask(Name, xml, status == RegistrationStatus.Absent ? create : update,
            sid, null, interactiveToken, null);
        Release(result);
        return true;
    }, false);

    public bool Remove() => WithFolder((folder, sid) =>
    {
        RegistrationStatus status = Inspect(folder, sid);
        if (status == RegistrationStatus.Absent) return true;
        if (status is RegistrationStatus.Foreign or RegistrationStatus.Unknown) return false;
        folder.DeleteTask(Name, 0);
        return true;
    }, false);

    private static T WithFolder<T>(Func<dynamic, string, T> operation, T failure)
    {
        object? service = null, root = null;
        try
        {
            using var current = WindowsIdentity.GetCurrent();
            string sid = current.User!.Value;
            service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
            ((dynamic)service).Connect();
            root = ((dynamic)service).GetFolder(@"\");
            return operation(root, sid);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current?.Record(DiagnosticEvent.StartupTaskFailed, ex.HResult);
            return failure;
        }
        finally
        {
            Release(root);
            Release(service);
        }
    }

    private static void Release(object? value)
    {
        if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    private static RegistrationStatus Inspect(dynamic folder, string sid)
    {
        object task;
        try { task = folder.GetTask(Name); }
        catch (Exception ex) when (ex.HResult is FileNotFound or PathNotFound) { return RegistrationStatus.Absent; }

        try
        {
            string xml = ((dynamic)task).Xml;
            return Classify(xml, sid, Environment.ProcessPath!);
        }
        finally { Release(task); }
    }

    internal static RegistrationStatus Classify(string xml, string sid, string path)
    {
        var root = XElement.Parse(xml);
        var principal = root.Element(Ns + "Principals")?.Elements().SingleOrDefault();
        var trigger = root.Element(Ns + "Triggers")?.Elements().SingleOrDefault();
        var action = root.Element(Ns + "Actions")?.Elements().SingleOrDefault();
        if (principal?.Name != Ns + "Principal" || trigger?.Name != Ns + "LogonTrigger" ||
            action?.Name != Ns + "Exec" ||
            (string?)root.Element(Ns + "RegistrationInfo")?.Element(Ns + "Description") != Description ||
            !IsUser((string?)principal.Element(Ns + "UserId"), sid) ||
            (trigger.Element(Ns + "UserId") is XElement user && !IsUser(user.Value, sid)) ||
            !string.IsNullOrWhiteSpace((string?)action.Element(Ns + "Arguments")))
            return RegistrationStatus.Foreign;

        var status = RegistryStartup.Classify((string?)action.Element(Ns + "Command") ?? "", path);
        if (status == RegistrationStatus.Foreign) return status;
        if ((bool?)root.Element(Ns + "Settings")?.Element(Ns + "Enabled") == false ||
            (bool?)trigger.Element(Ns + "Enabled") == false)
            return RegistrationStatus.Disabled;
        if ((string?)principal.Element(Ns + "RunLevel") != "HighestAvailable" ||
            (string?)principal.Element(Ns + "LogonType") != "InteractiveToken")
            return RegistrationStatus.Invalid;
        return status;
    }

    private static bool IsUser(string? user, string sid)
    {
        if (string.IsNullOrEmpty(user)) return false;
        if (user.StartsWith("S-", StringComparison.OrdinalIgnoreCase)) return user == sid;
        return new NTAccount(user).Translate(typeof(SecurityIdentifier)).Value == sid;
    }

    internal static string BuildDefinition(string sid, string path)
    {
        var task = XElement.Parse("""
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description /></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId /></LogonTrigger></Triggers>
              <Principals><Principal id="Author">
                <UserId /><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel>
              </Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
              </Settings>
              <Actions Context="Author"><Exec><Command /></Exec></Actions>
            </Task>
            """);
        task.Descendants(Ns + "Description").Single().Value = Description;
        foreach (var id in task.Descendants(Ns + "UserId")) id.Value = sid;
        task.Descendants(Ns + "Command").Single().Value = path;
        return task.ToString(SaveOptions.DisableFormatting);
    }
}
