# Container logs and terminal access

Connect to Docker or native Podman. Check the engine host, full container ID and start time. Managed containers support direct operations, but a controller may replace them. Missing tools, target permissions or container state are explained at the affected control.

## Enable browser access

Sign in over HTTPS. The service uses its own account and engine connection. Preserve [same-origin WebSocket upgrades](web-streams.md) through any proxy. **The login carries the service account’s full access.**

## Follow logs

Press **L** to read a snapshot. Retained logs may span restarts. Choose **Live…** to collect new output and **Follow** to scroll with it. [Live logs](live-logs.md) can contain plaintext credentials. Review text before copying.

## Open a terminal

Select a running container, press **S** and check the command and execution identity. The shell must exist in the image and may run as root. Paste starts disabled. Press F6 to leave terminal focus. A disconnect ends the stream and may leave a process running. Check the result before repeating commands.

# 容器日志和终端

连接 Docker 或原生 Podman 后核对主机、完整容器 ID 和启动时间。可直接操作受管容器，控制器可能替换它。缺少工具、权限或所需状态时，请查看入口旁的说明。

## 启用浏览器访问

通过 HTTPS 登录。服务使用自己的账号和引擎连接。代理需支持[同源 WebSocket 升级](web-streams.md)。**登录后拥有服务账号的全部操作权限。**

## 跟随日志

按 **L** 读取快照，保留的日志可能跨越多次重启。点击「实时…」采集新输出，「跟随」控制滚动。[实时日志](live-logs.md)可能包含明文凭据，复制前请核对。

## 打开终端

选中运行中的容器，按 **S**，核实命令和执行标识。镜像中需有相应 Shell，进程可能以 root 身份运行。粘贴默认关闭，按 F6 离开终端输入区。连接断开后进程可能仍在运行，请先核实结果。
