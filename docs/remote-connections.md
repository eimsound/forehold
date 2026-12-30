# Desktop engine connections

Click **+** to open **Add connection**. Web connects from the service host.

- **Engines & clusters** — For a direct connection choose **Docker** or **Podman**. Enter a **Connection name** and the absolute **Unix socket path** on this computer. Choose **Save** to connect.
- **Connect by product** — Choose the product that exposes your VM’s endpoint. Check which API your instance actually serves.
- **Transport & import** — Choose **SSH**, **Mutual TLS** or **Named pipe** to enter a destination, or **Import JSON** to review a saved connection.

## Choose a product

The first API listed opens by default. Check the dialog title, for example **Docker Desktop · Docker API**. For Lima and WSL, select **Docker** or **Podman** in the form.

| Product | APIs in picker order |
| --- | --- |
| Docker Desktop, Kiri, OrbStack | Docker / Kubernetes |
| Colima, Rancher Desktop | Docker / containerd / Kubernetes |
| Podman Machine | Podman |
| Lima | Docker / Podman / containerd |
| WSL | Docker / Podman |

When adding a connection, look under **Switch API** for **Kubernetes** or **containerd** where listed. These open separate setup pages for [kubeconfig import](desktop-kubernetes.md#kubernetes-on-desktop) or [node diagnostics](nodes.md#desktop-guide-in-english). Verify the destination for each connection. **Import JSON** on a product page opens the same metadata picker as **Transport & import → Import JSON**. The selected file entry supplies the endpoint.

For a Docker or Podman VM connection, start the VM yourself and check **Instance / profile**. In **Unix / npipe**, enter the absolute socket path exposed on the Linux or macOS host (or its `unix:///` URI). On Windows, enter a full `npipe:` URI. Podman Machine labels this field **SSH / Unix / npipe** and also accepts an SSH URI with a remote socket on Linux or macOS. Check the remote UID and identity file before using SSH.

## Add a transport or import JSON

- Choose **SSH**, **Mutual TLS** (mTLS) or **Named pipe** and select the API explicitly. SSH defaults to port 22. For a Windows pipe, enter a single name such as `docker_engine` or the full `npipe:////./pipe/docker_engine` URI. Strip the `\\.\pipe\` prefix from a Windows path.
- For **Import JSON**, choose **Docker context** or **Podman**, enter the absolute path to one trusted local metadata file and select **Preview**. Use Docker context `meta.json` or a context inspect JSON array, or Podman `podman-connections.json` or a connection list JSON array. Use a regular local file up to 2 MiB with at most 1,024 entries. Never supply a registry login file. A malformed entry can prevent preview of the whole file.
- Select one entry and check its original name and address. For TCP (explicit port required) or HTTPS, supply the three absolute PEM paths or leave them all blank to save a disconnected reference. Edit it to supply the files before connecting. A TLS directory hint does not select files. Replace entries that disable certificate verification.

For product, transport and imported profiles, **Display name** is optional. Check the endpoint before saving a new profile. Forehold connects automatically. The rail groups **K8s** first, then **Engines** and **Nodes**. Right-click a connection or open **Settings → Connections** to rename, replace or remove it. Changing display metadata keeps active sessions running. Removal leaves the source files and engine untouched.

## Review the destination

1. Verify the displayed Docker or Podman API. For a trusted Docker context or Podman connection, check the saved endpoint as well as the name. The profile captures the selected entry. Changing the default context will leave it unchanged.
2. Check the host, user, port, socket and any identity or certificate paths before connecting. Keep those files in trusted local directories. A profile stores references. It cannot protect files from replacement. Keep secrets out of names and addresses.
3. Selecting the engine loads its inventory. If the connection fails, choose **Retry** or **Edit**. Recheck the endpoint if a VM is rebuilt or its runtime changes.

## Engine operations and peer verification

Check the actual engine identity, SSH host key, TLS certificate or pipe owner. Socket access can confer host administration rights. Use [engine actions](desktop-engine.md), [live logs](live-logs.md) and [terminals](logs.md) directly after connecting. Controllers may reconcile your changes. [Compose](compose-actions.md) uses the execution host’s files and CLI. Verify its destination independently.

## Connection requirements

| Transport | What to check |
| --- | --- |
| Docker over SSH | System OpenSSH and the fixed remote command `docker system dial-stdio`. Imported Docker SSH URIs cannot specify a socket path. Verify the Docker environment for that remote account. |
| Podman over SSH | Linux or macOS client, OpenSSH Unix socket forwarding on both ends and an explicit remote socket such as `/run/user/1000/podman/podman.sock`. Check the actual UID and socket permissions. The remote path is limited to 103 characters. Enter an optional identity file by absolute local path. |
| Mutual TLS | HTTPS origin, trusted PEM CA, client PEM certificate and matching unencrypted PEM key. The server must require client authentication. Revocation checks are unavailable. Imported TCP addresses require explicit matching TLS settings. Plain HTTP and skipping certificate checks are unsupported. |
| Named pipe | Windows only. Select an existing local pipe such as `npipe:////./pipe/docker_engine` and the matching API. |

Forehold calls the execution host’s `ssh`. Check its config, aliases, jump hosts, agent and known hosts under the account that runs Forehold. Verify the destination host key independently. Set up noninteractive credentials before connecting.

# 桌面版引擎连接

点击「+」打开「添加连接」。网页版从服务主机连接。

- **引擎与集群**　直连时选择「Docker」或「Podman」，填写「连接名称」和本机的「Unix 套接字路径」（绝对路径）。核对后点击「保存」即可连接。
- **按产品连接**　选择提供虚拟机端点的产品，核对该实例实际提供的 API。
- **连接方式与导入**　选择「SSH」「双向 TLS」或「命名管道」填写目标，也可选择「导入 JSON」核对已有连接。

## 选择产品

默认打开排在首位的 API。请核对弹窗标题，例如「Docker Desktop · Docker API」。Lima 和 WSL 可在表单中选择「Docker」或「Podman」。

| 产品 | 按界面顺序列出的 API |
| --- | --- |
| Docker Desktop、Kiri、OrbStack | Docker / Kubernetes |
| Colima、Rancher Desktop | Docker / containerd / Kubernetes |
| Podman Machine | Podman |
| Lima | Docker / Podman / containerd |
| WSL | Docker / Podman |

添加连接时，若产品列出 Kubernetes 或 containerd，可在「切换 API」处点击对应按钮，分别打开[导入 kubeconfig](desktop-kubernetes.md)或[节点诊断](nodes.md)页面。请分别核对各连接目标。产品页的「导入 JSON」与「连接方式与导入」下的同名按钮打开同一元数据选择页，端点取自文件中的选中项。

连接虚拟机中的 Docker 或 Podman 时，请自行启动虚拟机并核对「实例或配置档」。在「Unix / npipe」中，Linux 或 macOS 填写宿主机上暴露的套接字绝对路径或对应的 `unix:///` URI，Windows 填写完整的 `npipe:` URI。Podman Machine 的此栏标为「SSH / Unix / npipe」。Linux 或 macOS 上还可在此填写包含远程套接字的 SSH URI，请核对远端 UID 和身份文件。

## 指定连接方式或导入 JSON

- 选择「SSH」「双向 TLS」或「命名管道」，再核对 API 类型。SSH 默认端口为 22。Windows 管道可填单段名称（如 `docker_engine`）或完整的 `npipe:////./pipe/docker_engine`。使用 Windows 路径时请去掉 `\\.\pipe\` 前缀。
- 选择「导入 JSON」，选择「Docker context」或「Podman」，填写可信本机元数据文件的绝对路径后点击「预览」。可使用 Docker 上下文的 `meta.json` 或 context inspect 的 JSON 数组，也可使用 Podman 的 `podman-connections.json` 或连接列表 JSON 数组。请使用不超过 2 MiB 的普通本机文件，最多 1,024 项。请勿提供镜像仓库登录文件。单项格式错误可能导致整个文件无法预览。
- 选择一项，核对原名和地址。TCP（须指定端口）或 HTTPS 需填写三个 PEM 文件的绝对路径，也可全部留空保存，连接前再编辑补全。不会根据 TLS 目录提示自动选取文件。请替换跳过证书验证的条目。

按产品、连接方式或导入添加档案时，「显示名称」可留空。保存新档案前请核对目标，保存后会自动连接。侧栏依次列出集群、引擎和诊断。右键点击连接，或打开「设置 → 连接」，可改名、更换引用或移除。修改显示信息不会中断已有会话。移除档案会保留源文件和引擎。

## 核对目标

1. 核对显示的 Docker 或 Podman API。从可信的 Docker 上下文或 Podman 连接导入时，同时核对名称和端点。档案保存选中项的快照，切换默认上下文不会改变档案。
2. 连接前核对主机、用户、端口、套接字以及身份文件和证书的路径。档案只保存引用，无法防止文件被替换。请使用可信的本机目录，名称和地址中不要填写密钥或密码。
3. 选中引擎会自动加载清单。连接失败时可选择「重试」或「编辑」。虚拟机重建或切换运行时时，请重新核对端点。

## 引擎操作与对端验证

核对实际引擎身份、SSH 主机密钥、TLS 证书或管道所有者。套接字可能赋予主机管理权限。连接后即可使用[引擎操作](desktop-engine.md)、[实时日志](live-logs.md)和[终端](logs.md)。控制器可能覆盖你的修改。[Compose](compose-actions.md) 使用执行主机的文件和命令行工具，请单独核对目标。

## 连接条件

| 传输方式 | 需要核对的内容 |
| --- | --- |
| Docker SSH | 系统 OpenSSH 和固定远端命令 `docker system dial-stdio`。导入的 Docker SSH URI 不能指定套接字路径。请确认远端账号使用的 Docker 环境。 |
| Podman SSH | 客户端为 Linux 或 macOS，两端支持 OpenSSH 的 Unix 套接字转发。明确指定远端套接字，例如 `/run/user/1000/podman/podman.sock`。核对实际 UID 和访问权限。远端路径最多 103 个字符。可填写本机身份文件的绝对路径。 |
| 双向 TLS | HTTPS 根地址、可信的 PEM 格式 CA、客户端证书及匹配的未加密 PEM 私钥。服务端需强制验证客户端证书。暂不检查吊销状态。导入 TCP 地址后需明确配置匹配的 TLS 参数。不支持明文 HTTP 或跳过证书验证。 |
| 命名管道 | 仅限 Windows。选择已有的本机管道，例如 `npipe:////./pipe/docker_engine`，并核对 API 类型。 |

Forehold 调用执行主机的 `ssh`，沿用相应账号的配置、别名、跳板、密钥代理和已知主机记录。连接前请独立核实主机密钥并配置非交互凭据。
