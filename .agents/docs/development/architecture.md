# 共享界面与执行宿主

> 架构边界与新增功能取舍统一以 [项目决策原则](../../PRINCIPLES.md) 为准。

桌面端和浏览器编译同一套界面。除 Web 入口的单用户登录 Token 认证外，Web 端（在服务端宿主执行）与原生桌面端提供完全一致的能力与交互行为（`P01`）。原生桌面在本机调用应用层逻辑，浏览器经同源 RPC 交由 `Forehold.Service` 在服务端宿主执行同等逻辑。

## 从界面到执行端

| 位置 | 职责和边界 |
| --- | --- |
| [Forehold.UI](../../../src/Forehold.UI/Forehold.UI.projitems) | 共享源码和资源。原生端和 Web 各自编译同一份 `Shell` 分部类、页面和对话框，生成本地化绑定。界面负责输入、选择、能力提示、预览和结果展示 |
| [Forehold.Client](../../../src/Forehold.Client/Forehold.Client.csproj) | 独立类库，只直接引用 Application。当前集中处理 Kubernetes 浏览、缓存、选择和操作流程。通过接口使用宿主提供的 I/O，保持代码与 Fuju、宿主条件符号和传输实现无关 |
| [Forehold.Application](../../../src/Forehold.Application/DesktopSlot.cs) | 定义共享读写契约，组合连接、任务和各领域适配器。执行端在这里建立真实会话，绑定租约、复核目标并调用引擎、项目适配器或[进程内集群客户端](clusters.md) |
| [Forehold.Desktop](../../../src/Forehold.Desktop/Forehold.Desktop.csproj) | 原生入口和本机适配器。处理本机选择、身份核对、文件、进程和操作批准，直接调用 Application，可独立于 Service 运行 |
| [Forehold.Web](../../../src/Forehold.Web/Forehold.Web.csproj) | 浏览器入口和 RPC 适配器。复用应用层类型，维护页面内的租约、选择和任务。实际套接字、CLI、kubeconfig 和集群客户端都留在执行端 |
| [Forehold.Service](../../../src/Forehold.Service/Program.cs) | 在服务所在机器上校验单用户登录票据与会话代次，持有实际连接、套接字、宿主 CLI 与会话状态，调用 Application 执行与 Desktop 完全对等的操作（`P01`）。服务不编译界面 |
| [Forehold.Compose](../../../src/Forehold.Compose/Forehold.Compose.csproj) | 原生 Desktop 和 Service 共用的 [Compose 文档库](desktop-manifests.md)，负责文件基线、安全保存和配置检查。只引用 Forehold.Connections 和 Forehold.Projects，不依赖 Fuju。Web、Application 和 Client 均不引用它。两个执行宿主提供对等的编辑、校验与部署能力 |

[Forehold.UI.projitems](../../../src/Forehold.UI/Forehold.UI.projitems) 由 Desktop 和 Web 各导入一次。新增共享页面、翻译和连接图标放在 `Forehold.UI` 的源码目录、`Strings` 和 `Assets/Connections`。不要再给某个宿主单独链接一份。共享代码沿用 `Forehold.Desktop` 和 `Forehold.Desktop.Cluster` 命名空间，定位实现时看项目和编译输入。引擎清单和写入契约直接复用 Application，无需绕经 Client。

### 浏览器的一次调用

[WebChannel](../../../src/Forehold.Web/Engine/WebChannel.cs) 按 Shell 的任务登记表维持工作区标识，读会话与临时写会话共用通道。[WebApi](../../../src/Forehold.Web/WebApi.cs) 向同源的 `/workspace/` 路径发起请求。例如容器清单使用 `/workspace/engine/containers`。浏览器的 [DesktopSlot](../../../src/Forehold.Web/Engine/DesktopSlot.cs) 管理本地代次和远端会话引用，无法凭本地租约获得引擎访问权。

[WebEndpoints](../../../src/Forehold.Service/WebAuth/WebEndpoints.cs) 检查同源与单用户登录票据。[Workspaces](../../../src/Forehold.Service/WebAuth/Workspaces.cs) 按票据族和工作区标识隔离会话状态，在同一工作区内串行调度普通请求。[网关注册表](../../../src/Forehold.Service/WebAuth/Registration.cs) 将 `engine`、`compose`、`kube` 和 `node` 分给各自的网关。注意：现有网关中按静态策略文件裁剪动作与路径的逻辑违反 `P01`/`P02`，演进中应移除服务端策略沙箱，使已认证 Web 会话直接对齐桌面端行为。

## 沿着一次容器停止操作读现有代码

> 注：以下 5 步描述当前主分支存量代码路径；其中「排除已有项目/标签归属（`RevalidateStandaloneAsync`）」「独立解锁写会话」「服务端静态动作 scope 检查」均属待按 `P01`/`P02` 简化的旧门禁，新增与重构代码不得沿用。

1. **取得清单。** [Inventory.Read](../../../src/Forehold.UI/Inventory.cs) 依赖 [IEngineInventoryReads](../../../src/Forehold.Application/EngineInventoryReads.cs)。原生端使用 [EngineSession](../../../src/Forehold.Application/EngineSession.cs)。[Web 读适配器](../../../src/Forehold.Web/Engine/EngineReads.cs) 通过 [Service 读网关](../../../src/Forehold.Service/Engine/EngineReads.cs) 取回 [ContainerItem](../../../src/Forehold.Application/ContainerItem.cs)，用浏览器当前租约重建行身份。服务保留自己的选择证据。列表按完整 ID 定位，短 ID 只供显示。
2. **判断是否显示入口。** [EngineActions](../../../src/Forehold.UI/EngineUI/EngineActions.cs) 对运行中的独立容器检查 [EngineWriteHost.Allows](../../../src/Forehold.UI/EngineUI/EngineWrite.cs)，排除已有管理者、项目或服务归属的行。这里的能力查询不触发 I/O。没有观察到管理标记仍需执行端核对。Web 的 [EngineGateway](../../../src/Forehold.Service/Engine/EngineGateway.cs) 根据目标和授权返回动作集合。清单需要 `read` 和 `inventory`，停止还要有 `stop` 和可验证的套接字。
3. **核对并预览。** 共享对话框为这次审核创建一个 `IEngineWrite`，核对身份、指纹、动作和目标。[LocalEngineWrite](../../../src/Forehold.Desktop/EngineUI/LocalEngineWrite.cs) 复核套接字或远端对端证据及容器执行实例，通过独立槽的 `WritableEngineAsync` 打开写会话。[ServerEngineWrite](../../../src/Forehold.Web/Engine/ServerEngineWrite.cs) 发送审核和预览请求。[服务端写网关](../../../src/Forehold.Service/Engine/EngineWrites.cs) 从当前会话保存的清单行恢复目标，经 `WritableSocketAsync` 打开独立写会话。原读会话始终只读。
4. **共用执行规则。** 两个执行端都构造 [EngineOperation.Container](../../../src/Forehold.Application/EngineWrites.cs)，用 `PreviewWriteAsync` 进入 `RevalidateStandaloneAsync`。写会话按完整 ID 重读并比较归属、名称、状态和可用的执行实例证据，用自己的代次生成计划。真实 `RuntimePlan` 留在执行端。Web 只收到预览数据和确认凭据。
5. **确认并核对结果。** 界面核对选中行、写租约、目标和有效期。明确确认后，执行端再次核对授权、身份和对象，消费一次性计划并调用 `ConfirmAsync`。服务在审核、预览、确认时都检查动作权限。丢弃审核时释放写会话，保留原读会话用于复核。结果为 `Unknown` 或 `Partial` 时先重读，禁止自动重试。

## 新增一个两端共用的操作

- **先定义输入和结果。** 明确目标完整身份（ID / UID）、会话代次、失败分类和需要重读的证据。共享执行规则放在 Application 和相应驱动；涉及集群视图状态的流程放在 Client。原样保留完整原始配置、路径与日志数据，仅对协议明确定义的专用凭据字段做默认折叠遮盖（`P03`）。
- **只写一套交互并保留受阻原因（`P06`）。** 在 `Forehold.UI` 中复用选择、校验、确认和结果显示。当操作因缺少宿主外部 CLI、远端权限或目标当前状态而暂不可用时，**在原位置保留可见禁用入口并说明具体缺失条件，不要隐藏入口**（仅概念上不适用于该资源类型的操作除外）。浏览器沙箱无法直接触达本机文件选择器或回环监听时，通过宿主绑定接口在 `Forehold.Service` 侧提供对等执行或代理转发（`P01`）。
- **双端同权直通，不设碎授权与策略沙箱（`P01`、`P02`）。** 连接建立（Web 通过单用户 Token 登录）后直接开放全部支持的读写、流式观察与终端操作；不要再设计连接默认只读锁、逐项能力解锁开关、控制器/标签归属拦截或 Web 服务端静态动作白名单。运行态变更统一接入轻量二次确认（设置中提供开关，默认开启），被动浏览候选配置保持零外部副作用。
- **单独设计取消与代次隔离。** 取消等待、断开租约和超时核对各有作用域。切换目标后忽略迟到的界面结果，保留原代次下已经派发的操作结果；提交结果不明时先按原身份重读核对，禁止盲目自动重试。详见[应用会话](application.md)。
- **补齐夹具与构建检查。** 在 [Application 测试](../../../tests/Forehold.Application.Tests)、[Desktop 测试](../../../tests/Forehold.Desktop.Tests) 与 [Service 测试](../../../tests/Forehold.Service.Tests) 同步覆盖正常用户端到端闭环、前置条件缺失提示、目标身份（ID/UID）变化拦截与取消行为，最后按[构建与架构检查](build.md)核对依赖和共享资源输入。
