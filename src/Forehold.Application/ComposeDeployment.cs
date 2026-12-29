using Forehold.Hosting;

namespace Forehold.Application;

public sealed partial class EngineSession
{
    public Task<Projects.Result<Projects.DeploymentPreview>> PreviewDeploymentAsync(
        Projects.DeploymentApproval approval, Projects.DeploymentRequest request,
        IProgress<Projects.DeploymentStage>? progress = null, CancellationToken token = default)
        => connection.Run("preview compose deployment", async ct =>
        {
            var session = await GetComposeSessionAsync(ct);
            if (!approval.Matches(Lease.Endpoint, session.Target.Identity, session.Target.SocketFingerprint))
                throw new UnauthorizedAccessException();
            var result = await session.Projects.PreviewDeploymentAsync(approval, request, progress, ct);
            // The provider exposes the resolved binding on the preview, not on the approval.
            if (result.Value is { } preview && (preview.Binding == null || !MatchesBinding(preview.Binding, session.Target)))
            {
                session.Projects.DiscardDeployment(preview.Ticket);
                throw new UnauthorizedAccessException();
            }
            return result;
        }, token, result => result.State == Projects.State.Ready ? Outcome.Confirmed : Outcome.Rejected);

    public void DiscardDeployment(Guid ticket) => composeSession?.Projects.DiscardDeployment(ticket);

    public async Task<Projects.Result<Projects.DeploymentOutcome>> ConfirmDeploymentAsync(Guid ticket,
        IProgress<Projects.DeploymentStage>? progress = null, CancellationToken token = default)
    {
        Lease.ThrowIfExpired();
        if (composeSession is not { } session) return new(Lease.Generation, Projects.State.Stale);
        var projects = session.Projects;
        lock (ActiveCompose)
            if (!ActiveCompose.Add(session.Target.Identity))
            {
                projects.DiscardDeployment(ticket);
                return new(Lease.Generation, Projects.State.Stale);
            }
        try
        {
            // Pull and build may outlive the regular read deadline. Preserve Unknown
            // if cancellation races dispatch, including retirement of the writer.
            using var operation = connection.Tasks.Start(Lease, "confirm compose deployment");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, operation.Token);
            var result = await projects.ConfirmDeploymentAsync(ticket, progress, stop.Token).ConfigureAwait(false);
            operation.Complete(result.State switch
            {
                Projects.State.Ready => Outcome.Confirmed,
                Projects.State.Unknown => Outcome.Unknown,
                Projects.State.Cancelled => Outcome.Canceled,
                _ => Outcome.Rejected
            });
            return result;
        }
        finally
        {
            projects.DiscardDeployment(ticket);
            lock (ActiveCompose) ActiveCompose.Remove(session.Target.Identity);
        }
    }
}
