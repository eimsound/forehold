# Follow Pod logs and open a container terminal

On Desktop and Web, connect to Kubernetes and select a running regular container. Check the context, namespace, Pod UID, runtime ID and restart count. The C# session uses the active cluster credentials for logs, exec and forwarding. Missing permissions and state appear at the action.

- Press **L** to open the current [snapshot](logs.md), then choose **Live…**. The API must permit Pod reads and `pods/log`. Previous attempts and init containers use snapshots.
- Press **S** to open a terminal. Verify the command and `pods/exec` access. A shell can change mounted data. Kubernetes addresses the Pod by name, so a replacement during startup can still race the identity check.
- Resolve a forward, verify the target and port and start it with `pods/portforward` access. Web provides an authenticated `/workspace/forward/{tab}/{handle}/` URL for HTTP and WebSocket traffic. Stop unused forwards.

## Access and limits

Logs and terminal traffic are raw and may expose secrets. Each cluster session allows two concurrent Pod streams and starts at least one second apart. A stream lasts up to 15 minutes and terminal input is limited to 1 MiB. [Web streams](web-streams.md) share workspace capacity. Closing a tab or losing the connection does not guarantee a remote command stopped.

# 跟随 Pod 日志与打开容器终端

连接集群后，选择运行中的普通容器。核对上下文、命名空间、Pod UID、运行时 ID 和重启次数。桌面和 Web 端的 C# 会话使用当前集群身份读取日志、执行命令和转发端口。

- 按 **L** 打开当前[日志快照](logs.md)，点击「实时…」。集群需允许读取 Pod 和 `pods/log`。初始化容器和上次实例请用快照。
- 按 **S** 打开终端，核实命令和 `pods/exec` 权限。命令可能修改挂载数据。Kubernetes 按名称寻址，启动过程中仍有 Pod 被替换的风险。
- 转发需要 `pods/portforward` 权限。解析并核对目标和端口。Web 提供需登录的 `/workspace/forward/{tab}/{handle}/` 链接，支持 HTTP 和 WebSocket。用完请停止转发。

## 权限与限制

日志和终端原样显示，可能包含凭据。缺少权限或状态不符时请查看操作提示。每个集群会话最多两条 Pod 流，启动间隔至少一秒。单条流最长 15 分钟，终端输入上限 1 MiB。[Web 流](web-streams.md)还共享工作区额度。断开连接后远端命令可能仍在运行。
