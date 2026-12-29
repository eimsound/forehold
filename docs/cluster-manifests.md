# Kubernetes YAML for existing resources

Select a current object and open **YAML**. Check the context, API group, resource, namespace, name, UID and resource version. The cluster decides which reads and updates it accepts. Treat configuration, diffs and server diagnostics as sensitive. Secret data starts collapsed in resource details and can be revealed with one click.

## Review and save

Edit the document while keeping the target identity intact. **Dry Run** asks the API server to validate a change without saving. **Save** replaces the reviewed revision. A successful dry run cannot guarantee a later write. Reopen after a conflict and compare with the latest version before merging your edits.

## Workload lifecycle

- **Create** opens a template. Edit or load YAML, check its kind and destination and optionally run a dry run.
- **Apply** uses the selected object. Run the server dry run and review the diff before applying.
- **Delete** targets the selected UID. Check dependants and finalizers. A submitted deletion may still be pending.

**Settings → General → Confirm changes** defaults to on. The extra check binds to the session generation and full target identity. Reselect after replacement or expiry. If a reply is lost, read the cluster before retrying. Verify the [rollout](cluster-overview.md) separately.

# Kubernetes 现有资源 YAML

选中刚读取的对象，打开「YAML」。核对上下文、API 组、资源、命名空间、名称、UID 和资源版本。集群决定读写权限。配置、差异和服务端诊断可能含有凭据。资源详情中的 Secret 数据默认折叠，可一键展开。

## 编辑、预演与保存

编辑时保留目标身份。「预演」请 API 服务器验证修改，不保存。「保存」替换核对过的版本。预演成功后仍可能发生冲突，请重新读取最新版本并对比后合并修改。

## 工作负载管理

- 「创建」打开模板。编辑或载入 YAML，核对类型和目标，可先预演。
- 「应用」针对所选对象。通过服务端预演查看差异后再提交。
- 「删除」绑定所选 UID。先核对关联对象及终结器。已提交的删除可能仍在处理中。

「设置 → 通用 → 变更前确认」默认开启，二次确认绑定会话代次及完整目标身份。目标被替换或过期后请重新选择。响应丢失时先查询集群，再决定是否重试。请单独[核实发布结果](cluster-overview.md)。
