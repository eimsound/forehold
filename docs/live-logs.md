# Live container logs · 实时容器日志

## Pods on Desktop and Web

Select a running regular container with a known runtime ID and restart count. Open **Current** in the [log dock](logs.md) and choose **Live…**. Check the Pod UID and container attempt. Previous and init container logs use snapshots. See [Pod streams](pod-streams.md).

## Docker and Podman on Desktop and Web

Press **L** on a running container or select up to four project replicas. Choose **Live…** after the snapshot loads. Check the engine and execution IDs. Each replica uses one [Web stream](web-streams.md) slot.

Live collection replaces the snapshot. **Follow** controls scrolling. **Pause collection** discards incoming lines until resumed. Switching tabs keeps collecting. **Stop** ends collection. Gaps are possible, and a replacement requires a new selection.

Logs are unmasked. Check copied text for credentials. A tab shares 2,000 lines and 262,144 UTF-16 code units across its sources. Busy sources can displace older lines.

## 桌面版和网页版 Pod 日志

选择运行中的普通容器，核对 Pod UID、容器运行时 ID 和重启次数。在[日志面板](logs.md)中打开「当前」，点击「实时…」。上次实例和初始化容器使用快照。参见 [Pod 流](pod-streams.md)。

## 桌面版和网页版 Docker 与 Podman 日志

在运行中的容器上按 **L**，或选择最多四个项目副本。快照加载后点击「实时…」，核对引擎和执行标识。每个副本占用一个 [Web 流](web-streams.md)名额。

实时采集替换快照。「跟随」控制滚动。「暂停采集」会丢弃暂停期间的日志。切换标签仍会采集，点击「停止」结束。日志可能有间断，实例更换后需重新选择。

日志原样显示，复制前请检查凭据。一个标签内各来源共用 2,000 行和 262,144 个 UTF-16 代码单元的容量，繁忙来源可能挤掉较早的行。
