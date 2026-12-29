using Forehold.Projects;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    sealed partial class LocalComposeHost
    {
        public void ReleaseWriter() => DiscardDeployment();

        static ReplicaInfo Target(Projects.Instance t) => new(t.Id, t.Service, t.Name, t.Status, t.Health);

        public async Task<ActionPreview?> PreviewAction(Choice choice, CancellationToken token)
        {
            await CheckPin(token);
            await document.SaveAsync(document.Text, token);
            string[] services = choice.Service == null ? [] : [choice.Service];
            var result = engine != null
                ? await engine.PreviewComposeAsync(binding, choice.Operation, services, true, token: token, wholeProject: choice.Service == null)
                : await node!.PreviewAsync(binding, choice.Operation, services, true, token, choice.Service == null);
            if (result.Generation != parent.Generation || result.State != Projects.State.Ready || result.Value is not { } plan)
                return null;
            return new(choice, plan.Ticket.ToString("N"), result.Generation.ToString(), plan.Expires,
                [.. plan.Targets.Select(Target)]);
        }

        public async Task<ActionOutcome> ConfirmAction(ActionPreview plan, CancellationToken token)
        {
            if (plan.Generation != parent.Generation.ToString()) return new(Projects.State.Stale, null, []);
            await CheckPin(token);
            await document.SaveAsync(document.Text, token);
            var id = Guid.ParseExact(plan.Ticket, "N");
            var result = engine != null ? await engine.ConfirmComposeAsync(id, token) : await node!.ConfirmAsync(id, token);
            if (result.Generation != parent.Generation) return ActionOutcome.Unknown;
            var after = result.Value?.Reconciliation;
            return new(result.State, result.Value?.ExitCode,
                after?.Generation == result.Generation && after.Value != null ? [.. after.Value.Instances.Select(Target)] : []);
        }
    }
}
