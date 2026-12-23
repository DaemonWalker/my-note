# M0 式样书：工程骨架、自包含发布与 AvaloniaEdit 冒烟

## 1. 目标

建立一个真正可启动、可测试、可自包含发布的 Avalonia 桌面工程，并提前验证 AvaloniaEdit 12 的关键 API。M0 结束时必须有应用外壳，而不是只有类库或编译通过的 csproj。

对应计划：M0-1～M0-4。需求依据：2.1、2.2、6/P2-4、8、9.1、9.2.5。

## 2. 范围

### 2.1 本里程碑交付

- `MyNote.sln`、`global.json`、`.gitignore`；
- `src/MyNote` Avalonia MVVM 桌面应用；
- `tests/MyNote.Tests` 测试工程；
- exe 目录路径服务、目录初始化、基础文件日志和未处理异常记录；
- Solarized Light 资源、48px 活动栏、三个视图占位、底部状态栏；
- 多 Tab AvaloniaEdit 专项冒烟页及可重复验证；
- `win-x64` .NET 10 自包含发布及 exe 实测。

### 2.2 不在本里程碑

- 不下载模型，不实现 ONNX、切片或索引；
- 不实现正式笔记文件管理、草稿持久化和搜索；
- 不实现 LLM 设置、问答或扩写业务；
- 不为占位页增加预览、语法高亮、主题切换等越界功能。

## 3. M0-1 解决方案与依赖锁定

### 3.1 实施要求

1. `global.json` 固定 SDK `11.0.100`，项目目标为 `net10.0`，运行时发布目标为 `win-x64`。
2. **Git 基线**：若工作区尚不是 Git 仓库，执行 `git init` 并完成首次提交（先写妥 `.gitignore`，禁止把个人配置、Key、笔记或模型权重提交进去）；创建 `specs/verification/` 目录。后续每个里程碑完成时提交代码与对应报告。
3. 主项目显式设置 `<AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>`；可空引用类型与隐式 using 开启；应用程序集名和启动 exe 名为 `MyNote`。
4. 精确锁定 Avalonia / FluentTheme 相关包 `12.2.2`、`Avalonia.AvaloniaEdit` `12.0.0`；核对传递依赖，禁止混入 Avalonia 11 包。
5. Sqlite、OnnxRuntime、Tokenizers 可在 M0 一并锁稳定精确版本，也可只在对应 M1/M3 引入；一旦引入不得使用浮动版本。
6. 测试选择 xUnit v3 与匹配 Avalonia 12 的 Headless 包，实际包名/API 以 NuGet 和编译核对。
7. `.gitignore` 至少覆盖 `bin/`、`obj/`、`publish/`、测试输出、`.venv*`、根 `/models/`（整目录忽略开发模型权重，不能用漏掉嵌套子目录的 `models/*.onnx`）、`/data/`、`/logs/`、运行生成的根 `/notes/` 和个人 `/config/settings.json`；不要把 `tests/.../Fixtures/` 中的基准 JSON 或必要小配置模板误排除。
8. ViewModel 不依赖具体窗口才能做核心逻辑；对话框、剪贴板等桌面能力通过抽象服务接入。

### 3.2 验收

```bash
dotnet --version
dotnet restore MyNote.sln
dotnet build MyNote.sln -c Debug
dotnet test MyNote.sln -c Debug
```

- SDK 输出为 `11.0.100`；目标框架和发布运行时仍为 .NET 10。
- restore/build/test 无错误；依赖树中 Avalonia 主版本一致。
- 记录所有顶层 NuGet 包的实际精确版本。

## 4. M0-2 路径、目录、日志与发布冒烟

### 4.1 `AppPaths`

实现集中路径服务，生产环境根目录只能取 exe 实际所在目录（如 `AppContext.BaseDirectory`），至少暴露：

```text
Root
NotesDirectory       = Root/notes
TrashDirectory       = Root/trash
ModelsDirectory      = Root/models
EmbeddingModelDirectory = Root/models/bge-small-zh-v1.5
DataDirectory        = Root/data
ConfigDirectory      = Root/config
LogsDirectory        = Root/logs
SettingsFile         = Root/config/settings.json
IndexDatabaseFile    = Root/data/index.db
```

- 启动时创建六个约定子目录及模型子目录；路径拼接使用 `Path.Combine`。
- 为单元测试可提供“指定测试根目录”的内部构造，但生产入口不得读取自定义根目录设置。
- 对创建目录失败、根目录不可写给出可读中文错误并记录日志，不能静默闪退。若 `logs/` 本身也不可写导致文件日志失败，必须在日志初始化失败处直接通过 Win32/平台消息框（或主窗口前的最小原生提示）显示中文错误后受控退出，不能只在控制台输出让 GUI 用户看不到。
- 路径比较和文件路径归属判断采用 Windows 语义；后续模块不得自行散写另一套根路径。

### 4.2 文件日志

- 写入 `logs/`，包含时间、级别、异常和必要上下文；并发写不能破坏文件。
- 捕获未处理 UI/后台异常并记录；不得把 API Key、完整 Authorization 请求头写入日志。
- 日志失败不应再次造成未处理异常循环。
- 日志滚动策略属于工程实现，可简单按日期分文件，不增加用户设置项。

### 4.3 初版统一设置存储（M1/M3/M4/M6 共用）

- 在 M0 即实现 `ISettingsStore` 与 `config/settings.json` 原子读写（临时文件写入并替换/提交），通过 DI 注入单例；不得让后续里程碑各写一套 JSON 配置读写器。
- 初版字段至少包含：`TopK`（工程默认 5）、`SimilarityThresholdEnabled`（默认开启）、`SimilarityThreshold`（初始占位工程值，M3 校准后更新默认值）、`CustomModelDownloadBaseUrl`（默认空）、`Profiles`（默认空列表，M4 使用）、`ActiveProfileId`（默认 null，M4 使用）。JSON 序列化属性名固定并加 `JsonExtensionData`（或保留未知字段机制），后续扩展不清空未知/既有字段。
- 非法 JSON 或非法字段值返回可读错误并保留原文件备份，绝不静默用默认空配置覆盖含 API Key 的文件；写入失败不改变当前有效值。

### 4.4 发布实测

```bash
dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote
```

- 直接启动 `publish/MyNote/MyNote.exe`，不依赖开发机 `dotnet run`。
- exe 同级自动创建约定目录。
- 产物含自包含运行时文件；通过应用日志或其他实际产物证据确认运行时为 .NET 10。
- 记录发布目录大小、启动结果和运行时验证方式。
- 若 SDK 11 编译/发布 net10.0 出现真实阻塞，保留完整错误并按定案回退方案 B；不得悄悄改成 net11.0。

## 5. M0-3 Solarized Light 与应用外壳

### 5.1 主题资源

集中定义并应用：

| 用途 | 色值 |
|---|---|
| 主背景 | `#FDF6E3` |
| 次背景 | `#EEE8D5` |
| 正文 | `#657B83` |
| 标题/强调 | `#586E75` |
| 辅助文字 | `#93A1A1` |
| 主强调 | `#268BD2` |
| 辅助绿/青 | `#859900` / `#2AA198` |
| 编辑器选区 | `#DDD6C1`，可仅为清晰度微调 |
| 气泡边框 | `#D3C9B4` 系 |

FluentTheme 的控件 Brush 覆盖需兼顾输入框、按钮、Tab、滚动条、弹层和禁用状态。只做固定主题，不出现主题切换控件。

### 5.2 主窗口

- 主窗口布局固定为四区：最左约 48px 活动栏 + 左侧三视图面板 + **常驻编辑器工作区** + 底部横贯状态栏。ASCII 结构：

```text
[48px 活动栏] [左侧视图面板：笔记列表 / AI 问答 / 扩写] [编辑器工作区（工具栏区 + Tab 区 + 编辑器区）]
[底部状态栏：索引状态 / 进度 / 非阻塞提示]
```

- 活动栏竖排 `笔记列表`、`AI 问答`、`扩写` 三个纯矢量图标；当前项以图标高亮与指示条表达，点击只切换左侧视图面板内容与顶部简体中文标题，**不得替换或卸载常驻编辑器工作区**。
- 编辑器工作区维护“最近激活的笔记 Tab”标识；焦点进入左侧搜索框、问答或扩写输入框时，该标识保持指向最近激活的笔记 Tab。M2 正式接入多 Tab，M0 用占位 Tab/编辑器区域验证切换不销毁实例。
- 主窗口右上角放 `设置` 按钮与全局激活档案下拉（M0 下拉可占位，M4 接真实档案）：点击 `设置` 打开/聚焦同一个统一设置页容器，容器预留检索设置区与档案设置区，后续 M3/M4 在同一容器内填充，不再新建互不相通的设置窗口。
- 三个左侧面板在会话内保持各自状态；所有 AXAML 编译绑定通过并设置 `x:DataType`。
- 占位内容只描述“后续里程碑接入”，不能制造功能已可用的假象。

### 5.3 验收

实际启动应用，逐项点击三个图标，检查：视图切换、当前高亮、中文显示、默认窗口尺寸下布局不重叠、窗口缩放后基本可用。通过 Headless 测试或等效 UI 自动化验证选中状态和标题切换。

## 6. M0-4 AvaloniaEdit 12 专项冒烟

### 6.1 冒烟页要求

建立一个可重复打开的专项测试页或临时 Tab，至少包含两个独立编辑器 Tab，每个 Tab 有独立 `TextDocument`、文本缓冲区、选择区和 Undo 栈。该页是开发验证载体，M2 用正式笔记编辑器替换。

逐项验证并记录 Avalonia 12/AvaloniaEdit 12 的真实签名：

1. UTF-8 文本载入 `Document.Text`，获取文本写回文件；
2. 文本修改事件驱动 `IsDirty` 与标题 `*`，保存状态清除 `*`；
3. 获取当前激活编辑器及 `SelectionStart` / `SelectionLength`；
4. 程序化 Selection 选中指定范围、滚动可见并聚焦，选区底色生效；
5. 选区替换、光标处插入和原选区快照校验所需的文档读取；
6. 文本包裹操作放入一个 Undo 单元，一次 `Ctrl+Z` 撤销整次操作；
7. 程序化写回放入一个 Undo 单元，一次 `Ctrl+Z` 完整撤销；
8. `Ctrl+S` 快捷键只触发当前激活编辑器保存命令；
9. Avalonia 12 剪贴板 `DataTransfer`、`SetDataAsync` / `TryGetTextAsync` 等实际可用 API；
10. Avalonia 12 焦点事件真实签名，以及焦点离开编辑器进入侧栏后“最近激活笔记 Tab”保持的判定；
11. `SelectableTextBlock` 气泡正文纯文本原样显示（`**`、反引号、三反引号不被渲染），鼠标划选部分原文后剪贴板得到精确 Markdown 子串。

自动化测试覆盖 ViewModel/服务和 Headless 可测项；发布 exe 冒烟脚本负责启动、窗口存活、目录创建与日志检查；原生划选手感/视觉底色列入“AI 桌面实测或待用户手测”并如实记录，不得把未做的 GUI 手测写成通过。

### 6.2 验收证据

- 自动化测试列出每项通过情况；
- 桌面实测或用户手测记录多 Tab 独立性、一次 Undo、复制粘贴、Selection、`Ctrl+S` 与 `SelectableTextBlock` 部分复制；未执行的手测明确标未验证；
- 将“可复用 API 签名清单”写入 **`specs/verification/M0_REPORT.md`**（实施回复只附摘要与链接），供新对话中的 M2/M5 直接读取；
- 若某 API 与计划示例不一致，以实际编译和运行结果更新实现，不改 Avalonia 大版本。

## 7. 建议测试清单

- `AppPaths` 各路径均位于指定 exe 根下，目录只创建到预期位置；
- 目录重复初始化幂等；
- 不可写/路径占用为文件时返回明确失败，不发生无意义异常吞噬；
- 主窗口三个活动栏项切换左侧面板但常驻编辑器工作区实例不重建，右上角 `设置` 按钮打开同一设置容器；
- `ISettingsStore` 初版原子写入、并发更新不丢字段、损坏 JSON 不覆盖原文件、Top-K/阈值/自定义模型下载源/预留档案字段往返一致；
- 编辑器脏标记、选区读写、单步 Undo 和快捷键命令路由、`SelectableTextBlock` 文本原样保留；
- 自包含发布不是测试替代项，必须执行真实 exe。

## 8. 完成交付物

1. Git 仓库已初始化（如原本没有）并完成 M0 基线提交，`.gitignore` 覆盖 `/models/` 与个人数据；
2. 可构建解决方案、锁定依赖和基础测试；
3. 可启动的 Solarized Light 四区外壳（含常驻编辑器工作区、右上角 `设置` 按钮与统一设置页容器）；
4. `ISettingsStore` 初版原子存储（含检索与自定义模型下载源字段）；
5. AvaloniaEdit 与 `SelectableTextBlock` 冒烟验证及 API 清单（落盘在 `specs/verification/M0_REPORT.md`）；
6. `publish/MyNote/MyNote.exe` 自包含实测记录（同样写入 `specs/verification/M0_REPORT.md`）；
7. M1/M2 可继续接入的路径、日志、主题、设置和依赖注入基础。
