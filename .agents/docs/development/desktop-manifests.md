# Compose 文档与宿主边界

[共享对话框](../../../src/Forehold.UI/ComposeDialog.cs)管理目标核对、打开、编辑和操作确认。[编辑器](../../../src/Forehold.UI/EditorUI/ComposeEditor.cs) 通过 [IComposeHost](../../../src/Forehold.UI/ComposeHost.cs) 管理文档基线与操作。`ComposeCapabilities` 分列保存、测试和各项生命周期动作；缺少宿主 Compose CLI 等前置条件时在原位保留入口并说明缺失原因（`P06`）。

[Forehold.Compose](../../../src/Forehold.Compose/Forehold.Compose.csproj) 只由原生 Desktop 和 Service 直接引用。它只引用 Forehold.Connections 和 Forehold.Projects，不依赖 Fuju。Web、Application 和 Client 均不引用它。文件选择、策略、用户批准和本地化由各宿主负责。

宿主库沿用 `Forehold.Desktop.Manifests` 命名空间。[ComposeDocument](../../../src/Forehold.Compose/ComposeDocument.cs) 管理文档基线和保存流程，[ManifestFile](../../../src/Forehold.Compose/ManifestFile.cs) 核验并安全替换本地文件，[ComposeCheck](../../../src/Forehold.Compose/ComposeCheck.cs) 离线检查 YAML 结构，[Binding.CheckAsync](../../../src/Forehold.Projects/Binding.cs) 调用宿主 CLI 检查配置。同一命名空间下的 [Web 版 ComposeDocument](../../../src/Forehold.Web/Compose/ComposeDocument.cs) 通过 RPC 提交草稿和修订标识，文件基线留在 Service。

调用 `ComposeDocument.Review` 时，宿主必须传入强类型的本地化标签 `ComposeReviewLabels`。该方法核对租约和绑定，生成供用户审核的文本，不访问文件、CLI 或引擎。生成文本不代表用户已批准打开文档，也不授予引擎写权限。

## 两端如何建立绑定

| 环节 | 原生 Desktop | Web 与 Service |
| --- | --- | --- |
| 选择 | [LocalComposeHost](../../../src/Forehold.Desktop/EditorUI/ComposeEntry.cs) 通过 `IComposeFiles` 选择文件和目录 | [ServiceComposeHost](../../../src/Forehold.Web/Compose/ComposeEntry.cs) 传递档案引用和项目参数。[ComposeGateway](../../../src/Forehold.Service/Compose/ComposeGateway.cs) 在服务端解析档案和绑定 |
| 审核 | 核对引擎身份、端点及指纹，展示完整绑定和风险 | 网关复核档案、租约、身份及指纹。后续请求须匹配当前文档修订标识 |
| 本地化 | [Forehold.Desktop 中的 Shell.ReviewLabels](../../../src/Forehold.Desktop/EditorUI/ComposeEntry.cs) 从当前界面的 `Messages.Snapshot` 取出审核标签 | 浏览器发送语言选择。[Forehold.Service 中的 ComposeWords](../../../src/Forehold.Service/Compose/ComposeWords.cs) 从嵌入的 [UI 字符串](../../../src/Forehold.UI/Strings) 反序列化中英文标签，网关调用 `ComposeWords.For` 选择对应语言 |
| 测试 | 单独核对本次编辑内容和绑定，明确确认后运行检查 | `IComposeTestPreparation` 先上传草稿。[网关](../../../src/Forehold.Service/Compose/ComposeGateway.cs)解码并暂存草稿，确认时核对一次性票据和两分钟时限 |
| 保存 | 要求文档租约可写，保存成功后使用返回的新基线 | [Web 文档适配器](../../../src/Forehold.Web/Compose/ComposeDocument.cs)保存后更新修订标识 |

[项目绑定](projects.md)固定项目名、项目目录、按顺序排列的 YAML 和环境文件、profiles、CLI、端点和引擎身份。路径和信任决定不能从容器标签或 YAML 推断。打开前完整展示绑定。关闭或切换目标时取消当前工作，发布结果前检查租约、对话框和编辑版本。旧结果不能清除新草稿。任务历史和日志不得包含文档内容。

## 检查、保存与冲突

配置检查把选中文件的草稿经标准输入传给宿主 CLI，在原有文件序列对应位置使用 `--file -`。其他文件保持绑定顺序。命令以项目目录为工作目录，使用参数数组执行 `compose … config --quiet`。

检查前后都要核对选中文件和其余绑定的 Compose 文件基线。检查默认预算为 30 秒。退出码零只说明 CLI 接受了输入，不能据此推断部署结果。Compose 插件仍能读取配置、凭据和外部引用，宿主须保护程序、项目目录及其上级目录、套接字和嵌套输入。进程组清理无法保证逃逸进程或阻塞中的系统调用立刻结束。

保存允许尚未完成的 YAML，不触发测试或部署。文档使用无 NUL 的严格 UTF-8，含 BOM 最多 1 MiB。编辑时统一为 LF，写回保留原 BOM 和逐行换行形式。未修改的文本也要核对基线。文件操作要求规范的物理绝对路径，拒绝符号链接、特殊文件和多硬链接文档。

替换前加非阻塞建议锁，在同目录准备临时文件，核验所有者、权限、元数据、目录和原始字节。无法保留权限或遇到不支持的扩展属性时拒绝保存。原子改名后再次核验。发生冲突时保留草稿，重新打开并比较。改名已发生但验证失败或响应丢失时，先查文件再决定下一步。取消无法撤回改名，外部写入仍可能与最后一次核对竞争，原子替换也不保证掉电后的目录持久性。

## 生命周期与部署

[原生动作适配器](../../../src/Forehold.Desktop/EditorUI/ComposeActions.cs)核对文件基线并固定摘要。[Web 动作适配器](../../../src/Forehold.Web/Compose/ComposeActions.cs)通过[服务动作网关](../../../src/Forehold.Service/Compose/ComposeActions.cs)预览和确认操作。核对目标、文件摘要和过期时间，提交后检查退出码和观察结果。

[原生端](../../../src/Forehold.Desktop/EditorUI/ComposeDeployment.cs)和 [Web 端](../../../src/Forehold.Web/Compose/ComposeEntry.cs) 都实现 `IComposeDeployment`。实际部署由执行宿主调用[应用层部署流程](../../../src/Forehold.Application/ComposeDeployment.cs)。

文件实现依赖 Linux x64 或 arm64 的 procfs、statx 和 glibc 进程创建扩展。[桌面测试](desktop-testing.md)使用临时文件和替身程序。[服务测试](../../../tests/Forehold.Service.Tests/WebComposeTests.cs)和[动作测试](../../../tests/Forehold.Service.Tests/WebComposeActionsTests.cs)覆盖服务端边界。夹具不能证明真实插件、引擎或其他平台兼容。
