using System.Diagnostics;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Forehold.Desktop.Tests")]

namespace Forehold.Desktop.Installation;

public enum InstallationState { Rejected, Busy, Cancelled, Failed, Partial, Unknown, CommandsCompleted }
public sealed record InstallationResult(InstallationState State, int CompletedSteps, int? ExitCode, string Message);
public sealed record InstallationProgress(int Step, int Total, string Message);

/// <summary>One per trusted desktop dialog. Construction is inert. Never expose this service to Web clients.</summary>
public sealed class LocalEngineInstaller
{
    private readonly Func<LocalSystem> read;
    private readonly Func<ProcessStartInfo, Task<int>> run;
    private readonly TimeProvider clock;
    private readonly string mutexName;
    private readonly Lock gate = new();
    private long generation;
    private InstallationPlan? pending;
    private long issued;

    public LocalEngineInstaller() : this(LocalPlatform.Read, PackageProcess.RunAsync, TimeProvider.System, "Forehold.Desktop.LocalEngineInstall") { }

    internal LocalEngineInstaller(Func<LocalSystem> read,
        Func<ProcessStartInfo, Task<int>> run, TimeProvider clock, string mutexName)
    {
        this.read = read;
        this.run = run;
        this.clock = clock;
        this.mutexName = mutexName;
    }

    private LocalSystem Inspect()
    {
        try { return read(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EntryPointNotFoundException)
        {
            return new(Platform.Unsupported, Words.SystemUnverified);
        }
    }

    /// <summary>Call only after a local installation request. A new preview revokes the previous one.</summary>
    public async Task<InstallationPlan> PreviewAsync(InstallEngine engine, CancellationToken token = default)
    {
        long request;
        lock (gate)
        {
            pending = null;
            request = ++generation;
        }
        if (!Enum.IsDefined(engine)) throw new ArgumentOutOfRangeException(nameof(engine));
        var host = await Task.Run(Inspect, token).ConfigureAwait(false);
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (request != generation) throw new OperationCanceledException(Words.InstallationPreviewReplaced);
            issued = clock.GetTimestamp();
            var plan = InstallationPlan.Create(engine, host, clock.GetUtcNow().AddMinutes(5));
            if (plan.Mode == InstallationMode.Executable) pending = plan;
            return plan;
        }
    }

    /// <summary>Revoke the open preview and any outstanding preview request when the dialog closes.</summary>
    public void Discard()
    {
        lock (gate)
        {
            pending = null;
            generation++;
        }
    }

    /// <summary>Only call from an explicit confirmation of this exact, fully displayed preview.</summary>
    public Task<InstallationResult> ConfirmAsync(InstallationPlan plan,
        IProgress<InstallationProgress>? progress = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        long timestamp;
        lock (gate)
        {
            if (!ReferenceEquals(plan, pending))
                return Task.FromResult(new InstallationResult(InstallationState.Rejected, 0, null, Words.PreviewAgain));
            pending = null;
            timestamp = issued;
        }
        return Task.Run(() => ExecuteAsync(plan, timestamp, progress, token));
    }

    private async Task<InstallationResult> ExecuteAsync(InstallationPlan plan, long timestamp,
        IProgress<InstallationProgress>? progress, CancellationToken token)
    {
        int done = 0;
        bool dispatched = false;
        InstallationResult Stop(InstallationState state, string message, int? code = null) =>
            new(done > 0 ? InstallationState.Partial : state, done, code,
                done > 0 ? Words.CompletedSteps(done, message) : message);
        InstallationResult Cancelled() => Stop(InstallationState.Cancelled, Words.InstallationCanceled);
        InstallationResult Stale() => Stop(InstallationState.Rejected, Words.SystemChanged);
        bool Valid() => Inspect() == plan.System && (done > 0 ||
            (clock.GetUtcNow() < plan.ExpiresAt && clock.GetElapsedTime(timestamp) < TimeSpan.FromMinutes(5)));

        try
        {
            if (token.IsCancellationRequested) return Cancelled();
            // Lifetime of the named handle is the guard. Never acquire thread-affine ownership across await.
            using var guard = new Mutex(false, mutexName,
                new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false }, out bool created);
            if (!created) return Stop(InstallationState.Busy, Words.InstallInProgress);

            foreach (var step in plan.Steps)
            {
                if (token.IsCancellationRequested) return Cancelled();
                int index = done + 1;
                void Report(string message)
                {
                    try { progress?.Report(new(index, plan.Steps.Count, message)); }
                    catch (Exception) { /* A disposed view must not change the transaction outcome. */ }
                }
                if (!Valid()) return Stale();

                var terminal = plan.System.Terminal;
                var info = PackageProcess.StartInfo(step, terminal);
                if (token.IsCancellationRequested) return Cancelled();
                if (progress != null)
                {
                    Report(step.Description);
                    // A synchronous observer could block across expiry or a change of desktop.
                    if (token.IsCancellationRequested) return Cancelled();
                    if (!Valid()) return Stale();
                }
                using var registration = token.Register(() => Report(terminal != null
                    ? Words.TerminalCannotCancel
                    : Words.CancelPending));
                if (token.IsCancellationRequested) return Cancelled();
                dispatched = true;
                int code = await run(info).ConfigureAwait(false);
                dispatched = false;
                if (terminal != null)
                    return new(InstallationState.Unknown, 0, null,
                        Words.TerminalExit(code.ToString()) +
                        (token.IsCancellationRequested ? Words.CannotUndo : "") +
                        Words.InstallationUnverified);
                if (code != 0)
                {
                    string problem = code is 126 or 127
                        ? Words.AuthorizationFailed
                        : Words.PackageFailure;
                    return Stop(InstallationState.Failed, Words.CommandExit(code.ToString(), problem), code);
                }
                done++;
            }

            return new(InstallationState.CommandsCompleted, done, 0,
                (token.IsCancellationRequested ? Words.LastStepStarted : "") +
                Words.CommandsSucceeded);
        }
        catch (Exception)
        {
            // No process messages, command output or environment in the UI.
            return dispatched
                ? new(InstallationState.Unknown, done, null, Words.CommandUnknown)
                : Stop(InstallationState.Rejected, Words.RequirementsChanged);
        }
    }
}
