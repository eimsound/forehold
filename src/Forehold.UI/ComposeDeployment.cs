using Forehold.Projects;
using Deploy = Forehold.Projects.DeploymentOperation;
using DeployState = Forehold.Projects.State;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed partial class ComposeDialog
    {
        IComposeDeployment Deployment => (IComposeDeployment)host;
        [State] private partial DeploymentRequest? Request { get; set; }
        [State] private partial DeploymentPins? Digests { get; set; }
        [State] private partial DeploymentPreview? Plan { get; set; }
        [State] private partial DeploymentOutcome? Outcome { get; set; }
        string[] deploymentServices = [];
        bool approvedContexts;
        DeploymentOrigin Origin => importing || row.Members is not { Length: > 0 }
            ? DeploymentOrigin.Import : DeploymentOrigin.Bound;

        Task BeginDeployment()
        {
            if (Page != Stage.Edit || !CanTest || Dirty || Blocked || Discard || work != null ||
                host is not IComposeDeployment) return Task.CompletedTask;
            Changes = null;
            actionVersion = Draft.Version;
            return Run(Words.PreparingPreview, async token =>
            {
                var yaml = document.Text;
                var services = await Task.Run(() => ServiceLines(yaml, token)
                    .Where(k => k.Value > 0 && k.Key.Length is > 0 and <= 128 && char.IsAsciiLetterOrDigit(k.Key[0]) &&
                        k.Key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
                    .Select(k => k.Key).Order(StringComparer.Ordinal).Take(128).ToArray(), token);
                token.ThrowIfCancellationRequested();
                if (!SameRevision(actionVersion) || Dirty) return;
                deploymentServices = services;
                Page = Stage.Deploy;
            });
        }

        void EndDeployment()
        {
            Plan = null;
            Request = null;
            Digests = null;
            Outcome = null;
            approvedContexts = false;
        }

        bool SameDeployment(DeploymentRequest request) => Page == Stage.Deploy && ReferenceEquals(Request, request) &&
            !Dirty && !Blocked && Draft.Version == actionVersion && host is IComposeDeployment;

        Task PinFiles(DeploymentRequest request)
        {
            if (work != null || !SameDeployment(request) || Digests != null) return Task.CompletedTask;
            return Run(ActionText("Checking selected files…", "正在核对所选文件…"), async token =>
            {
                var pins = await Deployment.PinAsync(token);
                token.ThrowIfCancellationRequested();
                Check();
                if (!SameDeployment(request)) return;
                if (pins == null) Error = ActionText("Could not verify the selected project files.",
                    "无法核对所选工程文件。");
                else Digests = pins;
            });
        }

        static string DeploymentError(DeployState state) => state switch
        {
            DeployState.TrustRequired => ActionText("Check the build contexts and CLI paths.",
                "请核对构建上下文和 CLI 路径。"),
            DeployState.Cancelled => Words.OperationCanceled,
            DeployState.Stale => ActionText("Target, files or replicas changed, or preview expired. Refresh and review again.",
                "目标、文件或副本已变化，或预览已过期。请刷新并重新核对。"),
            DeployState.Unsupported or DeployState.Invalid => ActionText("Check the supported YAML subset, Compose version, scope and replica ownership.",
                "请核对支持的 YAML 格式、Compose 版本、操作范围和副本归属。"),
            DeployState.Unknown => ActionText("Outcome unknown or partial. Check Docker and refresh before any retry.",
                "结果未知或仅部分完成。请核对 Docker 并刷新后再决定是否重试。"),
            _ => ActionText("Deployment unavailable. Verify local access, CLI and engine.", "无法部署。请检查本机权限、CLI 和引擎。")
        };

        IProgress<DeploymentStage> Progress(CancellationToken token)
        {
            var operation = work;
            return new Progress<DeploymentStage>(stage =>
            {
                if (!IsMounted || token.IsCancellationRequested || operation != work) return;
                Busy = stage switch
                {
                    DeploymentStage.Checking => ActionText("Verifying inputs and replicas…", "正在核对输入和副本…"),
                    DeploymentStage.DryRun => ActionText("Estimating changes…", "正在预估变更…"),
                    DeploymentStage.Dispatching => ActionText("Submitting to Docker…", "正在提交到 Docker…"),
                    _ => ActionText("Checking results…", "正在核对结果…")
                };
            });
        }

        async Task PrepareDeployment(DeploymentRequest request)
        {
            if (work != null || !SameDeployment(request) || Plan != null) return;
            if (Digests == null) await PinFiles(request);
            if (!Current || !SameDeployment(request) || Digests is not { } pins) return;
            approvedContexts = request.Operation == Deploy.Build;
            await Run(Words.PreparingPreview, async token =>
            {
                try
                {
                    var result = await Deployment.PreviewAsync(request, Origin, pins, approvedContexts,
                        () => Current && SameDeployment(request), Progress(token), token);
                    token.ThrowIfCancellationRequested();
                    Check();
                    if (!SameDeployment(request)) return;
                    if (result.State != DeployState.Ready || result.Value is not { } plan || plan.Request != request ||
                        plan.Origin != Origin || plan.Project != Deployment.Binding.Project)
                    {
                        Error = DeploymentError(result.State);
                        return;
                    }
                    Plan = plan with { Request = request };
                    WatchExpiry(plan.Expires);
                }
                finally { if (Plan == null) host.ReleaseWriter(); }
            });
            if (!shell.Options.ConfirmChanges && Plan is { } ready && Current) await SubmitDeployment(ready);
        }

        Task SubmitDeployment(DeploymentPreview plan)
        {
            if (work != null || !ReferenceEquals(Plan, plan) || Outcome != null) return Task.CompletedTask;
            if (!SameDeployment(plan.Request) || !CanSubmit(plan.Expires)) return Task.CompletedTask;
            return Run(ActionText("Rechecking deployment…", "正在复核部署…"), async token =>
            {
                var (state, result) = await Confirm(() => Deployment.ConfirmAsync(plan, Progress(token), token),
                    (DeployState.Unknown, (DeploymentOutcome?)null), token);
                if (!IsMounted || !ReferenceEquals(Plan, plan)) return;
                if (!SameDeployment(plan.Request) ||
                    state == DeployState.Ready && result?.ExitCode != 0) state = DeployState.Unknown;
                if (state == DeployState.Ready && result?.ExitCode == 0)
                    Message = ActionText("Command verified. Refresh inventory and check readiness.",
                        "命令已核实。请刷新清单并检查服务是否就绪。");
                else Error = DeploymentError(state);
                Outcome = result ?? new(null, []);
            });
        }
    }
}
