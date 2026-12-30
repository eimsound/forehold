# Watch for changes · 检查变化

## Desktop and Web

Open a Kubernetes resource list. Forehold reads that kind in the selected scope once, then asks Kubernetes for changes starting at the list’s version. **Live** means the subscription is active. Updates cover the whole list, including rows hidden by the filter or on another page. Searching, sorting and paging stay local.

- **Switch kinds or namespaces** to stop the previous watch immediately. Other sidebar entries and related resources stay idle.
- **Namespaces** load the first time you open the namespace list or its selector. They share one watch for the cluster session, even in a hidden workspace. If listing is denied, enter a known namespace and press Enter.
- **Switch workspaces** and the old workspace keeps its watch for 30 seconds. Return within that window to reuse it. After that, Forehold closes the stream and resumes from the last applied version when you return. Closing a workspace ends its watch immediately.
- **Review a change** using a fresh selection. Updates never transfer a selection to a replacement object with the same name. A live list does not extend the 30-second window for actions. Choose **Refresh to act** when prompted and verify the target again.

Kubernetes must allow both `list` and `watch` in the selected scope. Web uses [same-origin HTTPS and WSS](web-streams.md).

If you see **Watch denied · manual refresh**, use **Refresh list**. Metrics and lists without a usable version also need manual refresh. After a temporary interruption or rate limit, Forehold waits before resuming. If Kubernetes has discarded the required version, Forehold reloads the active list. Automatic recovery is limited to once per 30 seconds for that view. If the list stays expired, refresh it manually.

## 桌面版和网页版

打开 Kubernetes 清单时，Forehold 先读取当前范围内的这一种资源，再从清单的版本开始接收变化。看到「实时更新」就表示订阅已建立。其他页和筛选隐藏的行也会更新。搜索、排序和翻页都在本地完成。

- **切换资源类型或命名空间**会立即停止上一次订阅。侧栏里的其他资源和详情里的关联资源不会各自建立订阅。
- **命名空间**在首次打开命名空间页或选择器时加载。两处共用一份清单，切页或切换工作区后仍会持续监听，直到集群会话结束。如果没有列举权限，可以直接输入已知名称并按 Enter。
- **切换工作区**后，原工作区的订阅保留 30 秒。期间切回来可直接复用。超过 30 秒后，Forehold 关闭订阅，等你返回时从上次已应用的版本继续。关闭工作区会立即停止订阅。
- **执行操作**前请核对对象。同名对象被替换时，选中项不会自动指向新对象。实时更新不会延长操作所需的 30 秒有效期。看到「刷新后操作」时，请点击刷新并重新核对目标。

Kubernetes 账号需要在所选范围内拥有 `list` 和 `watch` 权限。网页版通过[同源 HTTPS 和 WSS](web-streams.md) 访问。

看到「无监视权限 · 手动刷新」时，请点击「刷新清单」。指标和没有可用版本的清单也需要手动刷新。连接中断或请求受限时，Forehold 会等一段时间再尝试续接。如果服务器已清理所需的版本，Forehold 会重新读取当前清单。同一视图每 30 秒最多自动重新读取一次。如果仍提示过期，请手动刷新。
