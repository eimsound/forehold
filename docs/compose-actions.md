# Preview rebuild impact or manage a Compose project

## Deploy on Desktop or Web

1. Open **Projects**. Import a new project or choose **Edit YAML** for an existing one. Check the engine, project directory, ordered Compose files, environment files and profiles on the execution host.
2. Save edits and choose **Deploy**. The native `docker compose`, `podman compose` or `nerdctl compose` command uses the host’s configuration and credentials. Web runs it on the service host. Check the action for missing tools or unsupported options.
3. Review the service selection, affected replicas, build contexts and proposed changes. Builds can execute code and send files to the builder. Submit only against the intended engine. **Settings → General → Confirm changes** controls the extra prompt and defaults to on.

| Action | Effect |
| --- | --- |
| Pull | Downloads service images and may replace local tags. Running containers keep their images. |
| Build | Sends local contexts, executes Dockerfiles and can update tags and caches. |
| Up | Runs `up -d`. May pull, build, replace containers, run startup scripts, publish ports and create networks or volumes. |
| Recreate | Adds `--force-recreate` even for unchanged containers. Replacement can discard writable container data. |
| Down | Stops and removes project containers and networks. Project only. Volumes remain. |

Check the project after submission. If the CLI fails, times out or is canceled, verify what changed before retrying. Check application readiness separately.

## Start, stop or restart

Choose the whole project or a service. Check existing replicas by full ID and state. Restart can start stopped replicas. Rebuild impact previews help identify affected services. Use deployment to apply configuration changes.

## 预览重建影响或管理 Compose 项目

在桌面版或 Web 版「项目」中导入新工程，或选择「编辑 YAML」。核对目标引擎、项目目录、多个 Compose 文件的合并顺序、环境文件和配置组。Web 版在服务主机执行操作。

保存修改后选择「部署」。宿主 `docker compose`、`podman compose` 或 `nerdctl compose` 使用本机配置和凭据。工具缺失或选项不受支持时，请查看操作旁的提示。「设置 → 通用 → 变更前确认」默认开启。

- 拉取镜像可能更新标签。构建会发送上下文并执行构建脚本。
- 启动项目可能拉取镜像、构建、创建网络和卷。强制重建可能丢失容器可写层。移除项目前核对容器和网络。
- 启动、停止或重启已有副本时，核对服务名、完整 ID 和状态。重启可能启动已停止的副本。重建影响预览可帮助确认受影响的服务。

命令超时、取消或失败后先检查项目实际状态。请单独验证服务就绪情况。
