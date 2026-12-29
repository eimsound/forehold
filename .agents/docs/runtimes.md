# 容器运行时、项目归属与远程连接

[项目决策原则](../PRINCIPLES.md) · [返回主报告](forehold-container-k8s-gui.md) · [交互设计](fuju.md) · [验收计划](validation.md)

## 1. 兼容对象按管理接口划分

“兼容”要同时说明入口、对象、操作和已测组合。例如在使用 CRI-O 的集群上管理 Deployment，通过的是 Kubernetes API。要看该节点孤立的 sandbox，才需要 CRI socket 权限。两种权限互不蕴含。

| 环境 | 如何接入 | 可以承诺的语义和首版边界 |
|---|---|---|
| Docker Engine / Moby，包括 rootless | Docker Engine HTTP API。Unix socket、Windows 命名管道、受信 TLS 或 SSH | 主要单机管理路径。按 daemon 的 OS、API 范围、驱动与权限判定功能。Windows 桌面能连 Linux 引擎也能连 Windows 引擎，后者需单独验证挂载、网络与资源限制 |
| Docker Desktop | 导入实际 context 的端点。Linux 上 `desktop-linux` 可指向用户目录中的 socket，与系统 Engine 并存 | 两个连接分开呈现，不修改当前 context。VM 设置、扩展、磁盘回收等产品私有功能不推断 |
| [Kiri](https://github.com/libracoder/kiri) | 从 Docker 上下文 `kiri` 或用户指定的端点读取 Docker Engine API。已启用的单节点 k3s 通过 kubeconfig 独立接入 | Docker 和 Kubernetes 上下文都可能叫 `kiri`，按接口类型与实际目标分别建档。首版先验证清单、日志、端口、事件与 Compose 标签。写操作逐项验收，不自动唤醒空闲虚拟机 |
| [Colima](https://colima.run/docs/profiles/) | 按配置档区分独立实例。Docker 模式读取对应 Docker context，已启用的 k3s 单独选择 kubeconfig 上下文 | 显示配置档名、运行时与端点。实例重建或模式变化后作废旧会话和写入计划。containerd / nerdctl 留待后续，Incus 暂不接入，不回退到默认 Docker 引擎 |
| OrbStack、Rancher Desktop、Lima、WSL | 导入具体 profile 或已暴露的服务。Moby 走 Docker。containerd 模式走独立后端或对应 nerdctl 包装器。kubeconfig 单独导入 | 这些产品名只作为来源标签。没有 host 端点时提示如何选择现有桥接，首版不自动进入发行版、安装组件或启动 VM |
| Podman / Podman machine | 优先 Libpod。Docker 兼容接口用于只支持该接口的桥接场景。导入连接 URI，按需读取 machine 的 ConnectionInfo | 原生 Pod 与容器、镜像、卷、网络、日志和统计分别探测。区分 rootless 用户、rootful 和 machine。只有兼容入口时显示受限模式 |
| Docker Compose、Podman Compose、nerdctl Compose | 运行态通过标签聚合。编排与构建调用执行宿主原生 CLI（`P05`） | 桌面端与 Web 端（在服务端宿主执行）同等支持多文件、`.env`、profiles、校验、服务启停与部署（`P01`）；未绑定工程文件时仍可直接启停或排查已有运行态容器 |
| 独立 containerd / nerdctl | 后续走原生 gRPC 观察与受控 nerdctl 适配 | 先做命名空间、镜像、容器、任务、统计。一般性写入不直发 Task API。独立项目可在具备同机 nerdctl 环境后单独验证 |
| CRI-O、containerd CRI、其他 CRI v1 服务 | 后续通过显式配置的节点 socket 调用 CRI RuntimeService / ImageService | 只读节点诊断，含 PodSandbox、Container、状态、镜像与统计。禁用下层停止、强删、垃圾清理 |
| Apple `container` | 后续在 macOS 上接官方 CLI 结构化输出。单独验证 Docker 桥接 | 按 CLI 版本验证枚举、详情、日志与生命周期。第三方桥能提供多少就显示多少，不承诺等价 |
| runc、crun、Kata、gVisor 等执行后端 | 在管理它们的引擎或 RuntimeClass 等对象上显示所选后端 | 不为每种 OCI 执行器单独暴露一套引擎管理页。Incus / LXD 的系统容器与 VM 另有项目和权限模型，待独立需求明确再立项 |

资料依据包括 [Docker Desktop Linux socket](https://docs.docker.com/desktop/troubleshoot-and-support/faqs/linuxfaqs/)、[OrbStack Docker](https://docs.orbstack.dev/docker/)、[Colima 模式](https://colima.run/docs/runtimes/)、[Rancher Desktop 引擎选择](https://docs.rancherdesktop.io/ui/preferences/container-engine/general/)、[OCI runtime 规范](https://github.com/opencontainers/runtime-spec)、[Incus 接口](https://linuxcontainers.org/incus/docs/main/rest-api/) 和 [LXD 接口](https://documentation.ubuntu.com/lxd/latest/rest-api/)。

## 2. 从候选地址到可执行动作

### 发现

启动时读取应用保存的档案引用和已授权的本机配置，列出常见位置是否存在。全新安装不扫描网络、不遍历用户主目录、不读私钥内容。设置里显式导入 Docker contexts、Podman connections 或 kubeconfig，界面标注来源和最后核对时间。导入命令本身也属于启动外部进程，应由用户点击触发。

- Docker 优先读取明确选择的端点。可通过 `docker context ls` / `docker context inspect` 导入元数据，保留 TLS、代理和证书引用。没有 CLI 也支持直接填写 URI。解释 `DOCKER_CONTEXT`、`DOCKER_HOST` 和应用选择之间的冲突，不继承一个与界面目标不同的全局默认值。[Docker contexts](https://docs.docker.com/engine/manage-resources/contexts/)
- Linux 候选包括 `/var/run/docker.sock`、`$XDG_RUNTIME_DIR/docker.sock`、`~/.docker/desktop/docker.sock`、`$XDG_RUNTIME_DIR/podman/podman.sock` 和 `/run/podman/podman.sock`。Windows 可导入 `npipe:////./pipe/docker_engine`。macOS 优先使用 profile 及其真实 socket，避免把软链当作另一台主机。[Docker 连接格式](https://docs.docker.com/reference/cli/docker/) · [Rootless Docker](https://docs.docker.com/engine/security/rootless/tips/)
- Podman 导入 [system connection list](https://docs.podman.io/en/latest/markdown/podman-system-connection-list.1.html) 结构化结果，保留远端 UID、URI 与身份文件引用。用户选择对应机器后才查询 [machine inspect](https://docs.podman.io/en/latest/markdown/podman-machine-inspect.1.html)。机器未运行就显示未运行。

### 握手与去重

| 步骤 | 实际动作 | 失败时 |
|---|---|---|
| 1 用户连接 | 固定档案和会话代次，验证目标、传输和信任 | 未授权时显示待信任，保留候选 |
| 2 判断服务 | Docker 家族先 `HEAD /_ping`，必要时改用 GET，再读 `/version`。发现 `Libpod-API-Version` 等线索后尝试受支持版本的 `/libpod/info` | 头被代理剥离时允许手选类型再验证。401/403 不能推断为缺特性，非预期 HTTP 服务不得自动提交写请求 |
| 3 协商能力 | Docker 按主次数字取双方支持集合的最高共同版本，遵守服务端最低值。Libpod 用受测版本、真实只读响应和上游差异表共同确定 | 无交集只给连接诊断。兼容代理字段缺失时标未知。禁止用删除或启动探测能力 |
| 4 核对身份 | 联合实际 socket 文件身份、服务端 ID、TLS / SSH 主机身份、rootless 用户、命名空间、认证档案 | 单一 UUID 或路径相同仅提示疑似别名。身份与作用域均一致且用户确认后才复用，永不从别名继承写授权 |
| 5 激活订阅 | 先接事件，再列清单并对变更 ID 二次查询。统计和日志按需开 | 断开标陈旧。端点发生替换、模式变化或证书变更时作废旧计划与所有旧流 |

[Docker 版本协商](https://docs.docker.com/reference/api/engine/) 适用于 Docker API。Podman [明确说明](https://docs.podman.io/en/latest/markdown/podman-system-service.1.html) 服务不会因请求中的版本不受支持就拒绝请求，一个 200 不能证明支持某版本所有行为。参考 [Podman Ping](https://github.com/containers/podman/blob/v6.2.1/pkg/api/handlers/compat/ping.go)。应用应保留能力判断的来源、最后确认时间与最后失败原因。

### 传输

| 路径 | 实现与限制 |
|---|---|
| 本地 UDS / 命名管道 | `SocketsHttpHandler.ConnectCallback` 注入 `NetworkStream` 或 `NamedPipeClientStream`。本地禁代理和跨地址重定向。长日志、事件和普通 CRUD 分开限制并发，避免长连接挤占所有请求 |
| TLS | 校验服务端名称与 CA，按档案加载客户端证书。密钥留在受信文件或系统凭据设施。拒绝把明文远程 2375 当默认选项，不自动忽略失效证书 |
| Docker SSH | 直接复用执行宿主 OpenSSH（`P05`），完整支持用户的 `~/.ssh/config`、别名、`ProxyJump`、主机证书与身份代理。远端存在 Docker CLI 时用 `docker system dial-stdio` 传 HTTP，stdout 承载协议，stderr 原样保留诊断报错（`P03`） |
| Unix 主机的 socket 转发 | 已知远端路径且两端支持时，使用 [OpenSSH 本地 socket 到远端 socket 转发](https://man.openbsd.org/ssh)。本地端点放在本次进程专属的 0700 目录中，退出清理。适用于 Podman 等没有 Docker CLI 的主机。远端服务未激活、UID 不同、转发不被允许需分别解释 |
| Windows 与 WSL | 优先已暴露的安全管道、TLS 或适用的 SSH stdio。不要假设 Windows OpenSSH 具备 Unix socket 转发或 ControlMaster。跨发行版访问须显式选择对应桥接，不能为兼容而暴露无认证 TCP |

用户主动发起 SSH 连接时正常启用其本机 SSH 配置与跳板（`P05`）；仅在被动浏览或批量导入候选阶段避免自动执行可能触发 `Match exec` 的外部进程（`P02`）。远端命令使用明确参数，不把外部不可信文本拼入远端 Shell。应用不要求 sudo，不改 socket 权限，不代用户加入 docker 组。[Docker 访问保护](https://docs.docker.com/engine/security/protect-access/) · [OpenSSH 配置](https://man.openbsd.org/ssh_config)

## 3. 运行态操作与归属展示

按目标实际能力开放生命周期与排障动作；因缺少宿主工具或状态不符暂不可用时，在原位保留入口并说明原因（`P06`）。展示 Compose、Podman Pod、systemd 单元、Swarm 或 Kubernetes 的归属导航，但**不因自定义标签或上层控制器归属拦截用户的直接容器操作**（`P02`，保护仅在默认开启、可于设置中关闭的状态变更轻量二次确认）。

| 观察到的对象 | 操作与导航 | 说明 |
|---|---|---|
| 普通容器与带自定义标签容器 | 按引擎精确 ID 直接支持启停、重启、删除（含 `created` 态清理）、终端与文件操作 | 相同名称重建后按完整 ID 区分实例；强删提示关联数据影响 |
| Podman Pod 及成员容器 | Pod 页支持组级生命周期操作，同时保留成员容器排障与操作 | 区分基础设施容器与普通成员；Quadlet 提供源文件查看与关联说明 |
| Compose 服务副本 | 支持从项目/服务级操作，也允许在容器列表按精确 ID 直接重启或排查单个副本 | 未绑定工程文件时不影响对现有运行态副本的直接操作 |
| Swarm task、Kubernetes 节点/容器 | 提供跳往所属服务或集群工作区的导航入口，不隐藏底层真实详情 | 变更二次确认中呈现目标实例信息，不做猜测式子串硬拦截 |
| containerd / CRI 节点诊断 | 节点只读诊断适配器独立于集群会话 | 按所接入的只读诊断接口边界展示状态、日志与指标，缺少写入能力时明确标明原因 |

Podman 的 [Quadlet 生成规则](https://docs.podman.io/en/latest/markdown/podman-systemd.unit.5.html) 区分系统和用户作用域。较新的 Libpod 已有 [Quadlet 列表与文件等端点](https://github.com/containers/podman/blob/v6.2.1/pkg/api/server/register_quadlets.go)，可用时先取清单。能看文件和能操作正确的 systemd 管理器是两项不同能力。Swarm 的 [service 与 task](https://docs.docker.com/engine/swarm/how-swarm-mode-works/services/) 同样有明确的上下层关系。

### 独立容器的首个写入流程

选择已验证的目标和镜像平台 → 显示远端仓库、标签及可用摘要 → 显式拉取并核对结果 → 预览完整参数 → 创建后保存返回的完整 ID → 启动 → 复查状态和端口。镜像流即使 HTTP 成功也要检查流内错误。启动失败保留已创建对象和失败原因，允许按该 ID 清理，避免重试时留下多个实例。

表单覆盖 Docker 与原生 Podman 的完整常用创建参数：名称、命令参数数组、环境变量、TCP/UDP 端口与指定绑定地址、命名卷与宿主机目录绑定挂载、多网络、健康检查、重启策略和资源上限（`P02`）。拉取私有镜像支持自定义端口仓库并复用宿主凭据助手或用户登录凭据（`P05`）。Inspect 详情原样呈现完整环境变量与挂载源路径（`P03`）。

## 4. Compose 的运行态与工程编排

**运行态。** 从实际端点的容器、网络和卷读取 [Compose 标签](https://github.com/docker/compose/blob/main/pkg/api/labels.go)，以引擎作用域和项目名分组，再按服务、序号、one-off 区分副本。容器全部移除后可能只剩卷或无标签，不能由此推断用户删除了工程。

**工程绑定与宿主 CLI 委托（`P01`、`P05`）。** 用户在桌面端本机或 Web 服务端宿主绑定工程目录，支持多文件顺序、非空 `.env` 环境文件、profiles、构建上下文及不同 Compose 提供方（`docker/podman/nerdctl compose`）。标签中的 `project.working_dir` 与 `project.config_files` 可能来自另一台机器，仅作提示，不自动在后台静默解析或执行。

1. 纯离线编辑 YAML、语法着色和静态差异对比直接在内存中完成，不依赖外部 CLI（`P05` `Unless`），且不对服务名或注释内容做猜测式脱敏过滤（`P03`）。
2. 配置校验（`compose config`）、构建、拉取、`up -d`、`down` 等编排操作直接委托执行宿主已安装的原生 Compose CLI（使用参数数组并固定目标端点/context），桌面端与 Web 端提供对等的校验与部署能力（`P01`）。
3. 宿主未安装对应 Compose CLI 时，在原操作位置保留禁用入口并说明缺失工具（`P06`）。CLI 执行中断后重新读取引擎状态，不把中断误判为已回滚。

将来支持远程工程时，须区分运行 CLI 的主机、保存源文件的主机、执行挂载的 daemon。远程 bind mount 在 [daemon 所在主机](https://docs.docker.com/engine/storage/bind-mounts/) 解析。`podman compose` [实际委派外部 provider](https://docs.podman.io/en/latest/markdown/podman-compose.1.html)，故需分别验证其选择规则、版本和预览。所有 Compose 配置都按[需信任的输入](https://docs.docker.com/compose/trust-model/)处理。

## 5. 事件、日志和统计

- **事件。** 先接流并缓冲受影响 ID，再列全量。清单完成后只把缓冲事件当成失效线索，按 ID 重查或再次列清单，避免旧事件回放覆盖新状态。[Docker 只保留最近 256 条事件](https://docs.docker.com/reference/cli/docker/system/events/)。断线、溢出、休眠恢复都强制对账，健康时低频校验。Podman 的事件源和保留由其实现决定。
- **日志。** Docker 先 Inspect `Config.Tty`。非 TTY 按 [Engine 流协议](https://github.com/moby/moby/blob/docker-v29.9.3/api/swagger.yaml) 解码 8 字节帧头和大端长度，处理半包、粘包和超长帧。TTY 按原始合并流处理。跨帧 UTF-8、CRLF、无换行尾段独立测试。Podman 两种接口分别按实测解码。日志驱动不支持读取时显示原因，不能显示“无日志”。
- **统计。** 只订阅可见或固定的少量实例，避免每行一个常驻请求。CPU 采样说明分母，首次缺少差分、计数器回退、容器重启都记为缺样。内存明确是否扣除 cache。不把引擎 CPU 百分比与 Kubernetes millicores 混成同一数值。

## 6. 下一批驱动的具体入口

- **containerd。** 通过 [Namespaces](https://github.com/containerd/containerd/blob/main/docs/namespaces.md) 列作用域，按 namespace + ID 关联 [Container](https://github.com/containerd/containerd/blob/main/api/services/containers/v1/containers.proto) 与 [Task](https://github.com/containerd/containerd/blob/main/api/services/tasks/v1/tasks.proto)。有元数据没任务不代表发生故障。命名空间不构成安全隔离。只转发 gRPC 不能保证访问宿主机 FIFO、CNI 或历史日志，需另证日志源。对独立项目复用 [nerdctl](https://github.com/containerd/nerdctl/blob/main/docs/command-reference.md) 的显式 address 与 namespace，避免解析私有目录。
- **CRI。** 根据 [CRI v1 proto](https://github.com/kubernetes/cri-api/blob/v0.38.0/pkg/apis/runtime/v1/api.proto) 生成客户端，分别询问版本、状态、sandbox、容器和镜像。可用时订阅事件，未实现则轮询。日志路径不能当成本机文件。集群内正常排障优先 Pod 日志。访问节点接口必须另有真实授权，[kubelet 与 CRI-O](https://cri-o.io/) 的控制路径保持不变。
- **Apple。** 以 [正式版本命令参考](https://github.com/apple/container/blob/1.8.0/docs/command-reference.md) 为依据，首先验证 `container list --all --format json`、inspect、镜像与日志。对版本保存脱敏的结构化夹具，未知字段保留，缺关键 ID 禁用写入。命令输出在 [1.0 出现过结构调整](https://github.com/apple/container/discussions/1667)，不解析人类可读表格，不直接依赖内部 XPC。

每条新驱动先给出“能列哪些对象、依赖谁、证据何时过期、不可用时怎样解释”，再独立增加写操作。跨驱动复用连接宿主、日志显示和任务列表即可。
