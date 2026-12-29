<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="images/forehold-horizontal-dark.svg">
    <img src="images/forehold-horizontal.svg" alt="Forehold" width="260">
  </picture>
</h1>

<p align="center"><strong>在桌面或浏览器中管理容器、Compose 项目和 Kubernetes 工作负载。</strong></p>

<p align="center">
  <a href="../README.md">English</a> ·
  <a href="#快速开始">快速开始</a> ·
  <a href="https://github.com/eimsound/forehold/releases">发行版本</a> ·
  <a href="web.md">Web 版</a> ·
  <a href="../LICENSE">MIT 许可</a>
</p>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="images/containers-dark.png">
  <img src="images/containers.png" width="100%" alt="Forehold 容器清单，展示状态、发布端口、镜像和所属 Compose 项目">
</picture>

**哪个容器发布了 8081 端口？** 加载容器清单后按 **Ctrl+K**，输入 `host:8081`，即可[搜索已打开的工作区](search.md#搜索资源和端口)。上图中，`shop-api-1` 将引擎主机的 `127.0.0.1:8081` 映射到容器的 `8080/tcp`。`shop-postgres-1` 暴露了 `5432/tcp`，但没有发布到主机，所以用 `host:5432` 搜不到它。

打开缓存结果会回到所属工作区，无需额外读取详情。只筛选当前清单时，可在编辑框和底部面板外按 **/**，或按 **Ctrl+F**。直接输入 `8081` 也会匹配文字和容器端口。[端口映射](projects.md#桌面版和网页版)无法证明端口正在监听。

选中容器，在编辑框和底部面板外按 **L** 搜索[日志快照](logs.md#桌面版和网页版)。打开「指标」读取一次，也可[开始采样](insights.md)查看趋势。用已有的观测结果[对比容器](compare.md)。

## 快速开始

桌面版使用本机账号，Web 版使用服务进程账号。两端用同一套 C# 客户端连接 [Docker 和 Podman](remote-connections.md)、[节点](nodes.md)及 Kubernetes。**持有密码或有效登录 Cookie 的人拥有服务进程账号的全部操作权限。** 请在可信网络中使用。

请在执行主机安装 `ssh`、Compose 命令行工具和 kubeconfig 引用的 `exec` 插件。浏览候选配置不会执行插件，连接时可能执行。

### 启动桌面版

从 [GitHub Releases](https://github.com/eimsound/forehold/releases) 下载 `0.1.0-preview.2` 对应平台的 **Native AOT** 发行包和同名 `.sha256` 文件。无需安装 .NET。先核对校验值，再运行 AppImage 或完整解压压缩包。

- Windows x64 选择 `win-x64.zip`，用 PowerShell 的 `Get-FileHash` 核对 SHA-256，解压后运行 `Forehold.exe`。预览版未签名。
- Apple 芯片的 Mac 需要 macOS 27 或更高版本。选择 `osx-arm64.tar.gz`，用 `shasum -a 256 -c <压缩包名>.sha256` 校验，解压后打开 `Forehold.app`。应用采用临时签名，未经 Apple 公证。
- Linux x64 和 ARM64 均可选 `.AppImage` 或 `.tar.gz`。发行包在 Ubuntu 24.04 上构建，需要 glibc 2.39 或更高版本、ICU、fontconfig 和系统字体。显示中文还需要中文字体。

以 Linux x64 为例，在下载目录以普通用户校验并运行 AppImage。

```sh
file=Forehold-0.1.0-preview.2-linux-x64.AppImage
sha256sum -c "$file.sha256" && chmod +x "$file" && "./$file"
```

没有 FUSE 时可改用压缩包。

```sh
name=Forehold-0.1.0-preview.2-linux-x64
sha256sum -c "$name.tar.gz.sha256" &&
  tar -xzf "$name.tar.gz" &&
  "./$name/forehold"
```

后续直接运行解压目录中的 `./forehold`，请将 `Assets/` 保留在同一目录。要在应用菜单中显示 Forehold，请[安装 `forehold.desktop` 快捷方式](desktop.md#首次连接)。

### 在桌面版添加连接

桌面版沿用本机权限，无需登录 Forehold。点击左侧栏底部的「+」添加连接。打开选择框或保存连接都不会探测目标。能访问套接字的进程可能拥有很高的主机权限。

- 在「引擎与集群」中选择 **Docker** 或 **Podman**，填写连接名称和 Unix 套接字绝对路径，点击「保存」，再点「连接」。如需安装引擎，可先查看[本机安装方案](installation.md)。
- 虚拟机请在「按产品连接」中[核对预设的 API 和端点](remote-connections.md#选择产品)。已有 Docker 上下文或 Podman 连接文件时，选择「连接方式与导入 → 导入 JSON」。保存档案，核对目标后连接。
- 在「引擎与集群」中选择 **Kubernetes**，预览 kubeconfig，添加信任的上下文。即使认得[别名或头像](avatars.md#kubernetes-别名和头像)，也请核实目标。点击[「连接」](desktop-kubernetes.md)即可查看该命名空间的 Pod。上下文未指定命名空间时，先选一个。

连接后即可使用目标支持的读写、流和终端功能。缺少工具、权限或前置状态时，入口会提示原因。控制器可能覆盖你对受管对象的修改。

「设置 → 通用 → 变更前确认」默认开启，可随时关闭。确认绑定当前会话代次及目标的完整 ID 或 UID。修改别名或头像不会中断连接。

日志、环境变量 `KEY=VALUE`、挂载源和检查 JSON 原样显示，可能包含凭据。Kubernetes Secret 数据默认折叠，可一键展开。

在[设置](desktop.md#设置与工作区)中管理连接、外观和语言。语言默认跟随系统，无法匹配时使用英文。简体中文和英文可即时切换。

### 打开 Web 版

已安装 ASP.NET Core 11 时可选 `web` 通用包。Linux 自包含包 `web-linux-x64`、`web-linux-arm64` 自带运行时。也可使用支持两种架构的镜像 `ghcr.io/eimsound/forehold-web:0.1.0-preview.2`。[使用 Docker 部署](web.md#deploy-with-docker)，或通过 HTTPS 打开[服务](service.md)。登录后核实服务端目标并连接。

## 使用多个连接

在 Kubernetes 集群之间切换时，已连接的集群会保留在各自的[工作区](workspaces.md#桌面版和网页版)。要同时查看其他引擎，或为同一连接再开一个工作区，可右键点击连接，选择「在独立工作区打开」。每个窗口最多打开六个工作区，各自保持独立会话。切换后指标采样停止，任务、转发和实时日志可继续。

选中运行中的容器，按 **L** 查看日志或按 **S** 打开终端。「实时」开始采集，「跟随」控制滚动。参见[容器流](container-io.md)和 [Pod 流](pod-streams.md)。

## 核对 Compose 文件的改动

[核对本地工程](project-check.md#核对本地-compose-工程)会对照缓存中的服务名和镜像名，文件留在本机。要修改执行主机上的文件，打开[项目 → 编辑 YAML](desktop-editor.md)，核对引擎、项目、文件顺序、环境文件和配置组。点击「对比更改」，按 **F7** 跳到下一处修改。

![Compose 对比视图展示镜像升级、端口从 8080 改为 8081，以及新增的 Redis 重启策略](images/compose-diff.png)

「保存」写入文件，「预演」验证修改。[项目操作](compose-actions.md)管理现有副本，「部署」对项目应用更改。桌面版和 Web 版均调用执行主机上的 `docker compose`、`podman compose` 或 `nerdctl compose`。

## 排查未就绪的副本

下图中，`shop` 命名空间的 `checkout` 期望运行两个副本，只有一个就绪。在[概览](cluster-overview.md)按需逐项读取资源，核对[部署字段](kube-fields.md)，从[下属](related.md)依次查看 ReplicaSet 和 Pod。检查事件，若有重启记录可查看上次实例的日志。

![shop 命名空间下的部署，checkout 期望两个副本，当前一个就绪](images/deployments.png)

选择命名空间并核对对象 UID。[创建、应用和删除](cluster-manifests.md#工作负载管理)会直接影响真实集群。可先通过服务端预演查看效果。提交后刷新，按 UID 核实结果。自动扩缩器可能再次调整副本数。

解析 Pod、服务或工作负载端口后核对目标。桌面版在本机监听，Web 版通过需登录的 `/workspace/forward/{tab}/{handle}/` 代理访问服务端转发。用完请停止转发。

## 使用指南与开发

[桌面版入门](desktop.md) · [引擎操作](desktop-engine.md) · [Compose 编辑器](desktop-editor.md) · [Kubernetes 工作区](desktop-kubernetes.md) · [部署 Web 版](web.md#deploy-with-docker)

### 开发

桌面版 Native AOT 与 Web 版 `browser-wasm` 共用 Fuju 界面和 C# 应用逻辑。引擎和 Kubernetes 客户端在桌面应用或同源 `Forehold.Service` 进程内运行。参见[构建与验证](../.agents/docs/development/build.md)和 [发行包构建](../tools/release/README.md)。

## 许可

Forehold 采用 [MIT 许可](../LICENSE)。第三方组件保留各自的许可，所有发行包附带第三方声明。
