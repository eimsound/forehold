# Forehold 桌面版 Kubernetes

## 导入与连接

在 [Ctrl+K](search.md) 中选择「导入 kubeconfig」，选择文件或输入路径。预览只列出候选配置。核对上下文、服务器和用户后连接。连接可运行配置指定的宿主 `exec` 凭据插件。若没有默认命名空间，请选择范围。连接后即可使用集群身份允许的操作。编辑[别名和头像](avatars.md)不会断开会话。

## 从未就绪的部署找到原因

1. 打开[概览](cluster-overview.md)，选定命名空间，读取 Deployment、Pod 和 Event。比较[期望、就绪和可用副本数](kube-fields.md)。
2. 在[下属](related.md)中沿 ReplicaSet 找到 Pod，核对 UID、容器重启次数、退出原因、事件和上次日志。
3. 查看 Service 的 EndpointSlice，检查就绪端点。当前清单会[接收更新](watch.md)。配置和日志原样显示，Secret 数据默认折叠，可一键展开。

## 变更与流

[编辑 YAML、创建、应用和删除](cluster-manifests.md)前核对目标。调节副本数时可先预演并按 UID 核实结果。HPA 可能再次修改副本数。「设置 → 通用 → 变更前确认」默认开启。缺少权限、插件或前置状态时，请查看操作旁的提示。

选择运行中的普通容器，按 **L** 查看[日志](pod-streams.md)，按 **S** 打开终端。转发前核对目标 Pod 和端口，优先使用回环地址。Web 在服务端转发，浏览器通过登录后的代理链接访问。

## Kubernetes on Desktop

### Import and connect

Choose **Import kubeconfig** from [Ctrl+K](search.md). Select a file or enter a path. Preview lists candidates without running plugins. Check the context, server and user. **Connect** can run configured `exec` credential plugins on the host. Select a namespace if there is no default. The connected identity supplies access. Editing an [alias or avatar](avatars.md) keeps your session running.

### Trace an unready Deployment

1. Select a namespace in [Overview](cluster-overview.md). Load Deployments, Pods and Events. Compare [desired, ready and available counts](kube-fields.md#english).
2. Under [Children](related.md), follow ReplicaSets to Pods. Match by UID. Check restart counts, exit reasons, Events and previous logs.
3. Check EndpointSlices for ready Service targets. The current list [updates automatically](watch.md). Configuration and logs can contain credentials. Secret data starts collapsed and can be revealed with one click.

### Changes and streams

Check the target before [editing YAML or managing workloads](cluster-manifests.md). Preview a scale change and recheck by UID. An HPA can change the count again. **Settings → General → Confirm changes** defaults to on. Check unavailable actions for missing permissions, plugins or runtime state.

Choose a running regular container and press **L** for [logs](pod-streams.md) or **S** for a terminal. Resolve a forward and verify the Pod and port. Prefer loopback. Web forwards on the service host and provides an authenticated proxy link.
