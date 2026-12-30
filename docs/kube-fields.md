# Kubernetes 清单字段 / Kubernetes list fields

从[集群工作区](desktop-kubernetes.md)选择一种资源和范围。点击列名排序，输入名称、状态、原因代码或关联名称筛选。打开一行查看同一快照中的摘要和条件。点击「按 UID 重新读取」可重新获取该实例。清单过期或刷新失败时，请先核对观测时间。

输入 `app=checkout` 可以按单个标签精确匹配，区分大小写。支持健康检查的资源还可以勾选「仅看异常」。两种筛选都在本地进行，实时更新时会自动应用。宽窗口可点详情右上角的展开按钮，查看完整面板。点「显示列表」恢复分栏，保留当前选项卡。

自定义资源的清单会显示 API 服务器随首行返回的前 12 个附加列。详情中可查看该行返回的全部列。实时更新有时不携带这些字段，缺失时请刷新清单。事件可按消息内容筛选。Secret 清单只返回元数据时，点击「显示 Secret」会按 UID 请求详情，需要对该对象的 `get` 权限。

**— 表示缺少可用信息**。明确报告的零才显示为 0。权限不足、未返回字段、旧版组件或超出显示限制都可能使信息不可用。清单不会为补齐字段而查询其他资源。名称引用只表示对象记录的关系，无法证明目标仍存在。

| 资源 | 如何阅读 |
| --- | --- |
| Pod | 就绪分母只含普通容器。重启总数包括初始化容器，任一容器缺少重启次数时总数未知。即使 Pod 阶段为 Running，容器也可能处于 CrashLoopBackOff。请在「详情」核对各容器的当前原因和上次退出记录。 |
| Deployment、ReplicaSet、StatefulSet、DaemonSet | 比较就绪、期望和可用数。DaemonSet 按节点统计。StatefulSet 显示关联服务、Pod 管理策略、当前与更新修订版以及卷声明模板名。模板名不能确定实际 PVC。对照代次与已观测代次判断控制器是否已处理更新。 |
| Job、CronJob | Job 显示成功、失败、活跃数和完成目标。耗时需要起止时间。详情还包括并行度、重试上限和暂停设置。CronJob 显示计划、时区、并发策略、历史保留上限、最近调度与成功时间，可跳转到活跃任务。 |
| HPA | 查看伸缩目标、副本范围、当前值与期望值。CPU 百分比仅来自 HPA 自身的资源指标。 |
| Node、Namespace、Event | 节点显示就绪、压力、可分配资源和版本。命名空间显示阶段。事件显示类型、关联对象、原因代码、次数和最近时间。 |
| Service、EndpointSlice | 查看服务类型、集群 IP、端口数和首个端口映射。详情列出返回的端口映射和负载均衡地址。在“网络”中读取 EndpointSlice 并打开切片，查看就绪数和目标引用。缺少任一端点就绪标志时该切片的就绪数未知。 |
| Ingress、NetworkPolicy | 入口显示首条路由的域名与服务、入口类和 TLS 配置数。详情按路由显示域名、路径匹配方式、后端服务和端口。策略显示方向、选择条件数和规则数。规则数量无法判断实际连通性。 |
| PVC、PV、StorageClass | 比较申请量与容量，核对卷、声明、存储类、访问模式、回收策略、绑定方式与扩容设置。 |

### 从部署排查到事件

1. 选择 Deployment，在“下属”中依次读取 ReplicaSet 和 Pod。打开有异常的 Pod，核对 Pod IP、节点、容器原因、上次退出码和重启数。
2. 在“事件”中读取该 UID 的有限事件历史。打开一条事件，核对类型、原因、次数和最近发生时间。可从“引用”返回关联对象。
3. “引用”也可打开 HPA 的伸缩目标、Ingress 后端、存储类或 PV 引用的 PVC。仅有名称时会打开筛选后的清单，请自行核对对象。有 UID 时，名称、命名空间和 UID 都匹配才会打开详情。快照过期时先刷新并重新选择。

异常数按当前资源快照中的对象计数，每行最多一次。包括当前容器错误、就绪不足、节点压力、任务失败、存储或伸缩异常和警告事件。已恢复的容器上一次退出、已完成任务的历史重试、仅暂停调度都不会单独增加异常数。零异常不能证明整个集群健康。

查看对象详情时，配置、事件消息、环境变量和原始 JSON 可能包含凭据。Secret 数据默认折叠，可一键展开。

## English

Choose a resource and scope. Sort by a column or filter locally by name, status, reason code or related name. Selecting a row shows the same snapshot. **Reload by UID** fetches the object and checks its UID. Check the observation time after a failed refresh.

Enter `app=checkout` to match a single label exactly, including case. Select **Issues only** for resources with health checks. Both filters run locally and apply to live updates. In a wide window, **Expand details** opens the panel across the full workspace. **Show list** restores the split view and keeps the current tab.

Custom resource lists show the first 12 additional columns supplied with the API server’s first row. Details show every column received for that row. Live updates can omit those fields. Refresh the list to retrieve them again. Event filters also search the message. If a Secret list contains only metadata, **Reveal Secret** requests the details with a UID check and requires `get` access to that object.

**A dash means unavailable.** Zero requires explicit evidence. Older components and display limits can leave fields blank. Forehold does not fetch related objects to fill gaps. A reference alone cannot confirm that its target still exists.

- For Pods, compare ready and regular container counts. Restarts include init containers. The total is unknown if any container lacks a restart count. A container can be in CrashLoopBackOff even when the Pod phase is Running. Check each container’s current reason and previous exit under **Facts**.
- Compare ready, desired and available replicas. DaemonSet counts refer to nodes. Check generation against observed generation. StatefulSet shows revisions and claim template names. A template name alone cannot identify a PVC.
- Job duration requires both timestamps. Check parallelism, backoff limit and suspension. CronJob shows scheduling, concurrency, history limits and active Job references. HPA CPU percentages come from its own resource metrics.
- Inspect node readiness, pressure and allocatable resources, namespace phase and warning events. Event counts include recurring observations when reported.
- Open Facts for the reported port mappings, load balancer addresses and Ingress routes, including path types and backend Services. From a Service, load EndpointSlices under Network and open a slice for target references and readiness. Readiness stays unknown if any endpoint lacks a readiness flag. NetworkPolicy rule counts cannot establish connectivity.
- Compare requested storage with capacity. Check the claim, volume, storage class, access modes, reclaim policy, binding and expansion settings.

### Trace a failing Pod

1. Select a Deployment. Under **Children**, load ReplicaSets, then Pods. Open an affected Pod and check its IP, node, container reason, last exit code and restart count.
2. Under **Events**, load the limited history for this UID. Open an Event for its type, reason, count and last observation time. Use **Links** to return to the involved object.
3. Links also include HPA targets, Ingress backends, storage classes and claims referenced by a PV. Name-only links open a filtered list for review. When a UID is available, only a matching namespace, name and UID open the detail. Refresh and reselect if the snapshot has expired.

The issue count covers the current snapshot and counts each affected row once. It includes current container errors, readiness shortfalls, node pressure, job failures, storage and scaling problems and warning events. Prior exits alone, retries on completed jobs and suspension alone do not count.

Object details can expose credentials in configuration, event messages, environment values and raw JSON. Secret data starts collapsed and can be revealed with one click.
