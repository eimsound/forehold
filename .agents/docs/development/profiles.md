# D1 连接档案

上层提供可信本机文件位置。测试可传临时文件。请排除网络挂载和指向不可信位置的链接。路径检查只看语法。新旧档案均拒绝以两个分隔符开头的 UNC 路径，包括正反斜线混用。Load 只读档案文件，缺失返回空数组，损坏抛异常。Save 校验整批后在同目录原子替换。调用方串行安排写入，包括读后修改。删除时用 Save 提交剩余列表。

旧接口 `Profile.Create(absolutePath, context)` 和 `new Profile(id, absolutePath, context)` 保留原值，context 可省略。旧 JSON 的 Target 为 null，需调用方明确用途，不推断默认引擎。新版文件不能交给拒绝未知字段的旧程序。

```csharp
var store = new ProfileStore(profileFile);
var socket = Profile.ForTarget(new SocketTarget(SocketKind.Podman), socketPath, label: "dev");
store.Save(store.Load().Append(socket));
store.Update(new Profile(socket.Id, newSocketPath, null, socket.Target, "local"));
var added = store.ImportContexts(configPath, ["dev", "Prod", "dev"]);
```

Update 按已有 Id 整条替换，未知 Id 抛 KeyNotFoundException。Label、Production、PreferredNamespace 只是偏好，不授予权限。仅填非敏感信息。ImportContexts 接受用户选中的名称，按完整路径（Windows 忽略大小写）与区分大小写的原始 Context 去重，含带 Context 的旧引用。保持已有记录和 Id，按首次选择顺序返回新增项。空增量不写，非法项整批失败。不解析文件或解析符号链接。

按 Target 分派，使用 `Profile.ForTarget(target, localPath, context)` 创建。

- SocketTarget 使用 Docker、Podman、Node 或 Containerd 和本机绝对 socket 路径。
- KubeconfigTarget 使用本机绝对文件路径与精确上下文。
- [管道、SSH 和 TLS 目标](../../../src/Forehold.Connections/Targets.cs)的 LocalPath 为空字符串，Context 为 null。PipeTarget 指定引擎种类和本机管道单段名称。DockerSshTarget 填 Host、User、Port。PodmanSshTarget 还要指定远端套接字，可提供身份文件引用。TlsTarget 填引擎种类、HTTPS 根地址 Origin 与 CaFile、CertificateFile、KeyFile 三个本机 PEM 绝对路径。
- [DiscoveredTarget](../../../src/Forehold.Connections/DiscoveredTarget.cs) 保存发现来源与端点引用，同样省略路径和上下文。由[应用会话](application.md)解析并核对用户选择的目标。

D1 不打开目标、不执行命令、不验证证书或身份（`P02` 被动候选阶段零副作用）。上层在用户主动发起连接后调用 `session.Activate(profile, endpoint, identity, fingerprint)`；按 [PRINCIPLES.md](../../PRINCIPLES.md)（`P02`），连接激活后应直接开放目标支持的全部能力，仅修改显示名称/头像等纯展示偏好不应使活动会话租约失效。切换目标端点前用 Invalidate 取消旧租约，提交结果前检查 ThrowIfExpired()。
