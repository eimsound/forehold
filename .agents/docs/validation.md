# 调研验证、评审分歧与发布前测试

[项目决策原则](../PRINCIPLES.md) · [返回主报告](forehold-container-k8s-gui.md) · [架构](axiomatic-design.md) · [引擎](runtimes.md) · [Kubernetes](kubernetes.md) · [Fuju](fuju.md)

> 注：本文保留 2026-12-26 前期实验原始记录。后续调查已进一步验证官方 K8s C# SDK 的完整缺陷清单及**自研纯 C# Native AOT 集群客户端（含 SPDY/WebSocket 转发）**的可行性，现行技术栈、双端同权与操作直通边界统一以 [PRINCIPLES.md](../PRINCIPLES.md) 为准。

2026-12-26。验证在工作区外的临时目录完成，没有改动 Forehold 工程、Fuju 源码或用户配置。实际服务只对本机 Docker 做了只读握手。集群相关实验使用合成配置、本机自编的模拟凭据程序和回环 TLS 服务，不使用用户的 kubeconfig、云凭据或真实集群。文中“通过”只针对列出的断言。

## 1. 两轮讨论如何改变方案

通过 Tcode 的 Antigravity 入口指定 `gemini-4-carbon` 和 `reasoningEffort=high`，通过 Claude Code 指定 `claude-opus-5-5`。首轮各自审查，第二轮把彼此意见、上游代码和本机反例交叉发回。评审是决策输入，协议结论以代码和实验为准。

| 评审 | 首轮重点 | 第二轮与最终采用 |
|---|---|---|
| agy Carbon 首轮 | 强调托管关系、被动发现、项目与运行态分离、日志选区和桌面可恢复性。最初仍建议 v5 转发与启动时提取 Shell 环境 | 交叉评审 修正转发与 Shell 方案，补充异机同路径、用户与系统 Quadlet、端点别名反例。采用核心资源专用投影和 CRD 服务端表格。未采用按 UUID 自动合并身份或自写整套 kubeconfig |
| Claude Code Opus 5.5 首轮 | 指出 Inbox 无界、标准包里有源生成代码、RBAC 降级、端口转发协议问题。初选 C# 配置加载加按需 kubectl | 交叉评审 结合大小写与凭据实测，改为锁版 client-go 辅助进程。采用同一身份处理读取、写入与转发，不自动重定向到新 Pod |

两位均支持先交付 Docker、Libpod 和 Kubernetes，先限制写入范围，延后通用清单 Apply。**最终的本地进程边界、首版功能、内存与响应目标属于本方案建议，未经用户指定，仍要实测。**

### 首轮调研与评审意见的复核

首轮调研修订为[竞品与任务对照](competitive-research.md)。下表保留原判断和复核依据，供后续选型时查证。

| 争议 | 复核结论 |
|---|---|
| “Dockerman 没有 Kubernetes 支持” | 其[集群文档](https://dockerman.app/en/docs/kubernetes/overview)已说明如何独立选择集群、管理工作负载和处理局部权限错误。应将它列为直接对照对象 |
| “Fuju.Editor、Fuju.Charts 还没有” | 独立 Toolkit 中已有实现和已发布预览包。另有 [Fuju.WebView 独立仓](https://github.com/eimsound/Fuju.WebView/blob/e9ca38ee696bbc0e27b53c78f728ac4920bbe0b2/README.md)，本方案不依赖它 |
| “SDK 强制所有项目用相同构建设置” | Sdk.props 是带条件的默认值。原生库的可用架构、系统版本和打包方式是真实约束 |
| “Inbox 按帧处理，能自动背压” | 仅合并唤醒，内部无容量上限。资源变更、日志、指标分别在控件之前控制负载 |
| “Podman 固定 v5 就够” | 本次可查到 [v6.2.1 发行版](https://github.com/containers/podman/releases/tag/v6.2.1)，下载的 [公开 Swagger](https://docs.podman.io/en/latest/_static/swagger.yaml) 自报 6.0.0。需区分产品版本、API 版本和真实端点能力 |
| “标准包完全不能 AOT”或“看到了生成器就能用” | 两种说法均不够准确。标准包的 Pod JSON 通过，但同一程序的 YAML 初始化失败。AOT 包能读该 YAML，仍有配置语义风险 |
| “端口转发走 v5，加端口头” | 本次验证的 client-go 新路径为 WebSocket 上的 SPDY 隧道。其他项目可能另有旧 WebSocket 路径，不能混用 |
| “所有 RV 永远不可比较” | 新版对同类资源已有排序保证。设计仍以集合 RV 和流内顺序工作，无需跨资源比较 |
| “已完成 75%”“覆盖 90%”“百万行零堆分配” | 缺少分母、工作负载、基线和重复测量，全部移出承诺 |

## 2. 环境与输入

| 项目 | 版本或来源 |
|---|---|
| 主机 | Debian GNU/Linux 13，linux-x64，.NET SDK 11.0.100，ILCompiler 11.0.0，Go 1.27.5 |
| 本地源码快照 | `~/dev/Fuju/Fuju` 的 `f4c52445`，`~/dev/Fuju/Fuju.Toolkit` 的 `c35bf6b`。Toolkit 自己的 global.json 引用 SDK preview.29，下面实验用另行还原的发布包 |
| 测试引用 | [Fuju.Sdk 0.1.0-preview.31](https://www.nuget.org/packages/Fuju.Sdk/0.1.0-preview.31) 自动带同版 Fluent。另用 [Editor preview.1](https://www.nuget.org/packages/Fuju.Editor/0.1.0-preview.1)、[Charts preview.2](https://www.nuget.org/packages/Fuju.Charts/0.1.0-preview.2)，挂载实验另加同版 Fuju.Testing preview.31 |
| Kubernetes C# 包 | [KubernetesClient](https://www.nuget.org/packages/KubernetesClient/21.0.41) 和 [KubernetesClient.Aot](https://www.nuget.org/packages/KubernetesClient.Aot/21.0.41) 分别使用 21.0.41。两份 NuGet 元数据均指向 `d05b908e209ada65bdff74d69b9524794164e1c9` |
| Kubernetes Go 包 | [client-go v0.38.0](https://github.com/kubernetes/client-go/tree/v0.38.0)，apimachinery、api、streaming 同版。用 `go build -trimpath -ldflags="-s -w"` 编译 |
| 消息生成 | protoc 36.2、protoc-gen-go 与 Go protobuf v1.36.12、Google.Protobuf 3.37.1。每种语言各自固定符合[上游兼容约定](https://protobuf.dev/support/cross-version-runtime-guarantee/)的生成器与运行库 |

**依赖告警。** 初次还原 AOT 包选择 YamlDotNet 18.1.0，NuGet 报 NU1903。[GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h) 标记 18.1.2 已修复。本次两个对照工程均直接指定 18.1.2 后再发布，未复现该告警。这是依赖版本风险，不代表已经证实模拟输入可触发漏洞。现行集群客户端的依赖见[项目文件](../../src/Forehold.Clusters/Forehold.Clusters.csproj)。

## 3. 实测结果与复核方法

### A. Native AOT、Fuju 与引擎握手

`dotnet publish -c Release -r linux-x64`，开启 `TrimmerSingleWarn=false` 展开诊断，未屏蔽 IL 警告。真正运行发布目录中的原生文件。第一次对照仅换 Kubernetes 客户端包，之后的控件挂载与 IPC 另做实验。

| 输入与动作 | 观察结果 | 结论边界 |
|---|---|---|
| `SocketsHttpHandler.ConnectCallback` 接 `/var/run/docker.sock`，只读 `/_ping` 和 `/version` | ping 为 OK，Engine 29.9.3，Linux amd64，API 1.56，MinAPIVersion 1.40。另用 HEAD 看到 API-Version 1.56 | 仅验证原生发布物到真实本地 UDS 的 HTTP 路径。没有操作用户容器，也未验证完整客户端 |
| Editor 加载带两个 CRLF 的两行文本，识别 `app.yaml` 和 `x.json` | 归一为 LF、3 个文档行，分别为 Plain text 与 JSON | 编辑器已有基础。需要专用 YAML 着色和原文保存策略 |
| Fuju.Testing 挂载 960×720，表格高 320、行高 32，100,000 个整数键、单列，另挂只读 Editor 与含缺样的折线图 | 统计单元格工厂调用，初次空闲 13，`MoveCurrent(99999)` 后累计 26，找到 `Pod #99999`。原生发布无 IL 告警 | 验证虚拟化与末行定位。调用次数不等于驻留行数。没有验证 GPU 实帧、排序成本、长时间内存或多列压力 |

另核查 [Moby 29.9.3 的 Swagger](https://github.com/moby/moby/blob/docker-v29.9.3/api/swagger.yaml) 标为 1.56。Podman Swagger 存在 `/v{version}/libpod/containers/json`、`pods/json` 和 `quadlets/json` 等原生路径。未对真实 Podman 发请求。生成客户端时应固定输入版本与校验值，不能在 CI 每次构建时直接下载 latest。

### B. C# 两个包读取相同配置

第一阶段使用下方输入去掉 `TARGET` 条目，仅留 `target`。第二阶段加回 `TARGET`，仍显式请求小写 `target`。服务器是保留的无效域名，本实验不会向它发请求。

```yaml
apiVersion: v1
kind: Config
clusters:
- name: demo
  cluster:
    server: https://example.invalid:6443
contexts:
- name: TARGET
  context:
    cluster: demo
    user: fixture
    namespace: other
- name: target
  context:
    cluster: demo
    user: fixture
    namespace: restricted
current-context: target
users:
- name: fixture
  user:
    token: mock
```

将 UTF-8 内容放入 MemoryStream，调用 `KubernetesClientConfiguration.BuildConfigFromConfigFile(stream, "target", null, ExecCredentialPluginPolicy.DenyAll)`。独立捕获异常后，调用 `KubernetesJson.Deserialize<V1Pod>` 读取包含 `metadata.resourceVersion="89"` 的模拟 Pod。

| 发布后对照 | 第一阶段配置 | Pod JSON | 第二阶段 |
|---|---|---|---|
| 标准包 21.0.41 | 47 条 IL 警告，其中 IL2026 8 条、IL3050 14 条。运行时 KubernetesYaml 初始化出现 TypeInitializationException，内部 NoMetadataTokenAvailable | 读取 RV 89 | 第一阶段失败，未做双 context 实验 |
| AOT 包 21.0.41 | 0 条 IL 警告，地址、namespace 与模拟 token 均匹配 | 读取 RV 89 | 请求 `target` 返回 `TARGET` 和 `other`，与选择不符 |

[对应版本源码](https://github.com/kubernetes-client/csharp/blob/d05b908e209ada65bdff74d69b9524794164e1c9/src/KubernetesClient.Aot/KubernetesClientConfiguration.ConfigFile.cs) 使用 `OrdinalIgnoreCase` 选择 context、cluster、user。配置构造还可能直接执行外部凭据命令。不能把读取清单的动作实现为对所有 context 批量构造客户端。

### C. 插件参数与 client-go 对照

C# 实验将第一阶段的 `token` 换为 `client.authentication.k8s.io/v1` 的 exec，参数数组为 `["one two", "three"]`，配置 `interactiveMode: Never`。使用不存在的绝对路径，先 `LoadKubeConfig`，查看 `CreateRunnableExternalProcess` 生成的启动信息，**没有启动该命令**。

- 本机输出的 `KUBERNETES_EXEC_INFO` 中 kind 为 `ExecCredentials`，interactive 为 true。启动参数成为 `one two three`，无法保留两项边界。这里的 true 与当前进程环境有关，不断言所有平台都为 true。
- 对同一模型用 `DenyAll` 构造客户端得到 `ExecCredentialPluginDeniedException`。拒绝策略有效，不能解决大小写及参数语义。参见 [官方认证格式](https://kubernetes.io/docs/reference/access-authn-authz/authentication/#client-go-credential-plugins)。

Go 实验使用 `clientcmd.Load`、`NewNonInteractiveClientConfig` 和本机 `httptest.NewTLSServer`，由专用测试程序自身提供模拟凭据。只有命令参数仍为两项、kind 为 `ExecCredential`、interactive 为 false 时才返回虚拟 token。子程序只访问回环服务。

| 断言 | 结果 |
|---|---|
| 在两个大小写不同的 context 中选择 `target` | 得到 namespace `restricted` |
| 先 DenyAll，再允许已知的测试程序绝对路径 | 前者明确拒绝，后者通过参数与协议断言，模拟服务接受凭据 |
| 动态客户端对虚构 Widget 执行 List，再以集合 RV Watch | 集合 RV 为 89，单行 RV 为 88。只有请求使用 89 才返回事件。收到旧 UID 删除、同名新 UID 新增和流内 ERROR 410 |

最后一项验证了解码及正确选择游标的最小路径，未实现正式缓存重建、分页恢复和多集群压力测试。

### D. 端口转发回环实验

使用 client-go 原生 `NewSPDYOverWebsocketDialerForStreaming` 与 `NewOnAddressesForStreamingWithContext`。本地 TLS 模拟端按 [上游隧道测试](https://github.com/kubernetes/client-go/blob/v0.38.0/tools/portforward/tunneling_connection_test.go) 的方式升级 WebSocket，构造 SPDY 服务端并回显数据。监听限定 `127.0.0.1`，动态分配端口。

- 实际协商出 `SPDY/3.1+portforward.k8s.io`。并发 10 个 TCP 客户端，各发送不同的 4096 字节载荷，全部逐字节匹配。观察到 10 个数据流与 10 个错误通道，错误通道计数并不意味着 10 次失败。
- 取消后转发器返回，连接原端口失败，满足该次监听释放断言。
- 未覆盖真实 API Server 到 kubelet、代理升级、SPDY 回退、RBAC、半关闭、睡眠恢复和 Pod 更换。正式验收需要重复上述并发与断线场景。

### E. C# Native AOT 与 Go 的私有管道

以同一份 proto3 定义生成 Query 和 Reply。C# 主程序从绝对路径启动 Go 子进程，重定向 stdin / stdout，清空继承环境。C# 用 `WriteDelimitedTo`，Go 用 `protodelim`，以请求 ID 核对响应，Go 端实验帧上限 64 KiB。

```text
1 target -> restricted
2 TARGET -> other
3 资源 -> chinese
EOF exit code=0
```

主程序发布无 IL 告警，三个请求均匹配，关闭输入后子进程退出。仅验证双向编码、Unicode 和正常 EOF。现行集群客户端已移除这条跨进程通道。不把小程序体积当成完整应用包体积，也不把几个独立实验相加当成端到端产品。

## 4. 未执行的验收矩阵

以下数字是建议的起始门槛，需记录硬件、窗口尺寸、刷新率、冷暖状态和原始测量后校准。桌面端统计整个应用进程的资源消耗。

| 范围 | 最少组合与故障注入 | 判定 |
|---|---|---|
| 安装与进程 | Windows 11 x64，macOS 27 arm64，Linux x64 / arm64。签名、路径含空格和中文、宿主 CLI 缺失或版本错配、应用崩溃 | 正常打开容器页。缺失的 CLI 只影响依赖它的操作。退出后无遗留转发、插件进程或可访问的控制端点 |
| Web 与跨端控件 | browser-wasm，Chromium、Firefox、Safari。复用桌面日志选区、YAML 与差异样例，覆盖剪贴板拒绝、中文输入、后台恢复和断线 | 裁掉选区时有提示，拒绝写入时不报成功。恢复后核对状态，旧会话不可执行写入。服务端按时回收失效任务 |
| 容器接口 | 本机 rootful / rootless Docker、Desktop 的 npipe 与用户 socket、SSH 与 mTLS、Podman 5 / 6 的 rootless / rootful 与 machine | 以对应客户端的清单与状态为准。重启、事件丢失、socket 替换和重名创建后归属正确。未激活档案无网络或进程副作用 |
| Kiri | Docker 与 k3s 上下文均名为 `kiri`，另测未启用集群和空闲虚拟机 | 选择容器连接不会连带访问集群。与指定 Docker 上下文核对容器、日志、端口和 Compose 分组。未连接时不唤醒虚拟机 |
| Colima | 两个配置档各有同名容器，另测实例重建、containerd、Incus 和可选 k3s | 端口、日志和缓存归属正确。重建后旧计划失效，不支持的模式不回退到默认 Docker。集群连接单独验收 |
| Compose 与托管者 | 同名异机项目、缺少 env、同路径不同文件、错误 provider、Quadlet 用户总线不可用、Swarm、kind 节点 | 错误绑定或受控对象不产生底层写请求。预览过期重做，失败不自动再次执行 |
| K8s 正确性 | 1.36–1.38，至少一个真实受限帐号、三种 CRD、禁列 namespace、禁 watch、410、429、局部 503、凭据过期 | 只影响相关视图。稳定后按 UID 与 RV 对照独立完整 List，漏项、鬼影和串集群为零。旧 UID 计划不可提交 |
| 云认证与转发 | 带代理的客户端证书、至少一种真实云 exec 插件、无标准输入、路径变化，另测十路并发、半关闭、端口冲突、目标重建、网络中断 | 未授权插件执行次数为零。转发关闭后释放监听，不切到未确认的目标。凭据与敏感原文不进入诊断包 |
| 扩缩容 | 仅允许 get、禁止 update、HPA 管理、预检后变更、同名重建、请求已提交但响应丢失 | 预检拒绝不提交，冲突必须重新确认，未知结果先重读。控制器未就绪不能报完成 |
| 有界流与 UI | 5,000 个对象、每秒 200 个事件持续 10 分钟，中途 500/s 冲击 30 秒。累计注入十万行彩色及中文日志，跨屏选择与删头 | 数据稳定后完全收敛。建议可见变化 p95 ≤ 250 ms、输入到界面反馈 p95 ≤ 100 ms。记录应用进程峰值 RSS、GC、队列深度与日志缺失。容量达到上限后不得随输入总量线性增长 |
| 后续驱动 | 分别测试 [containerd](https://github.com/containerd/containerd/releases/tag/v2.4.4)、[nerdctl](https://github.com/containerd/nerdctl/releases/tag/v2.4.5)、CRI-O、[Apple container](https://github.com/apple/container/releases/tag/1.8.0)。选择独立与被托管对象 | 对照实际守护进程、CLI 及权限边界，测试前不标为正式支持 |

发布记录应以“桌面 OS / 架构 × 服务端版本 × 传输 × 身份 × 已通过的动作”为最小单位。未通过的单项降级或明确移出支持表，不能通过一次 ping 宣称整套产品兼容。
