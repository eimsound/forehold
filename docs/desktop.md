# Forehold 桌面版

[English](#forehold-desktop)

## 首次连接

按[启动说明](README.zh-CN.md#启动桌面版)下载并校验对应平台的发行包，无需安装 .NET。Windows x64 解压后运行 `Forehold.exe`，Apple 芯片的 Mac 解压后打开 `Forehold.app`。macOS 套接字互操作尚未在真机上验证。

Linux x64 和 ARM64 可用 `chmod +x` 为 `.AppImage` 添加执行权限后直接运行，也可完整解压 `.tar.gz`，以普通用户运行 `./forehold`。要使用应用菜单，请保留 `Assets/`，将解压目录加入桌面会话的 `PATH`，再将 `forehold.desktop` 和 `Assets/forehold.png` 分别安装到 `~/.local/share/applications/` 和 `~/.local/share/icons/hicolor/256x256/apps/`。

点击左侧栏的「+」，在弹窗中选择连接类型并填写信息。点左上角的返回箭头可重新选择，按 Esc 关闭。选中或新增引擎和集群时会自动连接。请先核实主机、路径、套接字和桥接服务的所有者。连接套接字可能唤醒虚拟机。

![添加连接弹窗分为引擎与集群、按产品连接、连接方式与导入](images/connections.png)

- **引擎与集群**　直连时选择「Docker」或「Podman」。Docker 需支持 1.41 至 1.47 范围内的至少一个 API 版本。Podman 使用原生 Libpod 5.x。填写连接名称，核对 Unix 套接字绝对路径，保存后会自动读取容器清单。注意区分普通用户与 root 的 Podman 套接字。需要安装时先查看[安装方案](installation.md)。
- **[按产品连接](remote-connections.md#选择产品)**　自行启动虚拟机，选择产品。默认打开首个 API，核对标题、实例和宿主机端点。Lima 和 WSL 可选 Docker 或 Podman。「切换 API」下的 Kubernetes 或 containerd 按钮打开各自的配置页。
- **[连接方式与导入](remote-connections.md#指定连接方式或导入-json)**　选择「SSH」「双向 TLS」或「命名管道」，核对 API、地址、账户和信任文件。用「导入 JSON」预览 Docker 上下文或 Podman 连接文件，选中一项。产品页的同名按钮也打开此导入流程。保存档案，核对目标后连接。
- **[节点诊断](nodes.md)**　核对 CRI 或 containerd 的套接字和范围。使用 nerdctl 或 Apple container 前请检查程序路径。
- **[Kubernetes](desktop-kubernetes.md)**　核对上下文再导入 kubeconfig，导入后会连接首个新集群。配置中的 `exec` 插件可在连接时运行。

## 排查容器

1. 在「概览」查看异常容器，或在「容器」或「Compose」按 Ctrl+F。`host:8081` 只查发布端口，`host:53/udp` 还限定协议。`8081` 也匹配文字和容器端口。核对[项目与端口](projects.md)中的引擎主机地址。发布记录无法证明有进程监听，远端回环地址属于远端。
2. 在「检查」查看原始 JSON 和挂载源，「环境」显示 `KEY=VALUE`。用[对比容器](compare.md)固定 A、B 两次观测，核对实例和时间。Podman 的 Pod 可在引擎下查看。
3. 「指标」打开时读取一次。「开始采样」立即读取当前实例，每次完成后等三秒再读。离开页面、隐藏窗口、读取失败或会话失效会停止[采样](insights.md)，回来后需手动启动。
4. 选中资源，在编辑框和底部面板外按 **L** 打开[日志面板](logs.md)。可选一个容器、最多四个项目副本或指定 Pod 容器的当前或上次实例。优先复用快照，否则只读取一次。按需手动刷新。「跟随」只控制滚动。引擎日志可能跨重启，复制前检查敏感内容。

连接后即可使用目标支持的[引擎操作](desktop-engine.md)、流和终端。修改受管容器后，控制器可能覆盖变更。工具缺失、权限不足或实例状态不符时，入口会提示原因。[核对本地文件](project-check.md)只比较缓存。[编辑](desktop-editor.md)和[部署](compose-actions.md)使用执行主机的项目文件。

## 设置与工作区

点击引擎名称左侧的菜单按钮可以收起或展开资源导航，拖动右侧分隔线可调整宽度。

按 `Ctrl+,` 打开设置。「通用」可调资源导航、异常数量和列表密度。语言默认跟随系统，支持简体中文和英文，无法匹配时使用英文。切换立即生效，连接保持打开。在「外观」下可调整主题、字体和编辑器配色。「日志与终端」可分别设置日志和终端配色。在「连接」按 Ctrl+F 可搜索连接名称或说明，还可管理档案及 Kubernetes [别名和头像](avatars.md#kubernetes-别名和头像)。修改名称或头像不会中断会话。「设置 → 通用 → 变更前确认」默认开启，可关闭。确认绑定会话代次和目标的完整 ID 或 UID。

按 **Ctrl+K** 打开[搜索与命令](search.md#搜索资源和端口)。输入名称、ID、服务名或端口，核对连接与范围后按 Enter。最多显示 40 条资源匹配结果，仅来自已打开工作区的清单缓存。打开结果会回到所属工作区。搜索使用缓存，打开结果无需额外读取详情。执行 `:pods` 等命令可能读取清单。

在编辑框和底部面板外按 **/** 筛选当前清单。Alt+左右方向键浏览历史。点击列标题排序，Shift+点击追加排序。表格按可见范围渲染，筛选和排序都在本地完成。[Kubernetes 清单](desktop-kubernetes.md)支持[增量更新](watch.md#桌面版和网页版)。

在集群之间切换时，已连接的集群会保留在各自的[工作区](workspaces.md#桌面版和网页版)。要保留当前引擎或节点会话，请右键点击目标，选择「在独立工作区打开」。每个窗口最多六个工作区，各自保持独立会话。

点击标签或按 `Ctrl+Page Up`、`Ctrl+Page Down` 切换。切走后指标采样停止，30 秒后暂停监听当前资源清单。命名空间监听会保留到会话结束。转发和实时日志采集仍可继续。点左下角查看连接信息，点右下角的「活动任务」查看正在执行或等待取消的操作，操作结束后自动移除。用 **×** 关闭工作区。

### 实时日志与终端

使用[经核验的引擎连接](remote-connections.md#引擎操作与对端验证)时，请核对实际引擎主机、传输方式、对端信息、操作指纹、引擎身份、运行中容器的 ID 和启动时间。

- **[实时…](live-logs.md#桌面版和网页版-docker-与-podman-日志)**　按 **L**，等快照加载后点击「实时…」。核对每个实例，点击「开始实时采集」。新输出会替换快照，衔接处可能缺行。「暂停采集」会丢弃期间的输出，「停止」结束采集。不会自动重连或跟随替代实例。
- **[终端](logs.md)**　选中运行中的容器，按 **S**，核对容器和命令。终端可修改挂载数据。粘贴默认关闭，按 F6 离开终端输入区。收起面板不会停止命令。

## Forehold Desktop

### Connect

[Download and verify the package for your platform](../README.md#run-the-desktop-app). Extract and run `Forehold.exe` on Windows x64 or open `Forehold.app` on Apple silicon. No .NET installation is required. macOS socket interop has yet to be tested on hardware.

On Linux x64 or ARM64, make the `.AppImage` executable with `chmod +x` and run it as a regular user, or extract the complete `.tar.gz` and run `./forehold`. For an application menu shortcut, keep the extracted directory on your desktop session’s `PATH` with `Assets/` intact. From that directory, install the shortcut and icon under your XDG data directory.

```sh
data=${XDG_DATA_HOME:-"$HOME/.local/share"}
install -Dm644 forehold.desktop "$data/applications/forehold.desktop"
install -Dm644 Assets/forehold.png "$data/icons/hicolor/256x256/apps/forehold.png"
```

Click **+** in the left rail, choose a connection type and fill in its details in the same dialog. Use the back arrow to choose a different type or Esc to close. Selecting or adding an engine or cluster connects automatically. Verify the host, path and owners of the socket and any bridge. Opening a socket can wake a VM.

![Add connection dialog with Engines & clusters, Connect by product and Transport & import](images/connections-en.png)

- **Engines & clusters** — Choose **Docker** or **Podman** for a direct connection. Docker must support an API version in the 1.41–1.47 range. Podman uses native Libpod 5.x. Enter a connection name and verify the absolute Unix socket path, especially for rootless Podman. Save to load containers. See [installation](installation.md).
- **[Connect by product](remote-connections.md#choose-a-product)** — Start the VM yourself and select its product. The first listed API opens by default. Check the title, instance and host endpoint. Lima and WSL let you select Docker or Podman. Under **Switch API**, choose **Kubernetes** or **containerd** where listed to open its own setup page.
- **[Transport & import](remote-connections.md#add-a-transport-or-import-json)** — Choose **SSH**, **Mutual TLS** or **Named pipe**. Check the API, address, account and trust files. For a Docker context or Podman connection file, choose **Import JSON**, preview it and select one entry. The same button on a product page opens this import flow. Verify the endpoint and connect.
- **[Node diagnostics](nodes.md#desktop-guide-in-english)** — Check the CRI or containerd socket and scope. Verify the executable before using nerdctl or Apple container.
- **[Kubernetes](desktop-kubernetes.md#kubernetes-on-desktop)** — Import a kubeconfig, check the context and connect. Configured `exec` plugins can run at connection time.

### Inspect a container

1. Check **Attention** in **Overview** or press Ctrl+F in **Containers** or **Compose**. Search `host:8081` for published ports, `host:53/udp` to narrow by protocol or `8081` to include text and container ports. Check the engine host in [Projects and ports](projects.md). A binding cannot confirm a listener. Remote loopback belongs to the remote host.
2. Check raw JSON and mount sources in **Inspect**. **Env** shows `KEY=VALUE`. [Pin A and B](compare.md#desktop-and-web) to compare observations, checking execution IDs and times. Look under the Podman engine for Podman pods.
3. **Metrics** reads once on opening. **Start sampling** reads that execution immediately and waits three seconds after each read. Leaving the view, hiding the window, a failed read or a lost connection stops [sampling](insights.md#engine-overview-and-container-details). Restart it manually.
4. Select a resource and press **L** outside editors and the dock for the [log dock](logs.md). Choose a container, up to four project replicas or a current or previous Pod container attempt. The dock reuses matching snapshots or reads once. Refresh manually. **Follow** controls scrolling. Engine logs may span restarts. Check for secrets before copying.

Connecting enables supported [engine actions](desktop-engine.md), streams and terminals. Controllers can override changes to managed containers. Unavailable actions explain missing host tools, permissions or state. [Local comparison](project-check.md) uses cached observations. [Editing](desktop-editor.md) and [deployment](compose-actions.md) use execution-host files.

### Settings and workspaces

Use the menu button beside the engine name to collapse or expand resource navigation. Drag its right edge to resize it.

Press `Ctrl+,` to open **Settings**. **General** controls navigation, issue counts, density and language. Choose English, Simplified Chinese or the system language. Unsupported languages fall back to English. Switching takes effect immediately and keeps connections open. Choose a theme, fonts and editor colors under **Appearance**. **Logs & terminal** has separate color settings for each. In **Connections**, press Ctrl+F to search by name or description. You can also manage profiles and [Kubernetes aliases and avatars](avatars.md). Editing a name or avatar leaves sessions running. **Settings → General → Confirm changes** is on by default. This optional confirmation checks the session generation and full target ID or UID.

Press **Ctrl+K** for [Search and commands](search.md). Enter a name, ID, service or port, verify the connection and scope, then press Enter. Search shows up to 40 resource matches using only cached lists in open workspaces. Opening a match returns to its workspace. The search uses cached data and does not fetch details. Running a command such as `:pods` can read a list.

Press **/** outside editors and the dock to filter the current list. Alt+Left and Alt+Right navigate history. Click headers to sort and Shift+click to add a sort key. Tables render visible rows and columns. Filtering and sorting stay local. [Kubernetes lists](desktop-kubernetes.md) can [receive updates as resources change](watch.md).

Switching between clusters keeps each connected cluster in its own [workspace](workspaces.md). To keep an engine or node session open, right-click the next profile and choose **Open separately**. Each window holds up to six workspaces with independent sessions.

Click a tab or use `Ctrl+Page Up` or `Ctrl+Page Down`. Switching stops metrics sampling and pauses the active resource watch after 30 seconds. Namespace updates continue until the session ends. Forwards and live logs can continue. Choose the connection at the bottom left for details. **Tasks** at the bottom right shows operations in progress, including pending cancellations. Entries disappear on completion. Close a workspace with **×**.

### Live logs and terminals

For a [verified engine connection](remote-connections.md#engine-operations-and-peer-verification), check the engine host, transport, peer evidence, fingerprint, engine identity, running container ID and start time.

- **[Live…](live-logs.md#docker-and-podman-on-desktop-and-web)** — Press **L**, wait for the snapshot and choose **Live…**. Review each instance and choose **Start live logs**. New output replaces the snapshot. Gaps are possible. **Pause collection** discards incoming lines. **Stop** ends collection. There is no automatic reconnect or switch to a replacement.
- **[Terminal](logs.md#container-terminals-on-desktop-and-web)** — Select a running container and press **S**. Check the target and command. Shells can modify mounted data. Paste starts disabled. F6 moves focus out. Collapsing the dock keeps the session open. Type `exit` to finish.
