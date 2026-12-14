using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace FlipSwitcher.Services;

internal enum StartupMode { Disabled, Normal, Elevated }
internal enum RegistrationStatus { Unknown, Absent, Present, Disabled, Invalid, Foreign }

internal interface IStartupRegistration
{
    RegistrationStatus Query();
    bool Register();
    bool Remove();
}

internal readonly record struct StartupState(RegistrationStatus Registry, RegistrationStatus Task)
{
    public bool? HasRegistration =>
        Registry == RegistrationStatus.Present || Task == RegistrationStatus.Present ? true :
        Registry == RegistrationStatus.Unknown || Task == RegistrationStatus.Unknown ? null : false;
}

internal readonly record struct StartupChange(StartupMode? ApplyNow, bool PendingElevation)
{
    public static StartupChange Plan(bool changeAdmin, bool enable, bool wantAdmin, bool elevated)
    {
        bool defer = enable && wantAdmin && !elevated;
        if (changeAdmin && (!enable || defer)) return new(null, defer);
        return new(StartupManager.GetMode(enable, wantAdmin && elevated), defer);
    }
}

internal sealed class StartupManager(IStartupRegistration registry, IStartupRegistration task)
{
    public static StartupMode GetMode(bool enabled, bool runAsAdmin) =>
        !enabled ? StartupMode.Disabled : runAsAdmin ? StartupMode.Elevated : StartupMode.Normal;

    public StartupState Query() => new(registry.Query(), task.Query());

    // Cold start only checks the expected backend. Missing or disabled entries may be deliberate.
    public bool Reconcile(StartupMode mode, CancellationToken token)
    {
        if (mode == StartupMode.Disabled) return true;
        var target = mode == StartupMode.Normal ? registry : task;
        var status = target.Query();
        if (status != RegistrationStatus.Invalid)
            return status is not (RegistrationStatus.Unknown or RegistrationStatus.Foreign);
        token.ThrowIfCancellationRequested();
        return target.Register() && target.Query() == RegistrationStatus.Present;
    }

    public bool Apply(StartupMode mode, CancellationToken token = default, bool pendingElevation = false)
    {
        var state = Query();
        token.ThrowIfCancellationRequested();
        if (state.Registry == RegistrationStatus.Unknown || state.Task == RegistrationStatus.Unknown)
            return false;

        if (pendingElevation && (state.Registry != RegistrationStatus.Present ||
            state.Task == RegistrationStatus.Disabled))
            return state.Task == RegistrationStatus.Present && state.Registry == RegistrationStatus.Absent;

        if (mode == StartupMode.Disabled)
            return Remove(task, state.Task) && Remove(registry, state.Registry);

        bool elevated = mode == StartupMode.Elevated;
        var target = elevated ? task : registry;
        var previous = elevated ? registry : task;
        var before = elevated ? state.Task : state.Registry;
        var old = elevated ? state.Registry : state.Task;
        if (before == RegistrationStatus.Foreign) return false;
        if (before != RegistrationStatus.Present &&
            (!target.Register() || target.Query() != RegistrationStatus.Present))
            return false;

        try
        {
            if (Remove(previous, old)) return true;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Current?.Record(DiagnosticEvent.StartupApply, ex.HResult);
        }

        // Undo only our new registration, and only if the previous one is still usable.
        if (before == RegistrationStatus.Absent && previous.Query() == RegistrationStatus.Present)
            target.Remove();
        return false;
    }

    private static bool Remove(IStartupRegistration backend, RegistrationStatus status) =>
        status is RegistrationStatus.Absent or RegistrationStatus.Foreign ||
        (backend.Remove() && backend.Query() == RegistrationStatus.Absent);
}

internal sealed class StartupService(StartupManager manager, TimeSpan timeout)
{
    public static StartupService Instance { get; } = new(
        new StartupManager(new RegistryStartup(), new ScheduledTaskStartup()), TimeSpan.FromSeconds(8));

    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _version;
    public int Version => Volatile.Read(ref _version);

    public Task<StartupState> QueryAsync() =>
        RunAsync(DiagnosticEvent.StartupQuery, _ => manager.Query(), default(StartupState));

    public Task<bool> ApplyAsync(StartupMode mode, bool pendingElevation = false)
    {
        Interlocked.Increment(ref _version);
        return RunAsync(DiagnosticEvent.StartupApply, token => manager.Apply(mode, token, pendingElevation), false);
    }

    public Task<bool> ReconcileAsync(StartupMode mode)
    {
        if (mode == StartupMode.Disabled) return Task.FromResult(true);
        int version = Version;
        return RunAsync(DiagnosticEvent.StartupReconcile,
            token => version == Version && manager.Reconcile(mode, token), false);
    }

    private async Task<T> RunAsync<T>(DiagnosticEvent operation, Func<CancellationToken, T> work, T failure)
    {
        long started = Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource(timeout);
        var token = deadline.Token;
        try
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            // Only the worker releases the gate. A timeout cannot abort an in-flight COM call.
            var worker = Task.Run(() =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    var result = work(token);
                    DiagnosticLog.Current?.Record(operation, result is false ? 1 : null, started);
                    return result;
                }
                catch (Exception ex)
                {
                    DiagnosticLog.Current?.Record(operation, ex.HResult, started);
                    return failure;
                }
                finally { _gate.Release(); }
            });
            return await worker.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            DiagnosticLog.Current?.Record(DiagnosticEvent.StartupTimeout, started: started);
            return failure;
        }
    }
}
