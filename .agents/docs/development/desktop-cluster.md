# Kubernetes 工作区与两端适配器

[共享界面](architecture.md)中的 `ClusterUI` 负责导航、表格、详情和变更确认。[Forehold.Client/Cluster](../../../src/Forehold.Client/Cluster) 保存与宿主无关的工作区契约、`ClusterBrowser`、`ResourceView`、资源投影和操作流程。这里保留了 `Forehold.Desktop.Cluster` 命名空间。两端各自实现 [IClusterIO](../../../src/Forehold.Client/Cluster/IClusterIO.cs) 等接口，无需复制浏览逻辑或在 Client 中判断宿主。

## 选择与批准

- [原生 ClusterWorkspace](../../../src/Forehold.Desktop/Cluster/ClusterWorkspace.cs) 持有一个 [Application 槽](application.md)。`PreviewAsync` 在进程内解析选定文件，返回候选后断开。用 `KubePreview.Import` 把选中的受支持上下文写入[档案库](profiles.md)。需要保留当前连接时为导入另建工作区。
- [Web ClusterWorkspace](../../../src/Forehold.Web/Kube/ClusterWorkspace.cs) 经 `kube/preview` 和 `kube/review` 请求候选和审核。[KubeGateway](../../../src/Forehold.Service/Kube/KubeGateway.cs) 在服务端解析档案、打开集群会话并返回身份、指纹和租约标识。[Web SessionIO](../../../src/Forehold.Web/Kube/SessionIO.cs) 随 RPC 发送远端租约标识。
- 两端都通过 [ClusterReview.CreateDirect](../../../src/Forehold.Client/Cluster/WorkspaceContracts.cs) 建立审核。核对上下文、用户、集群、服务地址、命名空间、CA 来源和指纹。`ApproveAsync` 成功激活后返回绑定当前租约的 `ClusterBrowser`。无需逐项勾选权限，具体请求由 Kubernetes API 服务端鉴权。断开时向 `DisconnectAsync` 传原租约。

```csharp
var review = await workspace.ReviewAsync(profile);
// 宿主展示并核对本次目标和配置指纹，明确同意后继续
var (state, browser) = await review.ApproveAsync();
if (state != State.Ok || browser is null) return;
var view = browser.Select(ResourceType.Pods, selectedNamespace);
var result = await view.RowsAsync();
```

## 读取、筛选和订阅

1. 用 `ResourceType.BuiltIns` 提供快捷入口。按需调用 `GroupsAsync` 和 `DiscoverAsync` 展开一个组版本。发现的类型只属于当前代次。服务声明的动词不能证明实际访问权。命名空间列表被拒绝时保留手动输入。明确区分单个命名空间、`ResourceView.All` 和集群级空字符串，不要在拒绝后悄悄扩大或改变作用域。只有 get 权限时用 `LookupAsync` 精确查找。
2. [ClusterBrowser](../../../src/Forehold.Client/Cluster/ClusterBrowser.cs) 合并相同读取，最多容纳八项待处理读取，串行执行普通查询。单个调用方的令牌只取消等待，不传给 `IClusterIO.ReadAsync`。切换视图时取消旧队列，丢弃过期结果。
3. 发布 [ResourceView](../../../src/Forehold.Client/Cluster/ResourceView.cs) 的结果前检查租约、视图和 `Observation.IsCurrent`。只有成功的当前空页表示零项。失败时可保留上次成功值，同时展示错误、`ObservedAt`、`AttemptedAt` 和 `IsStale`。普通快照 30 秒、发现结果 5 分钟后过期，时间判断本身不触发读取。`RequiresApproval` 为真时停止使用旧连接。
4. 按索引绑定行。选择键包含代次、组版本资源、命名空间、名称和 UID。切换选择时清除详情，不跨刷新沿用行号。[Resources.cs](../../../src/Forehold.Client/Cluster/Resources.cs) 保留原始状态和通用匹配。[ClusterPresentation.cs](../../../src/Forehold.UI/ClusterPresentation.cs) 负责显示文本。[表格](../../../src/Forehold.UI/ClusterUI/Table.cs)、[发现页](../../../src/Forehold.UI/ClusterUI/Discovery.cs)和订阅更新按次传入 `ClusterPresentation.MatchesLabel`。Client 无需依赖界面语言或全局回调。
5. [共享订阅流程](../../../src/Forehold.Client/Cluster/Subscriptions.cs) 绑定已取得的列表、监视标识和游标。[界面](../../../src/Forehold.UI/ClusterUI/Subscriptions.cs) 根据视图和可见性管理订阅，避免筛选时重复开启。[原生端 DirectClusterIO](../../../src/Forehold.Client/Cluster/DirectClusterIO.cs) 调用 `ClusterSession.SubscribeAsync`，[Web 端](../../../src/Forehold.Web/Kube/Subscriptions.cs) 经服务申请流凭据。订阅有独立的取消令牌。无监视权限时提供手动刷新，不能把断流解释为空列表。

## 详情、日志和动作

`CopyDetails` 返回投影副本。需要重新读取时用 `DetailAsync` 核对 UID。同名对象被替换后重新选择。原始 YAML 由单独的读取请求取得。指标可能缺少身份，不能单凭名称并入另一条观测。

`LogsAsync` 核对容器尝试。上一次日志还需要已知且大于零的重启次数。两端按原文展示日志，任务历史不保存日志正文。持续跟随和终端流分别管理生命周期。

[Operations.cs](../../../src/Forehold.Client/Cluster/Operations.cs) 对当前新鲜行检查 UID 和版本。扩缩容使用所选资源的 `scale` 子资源。预览成功后展示 `ScaleReview`，确认时传回同一对象，缩至零须另行同意。[Service 操作网关](../../../src/Forehold.Service/Kube/Operations.cs) 依据服务保存的选择和短期审核标识核对请求，持有真实计划，提交前重查配置指纹。[应用会话](../../../src/Forehold.Application/ClusterSession.cs) 在预览和确认时都要求会话已激活。提交后按 UID 刷新核对，不能据此推断滚动更新完成。

[工作负载流程](../../../src/Forehold.Client/Cluster/Workloads.cs)核对资源类型和目标命名空间。[服务端](../../../src/Forehold.Service/Kube/Workloads.cs)保存准备或预演结果，[Application](../../../src/Forehold.Application/ClusterWorkloads.cs) 把审核绑定到会话。过期或已丢弃的审核不能重用。

转发可从 Pod、Deployment 或 Service 解析候选。核对来源、端口、选中 Pod 的 UID 和关联证据后，把原 `ForwardTarget` 交给 `StartForwardAsync`。仅成功后显示监听地址。Web 由服务端监听回环地址，并通过转发注册表向浏览器提供访问入口。跨页面保留句柄，显式调用 `StopForwardAsync` 停止。不自动改指同名对象。

## 验证

[工作区夹具](../../../tests/Forehold.Desktop.Tests/Cluster)验证投影、权限和选择变化。[界面夹具](../../../tests/Forehold.Desktop.Tests/ClusterUI)覆盖本地化及订阅。[服务夹具](service-tests.md)验证 RPC 与授权。可选的受限集群测试按[隔离验证](build.md)执行。临时控制面没有 kubelet，不能据此验证真实日志或转发。
