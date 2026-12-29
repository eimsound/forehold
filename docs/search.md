# Search resources and ports

Open **Search and commands** with **Ctrl+K** (⌘K on macOS). Type a name, resource ID, Kubernetes UID, Compose service or port. Wait for the cached matches, check the connection and scope, then click a result or use ↑, ↓ and Enter. Esc closes the palette. To filter just the current list, choose the filter command or press **/** outside editors and the dock. Ctrl+F (⌘F) also focuses the list filter.

| Search | What to look for |
| --- | --- |
| `shop` | A project, service, resource or connection with a matching name |
| `8080` | Published and target ports, exposures, Kubernetes declarations, forward records and matching names or IDs |
| `host:8080` | Engine publications whose host range includes 8080 |
| `host:53/udp` | Engine publications covering host port 53 over UDP |

For example, `127.0.0.1:8080–8082 → 80–82/tcp` includes host port 8081 and target port 81. **Exposed only** means the engine listed a container port without a published mapping. A Pod hostPort is a declaration on a node. A Service port or NodePort is also a declaration. These do not prove a listener is running.

The scope describes the connection. A local socket can lead to a VM or another host. A remote address is relative to the engine. A loopback forward runs on the desktop machine or, in Web, on the Forehold server. Forward records can outlive a listener. Use **Check status** in the owning workspace to verify a forward. Search never probes ports or identifies a host process.

Search covers the current cached lists of open workspaces, including retained containers and the current Kubernetes scope. Up to 40 cached matches appear. If results are partial, narrow the query or use the list filter. No match does not establish that a port is free.

Opening a cached match uses the original workspace and exact object when available. It can clear a filter that hides the row. A forward without a matching cached object opens its workspace. A closed workspace, replaced list or expired observation can invalidate a match. Search again after reviewing the list. Search and cached selection never connect, refresh or request details.

From a connected Kubernetes workspace, switching to another cluster opens or reuses its workspace. Other profile changes replace the session and clear its logs. To keep a session open, right-click the profile in the left rail and choose [**Open separately**](workspaces.md). In a connected Kubernetes workspace, `:pods` and `:deploy` use normal list navigation, including namespace selection and any required list read. Search for **theme** to switch between light and dark. Alt+← and Alt+→ navigate history.

# 搜索资源和端口

按 **Ctrl+K**（macOS 使用 ⌘K）打开「搜索与命令」。输入名称、资源 ID、Kubernetes UID、Compose 服务名或端口，等待缓存结果出现。核对连接和范围后，单击结果或用 ↑、↓ 和 Enter 打开。按 Esc 关闭。若只想筛选当前清单，可选择筛选命令，或在编辑器和底部面板之外按 **/**。Ctrl+F（⌘F）也可聚焦清单筛选框。

| 输入 | 查找内容 |
| --- | --- |
| `shop` | 名称匹配的项目、服务、资源或连接 |
| `8080` | 发布端口、目标端口、容器内端口、Kubernetes 声明、转发记录及匹配的名称或 ID |
| `host:8080` | 主机端口范围包含 8080 的引擎发布映射 |
| `host:53/udp` | 主机端口范围包含 53 且支持 UDP 的引擎发布映射 |

例如，`127.0.0.1:8080–8082 → 80–82/tcp` 包含主机端口 8081 和目标端口 81。「仅容器内」表示引擎列出了容器端口，未列出相应的发布映射。Pod 的 hostPort 是节点端口声明。Service 端口和 NodePort 也只是声明，无法证明端口正在监听。

范围描述连接方式。本地套接字也可能连到虚拟机或另一台主机。远程发布地址以引擎所在环境为准。桌面端的回环转发位于运行应用的机器上，Web 的回环转发位于 Forehold 服务器上。转发停止后记录可能仍在，可在所属工作区主动检查状态。搜索不会探测端口，也无法确定宿主机进程。

搜索使用各打开工作区的当前清单缓存，包括保留的容器清单和 Kubernetes 当前范围。最多显示 40 条缓存结果。若提示结果不完整，请缩小搜索范围或使用清单筛选。无结果不代表端口空闲。

打开缓存结果时，应用会进入所属工作区，在能核对身份时选中原对象。若筛选条件隐藏了目标行，可能会清除筛选。转发记录没有对应的缓存对象时，仅打开所属工作区。工作区关闭、清单被替换或快照过期都可能导致结果失效，请核对清单后重新搜索。搜索和打开缓存结果不会连接、刷新或请求详情。

从已连接的 Kubernetes 工作区切换到其他集群时，会打开或复用目标工作区。直接切换到其他类型的连接会替换当前会话并清空日志。要保留原会话，请右键点击左侧栏中的连接，选择[「在独立工作区打开」](workspaces.md#桌面版和网页版)。已连接 Kubernetes 时，`:pods` 和 `:deploy` 按常规流程进入清单，可能需要选择命名空间并读取清单。搜索「主题」可切换浅色或深色。Alt+← 和 Alt+→ 浏览历史。
