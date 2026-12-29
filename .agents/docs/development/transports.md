# D3 连接发现与传输

> 注：本文记录 `Forehold.Transports` 当前存量实现。按照 [项目决策原则](../../PRINCIPLES.md)，被动发现保持零外部副作用（`P02`），但主动发起 SSH 连接时忽略本机 `~/.ssh/config` 与跳板、以及批量导入因单条不支持项整批失败的限制均需按 `P05`/`P06` 放开，直接复用执行宿主 OpenSSH 配置生态并对单条无效配置逐项提示原因。

`Forehold.Transports` 独立编译，无项目依赖。发现只生成候选证据。传输只接受调用方明确选定的参数。Runtime 负责 HTTP 路径、响应解析、服务身份核对与能力探测。

## 被动读取

- `Discovery.Local(home, runtimeDirectory, windows, exists)` 接受可信的本地绝对目录。Unix 默认用 File.Exists 查固定路径，可注入存在性函数。Windows 只列出待确认的本地管道。Present 不证明是 socket 或有权限，MissingOrInaccessible 也不能证明 VM 已停止。禁止传入网络挂载路径。
- 显式导入时，向 `DockerContexts` 传入一个 Docker meta.json 对象或 context inspect 数组，向 `PodmanConnections` 传入 podman-connections.json 或 system connection list JSON 数组。参数是 JsonElement，在释放 JsonDocument 前用 ToArray 完成枚举。结构错误、缺字段和不支持的端点会抛异常，整批失败时不要应用部分结果。只提供可信的元数据，避免记录原始内容和异常细节。
- 保留名称、原始 URI、身份文件引用、Docker Storage.TLSPath 与 SkipTLSVerify（字段存在时）。不读取这些路径，不采用默认上下文，不导入代理或认证内容。名称、路径、IsMachine 等只提供来源提示。UID 来自 /run/user 路径。别名、rootless 和 rootful 都需激活后核对。无端点的 VM 需用户提供桥接。没有自动扫描 profile、调用 CLI 或启动 VM 的逻辑。

## 显式连接

每个会话创建独立传输，传入租约的取消令牌。先取消并结束活动请求，再释放客户端。以下示例中客户端拥有处理程序。

```csharp
var transport = EngineTransport.MutualTls(origin, caFile, certificateFile, keyFile);
using var client = new HttpClient(transport.Handler) { BaseAddress = transport.BaseAddress };
using var response = await client.GetAsync("/_ping", cancellationToken);
```

- `NamedPipe("npipe:////./pipe/docker_engine")` 仅支持 Windows 本机单段管道名。Unix socket 交给 Runtime。
- `MutualTls` 要求 HTTPS 根地址、单个 PEM 信任根、客户端 PEM 证书及匹配的未加密 PEM 私钥。显式激活时读取。仅信任指定根，验证服务器名称、用途、有效期和证书链。关闭证书下载与吊销查询，未提供 CRL/OCSP 校验。服务端负责强制客户端认证。导入 tcp 地址后需单独确认 TLS 配置。没有跳过验证或明文回退。
- `DockerSsh(host, user, port)` 使用 /usr/bin/ssh 或 Windows System32 下的 OpenSSH。仅接受简单 ASCII 主机名或 IPv4 和用户名，端口必填。使用系统默认密钥或本地 agent，需事先配置 known_hosts。忽略 SSH 配置，禁用交互与转发，固定执行 docker system dial-stdio。每个 HTTP 连接一个进程。审核连接时还需验证对端证据。
- [PodmanSsh](../../../src/Forehold.Transports/EngineTransport.cs) 在 Linux 和 macOS 上使用 OpenSSH 转发到明确指定的远端 Unix 套接字，可提供身份文件引用。两种 SSH 目标都必须先通过[应用层审核](application.md)才能用于受控操作。
- 管道与 SSH 的 `http://localhost/` 仅用于构造请求，不监听端口。全部传输限定同源 HTTP/1.1，拒绝 Host 覆盖和 CONNECT，禁用代理、重定向和 Cookie。调用方分别核对读取、写入和长连接授权，管理各自的取消范围。

运行 `dotnet test tests/Forehold.Transports.Tests`。TLS 用临时证书与回环服务，Unix 用本地进程模拟 stdio，管道测试只在 Windows 执行。真实服务互操作和 Native AOT 发布另验。
