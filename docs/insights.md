# 引擎概览与容器排查

桌面版和 Web 版都可以在连接 Docker 或 Podman 后使用「概览」。先核对连接名称、地址和快照时间。点击顶部数字只筛选缓存，点击刷新可重新读取清单。

## 从异常定位容器

- 有异常时，概览优先列出正在重启、已失效或状态中报告健康检查异常的容器。运行中的容器也可能不健康，所以各项数量会重叠。
- 「有发布端口」统计列出发布端口的容器数，每行显示首个绑定和其他绑定数量。点击行查看全部发布地址、端口范围、协议和容器端口。地址由引擎报告，回环地址可能属于远端主机或虚拟机。请另行核实本机转发和可达性。
- 归属来自 Compose 项目和服务标签。标签无法证明项目文件可信，归属未知时也可能有其他管理程序。打开容器后可按需查看日志或使用已有操作，控制器可能覆盖你的修改。

## 查看检查结果

「检查」展示本次选择已读取的状态、健康检查、重启次数、执行标识、镜像、端口和挂载。「JSON」切换到同一组证据的只读视图。镜像标签相同无法证明镜像相同。缺少平台信息或摘要类型不同时，无法凭摘要确认两个镜像一致。

「环境」显示 `KEY=VALUE`，检查页可查看原始 JSON 和挂载源。JSON 中的 `null` 表示缺少可靠信息。`ExposedPorts` 即使为空也无法证明没有声明端口，字段缺失或条目过多时也可能显示空列表。要检查新实例，请刷新清单并重新选择。

## 采样

1. 打开容器的「指标」读取一次。引擎须提供有效的启动时间。读取成功后才能开始采样，未采样时可点击右上角刷新再读一次。
2. 点击「开始采样」立即读取，之后每次读取完成再等 3 秒。采样仅针对当前容器的本次执行。点击「停止采样」可保留当前图表。
3. 切换工作区或容器、离开指标页、隐藏窗口或浏览器标签、会话失效及读取失败都会停止采样。返回后需要手动启动。读取失败时先核对提示，再手动刷新。

两张图从左到右按采样顺序显示最近 60 个位置，包含缺样和中断。横向间距不代表实际时长。CPU 以单核为 100%，多核可超过 100%。内存按引擎报告的原始字节数显示，应用不会再扣除缓存。缺样会断线，未知值不能当作零。关闭详情或更换选择会清空这段历史。概览不会采集全引擎的 CPU 排名。

## Engine overview and container details

After connecting to Docker or Podman, open **Overview** and check the endpoint and snapshot time. Click a count to filter the snapshot. **Attention** lists restarting, dead and reported unhealthy containers. A running container can also be unhealthy. **Published** counts containers with listed port bindings. Open a row to see all reported bindings. Loopback may belong to a VM or remote host. Verify forwarding and reachability separately. Compose labels suggest ownership but cannot verify the project.

**Inspect** shows raw JSON and mount sources. **Env** displays `KEY=VALUE` pairs. Unknown or JSON `null` means evidence is unavailable. `ExposedPorts` can be empty when port declarations are missing or exceed the display limit. Matching image tags alone cannot establish image identity.

**Metrics** reads once when opened and requires an execution start time from the engine. Refresh for another sample. After a successful read, choose **Start sampling** for an immediate read followed by a three-second wait after each completed read. Choose **Stop sampling** to keep the chart. Sampling stops if you switch workspaces or containers, leave the view, hide the window or browser tab, lose the session or encounter a read failure. It never restarts automatically. Refresh the inventory and reselect after a restart.

Each chart holds 60 positions, including gaps, in sample order. Spacing does not measure elapsed time. One CPU core is 100%. Usage can exceed 100% across cores. Memory shows the engine's reported usage without further cache subtraction. Gaps indicate interruptions or missing values. Closing details or changing selection clears the history.
