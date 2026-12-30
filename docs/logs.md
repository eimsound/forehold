# Log dock · 日志面板

## Desktop and Web

Select a container, Compose project or Kubernetes Pod and press **L** with focus outside editors and the dock, or use **Open in log dock** in its detail header. The dock stays open as you navigate the connection. You can still use **Tasks** and the **Logs** tab in container or Pod details where available.

- **Container** opens a bounded tail pinned to the observed execution. The engine's retained output may include earlier restarts.
- **Compose project** opens a picker. Search by service or container name. Check up to four individual containers, then choose **Open in log dock**. Only checked replicas are read, one at a time. Lines are grouped by source and labeled with the service and container. Their order across services does not establish event time.
- **Pod** opens the displayed log attempt, or the current attempt for a single container with a known restart count. Otherwise **L** opens **Logs**. Once the restart count is known, use the dock icon beside **Current** or, after a restart, **Previous**. See [live Pod logs](live-logs.md) to collect new output.

Opening a new tab reuses a matching detail snapshot when available. Otherwise it reads once. Switching tabs, reopening the same attempt, expanding the dock and resuming reads make no requests. **Refresh logs** replaces the snapshot. **Pause reads** cancels a pending read and disables refresh until cleared. A cluster request already sent can finish in the background. Canceled results are discarded.

Drag the top edge to resize, or focus it and press **↑** or **↓**. Select **Maximize dock** for more space. Select **Restore dock** to return to the list. With focus in the tab strip, press **Ctrl+Tab** to switch tabs. Drag a tab to reorder it or middle-click to close it. Collapse with the chevron or the log count in the status bar. Each tab keeps its search, filter, scroll position and selection while you switch tabs. **Follow** controls scrolling only.

When the log viewer has focus, press **Ctrl+F** (**⌘F** on macOS) to search retained output. Use **Matches only** to filter, Enter or Shift+Enter to move between hits, and select text or use **Select all** before choosing **Copy selection**. Refreshing replaces the lines and clears selection. Logs are unmasked. Review the text before sharing it.

Snapshots show as stale after 30 seconds or an unsuccessful read. If a replica fails, the last complete project snapshot stays visible. A changed or missing attempt stops refresh. Refresh the resource list and select the desired replacement explicitly. For a matching replacement Pod, **Open selected attempt** opens a separate tab. Hover over the title to check identity.

Each workspace has eight dock tabs shared by logs and terminals. Each log tab retains at most 2,000 lines and 262,144 UTF-16 code units, including source prefixes and line breaks. Project members split this allowance equally for snapshots and share it during live collection. A truncation notice indicates omitted lines. Close individual tabs or use **Close all dock tabs** to release them. Disconnecting, changing connection or losing authorization clears the dock. Clipboard copies remain on the system clipboard.

### Container terminals on Desktop and Web

Select a running container and press **S**. Verify the target, execution and shell. Paste starts disabled. Press **Ctrl+Shift+F** (**⌘F** on macOS) to search terminal history locally. Use Enter and Shift+Enter to move between matches and Esc to return to the shell. Press F6 to move focus out. A shell can run as root and modify mounted files. Use `exit` to finish. Closing the tab ends the connection but the remote process may continue.

### Pod terminals on Desktop and Web

Select a running regular container and check the namespace, Pod UID and restart count. The cluster must allow exec. See [Pod streams](pod-streams.md) and [Web transport](web-streams.md).

## 桌面版和网页版

选中容器、Compose 项目或 Kubernetes Pod，在编辑框和底部面板外按 **L**，或点击详情标题旁的「在日志面板中打开」。在同一连接内切换资源时，面板会保留已打开的标签页。仍可查看状态栏的「活动任务」，以及有权限访问的容器或 Pod 详情中的「日志」。

- **容器**按已观察到的运行实例读取末尾日志。引擎保留的输出可能包含重启前的内容。
- **Compose 项目**先打开选择器。按服务名或容器名搜索，勾选最多四个容器，再点击「在日志面板中打开」。仅依次读取已选副本。日志按来源分组，逐行标出服务和容器。不同服务之间的顺序不代表事件发生时间。
- **Pod** 优先打开详情中已显示的那次日志。若只有一个容器且已知重启次数，默认打开当前实例。其余情况按 **L** 进入「日志」。已知重启次数时，可点击「当前」旁的面板图标，发生过重启后还可选择「上次」。采集新输出请参阅[实时 Pod 日志](live-logs.md)。

新标签页优先使用详情中已有的对应快照，否则只读取一次。切换标签、重新打开同一实例、展开面板和恢复读取都不会发起请求。点击「刷新日志」替换快照。「暂停读取」会取消当前读取并禁用刷新。已发出的集群请求可能在后台完成，取消后的结果会被丢弃。

拖动面板上边缘调整高度，或将焦点移到分隔条上按 **↑** 或 **↓**。点击「最大化面板」查看更多输出。点击「还原面板」返回列表。焦点在标签栏时，按 **Ctrl+Tab** 切换标签，拖动标签可排序，中键点击可关闭。点击折叠箭头或状态栏的日志数量收起面板。切换标签会保留各自的搜索词、筛选、滚动位置和选区。「跟随」仅控制滚动。

焦点在日志查看器中时，按 **Ctrl+F**（macOS 上按 **⌘F**）搜索已保留的日志。勾选「仅匹配」筛选日志，按 Enter 或 Shift+Enter 跳转到下一处或上一处匹配。选中文字或全选后点击「复制选区」。刷新会清除选区。日志原样显示，分享前请核对敏感信息。

快照在 30 秒后或读取失败时标为已过期。任一副本读取失败时保留上次完整的项目快照。实例变化或消失后，旧标签停止刷新。请刷新资源列表，明确选择新实例。若选中了对应的新 Pod，可点击「打开所选实例」另开标签。悬停标题可核对来源。

每个工作区的日志和终端共用八个面板标签页，每个日志标签最多 2,000 行、262,144 个 UTF-16 代码单元，含来源前缀和换行。项目内各副本在读取快照时平分额度，实时采集时共用额度。内容被裁剪时面板会显示提示。可单独关闭标签或点击「关闭全部面板标签页」。断开、切换连接或授权失效时会清空面板。已复制到系统剪贴板的内容仍会保留。

### 桌面版和网页版容器终端

选中运行中的容器并按 **S**。核对目标、执行实例和 Shell。粘贴默认关闭。按 **Ctrl+Shift+F**（macOS 上按 **⌘F**）在本地搜索终端历史，按 Enter 或 Shift+Enter 跳转匹配项，按 Esc 返回 Shell。按 F6 离开输入区。Shell 可能以 root 身份运行并修改挂载文件。输入 `exit` 退出。关闭标签会断开连接，远端进程仍可能继续运行。

### 桌面版和网页版 Pod 终端

选择运行中的普通容器，核对命名空间、Pod UID 和重启次数。集群需允许执行命令。参见 [Pod 流](pod-streams.md)和 [Web 传输](web-streams.md)。
