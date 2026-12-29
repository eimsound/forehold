namespace Forehold.Projects;

public sealed partial class Projects
{
    sealed class DeploymentCli
    {
        readonly Binding b;
        readonly DeploymentApproval approval;
        readonly Func<bool> socketCurrent;
        public string Pin { get; }

        public DeploymentCli(DeploymentApproval approval, Func<bool> socketCurrent, CancellationToken ct)
        {
            b = approval.Binding;
            this.approval = approval;
            this.socketCurrent = socketCurrent;
            CheckEndpoint();
            Pin = Inputs(b, ct, toolDigest: approval.DockerSha256);
        }

        void CheckEndpoint()
        {
            Require(socketCurrent(), State.Stale);
            if (OperatingSystem.IsLinux() && b.Host[1].StartsWith("unix://", StringComparison.Ordinal))
                Require(InspectLinux(b.Host[1][7..], 0xc000).Identity == approval.SocketFingerprint, State.Stale);
        }

        public void Check(CancellationToken ct)
        {
            CheckEndpoint();
            Require(Pin == Inputs(b, ct, toolDigest: approval.DockerSha256), State.Stale);
        }

        public Task VerifyEngine(CancellationToken ct) =>
            Projects.VerifyEngine(b, args => Read(args, ct));

        public async Task<string> Read(IReadOnlyList<string> args, CancellationToken ct)
        {
            CheckEndpoint();
            var result = await Local.Execute(b.Docker, b.Directory, args, null, ct);
            Require(result.ExitCode == 0, State.Unavailable);
            return result.Output;
        }

        public Task<string> Config(CancellationToken ct) =>
            Read(b.Compose(["config", "--format", "json"], progress: true), ct);

        public Task<(int ExitCode, string Output, string Error)> Compose(string[] args, bool dryRun,
            CancellationToken ct, Action? beforeStart = null)
        {
            Check(ct);
            var command = b.Compose(dryRun ? ["--dry-run", .. args] : args, progress: true);
            return Local.Execute(b.Docker, b.Directory, command, null, ct, beforeStart);
        }
    }
}
