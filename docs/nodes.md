# 节点诊断与本机命令行工具

## Unix 桌面版

在「添加连接」中选择 CRI / CRI-O、containerd 或 Apple container。核实主机、套接字、命名空间和工具路径后连接。点击列标题可排序，拖动列边缘可调整列宽。筛选、排序和翻页使用现有快照，刷新时重新读取。

- CRI v1 显示运行时状态、沙箱、容器、镜像和用量。退出不一定表示失败，查看退出码及原因。
- containerd 可列出命名空间，选定后查看容器、任务和镜像。容器可能没有运行中的任务。
- nerdctl 和 macOS 的 Apple container 使用宿主命令行工具。请核实程序路径和运行账号。

## 在浏览器中查看节点

Web 在服务主机访问节点。请提供相应套接字、工具和权限。容器化部署需挂载实际套接字。读取失败表示数据未知。诊断内容可能包含敏感信息。

## Desktop guide in English

Choose **CRI / CRI-O**, **containerd** or **Apple container** in **Add connection**. Verify the actual host, socket owner, namespace and tool path before connecting. Click a column header to sort or drag its edge to resize it. Filtering, sorting and paging use the local snapshot. Refresh to fetch new data.

- **CRI v1** shows runtime health, sandboxes, containers, images and sampled usage. Check an exited container’s code and reason. CPU is cumulative core nanoseconds and memory is the working set.
- **containerd** can list namespaces. Select one to inspect containers, tasks and images. A container can exist without a running task.
- **nerdctl** and macOS **Apple container** use the host CLI. Verify the executable and account. These tools can access host files and credentials.

## Viewing nodes in a browser

Web uses sockets and tools on the service host. Supply the necessary paths and permissions there. Containerized deployments need the corresponding socket mounts. A failed read leaves that section unknown. Check diagnostic text for sensitive data before sharing.
