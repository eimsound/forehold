# 开发环境与验证

## 架构检查

修改[共享界面与宿主](architecture.md)的项目引用、源码或资源时，先核对构建输入。[tools/check.sh](../../../tools/check.sh) 先检查解决方案是否遗漏或重复收录项目，再调用 [tools/check_architecture.py](../../../tools/check_architecture.py)，并运行检查器回归测试，随后才进入可选的运行时协议检查、构建和测试。只检查架构和运行检查器的回归测试时，在仓库根目录执行以下命令。

```sh
export DOTNET_PROCESSOR_COUNT=2 MSBUILDDISABLENODEREUSE=1
python3 -B tools/check_architecture.py
python3 -B tools/test_check_architecture.py
```

检查器读取项目声明，并串行调用 MSBuild 求值 Release 配置，不编译或链接程序。[tools/test_check_architecture.py](../../../tools/test_check_architecture.py) 单独运行 16 个回归用例，在临时副本中修改构建项，验证检查器能发现违规引用和资源错误。`-B` 避免在工作树中写入 Python 字节码。

- 核对直接项目引用、导入和实际参与构建的项目项，防止跨宿主引用或把 UI 源码带入下层。Client 只直接引用一次 Application，项目条件和源码预处理指令不能用宿主符号分支。
- Desktop 与 Web 各从 `Forehold.UI.projitems` 引入一份共享 C#、翻译 JSON 和连接图标。应用图标在 Desktop 作为文件复制，在 Web 作为资源嵌入。缺失、重复或从其他清单绕行都应排查。
- Desktop 和 Service 必须各自直接引用一次 [Forehold.Compose](../../../src/Forehold.Compose/Forehold.Compose.csproj)。该项目只引用 Connections 和 Projects，不得引入 Fuju。Web、Application 和 Client 不得引用它。回归用例还检查 Web 不能通过共享 UI 编入 Compose 源码或直接引用其程序集，Service 不能链接 Desktop 源码，即使链接来自导入文件或未生效的项目条件。
- Service 直接从 `Forehold.UI/Strings` 嵌入 [Compose 审核文本](desktop-manifests.md)所用的翻译，逻辑名为 `Compose.<文件名>`，`WithCulture` 为 `false`。不要恢复桌面字符串目录的符号链接。

检查器验证依赖与输入。权限拒绝、取消、重放和资源释放仍需[桌面夹具](desktop-testing.md)和[服务夹具](service-tests.md)验证。完整脚本包含解决方案构建，共享主机上只检查架构时使用上面的独立命令。

## 构建和验证

在 Linux x64 仓库根目录执行。需要 .NET 11 SDK、wasm-tools 和 Python 3.10+。完整测试中，Linux 上的 Application 和 Desktop 测试共用 [Go 1.26+ 回环 SSH 夹具](../../../tests/Forehold.Application.Tests/sshfixture)，发布包不依赖该夹具。

```sh
dotnet workload install wasm-tools
tools/check.sh
```

通过解决方案成员和架构检查后，脚本构建 .NET Release 解决方案并运行测试。节点协议随构建生成。新增项目用 `dotnet sln Forehold.slnx add path/to/Project.csproj`。单独复测可运行 `dotnet test tests/Forehold.Runtime.Tests`。

默认使用本机夹具，不连接用户引擎或集群。首次还原依赖可能需要联网。以下选项可组合，每次都包含默认检查。

```sh
tools/check.sh --runtime-schema
tools/check.sh --web-fixtures
tools/check.sh --docker
ENVTEST_ASSETS=/absolute/path/to/envtest tools/check.sh --envtest
tools/check.sh --aot
```

- `--runtime-schema` 用装有 PyYAML 的 /usr/bin/python3 下载并校验固定版本的 Swagger，重新生成并比对运行时绑定。
- `--web-fixtures` 另需支持 `--test` 的 Node.js 和 OpenSSL。部署脚本使用替身命令和回环 HTTPS，页面脚本使用模拟浏览器，检查中英文提示、英文回退及会话清理。不会部署或连接真实引擎、集群或远程主机。
- `--docker` 通过 RuntimeClient 仅读取 /run/docker.sock 的清单，输出各类对象数量。
- `--envtest` 启动[隔离控制面](envtest.md)，调用进程内 ClusterClient，枚举候选并激活受限上下文。验证命名空间列表被拒绝，以及 Pod、Deployment、Service 和 Widget 的列表和详情。夹具在临时集群创建数据并检查扩缩容预演，无节点，无法验证调度和真实日志。
- `--aot` 需要 clang 和 zlib 开发包，将冒烟程序发布到 artifacts/aot。与上述 Docker 或 envtest 选项组合时使用原生程序。覆盖范围限于该程序引用的路径。

[总体方案](../axiomatic-design.md)列出设计目标。[验证记录](../validation.md)说明早期实验范围。

## Web 夹具与低内存构建 / Web fixtures and low-memory builds

默认检查无需 Node.js。以下命令可单独运行 Web 夹具，无需构建 WASM 或部署。

Only `--web-fixtures` requires Node.js. Run the fixtures directly to skip the solution build.

```sh
python3 -I deploy/web/test_deploy.py
node --test tests/Forehold.Service.Tests/WebPageBrowserTests.mjs
```

内存有限时串行运行构建，避免并发执行 WASM 原生链接和 `wasm-opt`。以下命令只检查 Web 托管代码。

Use `Compile` for a managed-only check. Verify the browser runtime separately after a serial publish.

```sh
export DOTNET_PROCESSOR_COUNT=2 MSBUILDDISABLENODEREUSE=1
dotnet build src/Forehold.Web -c Release -m:1 -p:UseSharedCompilation=false -p:NuGetAudit=false -t:Compile \
  -p:WasmBuildNative=false -p:WasmNativeStrip=false -p:WasmEnableSIMD=false
```

完整构建可用 `dotnet build Forehold.slnx -c Release -m:1 -p:UseSharedCompilation=false`。单独发布 Web 时也加 `-m:1 -p:UseSharedCompilation=false`，保留默认链接设置。

## 应用层验证范围

默认检查覆盖 D5a 依赖方向、进程内集群会话、临时 Unix socket 写入失败与任务状态、端口协议和租约切换。接入方法见 [Application](application.md)。

## 隔离集成测试 / Isolated envtest

完成 Release 构建后，按 [envtest](envtest.md) 准备资产。首项验证受限账号、配置指纹、Scale 预演和 UID 校验。部分 Scale、清单和工作负载测试会写入临时资源，每次调用都启动新的控制面。仅在夹具内设置测试开关，不要全局导出或传入用户配置。真实引擎写入、Pod 转发和调度不在此范围内。

Run each case in a fresh disposable control plane.

```sh
export DOTNET_PROCESSOR_COUNT=2 MSBUILDDISABLENODEREUSE=1
export ENVTEST_ASSETS=/absolute/path/to/envtest
forehold_envtest() (
  project="tests/Forehold.$1.Tests"
  filter="FullyQualifiedName~$2"
  shift 2
  python3 tools/envtest/run.py env "$@" dotnet test "$project" -c Release -m:1 \
    -p:UseSharedCompilation=false -p:NuGetAudit=false --no-build --filter "$filter"
)

forehold_envtest Application Sessions.Restricted
forehold_envtest Application RestrictedAndAdminManifests FOREHOLD_TEST_MANIFEST=isolated-envtest
forehold_envtest Application ClusterWorkloads FOREHOLD_TEST_WORKLOAD=isolated-envtest
forehold_envtest Clusters RestrictedContext FOREHOLD_TEST_SCALE=isolated-envtest
forehold_envtest Service DisposableManifestRejectsUnpairedSurrogatesBeforeDispatch FOREHOLD_MANIFEST_ENVTEST=1
forehold_envtest Service DisposableManifestConditionalUpdate FOREHOLD_MANIFEST_ENVTEST=1
forehold_envtest Service DisposableWorkloadRejectsDriftTamperingAndReplay FOREHOLD_TEST_WORKLOAD=isolated-envtest
forehold_envtest Service WorkloadWatchAndCanceledResponseRetireReviewsInTabOrder FOREHOLD_TEST_WORKLOAD=isolated-envtest
forehold_envtest Desktop DisposableManifestDesktop FOREHOLD_MANIFEST_ENVTEST=1
forehold_envtest Service PreparedWorkloadRejectsDriftTamperingAndReplay FOREHOLD_TEST_WORKLOAD=isolated-envtest
forehold_envtest Service WorkloadBrowserUsesServerDiffAndNeverRetriesLostConfirmation FOREHOLD_TEST_WORKLOAD=isolated-envtest
for case_name in RestrictedWorkspace RestrictedClusterUI RestrictedServiceRelationships; do
  forehold_envtest Desktop "$case_name"
done
```

工作负载测试仅在夹具内设置 `FOREHOLD_TEST_WORKLOAD=isolated-envtest`。每次启动独立的控制面，核实目标变化、请求篡改、重放防护以及监视事件和取消响应后各标签页的预览失效顺序。
