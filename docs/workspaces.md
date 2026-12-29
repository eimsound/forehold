# Workspace tabs · 工作区标签页

## Desktop and Web

To keep one connection open while you check another, right-click a profile in the left rail and choose **Open separately**. You can also use **+** beside a profile in **Settings → Connections**. The **+** beside command search opens another workspace for the current profile.

- Open up to six workspaces in one window. Each starts disconnected. Verify the destination of each connection, even for two tabs with the same name.
- Click a numbered tab or use **Ctrl+Page Up** and **Ctrl+Page Down**. Some browsers reserve these keys. Hover over a tab to check its destination. Check the active profile and endpoint before acting. Cluster tabs show the alias or context without a production label.
- Switching keeps navigation history, filters, [log docks](logs.md), active tasks and port forwards with their workspace. Live logs keep collecting. Metrics sampling stops when you leave. The [Kubernetes watch](watch.md) stops after 30 seconds away and resumes when you return.
- Switch between Kubernetes clusters from the left rail. Forehold returns to an existing workspace for the other cluster or opens a new one if the current cluster is connected. For other profile changes, selecting directly replaces the current session and clears its logs. Use **Open separately** to keep it.
- Language and appearance changes apply to all tabs. Editing connection metadata such as an alias or avatar keeps sessions, logs and forwards running. Check active tasks and stop forwards before removing the profile or changing its destination.

Use **×** on the tab to close it. Closing the last workspace with **×** in the status bar leaves a new, disconnected workspace in the same window. Closing the desktop window or signing out of Web affects all workspaces. Finish pending saves and submissions first. If forwards are listed, review the addresses and targets. **Cancel** keeps them running. **Stop and continue** asks each owner to stop its forwards. If a stop cannot be confirmed, check the owning workspace before retrying. Web listeners run on the Forehold server. Sign out before closing the browser page to see the prompt.

Tabs stay in this window. They cannot be detached or restored after exit.

## 桌面版和网页版

要保留当前连接并查看另一个环境，请右键点击左侧连接，选择「在独立工作区打开」，或在「设置 → 连接」中点击对应连接旁的 **+**。命令搜索框旁的 **+** 会为当前连接另开工作区。

- 每个窗口最多打开六个工作区。新工作区默认断开。即使名称相同，也要分别核对目标。
- 点击带编号的标签，或按 **Ctrl+Page Up** 和 **Ctrl+Page Down** 切换。部分浏览器会占用这些快捷键。悬停可查看目标。操作前请核对当前连接和端点。集群标签显示别名或上下文，不显示生产环境标识。
- 切换标签会保留各自的导航历史、筛选条件、[日志面板](logs.md)、活动任务和端口转发。实时日志继续采集，指标采样停止。离开工作区 30 秒后会停止[监听 Kubernetes 清单](watch.md#桌面版和网页版)，返回时恢复。
- 在左侧栏切换 Kubernetes 集群时，优先回到目标集群已打开的工作区。若目标尚未打开且当前集群已连接，会另开工作区。其他类型的连接直接切换会替换当前会话并清空日志，需要保留时请选择「在独立工作区打开」。
- 语言和外观设置对所有标签生效。修改连接名称、头像等元数据不会中断会话、日志或转发。移除连接或更换目标前请检查任务并停止转发。

点击标签上的 **×** 关闭工作区。点击状态栏的 **×** 关闭最后一个工作区后，窗口会保留一个新的空白工作区。关闭桌面窗口或退出网页登录会影响全部工作区。请先等待保存和提交完成。若出现转发列表，请核对监听地址与目标。选择「取消」保留转发，选择「停止并继续」会逐一停止转发。若无法确认停止，请返回对应工作区检查后重试。网页版在 Forehold 服务器上监听端口。请先退出登录再关闭浏览器页面，以便看到确认提示。

标签仅在当前窗口内使用，暂不支持拆窗或退出后恢复。
