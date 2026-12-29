# D3 本机节点只读诊断

Linux 上使用 .NET 11 SDK，在仓库根目录运行以下命令。

```sh
dotnet build src/Forehold.Nodes -c Release
dotnet test tests/Forehold.Nodes.Tests -c Release
```

首次还原需 NuGet 或本地缓存。Grpc.Tools 2.71.0 在构建时生成内部客户端，运行时使用 Grpc.Net.Client 2.71.0 和 Google.Protobuf 3.37.1。测试使用 ASP.NET Core 共享框架、xUnit 2.9.3、Microsoft.NET.Test.Sdk 18.13.0 和 VS runner 4.0.2。测试只启动临时 Unix socket HTTP/2 服务。可传入自建 fixture 的绝对路径走相同调用。

## 接入

引用 Forehold.Nodes 项目。上层在确认节点授权后，为该端点的租约构造一个 `NodeReader(absolutePath, NodeAuthorization.ReadDiagnostics)`。枚举只记录调用者的授权决定，实际访问受进程身份和 socket 权限约束。只使用可信路径，运行时 socket 本身可能允许高权限写入。此模块不读取 kubeconfig、认证头、环境默认端点或凭据。创建对象不发请求。每次调用传入租约 CancellationToken，切换时取消、释放 reader 并丢弃旧代次结果。

* CRI v1 依次按需调用 VersionAsync、StatusAsync、SandboxesAsync、ContainersAsync、ImagesAsync、ContainerStatsAsync 和 SandboxStatsAsync。详情用完整 ID 调用 SandboxStatusAsync 和 ContainerStatusAsync。仅在同一端点和代次内按 Instance.SandboxId 精确匹配 Sandbox.Id。PodUid 仅来自 sandbox metadata，缺失不推断。统计投影保留 Linux CPU 累计核纳秒、内存工作集字节及各自的 Unix 纳秒时间，缺测为 null。
* 原生 containerd 先用 NamespacesAsync 列名称，再用 InventoryAsync(ns, token) 显式读取一个作用域。三个结果分别表示容器、任务和镜像。按端点、代次、namespace 和完整 ContainerId 关联任务。无任务不代表故障。namespace 不提供安全隔离。
* Read 的 Available 允许空列表。Unsupported、Denied、Missing 分别表示未实现、无权限和未找到。其余失败见 ReadState。取消抛出 OperationCanceledException。每个 RPC 限时 15 秒，接收上限 16 MiB。各调用独立，非原子快照。由上层按需刷新，无后台轮询、事件订阅、日志文件访问或生命周期写入。

## 协议来源

tools/nodes/api.proto 来自 [cri-api v0.38.0](https://github.com/kubernetes/cri-api/blob/v0.38.0/pkg/apis/runtime/v1/api.proto)，SHA256 为 `7f9b70931a4d89d0538ed52a73afef19052ca96e34dcdd723b30aee09af512cc`。
tools/nodes/github.com/containerd/containerd/api 来自 [containerd/api v1.9.0](https://proxy.golang.org/github.com/containerd/containerd/api/@v/v1.9.0.zip)，只取四个服务及其依赖和 LICENSE。更新时将 types/descriptor.proto 的 message Descriptor 改名为 ContentDescriptor，并同步替换 images、tasks 中的限定类型引用，以避开 C# 生成的 Descriptor 属性。字段编号、编码、服务名和方法路径不变。两套协议均为 Apache-2.0。

仅验证本地模拟协议和常规构建，未验证真实 CRI-O、containerd 或最终应用 Native AOT 发布。
