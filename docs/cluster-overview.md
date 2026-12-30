# Kubernetes 概览与扩缩容核实

[English](#kubernetes-overview-and-scale-checks)

## 按命名空间排查

首次连接集群时会打开概览。选定单个命名空间后，概览会自动读取 Deployment、事件和 Pod 摘要。点击左下角的连接状态，可核对集群、用户、服务器、配置指纹和当前上下文。

1. 选择一个命名空间。可手输已知名称。若网页版限定了命名空间，只能使用该范围。「所有命名空间」下请先切换到单个命名空间。
2. 在「资源摘要」中点击一种资源。每次只请求该命名空间的一种资源。拒绝访问时会显示错误，其他资源仍可单独读取。只返回元数据的类型无法判断健康状态。
3. 「Deployment 就绪」统计就绪副本数达到或超过期望值的 Deployment，缺少任一数值时计为未知。可用副本不足的部署仍可能出现在「需要关注」。统计基于完整快照，不受清单筛选影响。同一资源即使有多个异常也只计一次。仅处于 Pending 状态的 Pod 不计为异常。横线表示没有数据。事件按 Warning 记录计数，单条记录可能重复发生多次。历史有限。
4. 「需要关注」每种资源最多显示 128 条，标题显示异常总数，超出上限时也显示已展示数量。点击新鲜快照中的问题可打开对应资源。只有命名空间、名称和 UID 都一致时才会选中。点击顶部数字可打开该类型的清单。异常 Pod 和警告事件数量大于零时，打开清单会自动勾选「仅看异常」。当前清单可直接复用，若只剩摘要，打开时会读取一次清单。
5. 遇到 CrashLoopBackOff，可在 Pod 详情查看退出码、重启次数和事件。若已获日志权限且有重启记录，可在「日志」中查看上次实例。参见[资源导航与排查](related.md)。

快照 30 秒后过期。读取失败时，旧数据会标为过期。请核对上次成功和尝试时间，按需重新读取。点击「刷新摘要」会依次更新 Deployment、事件、Pod 以及本次概览已读取的其他资源。更换命名空间会清除该范围的概览统计。

## 提交后核实

选择刚读取的 Deployment，打开「扩缩容」，输入目标副本数并预演。需要对 `deployments/scale` 的读取和更新权限。核对 UID、修订版及当前、请求和服务端返回的副本数。缩容到零会中断服务。HPA 可能再次调整副本数。

上次请求已提交、结果未知或发生冲突时，在同一 Deployment 的「扩缩容」页点击「按 UID 核实」。每次只读取该 Deployment，不会重新提交。结果未知时不要重放。

分别核对提交结果、当前期望副本数、控制器观察到的代次，以及就绪、已更新和可用副本数。其他控制器也可能更改目标。数字一致不能证明业务可用。缺失字段保持未知。如果对象已替换或删除，请刷新清单并重新选择。

## Kubernetes overview and scale checks

The first connection opens **Overview**. With one namespace selected, Overview loads summaries for Deployment, Event and Pod resources. Click the status at the lower left to review the cluster, user, server, configuration fingerprint and context.

1. Choose one namespace. You can enter a known name manually. Web may lock the namespace. Switch from **All namespaces** to one namespace before loading snapshots.
2. Under **Resource summaries**, select a kind. Each request covers that kind in the selected namespace. A denial leaves other kinds available for separate requests. Metadata alone cannot establish health.
3. **Deployments ready** counts Deployments with at least as many ready replicas as desired. Missing counts are marked unknown. A ready Deployment can still appear under **Needs attention** if too few replicas are available. Counts cover the full snapshot, including rows hidden by list filters. Each affected resource counts once, even with multiple failures. Pending alone does not flag a Pod. A dash indicates missing data. Warning counts refer to Event records. A record can describe repeated occurrences, and history is limited.
4. **Needs attention** shows up to 128 examples per kind and the total number of issues. When the limit applies, it also shows the number displayed. Open an issue from a fresh snapshot to select the same namespace, name and UID. Select a top counter to open its list. **Pod issues** and **Warning events** open with **Issues only** checked when their count is positive. Forehold reuses the current list. If only a summary remains, opening the list requests it once.
5. For CrashLoopBackOff, check the Pod's exit code, restart count and Events. With log access and a recorded restart, open **Logs** and select **Previous**. See [resource navigation and diagnostics](related.md#kubernetes-navigation-and-diagnostics).

Snapshots become stale after 30 seconds. A failed read marks earlier values stale. Compare the last successful observation and attempt times and reload as needed. **Refresh summaries** updates Deployments, Events, Pods and any other kinds already read in this overview, one at a time. Changing namespaces clears the scoped counts.

### Verify a scale request

Select a Deployment from a fresh list, open **Scale**, enter the desired count and choose **Dry Run**. Kubernetes must allow reads and updates on `deployments/scale`. Check the UID, revision and current, requested and server counts. Scaling to zero can cause downtime. An HPA can adjust the count again.

For the last submitted, uncertain or conflicting request, use **Recheck by UID** on the same Deployment’s **Scale** tab. Each check only reads that Deployment. Never replay an uncertain submission.

Compare the submission outcome, current desired count, generation observed by the controller, and ready, updated and available counts separately. Other controllers can change the target. Matching counts cannot establish application health. Missing fields remain unknown. If the object was replaced or deleted, refresh the list and select again.
