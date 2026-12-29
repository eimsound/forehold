# Compare a local Compose project

1. In **Projects**, select a Docker or Podman project and refresh the inventory if needed. This comparison is offline. Use the [file editor](desktop-editor.md) to change execution-host files.

2. Click **Choose local project…**, then **Choose…**. Pick one trusted UTF-8 `.yaml` or `.yml` file up to 256 KiB with a single Compose document. On Web, choose a file on the device running the browser. Check its size first because the browser picker may buffer the whole file.
3. Check the connection, project and filename. **Compare and pin** compares the file with the cached inventory. Forehold uses no paths from labels, runs no commands, follows no includes and uploads no file content. The source file stays unchanged.

**Shared service names** counts local service names also seen in the cache, out of the distinct local names recognized. Image comparisons use literal text. For example, `api:2` and `api:1` differ. Even identical names or tags cannot prove project ownership or image identity.

| Result | How to read it |
| --- | --- |
| Missing locally / Not observed | A name appears on only one side. A cached list cannot establish whether the deployment is complete. |
| Ambiguous | Definitions repeat or replicas report different image names. Up to two examples are shown. |
| Unknown | Variables, extensions, merges, missing fields or unsafe text prevent a reliable comparison. A dash marks unavailable text. |
| One-off | Known one-offs are counted separately and excluded. Unknown one-off status is flagged and can make matching image text inconclusive. |

The YAML may contain secrets. Edit a temporary copy and use **Export YAML** to keep it (up to 256 KiB). Choose a private folder or check the browser download. Edits leave the comparison unchanged.

Closing the dialog discards unsaved edits. The pin keeps only counts and a file fingerprint for this selection. Unpin, choose a different file, leave the project or close the workspace to clear them. Select the file again to repeat the check.

# 核对本地 Compose 工程

1. 在「项目」中选择 Docker 或 Podman 工程。按需刷新清单。本地对比离线进行。修改执行主机上的文件请用[编辑器](desktop-editor.md)。

2. 点击「选择本地工程…」再点「选择…」。请选择一份可信的 UTF-8 `.yaml` 或 `.yml` 文件，只含一个 Compose 文档，大小不超过 256 KiB。网页版从浏览器所在设备选取文件。浏览器可能先缓冲整个文件，请先检查大小。
3. 确认连接、项目和文件名，点击「核对并绑定」与缓存清单比较。核对不使用标签路径，不执行命令，不读取引用文件，不上传文件内容，原文件保持不变。

「同名服务」显示缓存与本地同名的服务数及本地已识别的服务名总数（去重）。镜像仅比较字面名称。例如 `api:2` 和 `api:1` 不同。名称或标签相同也无法证明工程归属或镜像身份。

| 结果 | 含义 |
| --- | --- |
| 本地未列出 / 未观察到 | 只有一侧有该名称。缓存清单无法证明部署是否完整。 |
| 多义或冲突 | 定义重复，或副本报告不同镜像名。最多显示两个示例。 |
| 未知 | 变量、扩展、合并、字段缺失或文本不安全，无法可靠核对。横线表示没有可显示的值。 |
| 一次性运行 | 已知的一次性运行单独统计，不参与服务核对。标记未知时会另行注明，即使镜像名相同也可能显示「未知」。 |

YAML 可能含有密钥。编辑只影响临时副本，核对结果仍对应原文。若需保留修改，请点击「导出 YAML」（上限 256 KiB）。桌面版请选择私密目录，网页版请检查浏览器下载。

关闭对话框会丢弃未保存的修改。当前选择的绑定只保留统计和文件指纹。解除绑定、另选文件、离开项目或关闭工作区即可清除。再次核对时需重新选择文件。
