# Web streams

In [Forehold Web](web.md#logs-and-terminals), select a container or Pod. With focus outside editors and the dock, press **L** for the [log dock](logs.md) or **S** to review a terminal. **Follow** in the viewer controls scrolling. To receive new output, choose **Live…** on a current snapshot and check the running instance. For a terminal, verify the target and shell before opening it. Paste is off by default.

## Before using a stream

- Use HTTPS on one trusted origin. Administrators must allow same-origin WSS upgrades at `/workspace/stream` with the original Host and Origin. The service itself must receive TLS, even on loopback. A plaintext connection from a TLS gateway fails even with `TrustLoopback`.
- Check the target and running instance. [Container](container-io.md) and [Pod](pod-streams.md) streams use the connected identity. Logs and terminal traffic are unmasked. Commands can modify mounted data.
- Keep cookies, tickets and output private. Exclude request bodies, responses and socket traffic from diagnostic captures. Everyone using the deployment password has the same server permissions.

## When a stream ends

| Limit | Web service |
| --- | --- |
| Attachment | Each ticket is bound to the login, workspace, gateway, stream and read-only or duplex mode. Use once within 15 seconds. The upgrade and initial message share a 5-second deadline. The service allows 16 concurrent handshakes |
| Capacity | Four pending or active streams per workspace, 64 across the service. Each [Kubernetes list watch](watch.md) and each live project replica takes one slot |
| Duration and traffic | Up to one hour, 16 MiB and 16,384 messages per direction, with up to 16 KiB of data per message |
| Pod streams | Up to two per cluster session and eight per service process. Starts in one session must be at least a second apart. [Pod limits](pod-streams.md) include 15 minutes and 1 MiB of terminal input |

A Pod shell can start on launch, even if the browser never attaches. Keep the Pod selected until startup finishes. Once connected, switching tabs or collapsing the dock keeps streams open. Close unused tabs to free capacity. Passive output does not reset the workspace idle timeout (five minutes by default). Terminal input and resize count as activity. WSS does not renew the browser login.

Closing the workspace, replacing the connection, losing authorization, login expiry or service restart ends access. Signing out revokes the login across all browser tabs that share it. After a disconnect, check the target and any command results. A lost connection cannot prove a command stopped. Reconnect as needed. Each new stream uses a fresh ticket. Forehold never reconnects or replays commands automatically.

# Web 数据流

在 [Forehold Web](web.md#logs-and-terminals) 中选择容器或 Pod。在编辑框和底部面板外按 **L** 打开[日志面板](logs.md)，或按 **S** 核对终端请求。查看器中的「跟随」只控制滚动。要接收新日志，请在当前实例的快照中点击「实时…」并核对运行实例。打开终端前请核对目标和 Shell。默认关闭粘贴。

## 使用前

- 全程使用同一可信 HTTPS 地址和端口。管理员须允许同源 WSS 升级到 `/workspace/stream`，保留原始 Host 和 Origin。服务本身必须通过 TLS 接收连接，即使是回环地址也一样。开启 `TrustLoopback` 也无法使用网关转发的明文连接。
- 核实目标和当前运行实例。[容器](container-io.md)和 [Pod](pod-streams.md) 流使用连接身份。日志和终端原样显示，命令可修改挂载数据。
- 请妥善保管 Cookie、票据和输出。诊断时请勿记录请求正文、响应或通信内容。使用同一部署密码的用户共享服务端权限。

## 数据流结束时

| 限制 | Web 服务 |
| --- | --- |
| 连接 | 票据绑定登录会话、工作区、网关、数据流和单双向模式，15 秒内仅可使用一次。升级和首条消息须在 5 秒内完成。服务最多同时处理 16 次握手 |
| 数量 | 每个工作区最多 4 条，整个服务最多 64 条，均包含待连接和活动的流。[Kubernetes 清单订阅](watch.md)和每个项目副本的实时日志各占一条 |
| 时间与流量 | 每条流最长 1 小时，每个方向最多 16 MiB、16,384 条消息，每条消息的数据最多 16 KiB |
| Pod 数据流 | 每个集群会话最多 2 条，每个服务进程最多 8 条。同一会话内启动间隔至少 1 秒。[Pod 限额](pod-streams.md#跟随-pod-日志与打开容器终端)还包括最长 15 分钟和最多 1 MiB 终端输入 |

启动后，即使浏览器未能连接，Pod 中的 Shell 也可能已启动。启动完成前请保持选中该 Pod。连接建立后，切换标签或折叠面板会保持连接。请关闭闲置标签以释放名额。仅接收输出无法重置工作区空闲计时，默认 5 分钟后断开。终端输入和调整尺寸计为活动。WSS 不会延长浏览器登录有效期。

关闭工作区、更换连接、权限失效、登录过期或服务重启都会结束访问。退出登录会撤销共享该登录状态的所有浏览器标签页的访问权。中断后请核对目标和命令结果。断开连接无法证明命令已停止。必要时请重新连接。每条新数据流使用新票据。Forehold 不会自动重连或重放命令。
