using Forehold.Diagnostics;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    async Task<(string Target, Func<LiveLogInput[]> Inputs)?> ReviewLogSource(EngineSession engine,
        LogTab tab, Instance[] attempts, Func<bool> current, CancellationToken token)
    {
        var lease = tab.Lease;
        var connection = $"{ConnectionLabel(lease)} · {engine.Kind}\n{Words.Socket}  {lease.Endpoint}";
        var server = LiveServer;
        var identity = await engine.FollowIdentityAsync(token);
        for (int i = 0; i < attempts.Length; i++)
        {
            using var guard = await LiveRead(engine, tab.Members[i].Source, token);
            if (!current()) return null;
            await engine.PinFollowAsync(attempts[i], token);
        }
        var target = $"{DockText("Server", "服务器")}  {server}\n{connection}\n{Words.EngineIdentity}  {identity}";
        LiveLogInput[] Inputs() => attempts.Select((a, i) => new LiveLogInput(a, tab.Members[i].Label,
            ct => engine.FollowEntriesAsync(a, t => LiveRead(engine, tab.Members[i].Source, t), ct))).ToArray();
        return (target, Inputs);
    }
}
