namespace Forehold.Clusters.Discovery;
public record ApiGroup(string Group, string Version, State State, IReadOnlyList<ResourceType> Resources, string Diagnostic = "");
public record ResourceType(string Group, string Version, string Kind, string Resource, bool Namespaced,
    IReadOnlyList<string> Verbs, IReadOnlyList<string> Subresources)
{
    public bool Scale => Subresources.Contains("scale");
    public bool Status => Subresources.Contains("status");
    public bool Log => Subresources.Contains("log");
    public bool Exec => Subresources.Contains("exec");
    public bool PortForward => Subresources.Contains("portforward");
}
