# Kubernetes 资源导航与排查

[English](#kubernetes-navigation-and-diagnostics)

## 查找自定义资源

连接后展开侧栏的「自定义资源」，再展开 API 组。若组有多个版本，请展开所需版本。选择类型即读取清单。请先核对当前范围。若资源需要命名空间且尚未选定，界面会提示选择。也可从底部「API 组 / CRD」搜索并刷新。发现结果只说明服务器提供了该类型，读取权限以实际请求为准。

## 从摘要追踪问题

选择一行即可查看已有信息。切换摘要中的标签页不会请求集群。点击「读取」或「刷新」只请求按钮上标明的一种资源，范围限于当前对象的命名空间，即使原清单显示所有命名空间也是如此。

- 在「详情」查看副本数、控制器条件和容器退出信息。在「引用」查看所有者、控制器、事件对象或端点目标。仅有名称时，链接只打开筛选清单。无法确定资源类型或范围的引用不可跳转。
- Deployment 副本不足时，在「下属」依次读取 ReplicaSet 和 Pod。展开各组查看按控制器 UID 关联的 Pod。点击异常 Pod 核对重启次数、退出原因和事件。有日志权限且观察到重启时，可在「日志」中选择上次实例。
- 「网络」仅根据摘要中保留的部分标签匹配 Service 和 Pod，结果可能不完整或包含误匹配。即使没有选择器，也能按服务名称标签查找 EndpointSlice。若切片的 Service 属主与当前服务不符，该切片会被排除。打开切片核对就绪数与目标引用，不能从就绪总数判断某个目标是否就绪。从 Deployment 或 ReplicaSet 查询切片前，须先在「下属」读到匹配的 Pod。也可直接从 Pod 按目标 UID 查询切片。
- 在「事件」读取引用当前对象 UID 的事件。事件历史有限。权限被拒或读取失败时，结果未知。旧快照会标记过期，请刷新后再跳转。

使用后退和前进恢复范围、筛选、排序、分页和摘要标签。跨清单返回时可能重新读取该清单。仅在新鲜快照中找到名称、命名空间和 UID 都相符的对象时才恢复选中。相关清单、日志和操作预览不会自动重放。

## Kubernetes navigation and diagnostics

After connecting, expand **Custom resources**, then an API group. For a group with multiple versions, expand the version you need. Check the current scope before selecting a type. Selection loads the list immediately unless a required namespace scope is still unset. The **APIs / CRDs** picker also supports search and refresh. Discovery alone does not establish read access.

Selecting a row or switching Summary tabs uses the current snapshot. Each **Load** or **Refresh** button requests one resource type in the selected object's namespace, even from an all-namespaces list.

- **Facts** shows projected counts, conditions and container exits. **Links** lists owners, controllers, Event subjects and endpoint targets. Name-only links open a filtered list. Unresolved types or scopes cannot be followed.
- If a Deployment has too few ready replicas, open **Children**. Load ReplicaSets, then Pods. Expand a set to see Pods matched by controller UID. Open an affected Pod to check restart counts, exit reasons and Events. Where logs are allowed and a restart was observed, use **Logs** to inspect the previous attempt.
- **Network** matches Services and Pods using only the labels retained in the summary. Matches may be incomplete or include unrelated Pods. Even without a selector, a Service can find EndpointSlices by service-name label. A conflicting Service owner excludes the slice. Open a slice to check ready counts and target references. The total cannot identify which targets are ready. From a Deployment or ReplicaSet, first load matching Pods under **Children**. You can also look up slices directly from a Pod by target UID.
- **Events** shows limited history matched by object UID. Denied or failed reads leave the result unknown. Refresh stale snapshots before following links.

Back and Forward restore scope, filter, order, page and Summary tab. Returning across lists can request the destination list again. Selection requires the same namespace, name and UID in a fresh snapshot. Related lists, logs and action previews require a new request.
