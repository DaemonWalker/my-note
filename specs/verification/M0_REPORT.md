# MyNote V1 — M0 里程碑验收报告

- 验收日期：2026-12-23（本机 Windows x64，Git Bash 环境）
- 执行范围：严格仅 M0（M0-1～M0-4）。未实现 M1～M5 业务功能，未引入模型下载、ONNX、切片、索引、SQLite、LLM HTTP/SSE、正式笔记文件管理、草稿持久化、格式化 11 项工具栏、Markdown 渲染库、语法高亮、WebView 或主题切换控件。
- 初始 Git 基线提交：`7d1ff46`（`chore: initialize repository and M0 solution baseline`）；本报告与 M0 完整实现形成后续 M0 提交（见 Git 历史）。

## 1. 环境事实与版本口径（以实测为准）

| 项 | 实测结果 | 说明 |
|---|---|---|
| `dotnet` 路径 | `C:\Program Files\dotnet\dotnet.exe` | 默认 PATH 无 `dotnet`，执行时 `export PATH="/c/Program Files/dotnet:$PATH"` |
| SDK 解析结果 | `11.0.101` | `global.json` 固定 `"version": "11.0.100"` + `"rollForward": "latestPatch"`；仓库根目录 `dotnet --version` 输出 `11.0.101`（本机只装 11.0.101，未装 11.0.100）。式样书 3.2 节文字写的“输出为 11.0.100”按用户给定实际环境事实修正 |
| 目标框架 / 运行时 | `net10.0` / 自包含 `win-x64` | 未改成 `net11.0`；方案 A（用 SDK 11 编译/发布 `net10.0`）一次通过，无需启用方案 B |
| 自包含运行时版本 | `Microsoft.NETCore.App` `10.0.16` | NuGet 运行时包 `Microsoft.NETCore.App.Runtime.win-x64` 下载版本 `10.0.16`；`publish/MyNote/MyNote.runtimeconfig.json` 中 `tfm=net10.0`、`includedFrameworks=[{name:"Microsoft.NETCore.App", version:"10.0.16"}]`；exe 日志实测 `框架=.NET 10.0.16，CLR版本=10.0.16` |
| 本机共享运行时现状 | 仅有 `11.0.1`，无 `10.x` 共享运行时 | 因此测试工程（框架依赖型）在 `tests/MyNote.Tests.csproj` 显式配置 `<RollForward>LatestMajor</RollForward>`，使 `dotnet test` 的测试宿主在本机 `.NET 11.0.1` 上运行（被测发布 exe 本身仍为自包含 `.NET 10.0.16`，互不影响）。App 自身未加 `RollForward` |
| Python | 仅用于开发期发布冒烟脚本 `tools/smoke_m0_publish.py` | App 运行时、发布产物与 `dotnet test` 测试执行全程零 Python |

## 2. 锁定的 NuGet 包与依赖树核对

### 2.1 顶层精确版本（无浮动版本）

`src/MyNote/MyNote.csproj`：

- `Avalonia` = `12.2.2`
- `Avalonia.Desktop` = `12.2.2`
- `Avalonia.Themes.Fluent` = `12.2.2`
- `Avalonia.Fonts.Inter` = `12.2.2`
- `Avalonia.AvaloniaEdit` = `12.0.0`
- `CommunityToolkit.Mvvm` = `8.4.2`
- `Microsoft.Extensions.DependencyInjection` = `10.0.16`

`tests/MyNote.Tests/MyNote.Tests.csproj`：

- `Avalonia.Headless.XUnit` = `12.2.2`（传递引入 `Avalonia.Headless` `12.2.2` 与 `xunit.v3.extensibility.core` `[3.2.2, 4.0.0)`）
- `xunit.v3` = `3.2.2`（3.x 最新稳定版；4.0.x 超出 Avalonia Headless 依赖区间上限）
- `xunit.runner.visualstudio` = `3.1.5`
- `Microsoft.NET.Test.Sdk` = `18.13.0`

按用户指令与 M0 范围，`Microsoft.Data.Sqlite`、`Microsoft.ML.OnnxRuntime`、`Microsoft.ML.Tokenizers` 未在 M0 引入，留待 M1/M3 锁定精确稳定版。OpenAI SDK 未引入。

### 2.2 传递依赖核对（来自 `project.assets.json` 与 `dotnet list package --include-transitive`）

Avalonia 系全部包版本：

- `12.2.2`：`Avalonia`、`Avalonia.Desktop`、`Avalonia.Themes.Fluent`、`Avalonia.Fonts.Inter`、`Avalonia.FreeDesktop`、`Avalonia.FreeDesktop.AtSpi`、`Avalonia.HarfBuzz`、`Avalonia.Native`、`Avalonia.Remote.Protocol`、`Avalonia.Skia`、`Avalonia.Win32`、`Avalonia.X11`、`Avalonia.Headless`、`Avalonia.Headless.XUnit`。
- `12.0.0`：`Avalonia.AvaloniaEdit`、`Avalonia.BuildServices`（Avalonia 构建任务包，12.0.0 属 12 主版本）。
- `2.1.27548.20260419`：`Avalonia.Angle.Windows.Natives`（ANGLE 原生图形库独立版本线，不是 Avalonia 11 框架）。
- 非 Avalonia 原生依赖：`SkiaSharp 3.119.4`、`HarfBuzzSharp 8.3.1.3`、`MicroCom.Runtime 0.11.7`、`Tmds.DBus.Protocol 0.94.1`。
- **核对结论：依赖树中无任何 Avalonia `11.x` 包混入。**

## 3. M0-1～M0-4 完成项摘要与边界核对

### M0-1 解决方案、Git 与依赖锁定

- `git init` 已完成，仓库本地 `user.name = "MyNote Dev"`、`user.email = "mynote-dev@local"`；`.gitignore` 与基线提交 `7d1ff46` 先于功能代码建立。
- `MyNote.sln`（经典 `.sln` 格式；SDK 11 的 `dotnet new sln` 默认生成 `slnx`，故显式用 `-f sln` 并校正条目），`dotnet sln MyNote.sln list` 正确列出 `src\MyNote\MyNote.csproj` 与 `tests\MyNote.Tests\MyNote.Tests.csproj`。
- `global.json` 固定 `11.0.100` + `rollForward: latestPatch`；目标框架 `net10.0`，启动程序集与 exe 名均为 `MyNote`（`AssemblyName=MyNote`、`OutputType=WinExe`）。
- `<AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>`、`<Nullable>enable</Nullable>`、`<ImplicitUsings>enable</ImplicitUsings>` 均已设置；所有 AXAML 根节点与 `DataTemplate` 均写 `x:DataType`，编译绑定 0 警告通过。
- `.gitignore` 覆盖 `bin/`、`obj/`、`publish/`、`TestResults/`、`*.trx`、`.venv*`、根 `/models/`（整目录）、`/data/`、`/logs/`、`/notes/`、`/trash/`、`/config/settings.json`、`/config/*.bak` 等；不排除 `Fixtures/` 下的基准 JSON 或小配置模板（当前仓库无个人配置、Key、笔记或模型权重文件）。
- ViewModel 不依赖具体窗口：对话框通过 `ISettingsWindowService`（`SettingsWindowService` 实现）打开/聚焦；剪贴板通过 `IClipboardService`（`AvaloniaClipboardService` 实现）接入。

### M0-2 路径、目录、日志、设置与原生弹窗

- `src/MyNote/Infrastructure/AppPaths.cs`：生产构造函数从 `Environment.ProcessPath` 所在目录（回退 `AppContext.BaseDirectory`）解析 `Root`，暴露 `Root`、`NotesDirectory`、`TrashDirectory`、`ModelsDirectory`、`EmbeddingModelDirectory`（`models/bge-small-zh-v1.5`）、`DataDirectory`、`ConfigDirectory`、`LogsDirectory`、`SettingsFile`、`IndexDatabaseFile`，全部 `Path.Combine` 拼接。内部构造函数 `internal AppPaths(string rootDirectory)` 仅供测试（`InternalsVisibleTo`），生产入口不读取任何自定义根目录配置。`IsUnderRoot` 使用 `OrdinalIgnoreCase` Windows 语义并防止前缀兄弟目录误判。
- 目录初始化顺序：`StartupInitializer.Initialize` 先初始化 `FileLogger`（同时创建 `logs/` 并立即写入一行验证可写），再执行 `AppPaths.VerifyWritable()`（`EnsureDirectories` + 根/notes/config 写入探针文件并删除）。
  - 日志不可写（含 `logs` 被同名文件占用）：在任何 Avalonia 窗口创建前调用 `INativeErrorDialog`（Win32 `user32.dll` `MessageBoxW`）弹出中文标题 `MyNote 日志目录不可写`，受控返回退出码 `3`（`ExitCodeLogUnavailable`）。
  - 其他目录创建失败/不可写：先写入文件日志错误（`logs` 可写时），再弹原生中文弹窗 `MyNote 数据目录不可用`，受控返回退出码 `2`（`ExitCodeDataDirectoryUnavailable`）。
  - 单元测试以假 `INativeErrorDialog` 断言调用次数与中文内容；发布 exe 进程冒烟在真实 `MyNote.exe` 进程上实测两种弹窗、点击 OK 与自行退出码（见第 5 节）。
- 文件日志 `FileLogger`：按日分文件 `logs/mynote-yyyyMMdd.log`（UTF-8 无 BOM），行含时间偏移、级别、脱敏消息、异常类型/消息/调用栈；`FileShare.ReadWrite | FileShare.Delete` 打开并加锁串行写入；日志内部异常被捕获不再抛出（不会形成日志异常死循环）。`LogSanitizer` 用正则对 `Authorization`（Bearer/Basic）与 `ApiKey` 值打 `***REDACTED***`。`AppDomain.CurrentDomain.UnhandledException`、`TaskScheduler.UnobservedTaskException` 与 `Main` 顶层异常捕获均记录日志。
- 统一设置存储 `ISettingsStore` / `SettingsStore`（DI 单例，`config/settings.json`）：
  - 初版字段 JSON 名固定：`TopK`（默认 5）、`SimilarityThresholdEnabled`（默认 true）、`SimilarityThreshold`（默认占位工程值 **`0.5`**，M3 校准后更新默认值）、`CustomModelDownloadBaseUrl`（默认 `""`）、`Profiles`（默认 `[]`，`ModelProfile` 预留 `Id/Name/Provider/BaseUrl/ApiKey/ModelName`）、`ActiveProfileId`（默认 null）。`AppSettings` 与 `ModelProfile` 均带 `[JsonExtensionData]` 保留未知字段（含嵌套字段往返验证）。
  - 原子写入：同目录临时 `.settings-<guid>.tmp` 写入并 `Flush(true)` → `File.Move(..., overwrite: true)` 替换，finally 清理临时文件。`SemaphoreSlim` 串行化 `LoadAsync`/`UpdateAsync` 的读-改-写，并发更新不丢字段。
  - 损坏 JSON 或非法字段值（如 `TopK<=0`、阈值不在 `0～1`、`CustomModelDownloadBaseUrl` 为 null）：返回中文 `LastLoadError`，复制备份到 `settings.json.corrupt-<时间戳>.bak`，**原文件字节保持不变**；`_isCorrupted=true` 时 `UpdateAsync` 直接抛出 `SettingsStoreException` 拒绝用默认值覆盖含 API Key 的文件。
  - 写入失败：抛出中文 `SettingsStoreException`，`Current` 保持原有效值、原文件不变、临时文件清理（测试用 `BeforeCommitForTests` 注入失败与参数校验失败双重验证）。

### M0-3 Solarized Light 与应用外壳

- `src/MyNote/Themes/SolarizedLight.axaml`（`ResourceDictionary` 经 `ResourceInclude` 合并进 `Application.Resources`，`App.axaml` 固定 `RequestedThemeVariant="Light"`）：
  - 调色板资源：`SolarizedBase3Brush #FDF6E3`、`SolarizedBase2Brush #EEE8D5`、`SolarizedBase00Brush #657B83`、`SolarizedBase01Brush #586E75`、`SolarizedBase1Brush #93A1A1`、`SolarizedBlueBrush #268BD2`、`SolarizedGreenBrush #859900`、`SolarizedCyanBrush #2AA198`、`SolarizedSelectionBrush #DDD6C1`、`SolarizedBubbleFillBrush #F5EEDC`、`SolarizedBubbleBorderBrush #D3C9B4`。
  - FluentTheme Brush 覆盖：输入框/ComboBox/按钮（含 PointerOver/Pressed/Disabled/Foreground/Border）/Tab 各状态/滚动条/弹层（`MenuFlyout*`、`ToolTip*`）/选中高亮/`SystemControl*` 前景背景及禁用态。Headless 测试直接断言窗口内真实 `TextBox.Background = #FDF6E3`、`Button.Background = #EEE8D5` 生效。
- `src/MyNote/Views/MainWindow.axaml`：
  - 四区固定布局：`48px 活动栏` + `280px 左侧三视图面板` + `常驻编辑器工作区`，底部横贯状态栏（索引状态 / 进度 / 非阻塞提示 / 运行时信息）。
  - 活动栏为 3 个纯矢量 `<Path>` 图标（笔记列表 / AI 问答 / 扩写，中文 ToolTip），当前项图标 `#268BD2` 高亮 + 左侧 3px 蓝色指示条；点击只改左侧 `IsVisible` 与 `LeftPanelTitle`，不替换工作区。三个左侧面板在会话内保持各自输入状态（测试验证 `NotesSearchInput`、`ChatInputDraft`、`ExpansionInputDraft` 切换后原样保留）。
  - 编辑器工作区含占位工具栏（保存 Ctrl+S 与 M0 冒烟验证按钮，11 项格式化工具栏仅占位文字说明在 M2 接入，不放任何格式按钮）、自定义 Tab 标签条（`*` 脏标记）与非虚拟化 `<Panel>` 承载每个 Tab 原生 `<TextEditor>`（切换 Tab 或左栏均不销毁 `TextEditor`/`TextDocument` 实例，Headless 用 `ReferenceEquals` 断言通过）。工作区维护 `RecentNoteTab`（最近激活笔记 Tab）并在状态行显示。
  - 右上角 `ComboBox`（全局激活档案下拉占位）与 `设置` 按钮：点击打开/聚焦同一个 `SettingsWindow` 统一容器（`SettingsWindowService` 单实例聚焦；关闭后再打开仍为同一 `SettingsWindow` 容器类）。容器内含“检索设置区”（Top-K、阈值开关、阈值、自定义模型下载根地址，绑定同一 `ISettingsStore`）与“档案设置预留区”（M4 填充），无主题切换控件。

### M0-4 多 Tab AvaloniaEdit 与 `SelectableTextBlock` 冒烟

- 工作区固定含 2 个冒烟 Tab（`冒烟笔记 1`、`冒烟笔记 2`），各自独立 `new TextDocument()`、独立文本、独立 Undo 栈与独立选择区。开发期手动保存路径写在 `data/editor-smoke/*.md`（不在 `notes/` 下生成假笔记，避免干扰 M2 列表）。该冒烟载体已标明 M2 替换。
- 11 项签名核对与逐项测试结论见第 6、7 节。

## 4. 标准命令执行与原始结果摘要

全部在仓库根目录、先 `export PATH="/c/Program Files/dotnet:$PATH"` 执行：

| 命令 | 结果摘要 |
|---|---|
| `dotnet --version` | 输出 `11.0.101`（退出码 0） |
| `dotnet restore MyNote.sln` | 成功：`所有项目均是最新的，无法还原`（无警告、无错误，退出码 0） |
| `dotnet build MyNote.sln -c Debug` | 成功：生成 `src/MyNote/bin/Debug/net10.0/win-x64/MyNote.dll` 与 `tests/.../MyNote.Tests.dll`；**0 个警告，0 个错误** |
| `dotnet test MyNote.sln -c Debug` | 通过：`失败: 0，通过: 30，已跳过: 0，总计: 30`（耗时约 2 s，退出码 0；测试宿主按 `RollForward=LatestMajor` 在 `.NET 11.0.1` 运行，VSTest Adapter `3.1.5`） |
| `dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote` | 成功：输出到 `publish/MyNote\`，0 错误（退出码 0）；随后冒烟前已清理目录内残留运行时子目录再实测 |
| `py tools/smoke_m0_publish.py` | 输出 `[PASS] M0 发布进程冒烟全部通过`，退出码 0（详见第 5 节） |
| `dotnet list src/MyNote package --include-transitive` / `dotnet list tests/MyNote.Tests package --include-transitive` | 顶级版本如上 2.1，传递版本如上 2.2，无 Avalonia 11 |

## 5. 发布 exe 进程级冒烟（真实 `MyNote.exe`，非 `dotnet run`）

脚本：`tools/smoke_m0_publish.py`（仅开发期验收脚本，App/测试不调用；失败场景在 `%TEMP%` 下用硬链接复制发布二进制，测试后整目录删除）。

### 5.1 产物与正常启动/关闭实测

- 发布目录文件数 `229`；总大小 `216,970,790` 字节（`206.92 MiB`）；含 `coreclr.dll`、`clrjit.dll`（自包含运行时文件齐全）；`MyNote.runtimeconfig.json` 的 `tfm` 为 `net10.0`，`includedFrameworks` 为 `[{"name": "Microsoft.NETCore.App", "version": "10.0.16"}]`。
- 直接 `subprocess.Popen([".../publish/MyNote/MyNote.exe"])` 启动：
  - 找到主窗口句柄且标题为 `"MyNote"`；运行 3 秒后进程仍存活且窗口仍在。
  - exe 同级创建目录实测全部为 `true`：`notes`、`trash`、`models`、`models/bge-small-zh-v1.5`、`data`、`config`、`logs`。
  - 进程运行期间以 `CreateFileW`（`FILE_SHARE_READ|WRITE|DELETE`）直接读取活动日志文件，实测启动行原文：
    `2026-12-23 20:49:06.141 +08:00 [Info] 应用启动：框架=.NET 10.0.16，CLR版本=10.0.16，运行时标识=win-x64，系统=Microsoft Windows 10.0.26300，进程架构=X64，Root=C:\Users\21513\workspace\my-note\publish\MyNote，ProcessPath=C:\Users\21513\workspace\my-note\publish\MyNote\MyNote.exe`
    （`Has runtime .NET 10` 判定为 `true`）
  - 通过 Win32 `PostMessageW(hwnd, WM_CLOSE, 0, 0)` 触发正常窗口关闭（不弹确认框），15 秒内进程自行退出：`exit_code = 0`，日志含 `应用正常退出，退出码=0`（未使用强杀）。

### 5.2 日志不可写场景（`logs` 被同名文件占用）

- 真实 `MyNote.exe` 在窗口启动前弹出的 Win32 原生对话框被 `FindWindowW` 找到：`dialog_caption = "MyNote 日志目录不可写"`（窗口类 `#32770`），`GetWindowTextW` 读取正文：
  `程序无法写入日志目录：\n<临时目录>\logs\n\n原因：Cannot create '...' because a file or directory with the same name already exists.\n\n为保证运行与异常记录可用，程序将退出。请检查该目录权限或将 MyNote 移动到可写位置后重试。`
- 通过 `FindWindowEx` 定位 OK 按钮并 `SendMessage(BM_CLICK)` 点击确定，进程**自行退出**（`exited_without_kill = true`），退出码 **`3`**（未强杀）。

### 5.3 数据目录不可写场景（`config` 被同名文件占用，`logs` 可写）

- 原生对话框标题 `"MyNote 数据目录不可用"`，中文正文包含完整不可写路径、原因与“请将整个 MyNote 文件夹移动到当前用户有写入权限的位置（例如桌面或文档目录，不要放在 Program Files 等受保护目录中）”指引。
- 点击 OK 按钮后进程自行退出，退出码 **`2`**；`logs/mynote-*.log` 中实测含 `数据目录初始化/可写检查失败` 错误日志（`error_logged_to_file = true`）。

### 5.4 清理结果

- 冒烟结束后已删除 `publish/MyNote` 下本次创建的 `notes/`、`trash/`、`models/`、`data/`、`config/`、`logs/` 临时运行目录，保留干净的 `publish/MyNote` 自包含二进制发布产物（`publish/` 在 `.gitignore` 中）。当前冒烟无任何临时模型文件（M0 无模型）。
- `%TEMP%` 下所有硬链接失败测试目录、测试临时根目录与探针临时文件均已清理。

## 6. 11 项专项冒烟逐项结论（自动化实测 vs 待手测）

测试文件：`tests/MyNote.Tests/EditorAndBubbleSmokeTests.cs`、`SelectableTextBlockMouseTests.cs`、`MainWindowShellTests.cs`。

| # | 验证点 | 自动化实测结果 | 人工手测状态 |
|---|---|---|---|
| 1 | UTF-8 文本载入 `Document.Text`，获取文本写回文件 | 通过（`Item1_Utf8Text_LoadsIntoDocumentText_AndWritesBackUtf8WithoutBom`：含中文+emoji+Markdown，写回无 BOM，字节解码与 `Document.Text` 完全一致） | 不涉及纯手测项（已在 exe 冒烟载体可操作） |
| 2 | 文本修改事件驱动 `IsDirty` 与标题 `*`，保存清除 `*` | 通过（`Item2_DocumentTextChanged_...`：`TextDocument.TextChanged` 触发，标题 `笔记A`↔`笔记A*`，`SaveAsync` 写盘后清除） | 未验证（待用户手测视觉星号切换） |
| 3 | 获取当前激活编辑器及 `SelectionStart`/`SelectionLength` | 通过（`Item3_ActiveEditor_...`：切到 Tab 2 后 `GetActiveEditorTab()` 指向 Tab 2，`TextEditor.SelectionStart/Length/SelectedText` 与 `Document.GetText` 一致） | 未验证（待用户手测） |
| 4 | 程序化 Selection 选中指定范围、滚动可见并聚焦、选区底色生效 | 部分自动化通过：范围选中、滚动调用与 `#DDD6C1` 的 `TextArea.SelectionBrush` 属性值断言通过（`Item4_ProgrammaticSelection_...`），`TextArea` 聚焦断言通过 | 选区视觉底色渲染效果、滚动后肉眼位置：**未验证（待用户手测）**（可在 exe 点“选区定位高亮”按钮） |
| 5 | 选区替换、光标处插入、原选区快照校验文档读取 | 通过（`Item5_ReplaceSelection_...`：`GetText`、`CreateSnapshot` 不可变快照 `snapshot.Text` 修改后仍保留原文、`Replace` 替换、`CaretOffset`+`Insert` 光标插入均断言通过） | 不涉及 |
| 6 | 文本包裹放入一个 Undo 单元，一次 Ctrl+Z 撤销整次操作 | 通过（`Item6_WrapSelection_...`：包裹为精确 `original.Replace("独立内容", "**独立内容**")`；`UndoStack.Undo()` 一次恢复原文；再次包裹后经窗口真实 Headless `KeyPress(Key.Z, Control)` 一次 Ctrl+Z 恢复原文） | 物理键盘手感：**未验证（待用户手测）**（可点“** 包裹”后用键盘 Ctrl+Z） |
| 7 | 程序化写回放入一个 Undo 单元，一次 Ctrl+Z 完整撤销 | 通过（`Item7_ProgrammaticWriteback_...`：单 Undo 组写回后经窗口真实 `KeyPress` Ctrl+Z 完整恢复原文） | 物理键盘手感：**未验证（待用户手测）**（可点“程序化写回”后 Ctrl+Z） |
| 8 | `Ctrl+S` 只触发当前激活编辑器保存命令 | 通过（`Item8_CtrlS_OnlyTriggersCurrentActiveEditorSave`：真实窗口 tunnel `KeyDown` + `KeyPress(Key.S, RawInputModifiers.Control, ...)`，Tab 1 修改后 Tab 2 保持未保存带 `*`，切 Tab 再按只保存 Tab 2） | 物理键盘按键手感：**未验证（待用户手测）** |
| 9 | Avalonia 12 剪贴板 `DataTransfer`、`SetDataAsync` / `TryGetTextAsync` | 通过（`Item9_Clipboard_DataTransfer_SetDataAsync_TryGetTextAsync_...`：真实 `TopLevel.Clipboard` 写入 `DataTransfer` 再 `TryGetTextAsync()` 读回完全一致；`AvaloniaClipboardService` 读写往返一致；UI 冒烟页“复制气泡全文”按钮使用同一服务） | 外部应用间复制粘贴互通：**未验证（待用户手测）**（Headless 剪贴板为平台内实现，非 Windows 系统剪贴板跨进程互通验证） |
| 10 | 焦点事件真实签名 + 焦点离开编辑器到侧栏后最近激活笔记 Tab 保持 | 通过（`Item10_FocusEvents_UseFocusChangedEventArgs_...`：`EventHandler<FocusChangedEventArgs>` 收到非空参数与 `NewFocusedElement`；Tab 2 激活后焦点进 `NotesSearchBox`、`ChatInputBox`，`RecentNoteTab` 仍指向 Tab 2） | 不涉及额外手测项 |
| 11 | `SelectableTextBlock` 原样显示 `**`/反引号/三反引号；鼠标划选部分原文后剪贴板得到精确 Markdown 子串 | 通过（`Item11_SelectableTextBlock_...` 程序化部分区间 + `Copy()` 读回精确子串；`SelectableTextBlock_MouseDragSelectsSubstring_...` 用真实 Headless `MouseDown`/`MouseMove(RawInputModifiers.LeftMouseButton)`/`MouseUp` 拖拽产生部分选区，`Copy()` 后从剪贴板读回的字串等于 `SelectedText` 且是原文精确子串） | 真实桌面鼠标划选手感与选区视觉高亮：**未验证（待用户手测）**（可在左侧“AI 问答”面板的 M0 气泡上划选复制） |

主窗口外壳额外自动化证据（`MainWindowShellTests`）：
- 用真实 Headless 鼠标点击三个活动栏按钮中心：中文标题依次切为 `笔记列表`/`AI 问答`/`扩写`，当前高亮布尔与面板 `IsVisible` 正确；工作区容器与全部 `TextEditor` 实例 `ReferenceEquals` 不变。
- 左侧各输入框状态跨活动视图切换保留；默认 `1280×780` 与缩放后 `1024×640` 下三列不重叠、工作区尺寸充足。
- `设置` 按钮重复点击只存在一个可见 `SettingsWindow` 且同一实例；在设置容器修改 Top-K 与自定义模型下载地址并保存，`config/settings.json` 原子落盘成功。

## 7. 可复用 API 签名清单（Avalonia `12.2.2` / AvaloniaEdit `12.0.0` 实测）

> 以下签名均经 NuGet 程序集反射 dump 核对并由本项目编译与测试实际调用验证。M2 / M5 请直接按本节口径编写，避免沿用 Avalonia 11 旧签名。

### 7.0 两个必须先配好的前置条件（踩坑实证）

1. **AvaloniaEdit 12 必须显式引入自带主题资源，否则 `TextEditor.Template == null`、视觉子树为 0 个控件、`TextArea` 不在窗口视觉根下且无法聚焦**：
   - `Base.xaml` 编译类型是 `Avalonia.Controls.ResourceDictionary`（不能放 `Styles`，会报 `AVLN2000`），应放 `Application.Resources.MergedDictionaries`：
     `<ResourceInclude Source="avares://AvaloniaEdit/Themes/Base.xaml" />`
   - Fluent 主题样式是 `IStyle`，放 `Application.Styles`（`<FluentTheme />` 之后）：
     `<StyleInclude Source="avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml" />`
   - 另有 `<StyleInclude Source="avares://AvaloniaEdit/Themes/Simple/AvaloniaEdit.xaml" />`（Simple 主题备选，本项目未使用）。
2. **Avalonia 12 的 `ControlTheme` 按控件精确类型匹配，不要无主题地继承 `TextEditor` 子类**：
   - 实测 `class SolarizedEditor : TextEditor` 默认拿不到 `TextEditor` 的 `ControlTheme`（`Template` 为 null），需手动赋 `Theme` 资源或直接用原生 `<TextEditor>`。本项目采用原生 `<TextEditor xmlns:ae="using:AvaloniaEdit">` + `Window.Styles` + 代码后置事件接线（`MainWindow.axaml` / `.cs`）。

### 7.1 UTF-8 文本载入 / 写回

- 命名空间：`AvaloniaEdit`（`TextEditor`）、`AvaloniaEdit.Document`（`TextDocument`）。
- `TextEditor.Document` 是 `StyledProperty<TextDocument?>`（字段 `TextEditor.DocumentProperty`），AXAML 可绑 `<ae:TextEditor Document="{Binding Document, Mode=OneWay}" />`。
- `TextEditor.Text` 有 C# `get_Text(): string` / `set_Text(string)`，但**不是 `StyledProperty`**（没有 `TextProperty` 静态字段），不要对它写常规双向依赖属性绑定。
- `TextEditor.Load(Stream)`、`Load(string fileName)`、`Save(Stream)`、`Save(string fileName)` 存在；`TextEditor.Encoding` 为 `Encoding` 属性。
- `TextDocument.Text { get; set; }`、`TextLength { get; }`、`GetText(int offset, int length)`、`WriteTextTo(TextWriter)` 均实测可用。
- 写 UTF-8 无 BOM：本项目统一 `new UTF8Encoding(false).GetBytes(Document.Text)` 写临时文件后 `File.Move(tmp, target, overwrite: true)`。

### 7.2 文本修改事件与脏标记 `*`

- `TextDocument.TextChanged` 事件签名：`event EventHandler`（参数 `EventArgs`，不是旧版 `TextChangedEventArgs`）。
- `TextEditor.TextChanged` 事件签名：`event EventHandler`。
- 其它文档事件：`Changing` / `Changed` 为 `EventHandler<DocumentChangeEventArgs>`，`DocumentChanged`（在 `TextEditor` 上）为 `EventHandler<DocumentChangedEventArgs>`。
- 本项目在 `EditorTabViewModel` 订阅 `Document.TextChanged`（`OnDocumentTextChanged(object? sender, EventArgs e)`）驱动 `IsDirty` 与 `Title`（`IsDirty ? BaseTitle + "*" : BaseTitle`）。

### 7.3 当前编辑器与选区起止读取

- `TextEditor` 直接暴露：
  - `int SelectionStart { get; set; }`
  - `int SelectionLength { get; set; }`
  - `string SelectedText { get; set; }`（getter 返回当前选中文本；替换写回优先用 `Document.Replace` + Undo 组）
  - `int CaretOffset { get; set; }`
  - `bool CanUndo { get; }`、`bool CanRedo { get; }`、`bool CanCopy { get; }`

### 7.4 程序化 Selection、滚动可见、聚焦与选区底色

- `void TextEditor.Select(int start, int length)`、`SelectAll()`。
- `void TextEditor.ScrollTo(int line, int column)`（行、列从 1 开始：`var loc = Document.GetLocation(offset); editor.ScrollTo(loc.Line, loc.Column);`）、`ScrollToLine(int line)`、`ScrollToVerticalOffset(double offset)`。`ScrollToCaret` 不存在。
- **焦点必须给 `TextArea`**：实测 AvaloniaEdit 12 中 `TextEditor.Focusable == False`（`editor.Focus(...)` 返回 `false`），而 `TextArea.Focusable == True`。正确写法：
  `editor.TextArea.Focus(Avalonia.Input.NavigationMethod.Unspecified, Avalonia.Input.KeyModifiers.None)`（`NavigationMethod` 枚举中无 `Programmatic` 值；`Focus` 方法签名为 `Focus(NavigationMethod, KeyModifiers)`）。
- 选区底色在 `TextArea` 上（不在 `TextEditor` 上）：`TextArea.SelectionBrush`（`IBrush`）、`SelectionCornerRadius`（`double`）、`SelectionForeground`（`IBrush`）。
  - XAML 方式（命名空间 `xmlns:edit="using:AvaloniaEdit.Editing"`）：`<Style Selector="edit|TextArea"><Setter Property="SelectionBrush" Value="{StaticResource SolarizedSelectionBrush}" /></Style>`。
  - 代码方式：`editor.TextArea.SelectionBrush = new SolidColorBrush(Color.Parse("#DDD6C1"));`（实测类型为 `SolidColorBrush`，颜色 `#DDD6C1`）。

### 7.5 选区替换、光标插入与原选区快照读取

- `void TextDocument.Replace(int offset, int length, string text)`（另有 `ISegment` / `ITextSource` 重载）。
- `void TextDocument.Insert(int offset, string text)`、`void TextDocument.Remove(int offset, int length)`。
- `string TextDocument.GetText(int offset, int length)`、`string GetText(ISegment segment)`。
- 不可变原选区快照：`ITextSource TextDocument.CreateSnapshot(int offset, int length)`，`string ITextSource.Text`（文档后续修改不影响快照内容，适合 M5“原选区快照校验”）。
- `TextArea.Selection`（`AvaloniaEdit.Editing.Selection`）有 `ReplaceSelectionWithText(string newText)`、`GetText()`、`CreateDataObject(TextArea)`、`Length`、`IsEmpty` 等；需要跨键盘光标与单 Undo 控制时推荐显式 `Document.Replace(start, length, text)`。

### 7.6 / 7.7 单步 Undo 组与程序化写回

- 类型：`TextDocument.UndoStack`（`AvaloniaEdit.Document.UndoStack`）。
- 方法签名：
  - `void StartUndoGroup()`、`void StartUndoGroup(object? groupDescriptor)`
  - `void EndUndoGroup()`、`void StartContinuedUndoGroup(object? groupDescriptor = null)`
  - `bool CanUndo { get; }`、`void Undo()`、`void Redo()`、`void ClearAll()`
  - `void MarkAsOriginalFile()`、`bool IsOriginalFile { get; }`
  - 注意：`StartUndoGroup` **返回 `void` 而非 `IDisposable`**，用 `try { ... } finally { EndUndoGroup(); }`，不是 `using`。
  - 另一路 `TextEditor.Undo()` 返回 `bool`（命令绑定场景可用）。
- 本项目封装：`EditorTabViewModel.WrapSelection(prefix, suffix)` 与 `ReplaceSelectionInSingleUndo(newText)` 均把 `Document.Replace` 包在单个 `StartUndoGroup`/`EndUndoGroup` 内，一次 `UndoStack.Undo()` 或一次 `Ctrl+Z` 完整撤销。
- **UI 线程硬约束（实测踩坑）**：`await` 文件写入后线程可能回到线程池；若在非 UI 线程调用 `UndoStack.MarkAsOriginalFile()`，会通过 AvaloniaEdit `WeakEventManager` 触发 `TextEditor.HandleIsOriginalChanged` → `AvaloniaObject.GetValue(DocumentProperty)` → 抛 `TargetInvocationException`（内层 `InvalidOperationException: The calling thread cannot access this object because a different thread owns it`）。所有 `Document` 文本/撤销栈状态变更及绑定通知须用 `Dispatcher.UIThread` 封送回 UI 线程执行（参考 `EditorTabViewModel.RunOnUiThreadAsync`）。

### 7.8 `Ctrl+S` 快捷键与路由

- 本项目在主窗口构造函数用隧道事件拦截，确保先于编辑器内部处理且不重复触发：
  `AddHandler(InputElement.KeyDownEvent, OnWindowKeyDownTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);`
  条件 `e.Key == Key.S && (e.KeyModifiers & KeyModifiers.Control) != 0`，置 `e.Handled = true` 后调用 `WorkspaceViewModel.SaveActiveTabAsync()`（`GetActiveEditorTab()` 只取当前激活 Tab）。`Ctrl+Z` 在 `TextArea` 获得焦点后由 AvaloniaEdit 自身撤销处理（实测 `KeyPress` 可触发），无需在窗口拦截。

### 7.9 Avalonia 12 剪贴板 `DataTransfer` 与文本读写

- 命名空间：`Avalonia.Input`（`DataTransfer`、`DataTransferItem`、`DataFormat`、`IAsyncDataTransfer`、`AsyncDataTransferExtensions`）、`Avalonia.Input.Platform`（`IClipboard`、`ClipboardExtensions`）。
- `IClipboard` 来源：`TopLevel.GetTopLevel(control)?.Clipboard`（注意 **`TopLevel.Clipboard` 类型为 `IClipboard?`**，需判空；`Avalonia.Application.Current.ApplicationLifetime` 在 `[AvaloniaFact]` 测试上下文中为 `null`，不要强转 `IClassicDesktopStyleApplicationLifetime` 取 `Windows`）。
- 关键方法签名：
  - `void IClipboard.SetDataAsync(IAsyncDataTransfer dataTransfer)` → 实为 `Task SetDataAsync(IAsyncDataTransfer)`。
  - `Task<IAsyncDataTransfer?> IClipboard.TryGetDataAsync()`、`Task ClearAsync()`。
  - `DataTransfer` 实例方法：`void Add(DataTransferItem item)`（`DataTransfer` 可传给 `SetDataAsync`）。
  - `static DataTransferItem DataTransferItem.CreateText(string value)`。
  - `static DataFormat<string> DataFormat.Text { get; }`（泛型格式常量）。
  - 读取扩展：`static Task<string?> AsyncDataTransferExtensions.TryGetTextAsync(this IAsyncDataTransfer dataTransfer)`（在 `Avalonia.Input` 下 `using Avalonia.Input;` 即生效）。
  - `IClipboard` 便捷扩展（`Avalonia.Input.Platform.ClipboardExtensions`）：`Task<string?> TryGetTextAsync(this IClipboard clipboard)`、`Task SetTextAsync(this IClipboard clipboard, string text)`、`Task SetValueAsync<T>(IClipboard, DataFormat<T>, T)`、`Task<T?> TryGetValueAsync<T>(IClipboard, DataFormat<T>)`。
  - 旧 `SetTextAsync`/`GetTextAsync` 在 `IClipboard` 接口实例方法上**不存在**，只有 `ClipboardExtensions` 扩展形式；本项目统一用 `DataTransfer` + `SetDataAsync` 与 `TryGetDataAsync` + `TryGetTextAsync`（`AvaloniaClipboardService`）。
  - 注意 Headless 环境 `window.Clipboard` 为 Headless 平台内剪贴板，跨进程真实系统剪贴板互通仍需手测。

### 7.10 Avalonia 12 焦点事件真实签名与最近笔记 Tab 保持

- **Avalonia 12 不存在 `GotFocusEventArgs` / `LostFocusEventArgs`**（实测 `Type NOT FOUND`）。签名统一为：
  - `InputElement.GotFocus` / `LostFocus`：`event EventHandler<FocusChangedEventArgs>`（`RoutedEvent` 字段 `InputElement.GotFocusEvent` / `LostFocusEvent`）。
  - `Avalonia.Input.FocusChangedEventArgs` 属性：`IInputElement NewFocusedElement`、`IInputElement OldFocusedElement`、`NavigationMethod NavigationMethod`、`KeyModifiers KeyModifiers`（另有 `GettingFocus`/`LosingFocus` 使用 `FocusChangingEventArgs`）。
  - 订阅示例：`editor.GotFocus += (object? sender, FocusChangedEventArgs e) => ...;` 或 `editor.TextArea.GotFocus += ...`（`GotFocus` 为冒泡路由事件，焦点到 `TextArea` 时 `TextEditor` 上也能收到）。
- `TopLevel.FocusManager`（`IFocusManager`）的 `GetFocusedElement()` 获取当前焦点元素。
- 最近激活笔记 Tab 保持判定：只在笔记 Tab 被选中（`SelectedTab` 变更）或编辑器 `GotFocus`（`tab.NotifyEditorFocused()`）时更新 `WorkspaceViewModel.RecentNoteTab`；焦点进入侧栏/问答/扩写 `TextBox` 时不修改它（仅高亮 `IsActiveTab` 由选中 Tab 决定）。

### 7.11 `SelectableTextBlock` 纯文本原样显示与部分复制

- 命名空间与类型：`Avalonia.Controls.SelectableTextBlock`（继承 `Avalonia.Controls.TextBlock`），纯文本、无 Markdown 解析，`**`、`` ` ``、` ``` ` 在 `Text` 与 `SelectedText` 中原样保留。
- 实测属性与方法签名：
  - `string Text { get; set; }`（继承自 `TextBlock`）；`TextWrapping`（`TextWrapping.Wrap`）。
  - `int SelectionStart { get; set; }`（起始索引，含）
  - `int SelectionEnd { get; set; }`（结束索引，排他）——**注意属性名是 `SelectionEnd`，不是 `SelectionLength`**；选中长度 = `SelectionEnd - SelectionStart`。
  - `string SelectedText { get; }`、`bool CanCopy { get; }`
  - `IBrush SelectionBrush { get; set; }`、`SelectionForegroundBrush`
  - `void Copy()`、`void SelectAll()`、`void ClearSelection()`
  - `event EventHandler<RoutedEventArgs> CopyingToClipboard`
- 部分复制：鼠标拖拽产生选区后调用 `Copy()` 会把 `SelectedText` 精确子串写入剪贴板。Headless 鼠标拖拽模拟必须给移动事件传按键状态，否则按下起点后不扩展选区：
  `window.MouseMove(start); window.MouseDown(start, MouseButton.Left); window.MouseMove(end, RawInputModifiers.LeftMouseButton); window.MouseUp(end, MouseButton.Left, RawInputModifiers.LeftMouseButton);`

### 7.12 Avalonia 12 其它实测差异备忘（供后续里程碑避坑）

- `TextBox.Watermark` 在 Avalonia 12 已标记 `Obsolete`（编译警告 `AVLN5001`），改用 **`TextBox.PlaceholderText`**（`Watermark` 字符串本身未再使用）。
- Headless 模拟键盘扩展（`Avalonia.Headless.HeadlessWindowExtensions`）在 `12.2.2` 中**无默认参数**，5 个参数全必填：
  `void KeyPress(TopLevel topLevel, Key key, RawInputModifiers modifiers, PhysicalKey physicalKey, string keySymbol)`
  `void KeyRelease(TopLevel topLevel, Key key, RawInputModifiers modifiers, PhysicalKey physicalKey, string keySymbol)`
  示例：`window.KeyPress(Key.S, RawInputModifiers.Control, PhysicalKey.S, "s");`
- Headless 测试写法：NuGet 包用 `Avalonia.Headless.XUnit` `12.2.2`，程序集特性 `[assembly: AvaloniaTestApplication(typeof(MyNote.Tests.TestAppBuilder))]`（`Avalonia.Headless` 命名空间下 `AvaloniaTestApplicationAttribute`），`TestAppBuilder.BuildAvaloniaApp()` 返回 `AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions())`；测试方法标 `[AvaloniaFact]`（命名空间 `Avalonia.Headless.XUnit`，在 UI 线程执行）。测试前后用 `await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background)` 泵消息（`DispatcherPriority.Layout` 不存在，用 `Render`/`Background`）。

## 8. 建议人工手测步骤（供用户在本机执行 `publish/MyNote/MyNote.exe`）

1. 运行 `publish/MyNote/MyNote.exe`，确认固定浅色 Solarized Light 外观、无深色/主题切换入口、中文界面无乱码、活动栏三个纯矢量图标点击高亮切换且编辑器内容不丢。
2. 在 `冒烟笔记 1` 点“** 包裹”或先划选文字再包裹，按物理键盘 `Ctrl+Z` 一次确认整次撤销；点“程序化写回”后一次 `Ctrl+Z` 撤销。
3. 修改两个 Tab 内容均出现 `*`，切到其中一个按 `Ctrl+S` 确认仅当前 Tab 去掉 `*`；点左侧搜索框输入文字后按 `Ctrl+S` 确认仍保存最近激活笔记 Tab。
4. 点击“选区定位高亮”，肉眼确认选中范围、`#DDD6C1` 暖沙色选区底色与焦点滚回编辑区；打开“设置”两次确认聚焦同一窗口且界面布局不重叠。
5. 切到左侧“AI 问答”，在 `SelectableTextBlock` 冒烟气泡上用鼠标划选 `**` 或部分文字 `Ctrl+C` 复制，粘贴到外部记事本验证是精确原文子串（全角/半角星号、反引号原样）。

## 9. 未验证（待用户手测）清单

以下项目 AI 未以真实人手鼠标/键盘操作桌面窗口实测，统一如实标 **未验证（待用户手测）**（自动化替代证据见第 6、7 节）：

1. 物理鼠标点击 48px 活动栏图标的手感、悬停 ToolTip、视觉高亮与左侧指示条（Headless 模拟鼠标点击与绑定断言已通过，真实视觉未人工肉眼确认）。
2. 编辑器选区底色 `#DDD6C1` 的真实渲染视觉效果与滚动可见位置（Brush 属性值已自动断言）。
3. 物理键盘 `Ctrl+S` / `Ctrl+Z` 手感（Headless `KeyPress` 路由已通过）。
4. 真实 Windows 系统剪贴板跨进程复制粘贴互通（Headless 剪贴板内部读写与 `Copy()` 精确子串已通过，系统剪贴板跨进程未验证）。
5. `SelectableTextBlock` 在真实桌面上的鼠标划选手感与选区视觉样式（Headless 鼠标拖拽选区与 `Copy()` 精确子串已通过）。
6. 纯 ACL 权限拒绝（非同名文件占用）触发的只读目录实测：本次用“目标路径被同名文件占用”这一真实 NTFS I/O 失败场景验证了同一异常处理与原生弹窗路径；由于开发账号具备管理员级权限，Windows 只读目录属性/ACL 拒绝场景**未单独手测**（M6 干净环境便携验收计划覆盖只读目录场景）。
7. 无 .NET 环境的干净 Windows 机器便携解压运行：本机虽只有 .NET 11 共享运行时、发布产物自带 .NET 10.0.16 且日志确认独立运行，但未在另一台无 .NET 物理机实测（属 M6 范围）。

## 10. 交付物与新增文件清单

- 仓库配置：`MyNote.sln`、`global.json`、`.gitignore`。
- 主工程：`src/MyNote/`（`MyNote.csproj`、`app.manifest`、`Program.cs`、`App.axaml(.cs)`、`Infrastructure/`（AppPaths、FileLogger、LogSanitizer、NativeErrorDialog、StartupInitializer、NullAppLogger）、`Models/`（AppSettings、ModelProfile）、`Services/`（ISettingsStore、SettingsStore、ClipboardService、ISettingsWindowService）、`ViewModels/`（MainWindowViewModel、WorkspaceViewModel、EditorTabViewModel、SettingsViewModel）、`Views/`（MainWindow、SettingsWindow、SettingsWindowService、Converters/BoolBrushConverter）、`Themes/SolarizedLight.axaml`）。
- 测试工程：`tests/MyNote.Tests/`（`MyNote.Tests.csproj`、`TestAppBuilder.cs`、`TestVisualTreeExtensions.cs` 及 5 个测试类共 **30 个测试**）。
- 冒烟脚本：`tools/smoke_m0_publish.py`（可重复执行：自动先清理 `publish` 旧运行目录、运行正常/日志不可写/数据目录不可写三场景、收尾清理临时运行目录）。
- 发布产物：`publish/MyNote/MyNote.exe`（自包含 .NET 10.0.16 `win-x64` 目录已实测，保留在本地未纳入 Git，`.gitignore` 忽略 `publish/`）。
