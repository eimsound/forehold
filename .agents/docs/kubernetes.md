# Kubernetes 客户端设计

[项目决策原则](../PRINCIPLES.md) · [返回主报告](forehold-container-k8s-gui.md) · [架构设计](axiomatic-design.md) · [可复核实验](validation.md)

建议覆盖 [Kubernetes 维护的 1.36、1.37、1.38 分支](https://kubernetes.io/releases/)，现已采用[自研纯 C# 进程内集群客户端](development/clusters.md)（`P04`），外部 `exec` 凭据插件调用执行宿主原生程序（`P05`）。功能按服务端 discovery、实际 RBAC 响应和实测启用。

## 1. 配置、连接与外部认证插件

### 被动枚举零副作用，主动连接完整兼容（`P02`、`P05`）

1. 用户明确选择 kubeconfig 或导入已知来源。多文件按平台路径分隔符处理 `KUBECONFIG`，保留顺序、逐项来源与原始目录。相同 map key 由首个定义决定，同名用户不能跨文件拼字段。文件名、context、cluster、user、namespace 分别显示，精确匹配大小写。[合并规则与信任警告](https://kubernetes.io/docs/concepts/configuration/organize-cluster-access-kubeconfig/)
2. **被动枚举候选阶段**仅解析 YAML 结构（限制文件大小与文档数），绝不加载外部证书/tokenFile、不发起网络探活，也不执行任何 `exec` 凭据插件（`P02`）。
3. **用户主动发起连接后**，正常支持 kubeconfig 中的多 CA、客户端证书、外部 `tokenFile`、HTTP/HTTPS/SOCKS 代理及 `exec` 认证插件，不设额外逐项解锁开关。默认拒绝悄然回退到未选中的全局 `current-context`、localhost 或其他身份，严禁写回修改用户的 `current-context`。
4. 每个集群会话在 C# 进程内独立管理身份、凭据刷新与 HTTP/WebSocket 连接池，使 REST、Discovery、Watch、日志、Exec 和端口转发严格遵守一致的 TLS 与代理策略。连接目标或身份变更时使旧租约失效。

### 凭据插件调用（`P05`、`P03`）

- 仅在用户主动连接对应上下文后，按 kubeconfig 中的绝对路径或宿主 `PATH` 执行 `exec` 凭据插件，使用参数数组传递完整参数（不经 Shell 拼接，修复官方 C# SDK 丢失含空格参数边界的缺陷）。[ExecCredential 约定](https://kubernetes.io/docs/reference/access-authn-authz/authentication/#client-go-credential-plugins)
- 保留云认证工具所需的常规宿主环境变量（如 `HOME`、`PATH`、云配置目录与代理设置）。支持静态 token、客户端证书、tokenFile 及过期时间 / `401` 触发的并发合并刷新；持续 `401` 停止死循环并明确报错，`403` 转为具体权限不足提示。
- 插件执行失败时原样展示可诊断的错误信息与退出状态（`P03`），不静默吞掉原因；插件缺失时在界面原位提示所缺可执行程序（`P06`）。应用自身不持久化插件吐出的短期凭据。

## 2. 资源树、权限与表格

**按需展开。** 初次进入先用选中的 namespace 请求一类最需要的资源。`/api`、`/apis` 用于发现 group、版本、资源复数名、作用域、支持的 verbs 和子资源。优先聚合发现，按需回落到单组版本。失败的 APIService 单独标注，保留其他可访问组。OpenAPI v3 在编辑或解释字段时延迟加载。不要为了显示自定义资源，强制要求用户能列出集群的 CustomResourceDefinition 对象。[Discovery API](https://kubernetes.io/docs/concepts/overview/kubernetes-api/)

| 用途 | 读取与存储 | 降级 |
|---|---|---|
| Deployment、ReplicaSet、Pod、StatefulSet、DaemonSet、Job、CronJob | 按需生成强类型轻量投影。保留 UID、RV、时间、owner 引用、标签、环境变量、挂载与调度健康信息 | 缺少字段显示未知。完整原始 YAML/JSON 在详情或编辑时直接按需 GET（`P02`、`P03`），不设单独解锁开关 |
| Service、EndpointSlice、Ingress、PVC、事件 | 按需查关联，完整保留事件 `message` 正文、期望选择条件和已观察到的后端或挂载 | 无权查后端时显示无权限，不得伪装为“零端点”。事件是有限历史，不能作为审计记录 |
| 未注册专用视图的 CRD 与聚合资源 | 列表优先请求 `Accept: application/json;as=Table;g=meta.k8s.io;v=v1`（`includeObject=Metadata`）渲染服务端业务打印列；详情与编辑使用动态 JSON 保留完整未知字段 | 不支持 Table 时回退普通 JSON 列表。缺 UID / RV 的行标明原因 |
| ConfigMap 与 Secret | ConfigMap 原文与普通资源一样直接展示；`Secret` 列表仅取元数据，打开详情时键值默认折叠遮盖并支持原位一键展开原文（`P03`） | 拒绝访问时明确提示 RBAC 权限不足（`P06`） |

服务端 Table 能采用 CRD 自定义打印列。打印列有时是格式化结果，无法取代核心资源的数值排序、selector、owner 与健康投影。对受信 CRD 也要限制列数、单元格长度，防止敏感值通过打印列泄露。Table、元数据和 JSON 的协商语义见 [API Concepts](https://kubernetes.io/docs/reference/using-api/api-concepts/)。`list/watch secrets` 本身就可能授予读取内容的能力，元数据投影只减少应用接触的数据量，不能收窄 RBAC。[RBAC 建议](https://kubernetes.io/docs/concepts/security/rbac-good-practices/)

**受限账户是常规场景。** namespace 控件允许手输和收藏。无权列 Namespaces 时保持 context 中的 namespace，可手输另一个已知值。无权跨 namespace 列资源时回到当前范围。仅有 get 权限时提供按准确名称打开。list 允许、watch 禁止时切换到手动刷新或低频轮询并显示上次同步时间。禁止把权限拒绝画成“暂无资源”。

**动作检查。** discovery 能说明资源支持 update，不能说明当前用户有权 update。展开动作菜单或确认时才按准确 scope、verb、resource、subresource、name 请求 [SelfSubjectAccessReview](https://kubernetes.io/docs/reference/access-authn-authz/authorization/#checking-api-access)，短时缓存提示。SelfSubjectRulesReview 只作提示。检查不可用时显示未确认，以目标请求的授权结果为准。不得每行每按钮都发一次检查，不申请额外管理员权限。

## 3. 列表与 Watch 的一致性

一个查询由会话代次、GroupVersionResource、作用域、规范化的 label / field selector 和输出表示确定。资源路径用 discovery 返回的 GVR，GVK 描述内容。不同用户、模拟身份或过滤条件不能共享同步游标。同一查询的多视图读者共享当前会话内的一条订阅。

1. **建基线。** 分页 List 到新缓冲，沿用服务端 `continue` 与同一查询参数。使用该集合的 `metadata.resourceVersion`。绝不取单行最大 RV。分页中出现 410，丢弃整个未提交批次重列，不能拼不同时间点的页。
2. **跟踪。** 从集合 RV 发起 Watch，允许 bookmark，停止把 bookmark 当周期性心跳。串行处理 ADDED、MODIFIED、DELETED 和 BOOKMARK。先应用变更再推进检查点。BOOKMARK 只更新游标。可选 `sendInitialEvents=true` 必须配合 `resourceVersionMatch=NotOlderThan`，确认服务端支持和初始同步完成标志后再作为优化。
3. **区分实例。** 维护资源路径到当前 UID 的索引。旧 UID 删除只删同实例。新 UID 即使名称相同也使旧详情、修改草稿、转发目标与选中状态失效。只有完整快照或可信顺序才能更新索引，迟到的旧流按同步代次丢弃。
4. **正常重连。** 网络 EOF、正常超时从最后已应用的 RV 续接，使用有上限的指数退避和抖动。401 交给已授权凭据刷新，403 停止对应流，429 尊重 Retry-After，404 重新检查资源发现或具体对象是否存在。其他组失败不能清空整个工作区。
5. **失去连续性。** HTTP 410 或流内 `ERROR / Status.code=410` 都使该游标失效。显式标陈旧并重新建基线，完整替换旧索引并删除消失的对象。若输入队列溢出、解码丢帧或无法确定最后完整状态，同样重列。
6. **限流。** 状态流逐事件处理，向 UI 每 50–100 ms 合并一次已处理的变更。短时间多次更新可以合并最后的展示值，但删除旧 UID 和新增同名新 UID 两者都必须体现。隐藏页面释放不再使用的订阅，日志和转发使用独立租约。

[上游 API 语义](https://kubernetes.io/docs/reference/using-api/api-concepts/#resource-versions) 对 v1.35 起同一 API group 和资源类型的 RV 可排序性已有明确约定。客户端依旧按原字符串传递，不做固定宽度整数转换，不跨类型、集群或来源比较。这里的正确性只依赖流内顺序、快照边界和 UID。

## 4. 从故障定位到一次受控写入

**故障定位。** 先显示 `generation` 与 `observedGeneration`、控制器 conditions、期望 / updated / ready / available。用 [ownerReferences 中的 UID](https://kubernetes.io/docs/concepts/overview/working-with-objects/owners-dependents/) 关联 Deployment → ReplicaSet → Pod，显示退出码、前一容器状态、重启次数和事件。Service 是另一类关系，通过 selector、[EndpointSlice](https://kubernetes.io/docs/concepts/services-networking/endpoint-slices/) 和后端引用解释实际流量去向。无 selector 或外部端点不可硬连到同名 Pod。日志按 namespace、Pod UID、容器名与本次 / 上次实例区分，提供 tail、since、follow 和 previous。重启后分段显示。

**写入流程（以扩缩容与资源变更为例，`P02`）。**

1. 选中明确的集群、namespace 和目标对象，无需单独解锁写入模式。读取最新对象或 `/scale` 子资源，记录 UID 与 `resourceVersion`。
2. **不因 HPA、GitOps 标签或控制器归属拦截操作**（`P02`）：彻底移除子串猜测与归属阻断，保护仅放在运行态变更的轻量二次确认（默认开启，可在设置中关闭）以及提交时的 UID / `resourceVersion` 核对。
3. 用户可根据需要主动执行可选的 `dryRun=All` 预检，也可直接点击提交并在轻量确认后发送请求。409 版本冲突、UID 不符或目标已删除时保留草稿、展示差异并提示重新确认。超时先 GET 核对，不盲目自动重发。
4. 显示“已提交，等待控制器观察”，跟踪新一代和实际副本。接受写入、控制器观察到、业务可用是不同状态。

**后续写入分开实现。** 在线修改少量字段优先专用子资源或有条件的窄补丁。删除使用 `DeleteOptions.preconditions`，同时呈现传播方式、finalizers 与可能的重建。驱逐与直接删除含义不同，不承诺“删除 Pod 就能重启”。只有用户提供或明确接管的声明式清单进入 [Server-Side Apply](https://kubernetes.io/docs/reference/using-api/server-side-apply/) 流程。稳定的 fieldManager、最小字段集合、`force=false`，用相同内容执行服务端 dry-run 和正式 Apply。冲突逐字段说明，不能将整个 GET 对象清理几个字段后直接 Apply。预检不锁定服务端，正式执行仍须处理竞态、准入变化与多文档部分成功。

## 5. 端口转发、指标与连接中断

- **目标（`P01`）。** 支持单端口与多端口 TCP 转发。桌面端默认绑定本机 `127.0.0.1`（可选 `::1` 或指定端口）；Web 端由 `Forehold.Service` 在服务端建立转发并提供浏览器可达的受控代理入口，避免只绑服务端回环导致浏览器无法访问。显示实际访问入口与目标 Pod UID。Service 或 Deployment 入口解析到具体 Pod 和数值端口。
- **协议（`P04`）。** 在纯 C# 客户端中实现 WebSocket 承载的 `SPDY/3.1+portforward.k8s.io` 隧道协议（对照 [client-go tunneling dialer](https://github.com/kubernetes/client-go/blob/v0.38.0/tools/portforward/tunneling_dialer.go) 规范），包含流控、错误流与连接回收。依据实际请求检查 `pods/portforward` 权限。
- **存活。** 仅收到 ready 且拿到监听端口后显示已启动。出现 Pod 替换、身份失效、网络丢失、应用退出时释放监听并显示中断原因。目标 URL 按 Pod 名寻址，连接前后重验 UID，不能承诺原子绑定。服务选出新 Pod 时提示并重新确认，避免后台静默换目标。回环端口仍可能被同机其他进程访问，默认不恢复上次会话。
- **指标。** 先发现 [metrics.k8s.io](https://kubernetes.io/docs/tasks/debug/debug-cluster/resource-metrics-pipeline/)。显示样本时间、窗口和统一后的 CPU / 内存单位，历史从本次采集开始。缺 API、403、滞后、采样断档各自显示，不能以零填补。Prometheus 历史查询需要另外的来源、授权和查询预算，延后处理。
