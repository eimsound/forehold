# 对比容器 / Compare containers

## 桌面版与 Web 版

1. 在 Docker 或 Podman 容器详情中打开「检查」或「环境」。在 Kubernetes 中选择 Pod，打开「摘要」下的「详情」。
2. 点击「对比容器」。核对容器名称，选择「固定到 A」。Pod 中的普通容器和初始化容器可以分别选择。
3. 关闭对话框，在同一工作区或同时打开的另一个工作区中选择第二个容器。再次打开「对比容器」，选择「固定到 B」。重新固定会替换该侧的内容。点击列标题旁的 × 可取消固定这一侧。
4. 可按字段名或值搜索。「不同」列出已确认的差异，「待核实」列出证据不全或无法直接比较的行。

固定的内容不会自动更新。要比较新数据，请在读取后重新固定。对比只使用已读取的信息，不会刷新、拉取日志或更改配置。请核对连接 ID、会话代次、容器 ID 或 Pod UID、执行标识和 UTC 时间。固定时间可能晚于读取时间。无法确认执行实例或 Pod 数据已过期时，请手动刷新并重新选择。关闭工作区、断开连接、授权失效或发现实例被替换后，相关固定项会清除。独立启动的应用和不同浏览器标签页不共享固定项。

- 镜像引用相同不能证明镜像相同。只有摘要类型和已知平台（含变体）一致时才能比较摘要。索引、清单、配置摘要不可混用。Pod 报告的镜像 ID 单独展示。
- 「仅 A」或「仅 B」表示完整集合中的单侧条目。「未知」可能代表信息不全。环境变量按可读取的 `KEY=VALUE` 对比。请分别核对主机范围、发布端口和挂载。远端回环地址属于远端主机，Pod 卷名只在该 Pod 内有效。
- 要查看日志摘录，请先在 Pod「日志」中读取该容器的当前日志，再返回「摘要」固定。摘录最多显示当前实例有效快照的最后四行。摘录可能包含明文凭据。引擎日志可能跨多次重启，因此不显示。分享前请自行检查。

## Desktop and Web

1. Open **Inspect** or **Env** for a Docker or Podman container. For a Kubernetes Pod, open **Summary** and select **Facts**.
2. Choose **Compare containers**, check the container name and select **Pin A**. Regular and init containers have separate controls.
3. Close the dialog. Select a second container in this workspace or another active workspace in the same app. Open **Compare containers** and select **Pin B**. Pin again to replace a side or click the × in its column header to clear it.
4. Search for a field or value. **Different** shows confirmed differences. **Unverified** shows rows with incomplete or incompatible evidence.

Pins stay fixed. To compare newer readings, pin each side again after refreshing. Comparison uses existing observations. It makes no requests or configuration changes. Check the profile ID, session generation, container ID or Pod UID, execution ID and UTC times. Pin time can be later than the read. If the attempt is unavailable or the Pod data has expired, refresh and reselect. Closing the workspace, disconnecting, losing authorization or observing a replacement clears affected pins. Independent app instances and browser tabs have separate pins.

- Matching references cannot prove image identity. Compare digests only for the same kind and known platform, including variants. Index, manifest and configuration digests are distinct. The Pod image ID appears separately.
- **A only** and **B only** require two complete sets. **Unknown** can mean incomplete data. Environment entries show available `KEY=VALUE` pairs. Check host scopes before interpreting published ports or mounts. Remote loopback belongs to the remote host. Pod volume names are scoped to that Pod.
- For a log excerpt, open the Pod’s **Logs**, read the current attempt, then return to **Summary** and pin it. Only a fresh snapshot of that attempt can supply an excerpt of up to four lines. Excerpts can contain raw credentials. Engine logs can span restarts and are omitted. Review excerpts before sharing.
