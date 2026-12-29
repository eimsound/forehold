# 在 Forehold 桌面端安装本机容器引擎

安装目标是运行 Forehold 桌面版的计算机。软件包可能影响本机已有的服务、工作负载和网络。软件包管理器需要联网。请先核对本机的软件源、签名策略、可用空间、版本兼容性以及与已有引擎的冲突。使用普通用户运行 Forehold。请勿在 Forehold 中输入系统密码。

请先按[启动说明](README.zh-CN.md#启动桌面版)校验并运行桌面版。Windows x64 运行 `Forehold.exe`，Apple 芯片的 Mac 打开 `Forehold.app`。Linux x64 和 ARM64 可直接运行已添加执行权限的 `.AppImage`，也可解压后运行 `./forehold` 并[安装 `forehold.desktop` 快捷方式](desktop.md#首次连接)。

## 添加连接对话框

1. 点击连接栏的「+」，在「引擎与集群」中选择「Docker」或「Podman」，再点「在本机安装 Docker…」或「在本机安装 Podman…」。编辑已有连接时没有此入口。
2. 查看系统、安装源、命令、所需权限和影响。macOS 和 Windows 请按下方[手动安装步骤](#windows-和-macos)操作。只有 Linux 可执行方案可以确认，五分钟后需要重新预览。
3. 点击「确认在本机安装」后，仅在系统授权窗口或独立终端内授权。「取消安装」会请求停止后续步骤，已启动的命令可能继续执行，已做的更改会保留。
4. 命令完成后核对本机服务和套接字。Forehold 不会自动建立连接或修改用户组。请返回[添加连接](desktop.md)，填写「连接名称」和 Unix 套接字绝对路径，保存后点击「连接」。

如果结果显示「部分完成」或「结果未知」，先检查系统包管理器的日志，再决定是否重试。使用 Konsole 时请先在终端核对结果，再关闭终端窗口。Forehold 只能获取终端退出码，因此即使安装成功也会显示「结果未知」。

## Linux 可执行方案

按 `os-release` 的 `ID` 和 `VERSION_ID` 精确匹配。Fedora 的 `VARIANT_ID` 还须为 `workstation`、`kde` 或 `server`。衍生版、未识别版本和不可变 Fedora 变体不套用近似命令。下表每行的两个包分别对应 Docker 和 Podman，每次只指定所选引擎包，包管理器还可能安装或升级依赖。发行版提供的 Docker 引擎来自 Moby，版本和打包可能与 Docker CE 不同。

| 系统 | 包和官方资料 |
| --- | --- |
| Debian 12、13 | [docker.io](https://packages.debian.org/trixie/docker.io)、[podman](https://packages.debian.org/trixie/podman) |
| Ubuntu 22.04、24.04、26.04 | [docker.io](https://packages.ubuntu.com/noble/docker.io)、[podman](https://packages.ubuntu.com/resolute/podman)，需启用 universe |
| Fedora 44、45 | [moby-engine](https://packages.fedoraproject.org/pkgs/moby-engine/moby-engine/)、[podman](https://packages.fedoraproject.org/pkgs/podman/podman/) |

### 优先使用 pkexec

Debian 和 Ubuntu 先刷新所有已配置源的索引，再安装。以下为选择 Docker 时的完整命令。选择 Podman 时只有最后一个参数改为 `podman`。[apt-get 手册](https://manpages.debian.org/bookworm/apt/apt-get.8.en.html)说明了索引错误即失败、自动确认和禁止移除软件包的选项。

```text
/usr/bin/pkexec --disable-internal-agent /usr/bin/apt-get update --error-on=any
/usr/bin/pkexec --disable-internal-agent /usr/bin/apt-get install --assume-yes --no-remove docker.io
```

Fedora 直接使用 [DNF5 install](https://dnf5.readthedocs.io/en/latest/commands/install.8.html) 和 [自动确认选项](https://dnf5.readthedocs.io/en/latest/dnf5.8.html)。选择 Podman 时最后一个参数改为 `podman`。不指定允许擦除冲突包的选项。自动确认可能导入软件源密钥。请先核实来源。

```text
/usr/bin/pkexec --disable-internal-agent /usr/bin/dnf5 install --assumeyes moby-engine
```

[pkexec](https://www.freedesktop.org/software/polkit/docs/latest/pkexec.1.html) 使用桌面授权代理，禁用内置文字代理。授权失败、拒绝授权或代理不可用时，不会自动改用 sudo 或重试。

### 缺少可信 pkexec 时使用 Konsole

如本机具备可信的系统包管理器、Konsole、sudo 和可识别的本地图形会话，确认后仅运行一条命令。请先确保具有 sudo 权限，APT 用户还要确认索引已更新。以下为 Docker 示例，Podman 只替换最后一个参数。两行分别适用于 APT 和 DNF5。

```text
/usr/bin/konsole --builtin-profile --separate --hold -e /usr/bin/sudo -- /usr/bin/apt-get install --no-remove docker.io
/usr/bin/konsole --builtin-profile --separate --hold -e /usr/bin/sudo -- /usr/bin/dnf5 install moby-engine
```

按 [KDE 命令行手册](https://docs.kde.org/stable_kf6/en/konsole/konsole/command-line-options.html) 使用内置配置、独立进程并保留窗口。[Debian 13 的 Konsole](https://packages.debian.org/en/trixie/konsole) 对应的[上游实现](https://github.com/KDE/konsole/blob/v25.04.2/src/Application.cpp) 将 `-e` 后的程序和参数直接传入会话。Forehold 不运行 Shell、脚本或密码助手。[sudo](https://manpages.debian.org/trixie/sudo/sudo.8.en.html) 在该终端进行授权，Forehold 不读取终端输入或输出。不会传入自动确认参数，但 sudo 授权可能已缓存，包管理器也可能无需提示就开始安装。只在可信桌面和终端中继续。

仅接受常见的 Wayland 会话（`/run/user/数字` 和 `wayland-数字`）或本机 X11 显示（如 `:0`、`:0.0`）。预览不连接显示服务。Ubuntu 22.04 的[旧版 Konsole](https://github.com/KDE/konsole/blob/v21.12.3/src/Application.cpp) 缺少内置配置选项，不提供此途径。缺少必要程序或会话时仅提示联系本机管理员手动安装。终端启动失败或被提前关闭时也不要推断安装结果。

Konsole 需要绝对路径形式的 `HOME`，供 [KDE 配置](https://github.com/KDE/kconfig/blob/master/src/core/kconfig.cpp)解析用户路径。若 `HOME` 缺失、为空或为相对路径，或 `XAUTHORITY` 非空且为相对路径，则仅提供手动指引。X11 会话下，`XAUTHORITY` 未设置或为空时不传此变量，由 [X11 客户端](https://www.x.org/archive/X11R7.5/doc/man/man7/X.7.html)使用默认的 `$HOME/.Xauthority`。Wayland 会话不传 `XAUTHORITY`。启动前再次核对 `HOME` 和所选显示服务的参数，如有变化须重新预览并确认。

### 信任和连接

每步重新核对系统、程序路径和所选授权方式。终端方案还会比对图形会话参数。Linux 通过 statx 拒绝符号链接、非 root 所有、组或其他用户可写的程序和上级目录。依赖系统管理员保护系统目录、挂载、软件源、密钥和包管理器配置。没有固定版本、文件哈希或镜像站。包管理器可能升级依赖、运行维护脚本、启用服务或变更网络规则。

- Docker 用户请核对 docker.service 状态和 /run/docker.sock 权限。必要时请管理员启动服务。[docker 组可获得 root 级权限](https://docs.docker.com/engine/install/linux-postinstall/)。Forehold 不加组、不调整套接字权限。
- Podman 用户请检查从属 UID/GID，按 [Podman 服务文档](https://docs.podman.io/en/latest/markdown/podman-system-service.1.html) 自行运行 `systemctl --user start podman.socket`。选择本用户的 `$XDG_RUNTIME_DIR/podman/podman.sock` 实际绝对路径。
- 当前 [RuntimeClient.Handshake](../src/Forehold.Runtime/RuntimeClient.cs) 要求 Docker API 与 1.41 至 1.47 有交集，原生 Podman 要求 Libpod API 5.x。[Debian 12](https://packages.debian.org/bookworm/podman) 和 [Ubuntu 24.04](https://packages.ubuntu.com/en/noble/podman) 默认提供 Podman 4.x，[Ubuntu 22.04](https://packages.ubuntu.com/jammy/podman) 为 3.x，Fedora 45 已有 6.x。这些版本不符合原生连接要求。安装前核对实际版本，不保证可连接。

## Windows 和 macOS

以下步骤用于另行安装引擎。Windows 管道和 macOS 套接字互操作尚需真机验证。使用 [Web 版](web.md#release-bundles)时，请在服务端配置引擎。

### 打开官方指南

在「添加连接 → 引擎与集群」中选择「Docker」或「Podman」，点击对应的本机安装按钮。先核对虚拟化、磁盘空间、权限和 API 版本。使用 Windows 的 WSL 2 后端前请先完成 WSL 2 配置。

点击指南按钮（如「打开 Docker Windows 安装指南」）后，Forehold 才会请求系统浏览器打开对应的固定 HTTPS 地址。可先选中网址或点「复制链接」。如果系统拒绝或取消打开，请手动在浏览器中访问下表地址。若剪贴板不可用，请选中文本手动复制。浏览器接受请求或复制成功都不能证明安装完成。

| 引擎 | macOS | Windows |
| --- | --- | --- |
| Docker Desktop | [Mac 安装指南](https://docs.docker.com/desktop/setup/install/mac-install/) | [Windows 安装指南](https://docs.docker.com/desktop/setup/install/windows-install/) |
| Podman | [macOS 安装指南](https://podman.io/docs/installation#macos) | [Windows 安装指南](https://podman.io/docs/installation#windows) |

### 选择一种安装方式

建议按官方指南自行下载安装器，核对来源、签名、许可和订阅要求。手动方案没有待执行命令。Forehold 不下载安装器、不启动终端、不执行脚本或命令、不代为接受许可。关闭对话框无法撤销在其他程序中执行的操作。

也可以核对以下备选命令。点「复制命令」只复制该行。请在自己的终端中复核后再决定是否执行，已安装时无需重复安装。

- macOS 可自行核对 Homebrew 社区的 [Docker Desktop cask](https://formulae.brew.sh/cask/docker-desktop) 或 [Podman formula](https://formulae.brew.sh/formula/podman)，对应命令为 `brew install --cask docker-desktop` 或 `brew install podman`。Podman 建议优先使用官方安装包。
- Windows 的 Podman 可先核对 [App Installer](https://learn.microsoft.com/en-us/windows/package-manager/winget/)、[WinGet 选项](https://learn.microsoft.com/en-us/windows/package-manager/winget/install)、[社区清单](https://github.com/microsoft/winget-pkgs/blob/master/manifests/r/RedHat/Podman/5.7.1/RedHat.Podman.installer.yaml) 和本机软件源，再考虑 `winget install --id RedHat.Podman --exact --source winget --no-upgrade --interactive`。
- Windows 的 Docker Desktop 只提供官方指南。[WinGet 清单示例](https://github.com/microsoft/winget-pkgs/blob/master/manifests/d/Docker/DockerDesktop/4.98.0/Docker.DockerDesktop.installer.yaml) 包含自动接受许可的参数。

### 核对端点并另行连接

1. 自行启动 Docker Desktop，在「添加连接 → 按产品连接」中选择「Docker Desktop」，核对标题「Docker Desktop · Docker API」。macOS 请核对 [`~/.docker/run/docker.sock`](https://docs.docker.com/desktop/setup/install/mac-permission-requirements/) 展开后的实际绝对路径。Windows 请核对[本机管道](https://docs.docker.com/desktop/troubleshoot-and-support/faqs/general) `npipe:////./pipe/docker_engine`。
2. Podman 用户请先核对虚拟机名称和 rootless / rootful 模式。仅在需要创建默认虚拟机时运行 `podman machine init`（会下载镜像），仅在已停止时运行 `podman machine start`。用 [`podman machine inspect`](https://docs.podman.io/en/latest/markdown/podman-machine-inspect.1.html) 核对端点，其他实例请指定实际名称。在「添加连接 → 按产品连接」中选择「Podman Machine」，核对标题「Podman Machine · Podman API」及「实例或配置档」。macOS 请填写 `ConnectionInfo.PodmanSocket.Path` 中的宿主机绝对路径。Windows 请将 `ConnectionInfo.PodmanPipe.Path` 中的 `\\.\pipe\` 前缀替换为 `npipe:////./pipe/`。在 Linux 或 macOS 上也可填写包含远端套接字路径的 SSH URI。没有对应端点时先检查机器配置。
3. 保存后，在[「核对目标」](remote-connections.md#核对目标)页复核实例、权限和地址，点击「连接」。连接后即可使用目标支持的[引擎写入](desktop-engine.md)、[实时日志和终端](container-io.md#容器日志和终端)。请核实桥接服务的所有者和实际引擎主机。Windows 管道和 macOS 互操作仍需在对应平台验证。安装页不会探测引擎、启动虚拟机或修改连接。

Windows 也可以从「连接方式与导入 → 命名管道」入口连接。请选择管道实际提供的 Docker 或 Podman API。原生 Podman 需要 Libpod API 5.x。未指定类型的旧管道连接默认按 Docker 处理。
