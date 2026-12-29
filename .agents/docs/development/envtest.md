# 本机 Kubernetes 1.38 集成验证

在 Linux 上使用 Python 3.10+、OpenSSL 3 和已验证的 envtest 资产。将
`ENVTEST_ASSETS` 设为含可执行文件 etcd、kube-apiserver、kubectl 的绝对目录。
从仓库根目录显式运行。脚本不下载依赖，也不参与默认测试。

```sh
export ENVTEST_ASSETS=/absolute/path/to/envtest
python3 tools/envtest/run.py
python3 tools/envtest/run.py sh -ec '
  "$ENVTEST_ASSETS/kubectl" --kubeconfig "$FOREHOLD_KUBECONFIG" \
    --context "$FOREHOLD_LIMITED_CONTEXT" -n "$FOREHOLD_NAMESPACE" get widgets.forehold.test
'
```

无参数时只做冒烟验证。也可以把示例中从 `sh` 开始的部分替换为测试命令及其参数，
如 `dotnet test path/to/Tests.csproj --no-restore`。冒烟通过后才执行命令，
保留工作目录并传回正常退出码。测试进程应显式传入文件和区分大小写的上下文。

| 环境变量 | 值 |
| --- | --- |
| FOREHOLD_KUBECONFIG、KUBECONFIG | 同一临时文件的绝对路径，内嵌 CA、客户端证书和密钥，无插件 |
| FOREHOLD_LIMITED_CONTEXT | Forehold-Limited，当前上下文 |
| FOREHOLD_ADMIN_CONTEXT | Forehold-Admin，可列出命名空间 |
| FOREHOLD_NAMESPACE | forehold，两个上下文的默认命名空间 |

受限身份可以读取 web Deployment、Service、独立 Pod、managed Deployment 及指向它的
同名 HPA，以及 forehold.test/v1 的 Widget sample（Color 为 blue）。
Role 允许 get/update deployments/scale，包括实际写入。默认 RBAC 提供自查权限。
冒烟通过 kubectl 验证读取、HPA 列表和 can-i，要求禁止列出命名空间（会出现集群作用域提示）。
它读取 web 的 Scale，带原 UID 和 resourceVersion 提交 dryRun=All 的 PUT，
确认预览为 3，重新读取仍为 1。

每次启动使用独立临时 HOME、随机 IPv4 回环端口、TLS API 和单独 CA 的双向 TLS etcd。
禁用 ServiceAccount 准入和端点协调。没有控制器、调度器、节点或镜像拉取，
无法验证实际调度、HPA 调节、日志或端口转发。命令继承临时 HOME，依赖用户缓存的
测试应预先构建并显式指定缓存路径。只运行可信的本地命令，脚本不隔离任意子命令的
网络或文件访问，两套凭据都可读。请勿输出或保存配置。正常退出、失败及
INT、TERM、HUP 都触发进程组和临时目录清理。SIGKILL 或主机崩溃无法执行清理。
