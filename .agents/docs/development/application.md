# Application 会话与执行契约

> 注：本文记录当前 `Forehold.Application` 的代码结构。按照 [项目决策原则](../../PRINCIPLES.md)，其中涉及「连接默认只读与独立解锁写槽」「服务端 `follow`/`log-text`/`exec` 逐项策略门禁」「剥离网络/卷标签与挂载源路径」均属于待一步到位清理的旧实现，重构与新增功能须遵循 `P01`～`P06`。

[共享界面与执行宿主](architecture.md)说明一个操作如何接入两端。这里的 [DesktopSlot](../../../src/Forehold.Application/DesktopSlot.cs) 属于 `Forehold.Application`，原生 Desktop 和 Service 都用它管理真实连接。浏览器使用自己的 RPC 适配器。

## 租约、授权与取消

同一所有者可在多个槽之间共享 [TaskRegistry](hosting.md)。每个独立选择占一个槽。构造时没有 I/O。进入 `Open` 后立即激活新租约，后续失败或取消也不会恢复旧选择。`Current` 可以指向正在打开的连接，读取要用打开成功后返回的会话。发布前检查 `Lease.ThrowIfExpired()`、当前选择和请求版本，把检查与更新放在同一串行上下文。

| 事件 | 处理方式 |
| --- | --- |
| 用户取消一次读取 | 取消该调用的等待。共享容器列表和集群查询各有自己的底层生命周期 |
| 取消已登记任务 | 用属于当前所有者和代次的 `TaskSnapshot.Id` 调用 `TaskRegistry.Cancel`。`Connection.Run` 合并调用方和任务令牌，设置 60 秒协作超时 |
| 拒绝预览或关闭对话框 | 丢弃本次计划并释放专用写会话。仅关闭 Web 写入对话框时保留读会话和工作区通道 |
| 改变目标、身份或授权 | 使原租约失效并重新审核。断开时传入原租约调用 `DisconnectAsync`，避免迟到的关闭请求断开新连接。关闭宿主时异步释放槽。断开和释放各最多等待清理 6 秒，可能抛出异常 |
| 请求取消与提交并发 | 已派发的副作用可能仍然发生。保留已收到的写入结果，无法确认时按原目标重新核对。Web 请求超时后服务端队列仍等待实际处理完成 |

授权决定能否执行，取消决定哪些工作应当停止。每次执行都要检查当前授权和租约。取消不能回滚已提交的写入，也不能替代撤销权限。任务记录只包含必要的目标描述，不得保存凭据、计划、原始日志或 YAML。

长连接还要区分正常结束和权限撤销。[终端契约](../../../src/Forehold.UI/TerminalProvider.cs)把审核的撤销信号与会话寿命分开。执行端为指定写租约签发 [ExecAuthorization](../../../src/Forehold.Runtime/ContainerIOExec.cs)，权限丢失时即使连接仍在也要使授权失效。[服务端流网关](../../../src/Forehold.Service/Engine/EngineStreams.cs)分别检查日志跟随和交互终端权限。持续读取日志需要 `follow`、`logs` 和 `log-text`，不能据此执行 `exec`。[终端任务](../../../src/Forehold.Application/ContainerIO.cs)的取消登记持续到流关闭，正常 EOF 不表示撤权。

## 引擎读取和写入

下面的调用假设宿主已选定并批准本地 Docker 档案。真实目标和授权须由执行端掌握。

```csharp
var tasks = new TaskRegistry();
await using var readerSlot = new DesktopSlot(tasks);
var reader = await readerSlot.SocketAsync(profile, EngineKind.Docker);
var rows = await reader.ListAsync();
foreach (var row in rows.Where(r => r.HasHostPort(8080)))
{
    var overview = await reader.OverviewAsync(row.Source);
    reader.Lease.ThrowIfExpired();
}
```

- `SocketAsync` 根据明确选定的 Docker 或 Podman 套接字打开读会话。注入 HTTP 处理器仅用于可信夹具。对于经过审核的目标，按[档案](profiles.md)构造 [EngineReview](../../../src/Forehold.Application/EngineReview.cs)，明确批准后将原档案和一次性审核对象交给 `OpenEngineAsync`。远端传输和对端证据见[传输适配器](transports.md)。
- [SharedContainerList](../../../src/Forehold.Application/EngineInventoryReads.cs) 让同一读租约上的并发 `ListAsync` 等待同一项读取。每个等待者独立取消，最后一个退出或租约失效才由共享层取消底层读取。镜像、网络、卷和 Pod 分别查询。Pod 清单适用于 Podman。应用层移除网络和卷的标签及卷挂载点。失败不能当作空清单。
- 写操作先核对实际引擎身份和操作指纹。原生端使用独立槽调用 `WritableEngineAsync`，原读租约结束时连带停止写会话。Service 在独立槽用已核准的 Linux 套接字指纹和引擎身份调用 `WritableSocketAsync`。普通读取租约上的驱动名不能充当这些证据。
- [EngineWrites](../../../src/Forehold.Application/EngineWrites.cs) 用 `EngineOperation` 表达容器动作、拉取、创建和删除镜像。独立容器用 `StandaloneSelection` 保存读侧证据，交给 `PreviewWriteAsync` 在写侧重新选择。不要把读侧的 `Instance` 直接传给另一代次的 `PreviewContainerAsync`。预览展示动作、目标、内容和有效期，确认前复核独立容器。只向原写会话提交原计划一次，按[运行时写入结果](runtime-writes.md)核对。

### 项目与节点

[EngineSession](../../../src/Forehold.Application/EngineSession.cs) 的 `ComposeAsync` 需要匹配本地 Docker 套接字的 [Binding](projects.md) 和明确信任决定。绑定使用原始 Docker ID。单独批准生命周期操作后，在独立的可写套接字会话中启用 Compose。`PreviewComposeAsync` 返回 `Ready` 后展示目标，确认时用该会话的票据调用 `ConfirmComposeAsync`，检查状态、退出码和核对结果。文件保存和测试遵循[文档授权](desktop-manifests.md)。

[本机会话](../../../src/Forehold.Application/LocalSessions.cs)中，`CliAsync` 可为 Apple CLI 或指定 containerd 套接字建立会话。`NerdctlAsync` 另需可执行文件和命名空间。`NodeAsync` 要求独立的 `NodeAuthorization.ReadDiagnostics` 和匹配的节点或 containerd 套接字。集群授权不能沿用。节点读取区分可用、拒绝和未知，部分清单可用时保留部分结果。详见[节点诊断](nodes.md)。

## 集群激活与操作

[ClusterSession](../../../src/Forehold.Application/ClusterSession.cs) 使用[进程内集群客户端](clusters.md)。用 `CandidatesAsync` 枚举选定配置中的上下文，导入时保存所选上下文引用。连接时用 `OpenClusterAsync` 传入档案和已核对的配置指纹，`ApproveAsync` 重新读取配置并激活所选上下文。

```csharp
await using var clusterSlot = new DesktopSlot(tasks);
var cluster = await clusterSlot.OpenClusterAsync(profile, approvedFingerprintHex);
if (await cluster.ApproveAsync() != State.Ok) return;
// 从本次激活后的 Deployment 列表中明确选定 row
var target = new Reference { Kind = "Deployment", Namespace = row.Namespace, Name = row.Name, Uid = row.Uid };
var preview = await cluster.PreviewScaleAsync(target, replicas);
```

示例中的 `row` 必须从激活后新读的 apps/v1 Deployment 清单选择。预览成功后展示目标、版本、原值、请求值、服务端值和期限。保护 `Plan.Token`，确认时才调用 `ConfirmScaleAsync`，缩至零另行确认。`Submitted` 只表示服务端已接受，任务记录为 `Unconfirmed`。遇到冲突或不确定结果先按 UID 核对。

用 `ResolveAsync` 获取候选，审核选中的 Pod 和端口后才调用 `StartForwardAsync`。成功时展示执行端返回的监听地址和端口。保留句柄以便 `StopForwardAsync` 或取消相应任务。清单、订阅、日志、YAML 和工作负载的入口见[集群工作区](desktop-cluster.md)及[集群协议](clusters.md)。

## 诊断证据与验证

- 引擎的 `OverviewAsync` 用档案限定 Docker 挂载和发布端口。绑定源为空表示隐藏，不能推断两个目标指向同一宿主文件。仅可信清单描述符提供镜像摘要，配置 ID 和标签不能代替摘要。统计和日志使用带启动时间的执行身份，读取前后校验。历史尾日志可能包含旧实例的行，因此返回条目只标识容器。
- `PodsAsync` 按档案和 Pod UID 限定卷名，按档案和节点限定声明的宿主端口。声明不能证明可达性。集合为 null 时证据不完整，空集合表示已核实为空。日志核对 UID、容器、重启次数及可用的 `RuntimeId` 或 `LastRuntimeId`，缺少历史实例 ID 时按容器名和前一次重启计数定位。按 `P03`，日志与配置详情原样呈现完整原始数据，不做猜测式脱敏（此前展示前强制脱敏与丢弃挂载源路径的做法须清理）。
- [诊断](diagnostics.md)与应用层测试分别位于 `tests/Forehold.Diagnostics.Tests` 和 `tests/Forehold.Application.Tests`。受限集群夹具、构建和检查范围见[开发验证](build.md)。
