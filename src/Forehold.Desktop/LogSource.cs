using Forehold.Application;
using Forehold.Diagnostics;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    async Task<(string Target, Func<LiveLogInput[]> Inputs)?> ReviewLogSource(EngineSession engine,
        LogTab tab, Instance[] attempts, Func<bool> current, CancellationToken token)
    {
        var lease = tab.Lease;
        var pin = await Task.Run(async () =>
        {
            var fingerprint = engine.OperationFingerprint();
            var identity = await engine.EngineIdentityAsync(token);
            if (!SafeText(identity)) throw new InvalidDataException();
            for (int i = 0; i < attempts.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var source = tab.Members[i].Source;
                var attempt = attempts[i];
                if (source.WorkloadId.Length != 64 || source.WorkloadId.Any(c => !char.IsAsciiHexDigitLower(c)) ||
                    !SafeText(attempt.ContainerInstanceId) || attempt == source) throw new InvalidDataException();
                var latest = await engine.OverviewAsync(source, token);
                if (latest.State != "running" || latest.Evidence.Source != attempt) throw new InvalidOperationException();
            }
            if (engine.OperationFingerprint() != fingerprint) throw new UnauthorizedAccessException();
            return new EnginePin(identity, fingerprint);
        }, token);
        var target = $"{ConnectionLabel(lease)} · {engine.Kind}\n{OperationEvidence(lease, pin.Identity, pin.SocketFingerprint)}";
        LiveLogInput[] Inputs() => attempts.Select((a, i) => new LiveLogInput(a, tab.Members[i].Label,
            ct => engine.FollowLogsAsync(a, pin, ct))).ToArray();
        return (target, Inputs);
    }
}
