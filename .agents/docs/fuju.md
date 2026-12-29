# 两个工作区的交互与 Fuju 侧需求

[项目决策原则](../PRINCIPLES.md) · [返回主报告](forehold-container-k8s-gui.md) · [验证记录](validation.md)

**Fuju 使用边界** · Forehold 基于 `Fuju` 与 `Fuju.Fluent` 构建四端界面（Linux、macOS、Windows、Web）。项目所需的通用控件与业务高级组件直接在本仓内构建维护；仅遇到框架 bug 或底层系统能力缺口时按常规工程判断修上游或在应用层补齐，不要求新组件必须先发往 Fuju 上游。下文第 3 节仅保留早期向 Fuju 生态反馈的参考记录。

## 1. 先定页面行为

**主窗口。** 左侧 `NavigationView` 分“容器环境”“Kubernetes”“活动任务”三项。首次打开列出可导入来源和“手动添加”，不自动唤醒服务。每个已打开的标签绑定自己的目标。用户可以将测试环境和生产环境并排打开，切换左侧默认选择不影响已打开的编辑、日志或确认框。

**共同的视觉规则。** 窗口标题和页首一直显示目标名称、可区分的地址、用户或作用域及数据新鲜度。生产环境使用名称、图标和文本，颜色只作辅助。顶部放过滤器与常用动作，暂不可用的动作在原位保留禁用态并说明缺失条件（`P06`），详细错误留在当前资源旁的 `InfoBar`，后台任务在独立列表中保留。断开、无权限、过滤后无结果和资源确实为空，四种状态使用不同文案。

| 区域 | 容器工作区 | Kubernetes 工作区 |
|---|---|---|
| 顶栏 | `本机 · Podman · 用户 1000`，旁边显示连接入口和引擎能力 | `prod-eu · user-a · payments`，namespace 可手输。切换身份新开或明确替换当前页 |
| 主导航 | `SelectorBar` 切换容器、项目、Pod、镜像、卷、网络。只显示有意义的分类 | 按工作负载、网络、存储、配置、集群资源与自定义资源分组的懒加载 `TreeView` |
| 列表 | 名称、归属、状态、健康、镜像、发布端口、运行时间、采样趋势。按端口、镜像、标签或项目筛选 | 各类型有自己的列。Deployment 强调期望、就绪、可用与更新时间。Pod 强调所在节点、重启、原因和上次退出 |
| 详情 | `SplitPanel` 右侧展示摘要、端口、挂载源路径、环境变量、资源、原始日志和完整 Inspect JSON（`P03`）。项目先列服务及失败副本 | 先展示期望与实际、条件、事件正文、下属对象和后端。配置、完整 YAML、历史日志与转发直接按需加载（仅 `Secret` 等专用凭据字段默认折叠遮盖并可一键展开） |
| 主操作 | 容器直接显示与当前状态匹配的生命周期操作（含 `created` 删除），不因标签或项目归属隐藏拦截（`P02`），同时提供所属服务导航 | 选中控制器显示扩缩容、生命周期操作与关联资源（不因 HPA 或 GitOps 标签禁用）。Pod 提供日志、上次退出、终端、删除/驱逐、转发与上级控制器入口 |
| 批量选择 | 同目标、同作用域，只显示共同可用操作，执行前列出影响数和排除项 | 并排页和跨集群结果默认只读。回到明确的单一对象后才允许改动 |

宽窗口保留列表与详情。窄窗口将详情推入独立页，返回时按稳定键恢复筛选、位置和焦点。键盘从搜索到结果、详情、动作菜单的顺序固定。菜单、对话框、右键、系统复制快捷键和快捷键提示使用各平台习惯。桌面端跨屏查看用 `TabView.TearOutToWindow`，拆出时转移会话引用，不能因原树卸载就把新窗口正在看的连接关掉。

### 两条端到端交互

**远端项目的端口冲突。** 用户搜索 `8080`，结果显示 `dev-vm / shop / api-1`，区分容器端口、远端发布地址和本机转发端口。展开归属后发现 Compose 源文件未绑定。界面写“只能查看运行状态。部署时记录的目录来自另一台主机。”可继续看同组服务日志。用户显式选择自己的可信工程后才出现绑定核对。不可单靠标签里的路径解锁操作。

**副本卡在 2/3。** 用户直接键入 `payments`，无需先成功列出全部 namespace。展开未就绪的 ReplicaSet，跳到目标 Pod 的失败容器，查看上次日志与最近事件。若该 Pod 被重建，原日志页保留历史并标“旧实例已结束”，另给“查看新实例”。扩缩容等操作保持直接可用，同时支持跳转查看关联 HPA。

### 长任务与错误

| 场景 | 页面应显示的内容 |
|---|---|
| 初次连接或证书变化 | 最终地址、可验证的主机身份、影响的档案和信任操作。失败时可以修改路径或重试 |
| 只有 list 权限 | “不能持续监听，最后刷新于 14:32”及手动刷新。列表仍可筛选 |
| 提交后断线 | “尚未确认结果，正在重新读取”及任务标识。禁止重复提交同一计划 |
| 实例已被替换 | 旧实例标识、原操作和重新检查入口。不能自动套用到新对象 |
| 会话仍在转发时关闭最后一个窗口 | 列出监听地址与目标。提供停止并退出、取消，平台确有可返回入口时提供后台保留 |

托盘是任务面板的快捷入口。Linux 的托盘支持可在运行中消失，隐藏前检查 `TrayIcon.IsSupported`，失去可恢复入口时重新展示窗口。macOS 保留 Dock 和应用菜单语义。通知只显示概要，避免带出凭据、原始输出或生产资源详情。

## 2. 本地源码核查

源码基线为 [Fuju f4c52445](https://github.com/eimsound/Fuju/tree/f4c524457c196e5970405975537dedaac49d577e) 与 [Fuju.Toolkit c35bf6b](https://github.com/eimsound/Fuju.Toolkit/tree/c35bf6bfd97080f794a15aae384931e691168e6d)。以下链接指向对应版本，发布包版本和实测单列在[验证记录](validation.md)。仅在主仓检索会遗漏独立仓库。

| 已有能力及证据 | 用法与限制 |
|---|---|
| [Fuju.Sdk 默认值](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/src/Fuju.Sdk/Sdk/Sdk.props)、[隐式包引用](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/src/Fuju.Sdk/Sdk/Sdk.targets) | 桌面默认 net11.0、PublishAot、InvariantGlobalization、UseSystemResourceKeys。Fuju.Fluent 默认引用，避免重复 PackageReference。这些是可覆盖默认值，原生平台库另有实际限制 |
| [Fuju.Fluent 导航](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/src/Fuju.Fluent/Controls/NavigationView.cs)、[AutoSuggestBox](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/src/Fuju.Fluent/Controls/AutoSuggestBox.cs)、[窗口和容器](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/docs/guide/controls/containers.md) | 直接用 Fluent 布局、设计 token、拆窗、面板与输入控件。页面保留作用域，不试图在两种资源间同步选中行 |
| [表与树](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/docs/guide/controls/data.md)、[TableView 源码](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/src/Fuju/Controls/TableView.cs) | 行列虚拟化、键控选择、冻结列、列宽和多列排序均有。`.SortRows()` 本地稳定排序，`.Sort(...)` 可把排序交给应用。高频数据优先后者，先验证应用投影，不提前造新表格 |
| [异步指南](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/docs/guide/async.md)、[Inbox 源码](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/src/Fuju/Async/Inbox.cs) | `Inbox<T>` 内部 `Queue<T>` 没有容量上限。合并一次唤醒仍会逐条处理。流异常可到应用未处理异常入口，预期的断线应由会话层转成有类型的状态 |
| [虚拟列表文本选择](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/docs/guide/text.md) | `SelectionArea` 配 `List.SelectionText` 可复制离屏整项，部分选中的端点另行处理。端点被移除时可能移到剩余项。日志应补充截断通知与选择期间的保留策略 |
| [Fuju.Editor](https://github.com/eimsound/Fuju.Toolkit/blob/c35bf6bfd97080f794a15aae384931e691168e6d/src/Fuju.Editor/README.md)、[语言注册](https://github.com/eimsound/Fuju.Toolkit/blob/c35bf6bfd97080f794a15aae384931e691168e6d/src/Fuju.Editor/Syntax/SyntaxLanguage.cs)、[CodeDocument](https://github.com/eimsound/Fuju.Toolkit/blob/c35bf6bfd97080f794a15aae384931e691168e6d/src/Fuju.Editor/Document/CodeDocument.cs) | 已有 Rope、增量着色、行号、撤销、多光标、只读、查找替换及语法扩展。内建 JSON 可用，YAML 扩展名当前落到 Plain text。文档行尾归一为 LF |
| [Fuju.Charts](https://github.com/eimsound/Fuju.Toolkit/blob/c35bf6bfd97080f794a15aae384931e691168e6d/src/Fuju.Charts/README.md)、[ChartData](https://github.com/eimsound/Fuju.Toolkit/blob/c35bf6bfd97080f794a15aae384931e691168e6d/src/Fuju.Charts/ChartData.cs) | 有时间轴、Sparkline、折线、交互图例和可访问表格。最多八个颜色槽，无第二 Y 轴。CPU、内存分图，缺样在适配到图表时映射到文档规定的 NaN 断点 |
| [桌面集成](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/docs/guide/desktop-integration.md) | 应用菜单、文件选择、通知、托盘和设置可用。AppSettings 使用用户默认值、注册表或文本文件，仅放非敏感偏好。未找到跨平台安全凭据库公开 API |

### Web 平台与四端复用

- [Fuju.Web 宿主](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/src/Fuju.Web/WebPlatform.cs) 已有 `browser-wasm`、WebGPU 与 WebGL 2 渲染路径。额外窗口位于同一页面，Web 采用页内分栏和标签。桌面的托盘、窗口拆出和退出确认不作为 Web 依赖。
- [剪贴板](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/src/Fuju.Web/WebClipboard.cs)、[文件选择与下载](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/src/Fuju.Web/WebWindow.FilePicker.cs)、[前后台状态](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/src/Fuju/Hosting/AppLifecycle.cs) 均有实现。按可用能力提供下载或保存。复制被拒绝时保留选区并提示。后台标签可能被[浏览器限速](https://developer.mozilla.org/en-US/docs/Web/API/Page_Visibility_API)，恢复前台后先核对数据新鲜度。
- **四端共用验收用例。** 同一日志、YAML、差异样例分别在三个桌面端和浏览器执行。Web 额外检查中文输入法、键盘选择、拒绝剪贴板、后台恢复和大批追加时的输入延迟。现有 Web 宿主按单线程设计，搜索和布局应可拆成小批并取消。这里是待执行的测试计划。
- **Forehold 负责 Web 连接（`P01`）。** Web 端经单用户 Token 登录认证后，由 `Forehold.Service` 在服务端宿主执行与桌面端完全一致的容器、Compose 与集群操作，不设服务端静态策略沙箱。关闭标签页后由服务按超时回收空闲资源。文件选择、端口转发与宿主路径均按服务端宿主语义工作，并向浏览器提供可达的上传下载或转发通道。

### 桌面平台和构建

[发布文档](https://github.com/eimsound/Fuju/blob/f4c524457c196e5970405975537dedaac49d577e/docs/guide/publishing.md) 列出了实际目标。Windows 11 x64、macOS 27 Apple silicon、Linux x64 / arm64 的 X11 或 Wayland 分别打包。x64 Release 默认 x86-64-v3。即使覆盖 `IlcInstructionSet`，也须在相应硬件验证原生依赖。暂不承诺 Intel Mac、较早 macOS 或 Windows ARM64 原生发行。Linux 注意 glibc 下限和 Flatpak 中 socket、SSH、用户配置目录的可见性，不靠放宽整套沙箱解决。

建议先测试 `UseSystemResourceKeys=false` 对故障信息与体积的影响。界面按错误种类、状态码和修复动作生成本地化文案，不依赖系统异常正文做逻辑判断。协议标识用准确的序数比较。显示排序、中文检索和本地时区单独测。Fuju 原生窗口要求独立于 Native AOT。即使测试中用 JIT，也要在发布产物上重新跑关键路径。

## 3. 给 Fuju 维护者的需求单

桌面和 Web 共用 [Forehold 的日志视图](development/desktop-testing.md)，通过 `List`、`SelectionArea` 和 [Fuju.Terminal 的终端行](https://github.com/eimsound/Fuju.Terminal#display-output-row-by-row)实现虚拟化、跨行复制和样式显示。应用在无参数的 `SelectionChanged` 事件中比较选区起点键和列表首键，用 `CopyAsync` 的结果提示复制是否成功。

[Toolkit 约定](https://github.com/eimsound/Fuju.Toolkit/blob/c35bf6bfd97080f794a15aae384931e691168e6d/AGENTS.md) 要求扩展只依赖主库公开 API。下列提议均归 Fuju 生态，新名字仅表示候选。组件缺少底层能力时先在主库公开并发布，Toolkit 再引用。Forehold 不复制、反射或修改内部控件。

| 优先级与归属 | 最小公共能力 | 可验收案例 | 完成前 Forehold 可交付什么 |
|---|---|---|---|
| Fuju.Terminal 批量标记 | 一次遍历处理多个互不重叠的 UTF-16 区间 | 将 `ab` 重复 32,768 次，按 100 列排版，反色标记每个 `a`。preview.35 的 [WithAttributes](https://github.com/eimsound/Fuju.Terminal/blob/e1a0c54eeba29826b44ab5da9a81a622dbe5c08c/src/Fuju.Terminal/Cells/TerminalRow.cs#L103-L126) 每次从行首扫描到一个命中，单行密集命中会阻塞布局 | 跨日志行分帧查找。单行按当前布局的 `Join` 结果标记，连续命中共用一个反色区间 |
| P1，Fuju.Editor | YAML / YML 内建语言，块标量、注释、引号、锚点与别名、多文档分隔和增量着色。提供按文档版本绑定的诊断区间、严重性、行栏标记与定位 | 多文档增删行后着色收敛。旧版本诊断不覆盖新文本。中文、代理对和制表符的定位正确 | 只读 JSON 及纯文本 YAML，错误列表跳至公开 Select API。校验由具体提供方完成 |
| P1，Fuju.Editor 或 Toolkit 独立差异组件 | 只读并排与行内差异、联动滚动、分块跳转、键盘导航和一侧复制。接收通用文本或差异区间 | 大段插入、删除、长行、空文件、折行、高对比和读屏可用，用图标和文本补充红绿标记 | 展示业务字段的当前值与目标值，预检使用明确动作摘要。通用 Apply 编辑待差异组件可用 |
| 条件 P1，Fuju 桌面平台层 | 需要持久化自有密钥时，再补系统安全存储。支持按应用与项存取删除、锁定、不可用、取消与权限状态 | macOS Keychain、Windows 凭据设施、Linux Secret Service 不可用或锁定时不回落明文。用户取消后不反复弹窗 | 仅引用既有凭据源和系统代理，不提供保存密码功能。无须因此阻塞只读首版 |
| 测量后再定，Fuju 主库 | 如公开列表 API 无法承受批量删头、保留滚动锚点或动态列变更，再补确有缺口的批更新或锚点保持能力。已有 StateList.AddRange / RemoveRange 和 ListNode.ScrollToItem 可先用 | 先用当前实现复现焦点跳动、选区丢失或超预算，再用相同场景回归 | 保留现有表格、外部排序、固定行高和单个待处理刷新通知。无需立即增加全局数据网格或改动 Inbox 默认语义 |

## 4. 留在应用与客户端的责任

- **日志来源（`P03`）。** Docker 帧解码、Pod 选择、时间戳、增量去重、断线和按来源限流归适配器，原样保留原始日志文本，不做关键词或长度猜测式脱敏。按源保序，跨来源按接收顺序附源时间，明确时钟偏移。终端引擎在每行独立的临时屏幕上处理样式、光标移动和清除，不允许日志修改剪贴板、打开链接或下载文件。
- **容量。** 初始建议每个活动日志标签最多 5 万行或 16 MiB 文本，先达即裁，所有日志源共用 64 MiB 文本预算。另测索引、样式、解码和 UI 实际 RSS。超长行正常分段展示且不影响后续行，截断有明确提示，搜索标出保留范围，正则有超时。暂停滚动与暂停采集是两个不同动作。
- **YAML 与差异。** 语法着色、诊断装饰和差异呈现归编辑器组件。Forehold 负责提供方语义、文件来源、冲突检测、预检结果与专用凭据类型字段（如 `Secret` 数据）的默认折叠展开（`P03`）。磁盘文本保留原编码、BOM、行尾和末尾换行。混合行尾或无法无损处理时只读或明确另存，不用模型序列化覆盖原稿。服务端对象展示独立标为“服务器返回”，无法恢复原始注释。
- **数据吞吐。** 资源同步不可抽样，图表可按像素和时间窗降采样，日志可按容量截断。优先保护输入、取消、命令结果和失效提示。只给正在显示的行采样，集群有大量对象时不为每行单开统计请求。
- **可用性。** 连接异常和写操作不确定结果必须有键盘可达的详情。小字号、放大、中文输入法、左右布局、高对比、纯键盘和读屏在各平台分别验证。优先用 `Fuju.Testing` 复现交互，平台相关行为在实际安装包验收。
