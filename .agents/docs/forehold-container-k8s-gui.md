# Forehold 容器运行时与 Kubernetes 跨平台管理方案

2026-12-26 · 设计建议与验证记录（现行架构边界与取舍以 [项目决策原则](../PRINCIPLES.md) 为准）

**面向 Linux、macOS、Windows 和 Web，共用容器与 Kubernetes 两个工作区。** 用户在容器页找出哪个项目占用了端口，在集群页找出为什么副本没有就绪。两边共享连接、日志、任务、转发和窗口管理。桌面端与 Web 端（在服务端宿主执行，仅多一道单用户 Token 登录）提供完全一致的能力与操作行为，不在应用层设默认只读锁、逐项授权开关或受控对象拦截，仅对状态变更保留默认开启、可在设置中关闭的轻量二次确认。

覆盖目标包括 **Docker Engine / Moby、Kiri 的 Docker 兼容接口、Colima 的 Docker 模式、Podman 原生 Libpod 和 Kubernetes API**。UI 采用 C#、Fuju 和 Fuju.Fluent，项目所需通用与业务组件直接在仓内构建。自身运行时采用纯 C# 单一技术栈（桌面端 Native AOT，容器与 Kubernetes 核心协议均在进程内以纯 C# 实现，不内置跨语言辅助进程），远端主机和集群无需安装 Forehold 服务。用户本机配置与工具链定义的能力（SSH 配置与跳板、Compose 编排构建、外部认证插件与凭据助手）直接调用执行宿主的原生 CLI。

Web 端使用 Fuju.Web 发布为 `browser-wasm`，通过同源 `Forehold.Service` 在服务端宿主执行同等操作。桌面端可独立运行。

## 阅读路径

| 想解决的问题 | 对应文档 |
|---|---|
| P0 先打通哪些操作，P1、P2 还记录了哪些目标 | [开发路线图](roadmap.md) |
| 类似产品已经解决了哪些问题，哪些差异值得实测 | [竞品与任务对照（首轮调研修订版）](competitive-research.md) |
| 为什么拆成两条路径，两端如何共享应用逻辑，按什么顺序开工 | [架构、依赖矩阵与实施顺序](axiomatic-design.md) |
| Docker 兼容到哪一步，Podman、Compose、containerd、CRI-O、Apple 分别能做什么 | [运行时与远程连接](runtimes.md) |
| 怎样处理身份、RBAC、Watch 中断、CRD、扩缩容与端口转发 | [Kubernetes 客户端](kubernetes.md) |
| 主界面怎么用，Fuju 需要补哪些通用能力 | [交互与 Fuju 变更建议](fuju.md) |
| 有哪些实测、反例、来源和未通过的验证项，两轮讨论改变了什么 | [实验与评审记录](validation.md) |

## 1. 最值得做的三个使用场景

| 一线问题 | 操作路径 | 用户拿到的答案 |
|---|---|---|
| 本机 8080 为什么又被占了 | 在当前环境按端口筛选 → 展开项目或 Pod → 看发布地址、宿主机和所属服务 → 定位配置 | 区分本地发布、VM、远程映射和 Kubernetes 转发。若由 Compose 管理，回到绑定的项目操作。没有证据时不声称定位到了宿主机进程 |
| 刚部署的 API 只有 2/3 Ready | 选集群和命名空间 → Deployment → 未就绪的 ReplicaSet / Pod → 事件和上次退出日志 → 对照镜像与探针 | 区分拉取失败、调度、探针和应用崩溃。显示看不到的证据和具体权限，避免把拒绝访问当成正常 |
| 本地能跑，测试集群失败 | 从容器或 Compose 服务固定一组对比项 → 选择集群 workload → 对照镜像实际 ID、平台、环境变量、端口、挂载源路径与日志 | 标出可证实的差异和未读取/无权限/已截断项（绝不伪装为空或相等）。相同标签不能证明镜像相同，跨架构要区分多平台索引、子清单和配置摘要。只比较同类摘要，不自动改写清单 |

建议把前两条做成首版验收演示。第三条作为两个工作区放进同一款应用的主要理由，先支持手动选取对象和并排查看，再做字段级差异。连接名称、镜像标签、工作负载名称都不足以建立自动关联。

## 2. 产品范围与取舍

以下是**拟交付范围**，不能作为已通过的兼容性声明。真实环境验证情况见[实验记录](validation.md)。

| 对象 | 首版目标 | 后续扩展 |
|---|---|---|
| Docker Engine、Docker Desktop、OrbStack、Rancher Desktop 的 Moby 模式 | 验证实际 Docker 端点。容器、镜像、卷、网络清单及详情，日志、按需统计，拉公开镜像、创建普通容器和可控启停删除 | 私有仓库凭据、构建、文件传输、卷和网络写入、Swarm 服务级操作 |
| [Kiri](https://github.com/libracoder/kiri) | 从 Docker 上下文接入容器、日志、端口和 Compose 视图，可单独连接已启用的 k3s | 逐项验证写操作。虚拟机管理、Forge 构建和 Kiri Share 暂不纳入 |
| [Colima](https://colima.run/docs/profiles/) | 按配置档区分实例。Docker 模式接入引擎工作区，已启用的 k3s 通过 kubeconfig 接入集群工作区 | containerd / nerdctl 后续验证。Incus 和虚拟机生命周期暂不纳入 |
| Podman rootless / rootful 与 machine | 独立连接，原生容器与 Pod，受管单元归属提示，已暴露的 API 端点 | Quadlet 源文件和对应 systemd 管理器联动，机器生命周期 |
| Compose | 从运行态聚合项目、服务及多路日志。已显式绑定的本地 Docker 工程可预览后执行有限动作 | 远端工程、Podman 外部 provider、nerdctl Compose 分别验证 |
| Kubernetes | 多档案、并排活动上下文、受限命名空间、常用工作负载、Service 与 EndpointSlice、事件、动态 CRD 浏览、日志、端口转发、受控 Deployment 扩缩容 | 主动导入并 Apply、字段冲突处置、更多控制器、Helm 与跨集群只读聚合 |
| containerd / nerdctl、CRI-O / CRI、Apple container | 识别产品入口的差异，清楚告知未接入能力。通过 Kubernetes API 可管理采用这些 CRI 后端的集群工作负载 | containerd 及 CRI 节点只读诊断、独立 nerdctl 项目、Apple 官方 CLI 适配。分别交付和标注验证等级 |

不承诺接管 Docker Desktop 或其他产品的 VM、安装集群、替用户切换全局 context，也不强制所有基础连接都安装外部 CLI。Compose 编排构建、复杂 SSH 配置/跳板和云认证插件直接复用执行宿主已安装的原生 CLI，缺失时在原入口保留可见提示并说明缺失条件（`P05`、`P06`）。核心服务端协议采用纯 C# 进程内实现以支持干净的 Native AOT 分发，详见[架构取舍](axiomatic-design.md)。

## 3. 哪些结论改变了设计

1. **Fuju.Toolkit 已有编辑器和时序图。** 在 Linux x64 的 Native AOT 测试里同时挂载 `TableView`、`CodeEditor` 和 `LineChart`，十万行单列表首次构造 13 个单元格，跳到末行后累计 26 个。优先补的是滚动日志选区稳定性、YAML 语法、诊断标记和差异视图。没有测到真实帧率或百万行性能。
2. **官方 C# K8s SDK 存在结构性缺陷，集群协议改走纯 C# 自研。** 同时存在 `TARGET` 和 `target` 时，请求后者，KubernetesClient.Aot 21.0.41 选中前者；代理、多 CA、外部 Token、凭据插件参数、WebSocket 分片与 SPDY 转发亦存在缺陷。早期过渡期曾采用 `client-go` 辅助进程验证，后续实测已验证自研纯 C# Native AOT 客户端（含 SPDY/WebSocket 转发）可行且内存更优，现已采用[纯 C# 进程内实现](development/clusters.md)（`P04`）。[早期对照实验](validation.md)
3. **Kubernetes 和引擎具有不同的一致性保证。** 引擎事件只能提示重新核对状态。Kubernetes 使用集合版本和有序 Watch，历史过期后替换整个快照。若把两者都当作可以丢弃的界面通知，会出现已经删除的对象重新出现等问题。[Docker 事件保留](https://docs.docker.com/reference/cli/docker/system/events/) · [Kubernetes API 语义](https://kubernetes.io/docs/reference/using-api/api-concepts/)
4. **端口转发需完整实现 WebSocket 上的 SPDY 隧道语义。** 测试中 Kubernetes 控制面在 WebSocket 上协商出 `SPDY/3.1+portforward.k8s.io`，10 路回环连接互不串流。不能把 `v5.channel.k8s.io` 当作通用转发协议；纯 C# 客户端直接按该隧道协议实现转发，Web 端由服务端宿主提供浏览器可达的受控访问入口。[client-go 隧道参考](https://github.com/kubernetes/client-go/blob/v0.38.0/tools/portforward/tunneling_dialer.go)
5. **连接发现不应导致运行时或插件启动。** Podman 可以由 socket 激活，kubeconfig 可以引用可执行程序。首页只列候选，连接动作由用户触发。禁止启动时批量探活、自动运行登录 Shell 或读取标签指向的任意工程文件。[Podman 服务](https://docs.podman.io/en/latest/markdown/podman-system-service.1.html) · [kubeconfig 信任边界](https://kubernetes.io/docs/concepts/configuration/organize-cluster-access-kubeconfig/)

## 4. 竞品能证明什么

| 已有产品证据 | 对 Forehold 的启示 |
|---|---|
| Dockerman 支持 [Docker、Podman、SSH](https://dockerman.app/en/docs/getting-started)，也能[独立切换 Kubernetes 集群并按列表处理 403](https://dockerman.app/en/docs/kubernetes/overview) | 优先拿它做同类对照，验证多服务日志和受限权限下自定义资源浏览的差异。见[对照任务](competitive-research.md) |
| [Podman Desktop](https://podman-desktop.io/docs/kubernetes) 已提供上下文、Apply、端口转发等 Kubernetes 流程。 [OrbStack](https://docs.orbstack.dev/kubernetes/) 同时支持本地容器和集群 | 把两类对象放进同一窗口已经有先例。重点验证跨环境诊断能否省去重复定位 |
| [Rancher Desktop](https://docs.rancherdesktop.io/ui/preferences/container-engine/general/) 可以在 Moby 与 containerd 间切换。[Colima](https://colima.run/docs/runtimes/) 也有多种运行时 | 发现产品名称之后仍需识别实际端点。模式切换时需作废旧会话 |
| [Aptakube](https://aptakube.com/) 展示多集群表格与差异对比。[Headlamp](https://headlamp.dev/) 提供按 RBAC 适配的桌面体验 | 命名空间权限受限也能用、清楚显示每个来源的同步状态，均应列入基础体验 |

公开资料无法证实“市场空白”“覆盖 90%”“毫秒启动”或跨技术栈性能优劣。后续产品验证建议用同一故障、同一权限与同一组机器，对比定位时间、误选目标次数、额外工具切换次数、空闲驻留和日志滚动延迟。先测量再承诺。

## 5. 第一条可运行路径

先在 Linux x64 做两个可同时打开的只读页面。左侧选一个 Docker 或 rootless Podman 端点，右侧选只有一个 namespace 可用的 Kubernetes context。两边都能定位失败对象、看日志、关闭再打开。切换对象、断线、删除后同名重建时，验证旧日志与旧按钮不会迁移到新对象。通过后再加入首批写动作、转发和跨平台打包。

跨平台验证要覆盖 Fuju 通用控件、Native AOT 安装包和宿主 CLI 的生命周期。具体步骤见[实施顺序与测试门槛](axiomatic-design.md)。
