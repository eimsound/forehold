namespace Forehold.Service;

internal sealed partial class WebGateways
{
    private partial void Register(ServerProfiles profiles)
    {
        SetStreaming("engine", streams => new EngineGateway(profiles, issuer: streams), (g, a, r, ct) => g.Handle(a, r, ct));
        SetStreaming("kube", streams => new KubeGateway(profiles, streams), (g, a, r, ct) => g.Handle(a, r, ct));
        Add("compose", () => new ComposeGateway(profiles), (g, a, r, ct) => g.Handle(a, r, ct));
        Add("node", () => new NodeGateway(profiles));
    }
}
