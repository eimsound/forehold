using System.Runtime.InteropServices.JavaScript;
using System.Text.Json;
using System.Text.Json.Nodes;
using Forehold.Application;
using Forehold.Projects;
using System.Net;
using System.Collections.Immutable;
using Forehold.Connections;
using Forehold.Desktop.Manifests;
using Forehold.Runtime;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    ComposeAccess? ComposeSupport => Engine == null ? null : new(Import: true, ShowReference: true);

    [JSImport("globalThis.prompt")]
    private static partial string? ServerPath(string title);

    internal Func<Shell, EngineSession, IComposeHost> ComposeFactory { get; set; } =
        static (_, engine) => new ServiceComposeHost(engine.Channel, engine.Lease, engine.Kind.ToString());

    IComposeHost NodeCompose(SessionLease lease) => new ServiceComposeHost(WebChannel.For(tasks), lease, "containerd");

    sealed partial class ServiceComposeHost(WebChannel channel, SessionLease lease, string kind) : IComposeHost, IComposeTestPreparation, IComposeFiles, IComposeDeployment
    {
        string revision = "", name = "";
        ComposeDocument document = null!;
        bool disposed;
        public bool Current => !disposed && !channel.Lifetime.IsCancellationRequested;
        public CancellationToken WriterLifetime => channel.Lifetime;

        public void Dispose()
        {
            disposed = true;
            Reset();
        }

        public void Reset()
        {
            ReleaseWriter();
            if (revision != "") _ = Release(revision);
            revision = "";
            document = null!;
        }

        // A late reply may carry a replacement revision after cancellation or unmount.
        void Adopt(string id, CancellationToken token)
        {
            if (!Current || token.IsCancellationRequested)
            {
                _ = Release(id);
                throw new OperationCanceledException();
            }
            revision = id;
        }

        async Task Release(string id)
        {
            try { await channel.Post("compose/close", new() { ["revision"] = id }); }
            catch { /* Workspace disposal also releases the baseline. */ }
        }

        public Task<string?> PickAsync(string title, bool folder, bool yaml, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(ServerPath(title + (yaml ? " (server paths, comma separated)" : " (server path)")));
        }

        public Projects.Binding Binding { get; private set; } = null!;
        public string Fingerprint { get; private set; } = "";

        public async Task<ComposeReview> VerifyAsync(string project, ComposePaths? paths, CancellationToken token)
        {
            ArgumentNullException.ThrowIfNull(paths);
            static JsonArray Paths(string value) => new(value.Split(',', StringSplitOptions.TrimEntries |
                StringSplitOptions.RemoveEmptyEntries).Select(s => (JsonNode)s).ToArray());
            var result = await channel.Post("compose/review", new()
            {
                ["kind"] = kind.ToLowerInvariant(), ["key"] = lease.Profile.Id.ToString(),
                ["project"] = project, ["selected"] = paths.Selected, ["files"] = Paths(paths.Yaml), ["environmentFiles"] = Paths(paths.Environment),
                ["docker"] = paths.Docker, ["directory"] = paths.Directory, ["profiles"] = Paths(paths.Profiles),
                ["language"] = Chinese ? "zh-Hans" : "en"
            }, token);
            Binding = result["binding"].Deserialize(ComposeJson.Default.Binding) ?? throw new InvalidDataException();
            Fingerprint = (string)result["fingerprint"]!;
            Adopt(result["revision"]!.GetValue<string>(), token);
            name = result["name"]!.GetValue<string>();
            var allowed = result["actions"]!.AsArray().Select(v => v!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            var capabilities = new ComposeCapabilities(result["save"]!.GetValue<bool>(), result["test"]!.GetValue<bool>(),
                Enum.GetValues<Projects.Operation>().Where(op => allowed.Contains(op.ToString())).ToImmutableHashSet());
            var actionReview = $"{Words.Fingerprint}  {result["fingerprint"]}\n{result["review"]}";
            var review = $"{kind}  {result["identity"]}\n{Words.Fingerprint}  {result["fingerprint"]}\n\n{result["review"]}";
            return new ComposeReview(review, actionReview, capabilities);
        }

        public async Task<ComposeBaseline> OpenAsync(CancellationToken token)
        {
            var result = await channel.Post("compose/open", new() { ["revision"] = revision, ["approved"] = true }, token);
            Adopt(result["revision"]!.GetValue<string>(), token);
            document = new(channel, revision, name, result["text"]!.GetValue<string>());
            return new(name, document.Text);
        }

        public async Task<ComposeBaseline> SaveAsync(string text, CancellationToken token)
        {
            var saved = await document.SaveAsync(text, token);
            Adopt(saved.Revision, token);
            document = saved;
            return new(name, saved.Text);
        }

        public Task PrepareAsync(string text, CancellationToken token) => document.PrepareAsync(text, token);
        public Task<int> TestAsync(string text, CancellationToken token) => document.TestAsync(text, approved: true, token);

        public async Task<bool> ExportAsync(string name, string text, Func<bool> current, CancellationToken token) =>
            current() && await FilePicker.Save(new() { SuggestedName = name, Types = [new("YAML", "yaml", "yml")] }, text, token) != null;

        public async Task<DeploymentPins?> PinAsync(CancellationToken token)
        {
            var pins = await channel.Post("compose/deployment-pins", new() { ["revision"] = revision }, token);
            return new((string)pins["yaml"]!, (string)pins["docker"]!);
        }

        public async Task<(Projects.State State, DeploymentPreview? Value)> PreviewAsync(DeploymentRequest request,
            DeploymentOrigin origin, DeploymentPins pins, bool contexts, Func<bool> current, IProgress<DeploymentStage> progress,
            CancellationToken token)
        {
            if (!current()) throw new OperationCanceledException();
            progress.Report(DeploymentStage.Checking);
            var response = await channel.Post("compose/preview-deployment", new()
            {
                ["revision"] = revision, ["approved"] = true, ["yaml"] = pins.Yaml, ["docker"] = pins.Docker,
                ["origin"] = origin.ToString(), ["operation"] = request.Operation.ToString(), ["service"] = request.Service
            }, token);
            return (Enum.Parse<Projects.State>((string)response["state"]!),
                response["value"]?.Deserialize(ComposeJson.Default.DeploymentPreview));
        }

        public async Task<(Projects.State State, DeploymentOutcome? Value)> ConfirmAsync(DeploymentPreview plan,
            IProgress<DeploymentStage> progress, CancellationToken token)
        {
            progress.Report(DeploymentStage.Dispatching);
            var response = await channel.Post("compose/confirm-deployment", new()
            {
                ["revision"] = revision, ["approved"] = true, ["ticket"] = plan.Ticket.ToString("N")
            }, token);
            return (Enum.Parse<Projects.State>((string)response["state"]!),
                response["value"]?.Deserialize(ComposeJson.Default.DeploymentOutcome));
        }

        public ComposeFailure Describe(Exception e, bool actions)
        {
            var cause = e is ComposeDocument.UnconfirmedSave ? e.InnerException : e;
            var status = (cause as HttpRequestException)?.StatusCode;
            return new(status switch
            {
                HttpStatusCode.Gone => Words.PreviewExpired,
                HttpStatusCode.Conflict => Words.FileChanged,
                HttpStatusCode.PreconditionFailed => Words.ReplacementUnverified,
                HttpStatusCode.Forbidden => Words.AccessUnverified,
                HttpStatusCode.BadRequest => Words.InvalidFile,
                HttpStatusCode.GatewayTimeout => Words.ProgramTimeout,
                _ when e is InvalidDataException => Words.InvalidFile,
                _ when e is OperationCanceledException => Words.OperationCanceled,
                _ => Words.CheckSelection
            }, e is ComposeDocument.UnconfirmedSave || status is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed);
        }
    }
}
