using System.Security.Cryptography;
using Forehold.Desktop.Manifests;
using Forehold.Projects;
using Forehold.Runtime;
using DeployState = Forehold.Projects.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    sealed partial class LocalComposeHost
    {
        public Projects.Binding Binding => binding;
        public string Fingerprint => fingerprint;
        Guid? deploymentTicket;

        void DiscardDeployment()
        {
            if (deploymentTicket is { } ticket) {
                engine?.DiscardDeployment(ticket);
                node?.DiscardDeployment(ticket);
            }
            deploymentTicket = null;
        }

        public Task<DeploymentPins?> PinAsync(CancellationToken token)
        {
            var baseline = document;
            return Task.Run<DeploymentPins?>(async () =>
            {
                ManifestFile.Load(binding.Files[0], out var bytes);
                // The unchanged-text branch only checks the original bytes and statx version.
                // This also detects BOM, line ending and same-text replacements.
                await baseline.SaveAsync(baseline.Text, token);
                using var docker = new FileStream(ManifestFile.Regular(binding.Docker), FileAccess.Read);
                if (docker.Length > 256 * 1024 * 1024) throw new InvalidDataException();
                return new DeploymentPins(Convert.ToHexString(SHA256.HashData(bytes)),
                    Convert.ToHexString(await SHA256.HashDataAsync(docker, token)));
            }, token);
        }

        public async Task<(DeployState State, DeploymentPreview? Value)> PreviewAsync(DeploymentRequest request,
            DeploymentOrigin origin, DeploymentPins pins, bool contexts, Func<bool> current, IProgress<DeploymentStage> progress,
            CancellationToken token)
        {
            var approval = DeploymentApproval.ApproveLocal(binding with { ConfigSha256 = pins.Yaml }, origin,
                pins.Docker, fingerprint, approveLocalBuildContexts: contexts);
            await CheckPin(token);
            if (!current()) throw new OperationCanceledException();
            var result = engine != null ? await engine.PreviewDeploymentAsync(approval, request, progress, token)
                : await node!.PreviewDeploymentAsync(approval, request, progress, token);
            if (!current() || result.Generation != parent.Generation)
            {
                if (result.Value is { } preview) { engine?.DiscardDeployment(preview.Ticket); node?.DiscardDeployment(preview.Ticket); }
                throw new OperationCanceledException();
            }
            deploymentTicket = result.Value?.Ticket;
            return (result.State, result.Value);
        }

        public async Task<(DeployState State, DeploymentOutcome? Value)> ConfirmAsync(DeploymentPreview plan,
            IProgress<DeploymentStage> progress, CancellationToken token)
        {
            if (deploymentTicket != plan.Ticket) return (DeployState.Stale, null);
            await CheckPin(token);
            await document.SaveAsync(document.Text, token);
            var response = engine != null ? await engine.ConfirmDeploymentAsync(plan.Ticket, progress, token)
                : await node!.ConfirmDeploymentAsync(plan.Ticket, progress, token);
            return response.Generation == parent.Generation
                ? (response.State, response.Value) : (DeployState.Unknown, null);
        }
    }
}
