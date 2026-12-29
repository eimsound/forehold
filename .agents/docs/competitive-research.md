# Forehold 竞品与任务对照

2026-12-26 · 首轮调研修订版（历史调研记录；现行架构与产品边界以 [项目决策原则](../PRINCIPLES.md) 为准） · [主报告](forehold-container-k8s-gui.md) · [实验与纠错记录](validation.md)

**最值得对照的是 Dockerman。** 它已经把 Docker、Podman 和 Kubernetes 放进同一个桌面应用，也把容器主机和集群选择分开。Forehold 应先验证两项价值。用户能否从混在一起的日志中找出最先失败的服务？只有命名空间权限的用户能否在看不到 CRD 定义时读懂自定义资源？

下列事实来自项目文档，未在同一台机器上运行这些产品。文档没有说明的能力记为未知。原稿中的星数、主观排名、市场空白判断和未测的性能数字已移除。

## 1. 直接对照

| 用户任务 | 已有实现与证据 | Forehold 值得验证的设计 |
|---|---|---|
| 同时查看远端容器和集群 | Dockerman 支持[本地、TCP 和 SSH 容器端点](https://dockerman.app/en/docs/getting-started)。[集群文档](https://dockerman.app/en/docs/kubernetes/overview)说明切换集群独立于 Docker 主机，403 可以只影响一张列表 | 在两扇窗口中同时保留测试与生产目标。切换一个窗口的环境，另一个窗口的日志、待确认操作和转发必须仍指向原对象 |
| 从项目定位故障服务 | [Dockerman Compose](https://dockerman.app/en/docs/docker/compose) 按标签发现项目。其文档明确写明该页暂不合并项目日志，也不适用于 Podman 目标 | 让用户在同一时间线上按服务筛选并固定证据。将“能读运行态”和“已绑定可信工程，可重部署”分开呈现 |
| 浏览自定义资源 | [Dockerman 自定义资源](https://dockerman.app/en/docs/kubernetes/custom-resources) 可浏览实例和编辑 YAML，文档注明尚不渲染 Kubernetes 打印列 | 用 discovery 找出可访问的资源种类，向实例列表请求服务端 Table。优先验证只有实例权限、无法读取集群 CRD 定义的场景 |
| 从本地开发过渡到集群 | [Podman Desktop](https://podman-desktop.io/docs/kubernetes) 介绍容器迁移、上下文、清单应用和转发。[OrbStack](https://docs.orbstack.dev/docker/) 同时有容器管理和[本地 Kubernetes](https://docs.orbstack.dev/kubernetes/) | 并排比较本地容器与集群负载的实际镜像、端口、挂载和失败信息。默认只读，不根据同名服务自动建关联 |
| 管理不同运行模式 | [Rancher Desktop](https://docs.rancherdesktop.io/ui/preferences/container-engine/general/) 区分 Moby 与 containerd。[Colima](https://colima.run/docs/runtimes/) 提供 Docker context 和 nerdctl 等不同入口 | 当同一 profile 更换运行时后，重新协商能力并废弃旧操作。显示是哪一台机器、哪种引擎和哪个用户 |

## 2. 用户可能已经在用的替代工具

对照时按任务选工具，允许用户沿用熟悉的快捷键和现有组合。记录额外配置、前置条件与手工步骤，避免把安装偏好误算成诊断效率。

| 参照 | 上游资料可确认的能力 | 对照时观察什么 |
|---|---|---|
| [XPipe](https://github.com/xpipe-io/xpipe) | 复用本机命令行工具连接远端，明确列出 Docker Compose、Podman、Kubernetes 集群、Pod 与容器 | 多跳连接中，用户能否区分本机、远端、容器和集群。凭据程序缺失时能否看出问题发生在哪一层 |
| [Pods](https://github.com/marhkb/pods) | 面向 GNOME 的 Podman / Docker 界面，有远程连接、日志搜索和批量生命周期操作 | 选择 Pod 与成员混合的集合时，能否弄清动作影响的对象 |
| [Aptakube](https://aptakube.com/) 与 [Headlamp](https://headlamp.dev/) | 前者展示多集群资源和跨环境差异，后者根据集群权限调整操作 | 同名资源来自不同集群时，用户是否会认错写入目标。部分权限不足时能否继续排查 |
| [Seabird](https://github.com/getseabird/seabird) | 面向 GNOME 的 Kubernetes 客户端，结合日志、指标、编辑器和 API 参考 | 从失败的字段回到对应解释和原对象需要几步。可用现有 Fuju 控件先验证导航 |
| [lazydocker](https://github.com/jesseduffield/lazydocker) 与 [K9s](https://k9scli.io/topics/commands/) | 分别提供 Docker / Compose 与 Kubernetes 的键盘操作，后者能直接按上下文和命名空间定位资源 | 熟练用户只用键盘完成同一任务的时间、焦点丢失次数和手工复制对象名次数 |

## 3. 三个可复现的对照任务

以下是待执行的验证设计。先在隔离的测试环境准备答案，再让使用者独立排障。产品没有对应功能时记录该步需要的其他工具，不把无法完成的任务计为耗时零。

### A. 两个服务都在报错，哪个先坏了

用同一个 Compose 工程运行 API、队列和后台消费者。让消费者先因配置缺失退出，随后 API 出现积压超时。保留容器重启前后的输出，并让另一台主机存在同名项目。要求指出首个故障服务、实例和支持判断的两行日志。

比较 Dockerman、lazydocker 与 Forehold。记录首次正确定位用时、切换页面次数、能否复制带来源的证据。时间戳受时钟偏差影响，答案须能对应到具体实例和故障记录。工程未绑定时，运行态页面不应授权重新部署。

### B. 能读实例，不能列出 CRD

准备带业务状态打印列的命名空间级自定义资源。给测试用户 API 发现与该命名空间实例的 list / get 权限，禁用 watch、列举 namespace 和读取 CRD 定义。要求找出未就绪实例并说明列表何时更新。

比较 Dockerman、Headlamp 与 Forehold。分别记录能否输入命名空间、能否显示业务列、能否分清无权限与空结果。追加一次服务端拒绝 Table 的场景，检查界面是否解释了回退行为。实现依据见 [Kubernetes 的响应格式与权限处理](kubernetes.md)。

### C. 同名服务分布在本机、远端与集群

在开发机和远端各建一个同名服务，分别发布各自主机的 8080。再从测试集群转发到本机另一个端口。要求指出哪个端点占用本机 8080，并仅终止本次集群转发。随后同名 Pod 换成新 UID，检查旧页与新实例是否分离。

比较 Dockerman、XPipe 配合 K9s 与 Forehold。先记录是否误选主机、停止了其他会话或把旧日志归给新实例，再比较耗时。任何误操作都单独报告。

**记录方式。** 固定产品版本、系统、配置、权限和故障数据，轮换工具使用顺序。按任务记录成功次数、错误目标次数、完成时间中位数、额外应用切换次数和缺失的证据。冷启动与长时间日志滚动另测，统计桌面程序及其子进程的总成本。

## 4. 首轮技术建议的修订（历史快照，后续已被 `PRINCIPLES.md` 更新）

> 注：本节保留 2026-12-26 首轮调研当时的结论。关于「受管对象不拦截直接操作（`P02`）」「自有组件直接在仓内构建」「自研纯 C# 集群客户端替代 Go 辅助进程（`P04`）」等现行决定，统一以 [项目决策原则](../PRINCIPLES.md) 与更新后的 [架构文档](axiomatic-design.md) 为准。

- 原稿提出的两个工作区、能力探测、共享日志与转发管理继续保留。运行时写入要先确定生命周期归属。Libpod 版本、Quadlet、containerd 命名空间和 CRI 节点诊断分别按[引擎方案](runtimes.md)执行。
- Fuju.Editor 和 Fuju.Charts 已有实现。Inbox 合并唤醒但没有队列容量上限。日志控件、YAML 诊断、差异视图等通用需求归 [Fuju 侧](fuju.md)。终端由 Fuju 另行处理，不影响本项目排期。
- Native AOT 按实际发布路径验证。首轮曾建议随应用分发 client-go 辅助进程，统一处理集群身份、Watch 与转发。取消启动时执行登录 Shell 的建议。客户端大小写、凭据参数及转发协议的依据见[对照实验](validation.md)。
- 用户的 YAML 原文和服务端返回对象分别保存与展示。保留原格式是编辑要求，具体库要通过回写测试才能选用。其余未实测的库优劣判断不作为选型条件。后续技术取舍集中维护在[架构文档](axiomatic-design.md)。
