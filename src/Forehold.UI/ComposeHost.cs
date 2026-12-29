using System.Collections.Immutable;
using Forehold.Projects;
using Binding = Forehold.Projects.Binding;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed record ComposeAccess(bool Import, bool ShowReference);
    internal sealed record ComposePaths(string Yaml, string Directory, string Environment, string Docker, string Profiles, string? Selected = null)
    {
        internal static string[] Split(string value) =>
            value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }
    internal sealed record ComposeCapabilities(bool Save, bool Test, ImmutableHashSet<Operation> Actions);
    internal sealed record ComposeReview(string Text, string ActionBinding, ComposeCapabilities Capabilities);
    internal sealed record ComposeBaseline(string FilePath, string Text);
    internal sealed record ComposeFailure(string Message, bool BlocksBaseline = false);

    internal sealed record Choice(Operation Operation, string? Service);
    internal sealed record ReplicaInfo(string Id, string? Service, string? Name, string Status, string? Health);
    internal sealed record ActionPreview(Choice Choice, string Ticket, string Generation, DateTimeOffset Expires,
        ImmutableArray<ReplicaInfo> Targets);
    internal sealed record ActionOutcome(Projects.State State, int? Exit, ImmutableArray<ReplicaInfo> Observed)
    {
        internal static readonly ActionOutcome Unknown = new(Projects.State.Unknown, null, []);
    }

    // One adapter owns one dialog's baseline and at most one outstanding writer.
    // Capabilities govern UI dispatch. Each host still validates its own pins and grants.
    internal interface IComposeHost : IDisposable
    {
        bool Current { get; }
        CancellationToken WriterLifetime { get; }
        Task<ComposeReview> VerifyAsync(string project, ComposePaths? paths, CancellationToken token);
        void Reset();
        Task<ComposeBaseline> OpenAsync(CancellationToken token);
        Task<ComposeBaseline> SaveAsync(string text, CancellationToken token);
        Task<int> TestAsync(string text, CancellationToken token);
        Task<bool> ExportAsync(string name, string text, Func<bool> current, CancellationToken token);
        Task<ActionPreview?> PreviewAction(Choice choice, CancellationToken token);
        Task<ActionOutcome> ConfirmAction(ActionPreview plan, CancellationToken token);
        void ReleaseWriter();
        ComposeFailure Describe(Exception error, bool actions);
    }

    internal interface IComposeFiles
    {
        Task<string?> PickAsync(string title, bool folder, bool yaml, CancellationToken token);
    }

    internal interface IComposeTestPreparation
    {
        Task PrepareAsync(string text, CancellationToken token);
    }

    internal sealed record DeploymentPins(string Yaml, string Docker);
    internal interface IComposeDeployment
    {
        Binding Binding { get; }
        string Fingerprint { get; }
        Task<DeploymentPins?> PinAsync(CancellationToken token);
        Task<(Projects.State State, DeploymentPreview? Value)> PreviewAsync(DeploymentRequest request, DeploymentOrigin origin,
            DeploymentPins pins, bool contexts, Func<bool> current, IProgress<DeploymentStage> progress, CancellationToken token);
        Task<(Projects.State State, DeploymentOutcome? Value)> ConfirmAsync(DeploymentPreview plan,
            IProgress<DeploymentStage> progress, CancellationToken token);
    }
}
