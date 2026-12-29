using Forehold.Projects;
using Deploy = Forehold.Projects.DeploymentOperation;

namespace Forehold.Desktop;

internal sealed partial class Shell
{
    internal sealed partial class ComposeDialog
    {
        static string DeployTitle => ActionText("Deploy", "部署");
        static string OperationName(Deploy op) => op switch
        {
            Deploy.Pull => ActionText("Pull", "拉取"),
            Deploy.Build => ActionText("Build", "构建"),
            Deploy.Up => ActionText("Up", "部署启动"),
            Deploy.ForceRecreate => ActionText("Recreate", "强制重建"),
            Deploy.Down => ActionText("Down", "停止并移除"),
            _ => throw new ArgumentOutOfRangeException(nameof(op))
        };

        string OriginName => Origin == DeploymentOrigin.Import
            ? ActionText("Import · requires zero replicas", "导入 · 要求无副本")
            : ActionText("Existing project", "已有项目");

        Node DeploymentPicker()
        {
            Node Options(string? service)
            {
                Node Select(Deploy operation) => Button(OperationName(operation) + "…", () =>
                {
                    if (work != null || Page != Stage.Deploy || Request != null) return;
                    Error = "";
                    Request = new(operation, service == null ? DeploymentScope.Project : DeploymentScope.Service, service);
                    _ = PrepareDeployment(Request);
                }).TestId($"deploy-{operation}-" + (service == null ? "project" : "service-" + service));
                return Row(Text(service ?? WholeProject).Wrap().FontWeight(600).Grow(),
                    Select(Deploy.Pull), Select(Deploy.Build), Select(Deploy.Up), Select(Deploy.ForceRecreate),
                    Show(() => service == null && Origin == DeploymentOrigin.Bound, () => Select(Deploy.Down)))
                    .AlignItems(Align.Center).Padding(8).Gap(6);
            }
            return Column(Title($"{Deployment.Binding.Project}  ·  {OriginName}"),
                Text(ActionText("Choose the project or one service to deploy.",
                    "请选择要部署的项目或服务。")).Wrap().Color(Muted),
                Options(null).Background(Side),
                Text(ActionText("Services in saved YAML", "已保存 YAML 中的服务")).FontWeight(600),
                List(() => deploymentServices, s => s, Options).Grow()).Gap(10).Grow();
        }

        static string Effects(DeploymentRequest request)
        {
            var effects = request.Operation switch
            {
                Deploy.Pull => ActionText("Pull downloads images and may replace local tags. Running containers keep their images.",
                    "拉取镜像可能替换本地标签。运行中的容器继续使用原镜像。"),
                Deploy.Build => ActionText("Build sends local files, runs Dockerfiles and may access networks, replace tags and update caches.",
                    "构建会发送本地文件并执行 Dockerfile，可能联网、替换标签并更新缓存。"),
                Deploy.Down => ActionText("Down stops and removes project containers and networks. Volumes remain. Writable container data is lost.",
                    "停止并移除项目容器和网络，保留卷。容器可写层数据将丢失。"),
                _ => ActionText("May pull or build images, create networks and volumes, publish ports and run container scripts. ",
                    "可能拉取或构建镜像、创建网络和卷、发布端口并运行容器脚本。") +
                    (request.Operation == Deploy.Up
                        ? ActionText("Changed containers may be replaced.", "可能替换有变更的容器。")
                        : ActionText("Forces replacement even if unchanged.", "即使没有变更也会强制替换。")) +
                    ActionText(" Writable data may be lost.", "可能丢失可写层数据。")
            };
            if (request.Service != null && request.Operation is Deploy.Up or Deploy.ForceRecreate)
                effects += ActionText(" Dependencies will not start. Shared networks and volumes may change.",
                    "不会启动依赖服务。共享网络和卷可能变化。");
            return effects;
        }

        string TargetDetails(DeploymentPins? pins)
        {
            var b = Deployment.Binding;
            var hashes = pins == null ? "" : $"YAML SHA-256  {pins.Yaml}\nCLI SHA-256  {pins.Docker}\n";
            return hashes + $"""
                {OriginName}  ·  {b.Project}
                {Words.EngineID}  {b.EngineId}
                {Words.Socket}  {b.Socket}
                {Words.Fingerprint}  {Deployment.Fingerprint}
                {Words.Directory}  {b.Directory}
                YAML  {string.Join(", ", b.Files)}
                {Words.EnvironmentFile}  {string.Join(", ", b.EnvironmentFiles)}
                {Words.Profiles}  {string.Join(", ", b.Profiles)}
                CLI  {b.Docker}
                """;
        }

        static string Heading(DeploymentRequest request)
        {
            string options = request.Operation switch
            {
                Deploy.Up => "up -d",
                Deploy.ForceRecreate => "up -d --force-recreate",
                _ => request.Operation.ToString().ToLowerInvariant()
            };
            if (request.Service != null && request.Operation is Deploy.Up or Deploy.ForceRecreate) options += " --no-deps";
            var scope = request.Service == null ? WholeProject : ActionText("Service", "服务") + " · " + request.Service;
            return $"{OperationName(request.Operation)}  /  {scope}     compose {options}";
        }

        Node ReviewDeployment(DeploymentRequest request)
        {
            var pins = Digests;
            return Column(Text(Heading(request)).Wrap().FontWeight(600),
                Text(Effects(request)).Wrap().Color(ThemeColors.Caution),
                ScrollView(Text(TargetDetails(pins)).Wrap().Padding(10).SelectionArea()).Background(Side).AlignSelf(Align.Stretch).Grow(),
                Text(Deployment.Binding.Provider)).Gap(9).Grow();
        }

        Node DeploymentDetails(DeploymentPreview plan)
        {
            var outcome = Outcome;
            var members = outcome?.Observed ?? plan.ProjectMembers;
            var running = members.Count(m => m.Status == "running");
            var heading = outcome == null ? $"{Words.Expires}  {plan.Expires.ToLocalTime():HH:mm:ss zzz}"
                : ActionText("Result · Exit code", "结果 · 退出码") + " " + (outcome.ExitCode?.ToString() ?? "—");
            var summary = ActionText($"Observed replicas {members.Length} · Running {running}",
                $"已观察副本 {members.Length} · 运行中 {running}");
            if (outcome != null && members.IsEmpty && Error != "")
                summary = ActionText("Replica state unverified", "副本状态未核实");
            var contexts = approvedContexts ? ActionText("Local contexts authorized", "已授权本地构建上下文")
                : ActionText("Local contexts denied", "未授权本地构建上下文");
            return Column(Text(Heading(plan.Request)).Wrap().FontWeight(600),
                Text($"{plan.Project}  ·  {Deployment.Binding.EngineId}  ·  {heading}").Wrap().Color(Muted),
                ScrollView(Column(
                    Text(ActionText("Target services", "目标服务") + "  " + string.Join(", ", plan.TargetServices)).Wrap().FontWeight(600),
                    Text(ActionText("Project services", "项目服务") + "  " + string.Join(", ", plan.ProjectServices)).Wrap(),
                    Text(summary).FontWeight(600),
                    Text(string.Join("\n", members.Select(m =>
                        $"{m.Service}  ·  {m.Name}  ·  {EngineState(m.Status)}  {EngineHealth(m.Health ?? "")}\n{m.Id}")))
                        .Wrap().Visible(() => members.Length > 0),
                    HRule(), Text(ActionText("Estimated changes", "预计变更")).FontWeight(600),
                    Text(string.Join("\n", plan.Changes)).Wrap(),
                    Text(string.Join("\n", plan.Warnings)).Wrap().Color(ThemeColors.Caution),
                    HRule(), Text(contexts).FontWeight(600),
                    Text(() => TargetDetails(Digests)).Wrap()).Gap(6).Padding(10).SelectionArea()).Background(Side).Grow(),
                outcome == null
                    ? Text(Effects(plan.Request)).Wrap()
                    : Text(ActionText("Verify the current state before another deployment.",
                        "再次部署前请先核对当前状态。")).Wrap().Color(Muted)).Gap(7).Grow();
        }

        Node DeploymentPane() => Column(
            Dynamic(() => Plan is { } plan ? DeploymentDetails(plan) :
                Request is { } request ? ReviewDeployment(request) : DeploymentPicker()).Enabled(() => Busy == ""),
            Row(Result(), Dynamic(() =>
            {
                if (Busy != "") return CancelButton().TestId("deploy-cancel");
                if (Outcome != null || Request is not { } request)
                    return Button(Words.BackToEditor, BackToDocument).TestId("deploy-editor");
                return Row(Button(Words.BackToSelection, () => { EndActions(); Error = ""; }).TestId("deploy-back"),
                    Plan is { } plan ? Button(Words.Confirm + OperationName(request.Operation),
                        () => SubmitDeployment(plan)).TestId("deploy-confirm")
                    : AccentButton(Words.Preview, () => PrepareDeployment(request))
                        .Enabled(() => !Blocked).ToolTip(Words.ReconnectRequired).TestId("deploy-preview")).Gap(8);
            })).Gap(10).AlignItems(Align.Center)).Gap(10).Grow();
    }
}
