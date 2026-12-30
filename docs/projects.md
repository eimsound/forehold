# Projects and ports · 项目与端口

## Desktop and Web

**Group by Compose** is on by default in **Containers**. Use the arrow to collapse a group or select its name to see all observed members. Filtering hides unrelated rows while group totals still cover the full snapshot. Groups use `com.docker.compose.project` or, if absent, `io.podman.compose.project`. Containers without a recognized project name stay ungrouped.

- Search for `8080` to match text, published host ports and container ports, including numbers inside port ranges. Use `host:8080` for published ports only, or `host:53/udp` to specify a protocol. These filters also work in **Compose**.
- The **Ports** column shows published addresses and marks container ports with no observed publication as **Exposed only**. Use **Choose columns** to split them into separate columns. Open a container for all mappings. Neither field verifies a listening process or a local forward. A loopback address can belong to a VM or a remote engine.
- In project details, services with non-running or unhealthy members come first. Select a member to open its container. Counts describe observed containers. Project attention counts also include unknown states and stopped jobs that may have completed normally. Replica numbers come from labels. One-offs and members with unknown one-off status have separate counts. Open the container summary to check the label. Search for `one-off` to find labeled one-offs.
- Use the [log dock](logs.md) to choose members explicitly. Management hints such as systemd, Pod and Compose can overlap. Check the responsible manager before acting.

**Compose** starts with the container snapshot. Choose **Read networks & volumes** to also find names that appear only on those resources. A dash means the source was unread or unavailable. Check the read status above the table. Refreshing or leaving Compose clears these additional observations. Missing containers do not prove that a project was deleted.

Check the actual engine and project files independently of labels. Use [Edit YAML](desktop-editor.md) for files on the execution host and [project actions](compose-actions.md) to deploy.

## 桌面版和网页版

「容器」默认启用「按 Compose 分组」。点击箭头折叠分组，点击项目名称查看所有已观察到的成员。筛选会隐藏不匹配的行，分组统计仍基于完整快照。分组使用 `com.docker.compose.project`，缺少时使用 `io.podman.compose.project`。无法识别项目名的容器单独列出。

- 搜索 `8080` 会匹配文本、已发布的主机端口和容器端口，包括端口范围内的数字。用 `host:8080` 仅查发布端口，用 `host:53/udp` 指定协议。「Compose」也支持这些筛选。
- 「端口」显示引擎报告的地址和对应容器端口，未观察到发布映射的端口标为「仅容器内」。点击「选择列」可将两类端口分列显示，打开容器可查看全部映射。两者都无法确认监听进程或本机转发。回环地址可能属于虚拟机或远端引擎。
- 项目详情优先列出有成员未运行或健康检查异常的服务。点击成员打开容器。计数仅包括已观察到的容器。「需要关注」也包括状态未知的容器和可能正常结束的任务。副本序号来自标签。一次性成员和标记未知的成员分别统计，点击容器可在摘要中查看标记。搜索「一次性」可查找带此标记的成员。
- 通过[日志面板](logs.md)手动选择成员。systemd、Pod 和 Compose 等管理线索可能同时出现，操作前请核对实际管理者。

「Compose」默认使用容器快照。点击「读取网络和卷」还可查找仅出现在这些资源上的项目名。横线表示尚未读取或读取失败，表格上方显示读取结果。刷新或离开「Compose」会清除这些补充信息。没有观察到容器无法证明工程已删除。

请在标签之外核实实际引擎和工程文件。[编辑 YAML](desktop-editor.md) 使用执行主机上的文件，[项目操作](compose-actions.md)可部署修改。
