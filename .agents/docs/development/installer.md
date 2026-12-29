# LocalEngineInstaller 接入与验证

使用 `Forehold.Desktop.Installation`。每个对话框持有一个 `LocalEngineInstaller`。构造无 I/O。仅在用户选择“在本机安装”并选择引擎后预览。下面两段属于不同的用户操作。

```csharp
var installer = new LocalEngineInstaller();
InstallationPlan plan = await installer.PreviewAsync(InstallEngine.Podman, token);
```

完整展示 `Target`、`Source`、`Prerequisites`、`Privilege`、`Impact`、`Commands`、`Cancellation`、`NextSteps` 和 `ExpiresAt`。也可选 `InstallEngine.Docker`。不要与 Runtime.EngineKind 互转整数值。仅 `Mode == InstallationMode.Executable` 可显示“确认在本机安装”。Manual 仅提供手动说明，Unavailable 显示原因。这两种模式均无待执行命令。预览只读取本机系统标识、工具元数据和必要的图形会话环境变量，不查软件源、引擎、凭据或集群，也不运行进程。

```csharp
// 仅从用户明确确认以上方案的事件调用
InstallationResult result = await installer.ConfirmAsync(plan, progress, token);
```

- `progress` 类型为 `IProgress<InstallationProgress>?`。按当前对话框代次投递到 UI，显示从 1 开始的 Step、Total、Message。仅在核对目标和有效期后报告准备执行的步骤，进度不证明进程已启动。没有下载百分比。完成后忽略迟到的进度。按结果中的 Message、State、CompletedSteps 和可空 ExitCode 更新状态。
- 桌面端保存确切的方案对象。不要序列化、跨窗口传递或开放给 Web、服务或远程调用方。新预览立即撤销旧预览，过期或被取消的预览请求可能抛出 OperationCanceledException。关闭或切换时调用 `installer.Discard()` 撤销待确认方案，另行取消已提交任务的令牌。确认会消耗方案，即使任务忙或已取消也要重新预览。有效期为首次执行前五分钟。
- 取消会阻止尚未提交的步骤。当前命令可能已开始，可在系统窗口拒绝授权。等待当前命令结束，避免强杀包管理器导致数据库损坏。无强制超时，授权或包管理器阻塞时可能长时间等待。关闭应用前等待任务结束。直接通过 pkexec 提交的最后一步若已开始，以真实退出状态为准。Konsole 启动后，应用内取消无法撤回命令。请用户在终端操作，命令结束后核对结果并关闭窗口。
- 同一操作系统用户的 Forehold 实例用命名互斥量的存活期排他，冲突立即返回 Busy。Konsole 方案持锁至独立终端进程退出，包括命令结束后保留窗口的时间。其他用户、外部安装器和 Forehold 异常退出后仍在运行的子进程不在此保护范围内。系统包管理器仍负责自身事务锁。

| State | 可确认的事实 |
| --- | --- |
| Rejected / Busy / Cancelled | 本次没有提交命令 |
| Failed | 首条命令非零退出，可能已经更改系统。126、127 在 pkexec 下可能涉及授权或启动失败 |
| Partial | 某些命令已返回 0，后续步骤失败或未执行。例如索引刷新完成后取消。没有回滚 |
| Unknown | 无法确定提交或退出结果。Konsole 退出也返回此状态，CompletedSteps 为 0，ExitCode 为 null。Message 中的终端退出码无法说明安装是否成功。先在本机核对，勿自动重试 |
| CommandsCompleted | 所有命令返回 0，可能已安装过。未验证安装内容、服务、访问权限或连接 |

任何结果均不自动添加连接、探活、启动虚拟机或切换全局 context（`P02`）。用户另行选择端点发起连接后，按 [应用会话](application.md) 建立会话并直接开放该引擎支持的操作能力。

## 验证范围

执行器直接使用 ProcessStartInfo.ArgumentList，关闭标准输入，清理环境。pkexec 仅接收固定的 PATH 和 LANG。仅为 Konsole 额外传入 HOME 和所选显示服务的必要参数。Forehold 不读取 X11 授权文件。分别以 8 KiB 缓冲区丢弃标准输出和错误流。进度只包含固定阶段信息。诊断请在本机查看包管理器日志。测试位于 tests/Forehold.Desktop.Tests/Installation，使用合成系统信息、独立锁、假时钟及假进程。没有运行安装命令、提升权限、访问引擎或验证真实系统授权界面。
