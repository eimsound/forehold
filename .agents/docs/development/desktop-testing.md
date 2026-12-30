# 桌面端构建与验证

Linux 上有 `/usr/bin/ssh` 时，完整测试和 `EngineUI` 测试需要 Go 1.26+ 来编译[回环 SSH 测试服务器](../../../tests/Forehold.Application.Tests/sshfixture)。仅构建或发布桌面端无需 Go。

## desktop-editor

在仓库根目录运行以下命令。夹具使用临时目录、未监听的 Unix 套接字、内存 HTTP 响应及临时测试程序。截图只含夹具数据。

```sh
FOREHOLD_SCREENSHOTS="$PWD/artifacts/editor-shots" dotnet test tests/Forehold.Desktop.Tests -c Release \
  --filter 'FullyQualifiedName~EditorTests|FullyQualifiedName~DialogTests|FullyQualifiedName~Manifests'
```

## desktop-engine

在仓库根目录执行以下命令。测试挂载实际 Fuju 窗口，使用临时档案、合成系统、独立锁和模拟进程。Linux 测试使用临时 Unix 套接字和回环 SSH 服务。截图包括安装预览、进度、结果、窄窗口、目标核对、删除、创建和写入结果。

```sh
FOREHOLD_SCREENSHOTS="$PWD/artifacts/engine-ui" dotnet test tests/Forehold.Desktop.Tests -c Release --filter FullyQualifiedName~EngineUI
```

## desktop-kubernetes

使用 [envtest](envtest.md) 说明的已验证资产。构建 Release 后运行

```sh
export FOREHOLD_SCREENSHOTS="$PWD/artifacts/shots"
dotnet test tests/Forehold.Desktop.Tests -c Release --no-build
ENVTEST_ASSETS=/absolute/path/to/envtest \
python3 tools/envtest/run.py dotnet test tests/Forehold.Desktop.Tests -c Release --no-build
```

常规测试使用临时档案、进程内集群客户端和内存传输。envtest 使用临时控制面及受限身份验证命名空间拒绝、Pod、扩缩容预检和自定义资源。提交、历史日志和转发使用内存夹具，控制面没有 kubelet。Fuju UITest 截图以 cluster- 开头。原生文件选择器需要桌面环境另行验证。

## desktop

```sh
dotnet build tests/Forehold.Desktop.Tests -c Release
for lang in en zh; do
  FOREHOLD_TEST_LANGUAGE="$lang" FOREHOLD_SCREENSHOTS="$PWD/artifacts/locale/$lang" \
    dotnet test tests/Forehold.Desktop.Tests -c Release --no-build
done
```

测试通过 Fuju.Testing 挂载实际窗口，默认固定中文，另外覆盖两种语言的启动、交互和回退。截图可选，使用 LinuxTextSystem 的夹具统一在 DesktopScreenshotCollection 串行运行。测试仅使用隔离的临时档案、套接字、进程与内存传输。需要验证受限集群时，按 [envtest](envtest.md) 准备已核验资产，在上述构建之后执行。

```sh
ENVTEST_ASSETS=/absolute/path/to/envtest \
python3 tools/envtest/run.py dotnet test tests/Forehold.Desktop.Tests -c Release --no-build
```

## Fuju 动画与键盘回归

连接栏、引擎侧栏、Kubernetes 资源树和设置页使用 Fuju `NavigationView`。连接栏按档案 ID 复用行，资源树按资源键加载子项。上下键、Home 和 End 只移动焦点，Enter 或空格打开连接或资源。资源树还支持左右键展开、折叠和返回父级。测试应在指定导航面板内查询条目，展开后用 `ui.RunAnimations()` 等待布局稳定。

工作区和日志使用 `KeyedTabView` 管理选择、关闭、排序和溢出滚动。面板按会话键独立挂载，切换、重排或短暂打开命令面板时保留已有会话。详情页使用 `SelectorBar`，浮层跟随主题的 `AnimateFlyout`。

以下用例覆盖 900 个连接的首尾跳转、折叠资源树、选中指示条的中间帧、对话框关闭、减少动态效果和日志面板收放。测试浮层时先断言它已离开 `OpenPopupHosts`，再用 `ui.RunAnimations()` 推进测试时钟，检查平台窗口已销毁。

```sh
dotnet test tests/Forehold.Desktop.Tests -c Release --no-build \
  --filter 'FullyQualifiedName~RailVirtualizesSavedConnections|FullyQualifiedName~ResourceTreeArrows|FullyQualifiedName~ResourcePaneResizes|FullyQualifiedName~WorkspaceTabs|FullyQualifiedName~RailAndFluentSelection|FullyQualifiedName~ResourceIndicatorTravels|FullyQualifiedName~ClosingOverlay|FullyQualifiedName~WorkloadCreateDismissal|FullyQualifiedName~NarrowRefreshRetainsFilter'
```

## 日志视图

桌面和 Web 共用 Forehold 的 [LogView](../../../src/Forehold.UI/LogView.cs)。列表按日志行的稳定键虚拟化，每项由一个 `TerminalUI.Rows` 绘制，软折行不影响跨行选择和复制。[查找](../../../src/Forehold.UI/LogView.Search.cs)按帧扫描，在 256 列下缓存每行的纯文字，显示时从当前列宽下的 `TerminalRow.Join` 结果计算命中区间，调用一次 `WithAttributes` 将整行命中批量反色，再给当前命中加双下划线。选区起点因淘汰移到过滤后列表的第一行时显示裁剪提示。可单独运行[日志回归测试](../../../tests/Forehold.Desktop.Tests/LiveLogs/LogViewTests.cs)。

```sh
dotnet test tests/Forehold.Desktop.Tests -c Release --filter FullyQualifiedName~LiveLogs.LogViewTests
```

## 桌面版构建

从仓库根目录使用 .NET 11 SDK。在 Linux x64 图形会话验证，需 ICU、fontconfig 和支持中文的系统字体。Fuju.Sdk、Fuju.Fluent、Fuju.Icons.Fluent、Fuju.Testing、Fuju.Editor 和 Fuju.Terminal 统一使用 0.1.0-preview.38。无需本地 Fuju 源码或 Node.js。

```sh
dotnet build src/Forehold.Desktop -c Release
dotnet run --project src/Forehold.Desktop -c Release --no-build
dotnet publish src/Forehold.Desktop -c Release -r linux-x64 --self-contained false -o artifacts/published
XDG_DATA_HOME="$(mktemp -d)" artifacts/published/Forehold
```

最后一行使用空数据目录启动发布版。正常运行使用 `LocalApplicationData/Forehold`，Linux 通常为 `~/.local/share/Forehold`。请保护应用和数据目录的写入权限。上例使用 JIT，目标机需要 .NET 11 运行时。部署时保留整个发布目录，包括图标和 SDK 随发布复制的 `libfuju_native.so`、`libfuju_terminal.so`。Linux x64 Native AOT 归档的工具链和验证步骤见[发布说明](../../../tools/release/README.md)。
