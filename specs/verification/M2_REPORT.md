# MyNote V1 — M2 里程碑验收报告

- 验收日期：2026-12-23（本机 Windows x64，Git Bash 环境）
- 前序基线：M1 提交 `c92d625`（开工时工作区干净，M0 `0e88793` 已在历史中）
- 执行范围：严格仅 `specs/M2_NOTES_AND_EDITOR.md` 的 M2-1～M2-4。
- 明确未做（边界核对通过）：正文自动保存（只有 `Ctrl+S`/手动保存/保存并关闭写 `.md`）、移动或复制笔记到其他目录、回收站恢复 UI、外部文件实时监听/自动刷新/自动合并、Markdown 语法高亮/预览/编辑预览切换、图片与 `[[双链]]`、深色/主题切换、SQLite 向量索引或检索实现（仅提供保存/重命名/删除事件接口供 M3 订阅）、AI 写回（属于 M5）、任何绕过 M1 模型下载硬门禁的逻辑。
- NuGet 与依赖：M2 **未新增任何 NuGet 包**，保持 Avalonia `12.2.2`、AvaloniaEdit `12.0.0`、CommunityToolkit.Mvvm `8.4.2`、OnnxRuntime `1.32.0`、ML.Tokenizers `3.0.0` 精确版本。App 与测试运行全程零 Python（Python 仅用于开发期进程级冒烟脚本 `tools/smoke_m2_publish.py`）。

## 1. 环境与锁定依赖核对

| 项 | 实测结果 |
|---|---|
| `dotnet` / SDK | `C:\Program Files\dotnet\dotnet.exe`；执行前 `export PATH="/c/Program Files/dotnet:$PATH"`；`global.json` `11.0.100` + `latestPatch`，实际解析 SDK `11.0.101` |
| 目标框架与运行时 | `net10.0`；自包含 `win-x64` 发布 `runtimeconfig.json` 含 `Microsoft.NETCore.App` `10.0.16`，`tfm=net10.0` |
| Avalonia / AvaloniaEdit | `12.2.2` / `12.0.0`（依赖树无 Avalonia `11.x`，无 OpenAI SDK） |
| 统一设置与目录 | 沿用 `ISettingsStore` / `config/settings.json` 与 `AppPaths`（exe 同级 `notes/`、`trash/`、`models/`、`data/`、`config/`、`logs/`），未另建设置文件，未开放自定义数据根目录 |
| M1 模型门禁 | 生产 DI 仍注入 `ModelDownloadViewModel`（`autoStartDownload: true`），`MainWindow` 默认 `IsMainInterfaceVisible=false`、`IsModelSetupVisible=true`；M2 工作区扫描/草稿恢复只在模型校验通过进入主界面后执行 |

## 2. M2-1～M2-4 完成项摘要

### 2.1 M2-1 笔记文件服务与左侧列表

- `NoteFileService`（`INoteFileService`）是唯一负责笔记正文文件创建/扫描/重命名/移入 trash 及安全正文写盘的服务：
  - **扫描**：仅扫描 `notes/` 下严格匹配 `YYYY-MM`（01～12 月）的一级子目录内非递归 `.md` 文件；月份按 `Ordinal` 倒序（等同年月倒序）；月内按 `LastWriteTimeUtc` 倒序，再按文件名 `OrdinalIgnoreCase` -> `Ordinal` 稳定次级排序，避免同修改时间列表抖动；非 `.md`、嵌套子目录、非法月份目录和 `trash/` 均不进入列表。
  - **新建**：未输入 `.md` 自动补（`.MD` 大小写不敏感规范化为 `.md`）；目标月份优先取左侧 `NotesListViewModel.SelectedMonthGroup.Month`，未选分组时由服务时钟取本机日期 `YYYY-MM`；同月文件名按 `OrdinalIgnoreCase` 查重并以 `FileMode.CreateNew` 创建（绝不覆盖），跨月允许同名；拒绝空名、`.`/`..`、路径分隔符 `/` `\`、Windows 非法字符、控制字符、保留设备名（CON/PRN/AUX/NUL/COM1～9/LPT1～9）、超长（>200 字符含扩展名）和逃逸路径，抛带中文说明的 `NoteOperationException`；成功后写入 0 字节 UTF-8 无 BOM 文件、刷新列表并自动打开新 Tab。
  - **重命名**：`WorkspaceViewModel.RenameNoteAsync` 先查打开 Tab：若 `IsDirty`（带 `*`）则弹提示框显示精确文案 **`请先保存后再重命名`**，不做任何磁盘变更；只改文件名（目标目录取原文件所在 `YYYY-MM` 不变），正文与基准哈希不变；同月不区分大小写重名/扩展名冲突时弹窗提示并保留原名；成功后更新打开 Tab 的 `FilePath`/`BaseTitle`（标签标题）/`RelativePath`、刷新左侧列表与选中项、更新持久化打开记录，并在 `File.Move` 成功后通过 `INoteChangeNotifier` 发布一次 `NoteRenamed`（含旧/新路径与旧/新 `notes/` 相对路径）。未打开笔记同样可重命名。
  - **删除**：先调用 `INoteDialogService.ConfirmDeleteAsync` 弹确认框（文案说明移入 trash 及丢弃未保存草稿），取消时零文件变更、零通知、Tab 保持原样；确认后把 `.md` 移入 `trash/`，若重名追加 `yyyyMMddHHmmssfff`（仍冲突追加 `_n`）时间戳后缀并 `File.Move(overwrite: false)`，绝不覆盖 trash 已有文件；磁盘移动成功后才发布一次 `NoteDeleted` 并直接关闭对应打开 Tab（含脏 Tab，**不弹**三按钮关闭框）丢弃其草稿、刷新列表。
  - **左侧列表容器**：非搜索列表容器命名为 `NotesListContainer`（`Grid`），其可见性绑定 `Workspace.Notes.IsNoteListContainerVisible`（默认 `true`），外层 `MonthGroupsItemsControl` 按月份分组渲染月份标题按钮（可选中分组）和笔记文件按钮；顶部保留 `NotesSearchBox` 与 M3 搜索占位说明，M3 可在搜索态切换容器可见性/并列展示结果，不破坏现有列表实例。

### 2.2 M2-2 多 Tab 编辑、手动保存、通知与导航契约

- 正式生产 DI 使用 `WorkspaceViewModel(AppPaths, NoteFileService, DraftStore, INoteDialogService, ...)`，初始 `Tabs` 为空（**不再预置 M0 的两个“冒烟笔记”Tab**，工具栏也不再有“选区定位高亮/程序化写回”等冒烟按钮）。保留旧的 `WorkspaceViewModel(string smokeSaveDirectory, ...)` 重载仅供 M0 编辑器 API 回归测试直接调用，生产路径不使用。
- **唯一打开**：Tab 标识用规范化绝对路径（Windows `OrdinalIgnoreCase` 比较）；同路径再次打开只聚焦已有 Tab（不新建第二个 `TextEditor`/`Document`）；不同月份同名笔记各自独立打开。每个 Tab 拥有独立 `TextDocument`、Undo 栈、选区、脏状态与常驻 `TextEditor`（非虚拟化 `Panel` 承载，`IsActiveTab` 控制可见性，切左栏视图不重建编辑器实例，M0 外壳测试已验证）。
- **标题与脏标记**：`Title = IsDirty ? BaseTitle + "*" : BaseTitle`（`BaseTitle` 为文件名去 `.md`）；编辑只改内存缓冲区与 `IsDirty`（触发草稿防抖，不改 `.md`）；保存失败保持 `*` 与草稿。
- **手动保存**：`Ctrl+S` 由 `MainWindow` 隧道 `KeyDown` 拦截（`e.Handled = true`）调用 `Workspace.SaveActiveTabAsync()`，仅保存当前激活 Tab；工具栏另有 `保存 (Ctrl+S)` 按钮（`SaveActiveButton`）。写盘采用同目录临时文件 `.<name>.<guid>.tmp` -> 写入 UTF-8 无 BOM 字节 -> `FlushAsync` + `Flush(true)` -> `File.Move(overwrite: true)` 原子替换，`finally` 清理临时文件。文件写入在线程池后台执行，UI 线程只做文本快照读取与保存成功后的 `MarkAsOriginalFile` / `IsDirty=false` 标记更新，不等待任何索引任务（M2 无索引）。成功后删除该 Tab 脏草稿内容但保留其在打开列表中的干净记录（含 `RelativePath`），其他脏 Tab 草稿不受影响，并通过 `INoteChangeNotifier` 发布一次 `NoteSaved`（`SaveSequence` 由 `Interlocked.Increment` 保证单调递增）。写盘失败（例如 NTFS 独占文件锁）保持旧文件完整、零 `NoteSaved` 事件、临时文件清理干净、`*` 保留、草稿缓存不删除。若写入期间用户继续编辑导致缓冲区与快照不同，保持 `IsDirty=true` 不错误清除。
- **关闭 Tab**：干净 Tab 直接关闭并从持久化打开列表移除；脏 Tab 通过 `INoteDialogService.ShowDirtyTabCloseDialogAsync` 弹三按钮，生产实现按钮精确文案为 **`保存并关闭` / `不保存关闭` / `取消`**。`保存并关闭` 仅在保存成功后关闭，失败保持打开与 `*`；`不保存关闭` 不写 `.md` 并移除该 Tab 草稿记录与打开记录；`取消` 不关闭、不清草稿、不改正文。Tab 标签右侧有 `×` 关闭按钮，命令入口 `CloseTabAsync` / `tab.CloseTabCommand`。
- **最近激活笔记 Tab**：`WorkspaceViewModel.RecentNoteTab` 在 `SelectTab`（标签激活）与编辑器 `GotFocus` 时更新；焦点进入侧栏输入框（新建框/重命名框/搜索框）或工具栏按钮时不丢失。格式化工具栏 `GetFormattingTargetTab()` 优先取 `RecentNoteTab`（回退 `SelectedTab`），因此焦点在侧栏时格式化仍作用于最近激活笔记编辑器。
- **`OpenNoteAsync` / `OpenNoteAndSelectAsync` 定位与回退**：统一在工作区实现（M3/M5 只需传候选参数），基于当前编辑器缓冲区文本：
  1. 若 `fallbackText` 非空：先校验 `startOffset >= 0`、`length >= 0`、`startOffset + length <= 当前文档长度`，并核对 `Substring(startOffset, length) == fallbackText`（长度也一致），一致即直接原生 `Select` 选中并返回 `ExactOffset`。
  2. 偏移不匹配且提供有效 `lineHint`（1 起始行号）：在距 `lineHint` **±2 行**内查找 `fallbackText` 出现位置，按 `(行距离, 与 startOffset 的字符距离)` 取最小者；若最小组合有并列多个则返回 `Ambiguous` 定位失败，不随机选择。
  3. 无 `lineHint`（或 `<1`）或附近窗口无匹配时，在整个当前缓冲区查找 `fallbackText`：只有 1 处出现、或多处中与 `startOffset` 最近距离唯一最小者时选中，返回 `TextFallback`；多次出现且最近距离并列返回 `Ambiguous` 失败；完全找不到返回 `NotFound` 失败。失败一律**保持原选区不变**，绝不随意选中整篇。
  4. `fallbackText` 为 `null` 或空字符串（关键词模式）：只要精确 `startOffset`/`length` 在当前文档范围内就直接选中该偏移返回 `OffsetOnly`；偏移越界返回 `NotFound`。
  - 选中调用 `tab.SelectRangeAndFocus(start, length)` -> 视图 `editor.Select(start, length)`、`editor.ScrollTo(loc.Line, loc.Column)`、`editor.TextArea.Focus(...)`。选区为 AvaloniaEdit 原生 `Selection`，无自动淡出计时器，持续到用户点击/移动光标/输入；`Ctrl+C` 走原生剪贴板复制原文。定位结果返回 `NoteNavigationResult`（含 `Opened`、`Located`、`Mode`、`Tab`、`StartOffset`、`Length`、`Message`），供 M3/M5 调用方决定是否提示定位失败。
- **保存事件时序**：`NoteSaved` 严格在 `.md` 原子替换成功后发布（`NoteRenamed`/`NoteDeleted` 同理在 `File.Move` 成功后发布）；自动化用 `NoteChangeNotifier` 上的假订阅者（事件处理器计数列表）验证“成功一次、失败零次”。

### 2.3 M2-3 草稿缓存与启动恢复

- **存储位置与字段**：`data/draft-cache.json`（`DraftStore.DefaultFileName`）。顶层字段 `SchemaVersion`（当前 1）、`Generation`（本次提交单调代次）、`ActiveNoteRelativePath`、`SelectedMonth`、`Tabs`（按打开顺序排列的 `List<WorkspaceDraftEntry>`）。每个 `WorkspaceDraftEntry` 含 `RelativePath`（如 `2026-12/xxx.md`，统一正斜杠、不含根盘符）、`IsDirty`（打开状态与脏标记）、`DraftContent`（仅脏 Tab 非空；干净 Tab 为 `null` 但保留打开项）、`BaselineSha256`、`BaselineLastWriteTimeUtc`（辅助诊断）、`Generation`。
- **基准哈希口径**：统一为**落盘原 `.md` 文件的 UTF-8 原始字节 SHA-256 小写 hex**（不是换行规范化后字符串哈希，也不是 UTF-16 内存字符串哈希）。从磁盘载入时对读到的原始字节计算 SHA-256，解码时去掉 UTF-8 BOM 字符；手动保存成功时按实际写盘的无 BOM 字节计算并更新 `BaselineSha256`。测试专门用 CRLF 改为 LF（字符行相同但字节不同）验证哈希差异触发外部变动提示。
- **单写者串行提交 + 单调 `generation`（防旧防抖复活）**：`DraftStore` 内部所有写入（防抖、Tab 开关元数据、保存/放弃/删除清理、正常退出全量写）统一走 `WriteAsync`：`Interlocked.Increment` 分配严格递增代次 -> 克隆快照并在锁外序列化 JSON -> **序列化后、获取提交锁前**执行测试钩子 `AfterSerializeBeforeCommitAsync` -> 在唯一的 `_commitLock` 内核对 `generation >= _lastCommittedGeneration`，低于则直接 `Dropped` 丢弃；否则写同目录临时文件并 `Flush(true)` -> 钩子 `BeforeAtomicReplaceAsync`（中断测试用）-> 再次核对代次 -> `File.Move(overwrite: true)` 原子替换 -> 更新 `_lastCommittedGeneration` 后释放锁。清理类操作不排在阻塞的旧防抖序列化任务之后（共享的是提交锁而非串行等待旧快照序列化），因此旧防抖在测试钩子中暂停时，`Ctrl+S`/放弃/删除清理和正常退出全量写都能立即提交新代次；旧防抖随后放行时因代次低于 `_lastCommittedGeneration` 被丢弃，不能复活已删草稿或覆盖退出快照。
- **防抖机制**：`Document.TextChanged` 导致 Tab 变脏后调度防抖计时（默认 `2` 秒，构造参数 `draftDebounceDelay` 可注入），持续编辑取消旧计时重置；计时到点后捕获当前所有未关闭 Tab 快照写缓存（不写 `.md`、不清 `*`）。重启恢复本身不触发新的防抖写入（恢复正文在订阅 Tab 文本事件前完成且带脏保护）。手动关闭/打开/保存成功后同步 `await` 一次工作区快照落盘，确保打开元数据与清理立即持久化。
- **草稿内容只在三种情况删除对应记录**（与干净打开记录区分）：
  1. `Ctrl+S` 写盘成功：`IsDirty=false, DraftContent=null`，Tab 的 `RelativePath` 保留在 `Tabs` 打开列表中；
  2. 手动关闭脏 Tab 选择 `不保存关闭`：该 Tab 条目从 `Tabs` 移除；
  3. 删除笔记确认且移入 trash 成功：关闭对应 Tab 并从 `Tabs` 移除。
  其余任何情况（尤其正常退出全量写之后、外部变动恢复后、单个 Tab 的清理写快照中遇到其他脏 Tab）都**绝不清空其他或全部草稿内容**。
- **正常退出**：`MainWindow.Closing` 拦截首次关闭（先调用 `ModelSetup.CancelActiveDownload()`），异步 `await Workspace.PersistOnExitAsync()`（取消未触发的防抖计时器，立即捕获全部干净+脏 Tab、激活 Tab、选中月份并写入最高代次快照）成功后再次 `Close()`，**不弹任何确认框、不写 `.md`、绝不清空草稿缓存**；完成后桌面生命周期正常退出码 `0` 并写 `应用正常退出，退出码=0` 日志。该路径同时兼容引导页 `WM_CLOSE` 取消下载并退出（M0/M1 冒烟回归实测退出码均为 0）。
- **启动恢复与损坏兜底**（模型门禁通过后执行一次，幂等 `InitializeWorkspaceAsync`）：
  - 用当前 `AppPaths.NotesDirectory` 与持久化的 `YYYY-MM/文件名.md` 相对路径拼接解析绝对路径（绝不使用持久化旧绝对根），`DraftStore` 严格拒绝含 `..`、反斜杠或越界的相对路径；复制整个便携目录到新根后自动解析到新根 `notes/`（测试将 `rootA` 删除后从 `rootB` 恢复验证）。
  - 按持久化 `Tabs` 顺序恢复所有未关闭 Tab；干净 Tab 从当前 `.md` 读正文，脏 Tab 用缓存 `DraftContent` 恢复并继续标 `*`；恢复完成后选中 `ActiveNoteRelativePath` 对应 Tab（找不到回退第一个 Tab）并设为 `RecentNoteTab`。
  - 脏草稿基准与当前文件字节 SHA-256 不一致：照常恢复草稿并标 `*`，在主界面编辑器区顶部显示非阻塞提示条 `DraftRestoreNoticeBanner`（含精确文案 **`磁盘文件在外部有变动，当前恢复的是你未保存的草稿内容`** 与“知道了”关闭按钮），**不弹模态框、不自动合并、不覆盖磁盘或草稿**。基准一致时不显示该提示。
  - 原 `.md` 被外部删除：仍恢复草稿并标 `*`，非阻塞提示条含 **`原文件不存在`** 与 **`尚未写回磁盘`** 文案，启动与驻留期间**绝不自动重建 `.md`**；只有用户明确保存（`Ctrl+S` 或保存按钮）才按原路径写回，成功后清除脏草稿记录。
  - 整体 JSON 损坏/无法读取：捕获后保留原文件并复制 `.corrupt-yyyyMMddHHmmssfff.bak` 备份、写错误日志、`LastLoadWarning` 中文说明并显示在界面提示条，本次从空工作区启动不崩溃。单条记录损坏（类型错、路径逃逸、脏条目缺正文、重复路径）在 `JsonDocument` 逐元素解析中单独跳过并保留其余有效 Tab 与激活项。兼容带 UTF-8 BOM 的 JSON 文件。

### 2.4 M2-4 11 项格式化工具栏

- 工具栏位于常驻编辑区顶部（`FormattingToolbar`），只作用于最近激活笔记 Tab；每项通过一次 `Document.Replace` 包在 `StartUndoGroup()` / `EndUndoGroup()`（`try/finally`）中完成，**一次操作一个 Undo 组**，一次 `Ctrl+Z` 撤销整次，操作后标 `*` 且不写 `.md` 文件。按钮保持纯 Markdown 原文，不引入预览、高亮或弹窗。
- 11 项控件（XAML 名称）及规则（空选区光标与选区细节见第 5.4 节 API 契约）：

| 控件（XAML Name / 文案） | 规则 |
|---|---|
| `HeadingDropdownButton`（`标题 ▾` 下拉，菜单项精确为 `H1`、`H2`、`H3`） | 行首设置 `# ` / `## ` / `### `：已有 `#{1,6} ` 前缀替换之，无此前缀的普通行插入前缀；多行处理选区覆盖的所有目标行 |
| `BoldButton`（加粗） | 选区包裹 `**文本**`；空选区插入 `****`，光标置于两对 `**` 之间 |
| `ItalicButton`（斜体） | `*文本*`，空选区光标位于 `*` 与 `*` 之间 |
| `StrikethroughButton`（删除线） | `~~文本~~` |
| `InlineCodeButton`（行内代码） | `` `文本` `` |
| `CodeBlockButton`（代码块） | 独立行三反引号 ` ``` ` 多行包裹，原文行首/行尾无换行时自动补 `\n`，空选区生成 `"```\n\n```"` 并将光标置于空内容行 |
| `QuoteButton`（引用） | 每个目标行首添加 `> ` |
| `UnorderedListButton`（无序列表） | 每个目标行首添加 `- ` |
| `OrderedListButton`（有序列表） | **每个目标行首统一添加 `1. `**（绝不递增为 2.、3.，严格按 P2-4 定案） |
| `HorizontalRuleButton`（分割线） | 在光标处放置独立一行 `---`，前后紧邻非换行字符时自动补 `\n` |
| `LinkButton`（链接） | 有选区输出 `[选中文字](链接地址)` 并选中 URL 占位 `链接地址`；无选区输出 `[链接文字](链接地址)` 并选中占位文字 `链接文字` |

- 多行目标行计算细节：当非空选区终点恰好落在下一行行首（如全选整行到下一行开头）时，最后一行不计入目标行，避免多处理空行；保留原有 `\n` 或 `\r\n` 行分隔序列。

## 3. 测试与自动化覆盖证据

新增测试文件与用例数（`--list-tests` 实测共 **34 个新测试用例**，全部通过）：

| 测试文件 | 用例数 | 主要覆盖 |
|---|---:|---|
| `tests/MyNote.Tests/NoteFileServiceTests.cs` | 6 | 同月不区分大小写重名拦截、跨月同名、自动补 `.md`、默认当前月与指定月、非法字符/路径逃逸/保留名中文拒绝；月份倒序+修改时间倒序+同时间稳定次序+trash/非md/非法月份排除；重命名只改名内容不变与冲突保留原名；删除 trash 时间戳后缀防覆盖与扫描排除；无 BOM 安全写盘、修改时间更新、保存序号单调与独占锁写失败旧文件不变/零事件/零临时残留 |
| `tests/MyNote.Tests/DraftStoreTests.cs` | 6（含 Theory 3 分支） | **在途防抖竞态**：`AfterSerializeBeforeCommitAsync` 可控阻塞 writer 在序列化后暂停提交 -> 分别执行三类清理快照（`Ctrl+S` 保存清理 / `放弃关闭` 移除 / `删除` 移除）-> 清理先完成 -> 放行旧任务断言 `Dropped`、磁盘正式缓存代次为清理代次且对应草稿未复活、其他脏 Tab 草稿保留；正常退出全量写不被在途旧防抖覆盖且不清草稿；原子替换前模拟中断保持上一完整 JSON、无半文件无临时残留、恢复后再写成功；整文件 JSON 损坏备份隔离与 `Tabs` 单条损坏跳过保留其余有效 Tab |
| `tests/MyNote.Tests/MarkdownFormattingServiceTests.cs` | 7 | 11 项格式化逐项有选区/无选区、光标位置、选区位置、精确正文、`IsDirty=true` 与 `*`、清初始栈后一次 `Undo` 恢复原文且二次 `Undo` 无组；多行选区、行首选区边界、代码块与分割线无换行边界、标题旧级别替换与普通行插入、`1. ` 统一不递增、链接占位选中行为；格式化标脏但不写磁盘 `.md` |
| `tests/MyNote.Tests/WorkspaceFeatureTests.cs` | 10 | 规范化路径唯一打开与跨月同名并存；Ctrl+S 仅保存激活 Tab、无 BOM、去 `*`、更新时间、单调保存序号、草稿只清当前保留其他脏 Tab、失败保留 `*` 与草稿零事件；`OpenNoteAndSelectAsync` 精确偏移/行号提示/全局原文三段回退、`fallbackText` 空关键词偏移、找不到/歧义失败不乱选、文件不存在；脏重命名精确提示“请先保存后再重命名”零磁盘变更、干净打开 Tab 路径/标题/持久化相对路径更新、冲突保留原名、未打开重命名；删除取消零变更、确认后移 trash 关闭脏 Tab 不弹三按钮框且只清目标草稿、列表与 trash 刷新；关闭脏 Tab 四分支与干净关闭无弹窗、保存失败保持打开和草稿；真实防抖计时只写草稿不改 `.md` 后模拟崩溃重启恢复正文/`*`/顺序/激活项；防抖前立即正常退出全量写恢复干净+脏 Tab 且不清缓存；外部字节修改（仅 CRLF 改 LF）精确非阻塞提示且无模态/不合并、外部删除恢复草稿不自动建 `.md` 仅手动保存写回；相对路径随便携根目录整体迁移；工作区真实 `SaveTabAsync` 与在途防抖写竞态防复活 |
| `tests/MyNote.Tests/M2WorkspaceUiTests.cs` | 5 | Headless 真实 `MainWindow`：正式工作区初始 0 个冒烟 Tab、11 项工具栏控件齐全且标题下拉 3 项、无 M0 冒烟写回按钮、侧栏输入框聚焦时格式化作用于最近激活笔记 Tab、真实按钮点击加粗与一次真实 Ctrl+Z 撤销；鼠标点击月份分组标题后新建到选中月份、编辑去 `*`（侧栏聚焦下 Ctrl+S）、重命名按钮联动、删除确认后入 trash 并关闭 Tab；`OpenNoteAndSelectAsync` 原生 `Selection` 滚动聚焦与持续保留、原生 Ctrl+C 复制精确片段；窗口 `Close()` 全量写与恢复及恢复提示开关；M1 模型门禁未通过时主界面与 M2 工作区均不加载，手动放齐模型复检通过后自动进主界面并恢复草稿 Tab |

保存/重命名/删除通知“成功后一次、失败零次”通过 `NoteChangeNotifier` 的真实事件加测试内假订阅者列表计数验证（`NoteSaved`/`NoteRenamed`/`NoteDeleted` 各对应成功与失败分支）。

## 4. 标准命令、发布与进程级冒烟执行记录

所有命令均在仓库根 `C:\Users\21513\workspace\my-note`、先 `export PATH="/c/Program Files/dotnet:$PATH"` 执行：

| 命令 | 实测原始结果摘要 |
|---|---|
| `dotnet restore MyNote.sln` | 成功（退出码 0，`所有项目均是最新的，无法还原。`） |
| `dotnet build MyNote.sln -c Debug` | 成功：`MyNote -> src\MyNote\bin\Debug\net10.0\win-x64\MyNote.dll`、`MyNote.Tests -> tests\...\MyNote.Tests.dll`；**`0 个警告 0 个错误`**，退出码 0 |
| `dotnet test MyNote.sln -c Debug`（无 `--no-build` 字面标准命令，无过滤器） | **`已通过! - 失败: 0，通过: 98，已跳过: 0，总计: 98，持续时间: 7 m 3 s - MyNote.Tests.dll (net10.0)`**，退出码 0（含全部 M0 30 项、M1 34 项回归（含真实 ModelScope 下载与 46 项离线模型基准）+ M2 新增 34 项；本轮 ModelScope CDN 带宽较慢故耗时 7m3s，前一轮同代码全量测试实测 `1 m 7 s` 同样 `98/98` 通过；另有多次排除真实下载测试的 97 项子集均 30s 左右全绿）。最终 `find src tests publish -name model.onnx -o -name draft-cache.json` 结果为空（0 个模型权重或草稿文件落入 bin/publish） |
| `dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote`（发布前先清空旧 `publish/MyNote`） | 成功，退出码 0。产物 **237 个文件，共 `260,789,285` 字节（248.71 MiB）**，含 `coreclr.dll`、`clrjit.dll`、`onnxruntime.dll`、`Microsoft.ML.Tokenizers.dll`；`runtimeconfig.json` `tfm=net10.0`、`Microsoft.NETCore.App 10.0.16`；不含 `model.onnx`/`tokenizer.json`/`bge_baseline.json`/任何 `.py` 文件；发布二进制 `MyNote.dll` 时间戳晚于所有主工程源码最后一次修改 |
| `py tools/smoke_m1_publish.py`（M1 门禁冒烟回归） | 退出码 **0**，`[PASS] M1 发布进程模型门禁冒烟全部通过`。硬链接齐全模型时进主界面端到端墙钟 **1.839 秒**（`<10s`），`WM_CLOSE` 退出码 0；模型缺失隔离目录 0.463s 进阻塞引导页、代理指向未监听端口时阻塞 3s 不越门禁、`WM_CLOSE` 取消下载退出码 0；脚本清理后 `publish/MyNote/models` 不存在 |
| `py tools/smoke_m0_publish.py`（M0 冒烟回归） | 退出码 **0**，`[PASS] M0 发布进程冒烟全部通过`。正常启动退出码 0；`logs` 占用弹窗退出码 3；`config` 占用弹窗退出码 2；脚本清理后发布目录无运行时目录 |

### 4.1 M2 发布 exe 进程级端到端冒烟（`py tools/smoke_m2_publish.py`）

- 执行结果：退出码 **0**，结尾输出 **`[PASS] M2 发布进程级端到端冒烟全部通过`**，`passed: true`。完整原始 JSON 保存在 `%TEMP%\mynote-m2-publish-smoke-result.json`。
- 隔离与模型门禁方式：脚本在 `%TEMP%\mynote-m2-process-smoke-*` 创建独立隔离目录，用 NTFS 硬链接复制发布二进制，并在隔离目录 `models/bge-small-zh-v1.5` 对仓库根开发基准模型 5 文件建立硬链接以真实通过 M1 模型门禁。直接启动**隔离目录内的 `MyNote.exe`**（`ProcessPath` 指向隔离目录），绝不把模型放入 `publish/MyNote`。通过 PowerShell `UIAutomationClient`（按钮 `InvokePattern`、输入框 `ValuePattern`）与 Win32 `SendInput`（40 字节 x64 `INPUT` 结构，`KEYEVENTF_UNICODE` 输入中文/emoji）及真实系统剪贴板驱动真实桌面窗口。
- 实测各阶段 JSON 结果（全部 `true` / 符合预期）：

| 阶段 | 实测字段与值 |
|---|---|
| 新建（先点击左侧 `2026-11` 月份分组标题，再输入标题新建） | `selected_month="2026-11"`（非当前电脑默认月份），落盘 `notes\2026-11\冒烟笔记.md`，自动打开 Tab，`list_refreshed=true` |
| 编辑与手动保存 | `dirty_star_shown=true`（标签变为 `冒烟笔记*`）、保存前 `.md` 仍为 0 字节；`Ctrl+S` 后 `utf8_no_bom=true`、`content_matches=true`、`star_cleared=true`；点 `刷新` 按钮后列表仍保留 `冒烟笔记.md` |
| 重命名 | 重命名为 `冒烟改名.md`：`old_md_removed=true`、`new_md_exists=true`、`content_unchanged=true`、`tab_title_updated=true`（标签与左侧列表按钮均更新为新名） |
| 删除入 trash（预置同名 `trash/冒烟改名.md`） | 确认弹窗点 `移入 trash` 后：`source_md_removed=true`、`open_tab_closed=true`（无二次三按钮冲突）、`removed_from_list=true`；`preexisting_trash_preserved=true`（预置文件内容未变），新生成一个带时间戳后缀的不同文件名 `new_trash_file_with_timestamp_suffix=true` 且内容与已保存正文一致 |
| 防抖落盘后强杀恢复 | 编辑 `崩溃草稿` 后未手动保存即出现 `*`；2 秒防抖后 `data/draft-cache.json` 含脏正文 `强杀前未保存正文Killer123`、含相对路径 `2026-11/崩溃草稿.md`、不含绝对根路径，`original_md_not_autosaved=true`（`.md` 仍 0 字节）；`proc.kill()` 强杀退出码 `1`（非 0）。重启 `MyNote.exe` 后标签 `崩溃草稿*` 恢复出现，启动后 `.md` 仍 0 字节（`md_not_written_on_startup=true`），编辑器 `Ctrl+A`/`Ctrl+C` 读系统剪贴板得到精确原文（`clipboard_exact_restored_text=true`），点保存按钮后 `.md` 精确写回该文本且去 `*` |
| 正常退出全量写（防抖前立即 WM_CLOSE） | 打开干净 `退出干净` 与脏 `退出脏`（输入 `正常退出全量写入XYZ999` 并标 `*` 后立即 `WM_CLOSE`），`exit_code=0`、耗时仅 **0.12 秒**（远小于 2 秒防抖间隔）、`graceful_log=true`；`data/draft-cache.json` 非空且含完整脏正文（`draft_cache_not_cleared_after_exit=true`、`dirty_draft_content_complete=true`、`dirty_flag_kept=true`），干净 Tab 打开记录保留（`clean_open_tab_record_kept=true`），激活路径精确为相对路径 `"2026-11/退出脏.md"`，磁盘 `退出脏.md` 仍 0 字节（`original_dirty_md_not_autosaved=true`） |
| 再次重启恢复与二次正常退出 | 重启后 `clean_tab_present=true`、`dirty_tab_present_with_star=true`、未手动点 Tab 直接全选复制当前激活编辑器剪贴板内容精确等于 `正常退出全量写入XYZ999`（`active_tab_restored_content_matches=true`，证明上次激活项正确选中）；再次 `WM_CLOSE` 退出码 `0` 且草稿缓存仍完整保留 |
| 清理与边界 | `smoke_root_cleaned=true`（隔离目录整体删除）、`publish_runtime_dirs_cleaned=true`（`publish/MyNote` 下 `notes/trash/models/data/config/logs` 均不存在）、`publish_models_dir_absent=true`、`dev_baseline_model_still_valid=true`（仓库根基准模型 5 文件大小与 SHA-256 复核通过）、`publish_forbidden_files_after=[]`。验收结束后确认系统中无遗留 `MyNote.exe` 进程 |

### 4.2 测试中实测发现并修复的问题

1. **标题对无旧 `# ` 前缀普通行未插入前缀**：初版 `Heading` 仅调用正则 `Replace`，普通正文行因无匹配原样返回；单元测试捕获后改为 `IsMatch ? Replace : prefix + line`，普通行与旧级别替换均严格通过。
2. **未先执行恢复流程直接 `OpenNoteAsync` 打开笔记时防抖被 `_isInitialized` 标志拦截**：移除该多余门控，只要草稿存储存在且未在退出中，任何变脏 Tab 都正常调度 2 秒防抖（恢复装载本身已在订阅文本事件前完成，不会误触发）。
3. **草稿 JSON 读取兼容性**：外部工具或 PowerShell 写入带 UTF-8 BOM 的草稿文件时 `JsonDocument.Parse(byte[])` 会报 `0xEF` 错误；已在解析前剥离 `EF BB BF` BOM 前缀。
4. **进程冒烟 x64 `SendInput` 结构大小**：x64 下 `INPUT` 必须含完整 union（`sizeof=40`），仅含 `KEYBDINPUT` 会得到 32 字节而被系统拒绝；已在冒烟脚本修正并实测全部键入成功。

## 5. M2 编辑器与跨模块公共 API 签名清单（供 M3/M5 直接调用）

命名空间：`MyNote.Models`、`MyNote.Services`、`MyNote.ViewModels`、`MyNote.Views`。

### 5.1 笔记变更通知（M3 索引唯一接入口）

```csharp
public interface INoteChangeNotifier
{
    event EventHandler<NoteSavedEventArgs>? NoteSaved;     // 仅 Ctrl+S/手动保存写盘成功后发布
    event EventHandler<NoteRenamedEventArgs>? NoteRenamed; // 仅 File.Move 成功后发布
    event EventHandler<NoteDeletedEventArgs>? NoteDeleted; // 仅移入 trash 成功后发布（trash 内文件不应建索引）
    long CurrentSaveSequence { get; }
    void PublishSaved(string notePath, string relativePath);
    void PublishRenamed(string oldPath, string newPath, string oldRelativePath, string newRelativePath);
    void PublishDeleted(string notePath, string relativePath, string trashPath);
}
```

- 默认实现 `NoteChangeNotifier`（DI 单例 `INoteChangeNotifier`）。`SaveSequence` 用 `Interlocked.Increment` 分配，严格单调递增。
- `NoteSavedEventArgs`：`string NotePath`（绝对路径）、`string RelativePath`（`notes/` 相对路径，正斜杠）、`long SaveSequence`、`DateTimeOffset SavedAtUtc`。
- `NoteRenamedEventArgs`：`OldPath`、`NewPath`（绝对路径）、`OldRelativePath`、`NewRelativePath`（相对路径）、`ChangedAtUtc`。
- `NoteDeletedEventArgs`：`NotePath`、`RelativePath`、`TrashPath`（移入 trash 后的绝对路径）、`DeletedAtUtc`。
- 事件回调可能在后台线程触发（文件 IO 完成后发布），M3 订阅方应自行调度后台队列，**不要假设在 UI 线程**，也不要用事件之外的旧正文覆盖最新落盘文件；M3 应从最新落盘 `.md` 读取。草稿缓存事件不存在（草稿不入索引）。

### 5.2 笔记文件服务与模型

```csharp
public sealed record NoteInfo(
    string FilePath,          // 规范化绝对路径（运行时唯一标识）
    string RelativePath,      // 相对 notes/ 路径，如 "2026-12/xxx.md"（持久化用）
    string FileName,          // 含 .md 文件名
    string Title,             // 去 .md 文件名
    string Month,             // "YYYY-MM"
    DateTimeOffset LastWriteTimeUtc,
    long Length);

public sealed record NoteMonthGroupData(string Month, IReadOnlyList<NoteInfo> Notes);

public interface INoteFileService
{
    Task<IReadOnlyList<NoteMonthGroupData>> ScanAsync(CancellationToken cancellationToken = default);
    Task<NoteInfo> CreateAsync(string? targetMonth, string userFileName, CancellationToken cancellationToken = default);
    Task<NoteInfo> RenameAsync(string notePath, string newFileName, CancellationToken cancellationToken = default);
    Task<string> DeleteToTrashAsync(string notePath, CancellationToken cancellationToken = default);
    Task SaveContentAsync(string notePath, string content, CancellationToken cancellationToken = default);
}

public sealed class NoteFileService : INoteFileService
{
    public NoteFileService(AppPaths paths, INoteChangeNotifier? notifier = null, IAppLogger? logger = null, Func<DateTimeOffset>? clock = null);
    public string NotesDirectory { get; }
    public string TrashDirectory { get; }
    public string ResolveMonthDirectory(string month);
    // 另含上述 INoteFileService 五个方法实现；Rename/Delete/SaveContent 由本服务发布通知事件
}

public static class NotePathUtility
{
    public static bool IsValidMonthName(string? month);
    public static string NormalizeMonth(string month);
    public static string NormalizeFileName(string? userInput);
    public static string NormalizeFullPath(string path);
    public static bool IsPathEqual(string? a, string? b);
    public static string ToNotesRelativePath(string notesDirectory, string notePath);
    public static string ResolveFromNotesRelativePath(string notesDirectory, string relativePath);
    public static void ValidateRelativePath(string relativePath);
    public static bool ExistsCaseInsensitive(string directory, string fileName);
}

public sealed class NoteOperationException : Exception { public NoteOperationException(string message, Exception? innerException = null); }
```

注意：`NoteFileService.SaveContentAsync` 会写盘并发布 `NoteSaved`（供其他模块直接安全写正文用）；M5 精准写回按定案只写编辑器缓冲区并标 `*`，不应调用它直接保存。

### 5.3 工作区打开、保存、关闭与导航契约

`WorkspaceViewModel`（`MyNote.ViewModels`，`ViewModelBase, IDisposable`）生产构造：

```csharp
public WorkspaceViewModel(
    AppPaths paths,
    NoteFileService noteFileService,
    DraftStore draftStore,
    INoteDialogService dialogService,
    IClipboardService? clipboardService = null,
    Action<string>? statusReporter = null,
    IAppLogger? logger = null,
    TimeSpan? draftDebounceDelay = null,          // 默认 2 秒
    MarkdownFormattingService? formatter = null);
```

关键公共成员（完整签名与默认值）：

- 属性：`ObservableCollection<EditorTabViewModel> Tabs { get; }`、`NotesListViewModel Notes { get; }`、`EditorTabViewModel? SelectedTab { get; set; }`、`EditorTabViewModel? RecentNoteTab { get; set; }`（工作区统一追踪的最近激活笔记 Tab）、`string? LastSavedTabId { get; }`、`string RestoreNoticeText { get; }`、`bool HasRestoreNotice { get; }`（非阻塞提示条显隐）、`bool HasNoTabs { get; }`、`bool IsDraftCacheEnabled { get; }`、`Exception? LastSaveException { get; }`。
- 初始化与退出：
  - `Task InitializeWorkspaceAsync(CancellationToken cancellationToken = default)`（幂等；生产由 `MainWindowViewModel` 在模型门禁通过后调用并 await）
  - `Task PersistWorkspaceSnapshotAsync()`（工作区元数据/脏草稿快照经 `DraftStore` 串行提交）
  - `Task FlushDebounceNowAsync()`、`Task FlushPersistenceAsync()`（测试/等待在途写完成用）
  - `Task PersistOnExitAsync()`（正常退出全量写，绝不清草稿；由 `MainWindow.Closing` 自动调用）
- 打开与导航：
  - `Task<EditorTabViewModel?> OpenNoteAsync(string notePath, CancellationToken cancellationToken = default)`（规范化绝对路径唯一打开；已存在则选中聚焦已有 Tab；未打开则从磁盘读 UTF-8 文本并以原始文件字节 SHA-256 为基准）
  - `Task<NoteNavigationResult> OpenNoteAndSelectAsync(string notePath, int startOffset, int length, string? fallbackText = null, int? lineHint = null, CancellationToken cancellationToken = default)` —— **M3 搜索点击与 M5 引用定位统一入口**，调用方不要各自另写回退定位器。
  - `NoteNavigationResult(bool Opened, bool Located, NoteLocationMode Mode, EditorTabViewModel? Tab, int StartOffset, int Length, string? Message)`，`bool Success => Opened && Located`。
  - `NoteLocationMode` 枚举值：`ExactOffset`、`LineHint`、`TextFallback`、`OffsetOnly`、`NotFound`、`Ambiguous`、`FileNotFound`。`lineHint` 为 **1 起始行号**；成功时返回的 `StartOffset`/`Length` 为实际选中的当前缓冲区精确范围。
- Tab 与保存：
  - `void SelectTab(EditorTabViewModel? tab)`（命令 `SelectTabCommand`）
  - `Task SaveActiveTabAsync()`（命令 `SaveActiveTabCommand`，`Ctrl+S` 绑定）
  - `Task<bool> SaveTabAsync(EditorTabViewModel? tab, CancellationToken cancellationToken = default)`（保存成功 true；失败 false 保持 `*` 与草稿）
  - `Task<bool> CloseTabAsync(EditorTabViewModel tab)`（关闭成功 true；取消或保存并关闭失败 false；命令由 `tab.CloseTabCommand` 触发）
  - `EditorTabViewModel? GetActiveEditorTab()`、`EditorTabViewModel? GetFormattingTargetTab()`、`void NotifyEditorFocused(EditorTabViewModel tab)`、`bool IsRecentlyActive(EditorTabViewModel tab)`
- 笔记管理联动（M2-1 入口，左侧 UI 已绑定，M3 列表也可复用）：
  - `Task<bool> RenameNoteAsync(string notePath, string newFileName)`（脏 Tab 拦截文案 `请先保存后再重命名`）
  - `Task<bool> DeleteNoteAsync(string notePath)`（确认 -> trash -> 关闭含脏 Tab 丢弃草稿）
- 格式化入口：`void ApplyFormatting(MarkdownFormatKind kind, int headingLevel = 1)` 及命令 `FormatBoldCommand`、`FormatItalicCommand`、`FormatStrikethroughCommand`、`FormatInlineCodeCommand`、`FormatCodeBlockCommand`、`FormatQuoteCommand`、`FormatUnorderedListCommand`、`FormatOrderedListCommand`、`FormatHorizontalRuleCommand`、`FormatLinkCommand`、`FormatHeadingCommand`（参数 `"1"`/`"2"`/`"3"`）。
- 命令：`DismissRestoreNoticeCommand`（关闭非阻塞恢复提示条）、`UndoActiveOnceCommand`、`CopyActiveSelectionCommand` 等保留。

左侧列表 `NotesListViewModel` 供 UI/M3 使用：
- `ObservableCollection<MonthGroupViewModel> MonthGroups`、`MonthGroupViewModel? SelectedMonthGroup`（新建目标月份依据）、`NoteListItemViewModel? SelectedNote`、`string NewNoteName`、`string RenameInput`、`bool IsNoteListContainerVisible`（非搜索容器可见性，M3 搜索态可切换）。
- `Task RefreshAsync(string? preferredSelectedMonth = null, string? preferredNotePath = null, CancellationToken cancellationToken = default)`、`void SelectMonthGroup(MonthGroupViewModel? group)`、`void SelectMonthByName(string month)`、`Task<bool> CreateNewNoteAsync()`（命令 `CreateNewNoteCommand`）、`Task<bool> RenameSelectedNoteAsync()`（`RenameSelectedNoteCommand`）、`Task<bool> DeleteSelectedNoteAsync()`（`DeleteSelectedNoteCommand`）、`Task OpenItemAsync(NoteListItemViewModel item)`。

`EditorTabViewModel` 关键成员（M5 选区/快照/写回参考）：
- `string Id`、`string BaseTitle { get; }`（内部可变通知，重命名自动更新）、`string? FilePath { get; set; }`（规范化绝对路径）、`string? RelativePath`、`string Title`（含 `*`）、`bool IsDirty`、`TextDocument Document`、`int SelectionStart`、`int SelectionLength`、`string? BaselineSha256`、`int SaveCount`。
- `string GetText()`、`string ReadOriginalSnapshot(int offset, int length)`、`void SyncSelection(int selectionStart, int selectionLength)`、`void SyncSelectionFromView()`、`void SelectRangeAndFocus(int start, int length)`、`void FocusEditor()`、`void ReplaceSelectionInSingleUndo(string newText)`、`void WrapSelection(string prefix, string suffix)`、`bool UndoOnce()`、`Task<bool> SaveAsync(CancellationToken cancellationToken = default)`（直接保存该 Tab 文件并更新基准，不弹框）。
- 选区规则：`SelectionStart`/`SelectionLength` 在编辑器真实选区变化（`TextArea.SelectionChanged`）和光标移动时由视图代码同步；工具栏执行前还会 `SyncSelectionFromView()` 读取实时 `TextEditor.SelectionStart/SelectionLength`，所以即使焦点在侧栏按钮/输入框，也取到该编辑器最后一次真实选区/光标。

### 5.4 `DraftStore` 与持久化模型

```csharp
public sealed class DraftStore : IDisposable
{
    public const string DefaultFileName = "draft-cache.json";
    public DraftStore(AppPaths paths, IAppLogger? logger = null);
    public DraftStore(string filePath, IAppLogger? logger = null);
    public string FilePath { get; }
    public WorkspaceDraftState Current { get; }             // 最近一次已提交或已加载状态的深拷贝
    public string? LastLoadWarning { get; }
    public long LastCommittedGeneration { get; }
    public Func<CancellationToken, Task>? AfterSerializeBeforeCommitAsync { get; set; } // 测试钩子：序列化后、提交锁外
    public Func<string, CancellationToken, Task>? BeforeAtomicReplaceAsync { get; set; } // 测试钩子：临时文件落盘后、File.Move 前
    public Task<WorkspaceDraftState> LoadAsync(CancellationToken cancellationToken = default);
    public Task<DraftWriteOutcome> WriteAsync(WorkspaceDraftState snapshot, CancellationToken cancellationToken = default);
}
public sealed record DraftWriteOutcome(bool Committed, bool Dropped, long Generation);
```

- `WorkspaceDraftState`：`int SchemaVersion`、`long Generation`、`string? ActiveNoteRelativePath`、`string? SelectedMonth`、`List<WorkspaceDraftEntry> Tabs`、`DeepClone()`。
- `WorkspaceDraftEntry`：`string RelativePath`、`bool IsDirty`、`string? DraftContent`、`string? BaselineSha256`、`DateTimeOffset? BaselineLastWriteTimeUtc`、`long Generation`、`DeepClone()`。

### 5.5 `MarkdownFormattingService` 与对话框契约

```csharp
public enum MarkdownFormatKind { Heading = 1, Bold, Italic, Strikethrough, InlineCode, CodeBlock, Quote, UnorderedList, OrderedList, HorizontalRule, Link }

public sealed record MarkdownEditResult(
    int ReplaceStart, int ReplaceLength, string ReplacementText, int CaretOffset, int SelectionLength);

public sealed class MarkdownFormattingService
{
    public MarkdownEditResult Apply(ViewModels.EditorTabViewModel tab, MarkdownFormatKind kind, int headingLevel = 1);
    public MarkdownEditResult ComputeEdit(string text, int selectionStart, int selectionLength, MarkdownFormatKind kind, int headingLevel = 1);
    public static int NormalizeHeadingLevel(int headingLevel); // 仅 2->2、3->3，其余归 1
}
```

编辑器体验统一约定（已逐项测试）：

- 有选区包裹类（加粗/斜体/删除线/行内代码/代码块非空）：包裹后选中内部原文本；空选区包裹类：光标置于左右标记之间（`SelectionLength=0`）。
- 代码块边界规则：`before`（插入点前一个字符非 `\n` 时补 `\n`）+ `"```\n"` + 内容（空选区给 `"\n"`，非空且不以 `\n` 结尾补 `\n`）+ `"```"` + `after`（插入段后仍有字符且非 `\n` 时补 `\n`）。
- 分割线规则：在光标/选区起点放置 `before + "---" + after`（同上补换行规则），光标紧跟在 `---` 之后。
- 行首前缀类（标题/引用/无序列表/有序列表）：将选区覆盖的目标行计算为一个连续替换段做一次 `Document.Replace`，替换后光标位于修改段末尾（`CaretOffset = spanStart + replacement.Length, SelectionLength = 0`）。

对话框抽象（DI 注册 `INoteDialogService` -> `Views.NoteDialogService`）：

```csharp
public enum DirtyTabCloseDecision { SaveAndClose, Discard, Cancel }

public interface INoteDialogService
{
    Task<bool> ConfirmDeleteAsync(string noteDisplayName);                                  // 按钮：移入 trash / 取消
    Task<DirtyTabCloseDecision> ShowDirtyTabCloseDialogAsync(string noteTitle);             // 按钮：保存并关闭 / 不保存关闭 / 取消
    Task ShowMessageAsync(string title, string message);                                    // 按钮：确定
}
```

测试可直接注入 `FakeNoteDialogService`（本项目 `tests/MyNote.Tests/M2TestHelpers.cs` 已实现，或 M3 自建 fake）实现确定性分支测试；无窗口环境下默认安全返回取消/否，不会死锁。

### 5.6 DI 注册与 Avalonia 12 实测 API 复用备忘

- `Program.BuildServiceProvider` 新增单例：`INoteChangeNotifier -> NoteChangeNotifier`、`NoteFileService`、`DraftStore`、`INoteDialogService -> NoteDialogService`；`WorkspaceViewModel` 改为上述生产构造单例。`MainWindow` 通过 `MainWindow.Closing` 负责退出全量草稿写；`MainWindow.axaml` 为进程冒烟关键控件（`NewNoteNameBox`、`NewNoteButton`、`RenameNoteNameBox`、`RenameNoteButton`、`DeleteNoteButton`、`SaveActiveButton`、`BoldButton`、`NoteTextEditor`）显式设置了 `AutomationProperties.AutomationId`，其余工具栏按钮与列表项以 `x:Name`/`Content`（UIA Name）定位（不影响界面）。
- 沿用 M0 已验证的 Avalonia 12 API 口径：`editor.Select(start, length)`、`editor.ScrollTo(line, col)`、`editor.TextArea.Focus(NavigationMethod.Unspecified, KeyModifiers.None)`（`TextEditor` 本身不可聚焦，必须聚焦 `TextArea`）、`UndoStack.StartUndoGroup()` 返回 `void`（用 `try/finally EndUndoGroup()`）、`MarkAsOriginalFile()` 只在 UI 线程调用、`TextArea.SelectionBrush`（设为 `#DDD6C1`）、`PlaceholderText`（非 `Watermark`）、`FocusChangedEventArgs`（非 `GotFocusEventArgs`）。新增实测：`TextArea.SelectionChanged` 事件参数为 `EventArgs`，选区起止从 `TextEditor.SelectionStart`/`SelectionLength` 读取（`TextArea` 上无 `SelectionStart` 属性，须经由所属 `TextEditor` 或 `TextArea.Selection`）。

## 6. 定案边界与不做项最终核查

- `notes/YYYY-MM/*.md` 为唯一正文事实来源；草稿缓存只在 `data/draft-cache.json`；草稿从未写入 SQLite 索引或 `.md`（测试与进程冒烟均断言防抖/恢复/退出前后未手动保存的 `.md` 字节未变）。
- 跨重启持久化的 Tab 路径、草稿路径、激活 Tab 路径全部为相对 `notes/` 的 `YYYY-MM/xxx.md` 格式（`/` 正斜杠），自动化与真实进程冒烟均断言 JSON 内不含当前机器根目录绝对路径；复制/移动便携目录到新根后正确从新根解析。
- 未引入 SQLite 索引、Embedding 推理调用、搜索功能、问答/扩写正式逻辑、Markdown 渲染/WebView/语法高亮、移动/复制笔记或主题切换；M1 阻塞模型门禁未被绕过（有专门 Headless 测试验证门禁未通过时 M2 不加载工作区）。

## 7. 未验证（待用户手测）清单

以下属于第③类真实人手视觉/物理交互或特殊硬件环境验收项，AI 未以人手在桌面逐项操作或肉眼观察确认，统一如实标记为**未验证（待用户手测）**（括号内为已有的自动化/进程替代证据）：

1. 鼠标手动划选正文产生选区、滚轮滚动位置与 `#DDD6C1` 选区底色在真实显示器上的肉眼效果（原生 `Selection` 起止、底色 Brush、`ScrollTo` 调用与选中持续保留已由 Headless 和进程剪贴板验证）。
2. 物理键盘敲击 `Ctrl+S` / `Ctrl+Z` / `Ctrl+C` 的按键手感与输入法状态交互（Headless `KeyPress` 与发布 exe 的 Win32 `SendInput` 硬件级输入均已通过）。
3. 真实鼠标点击 `标题 ▾` 展开下拉并点击 `H1`/`H2`/`H3` 菜单项的弹出层视觉与点击手感（菜单 3 项存在性、`FormatHeadingCommand`/代码点击路径已自动验证；进程冒烟未用物理鼠标展开 Flyout）。
4. 真实鼠标点击 10 个格式化按钮、月份分组标题、列表笔记按钮、新建/重命名/删除/刷新按钮的悬停视觉、按压反馈与布局肉眼整齐度（按钮存在性、UIA Invoke 与 Headless 鼠标点击已验证）。
5. 真实桌面三按钮脏 Tab 关闭弹窗（`保存并关闭` / `不保存关闭` / `取消`）与重命名提示弹窗、删除确认弹窗的窗口居中、边框样式与文字换行视觉效果（生产按钮文案代码精确固定，分支逻辑由 fake 对话框自动测试全分支通过；进程冒烟真实弹出了删除确认窗并通过 UIA 点击按钮，但未人工肉眼观察布局）。
6. 重启后非阻塞提示条（外部变动、原文件不存在提示）在长文件名/多行提示下的视觉排版与手动点“知道了”关闭效果（提示文案与 `IsVisible` 及命令关闭已由 Headless 验证，无模态框已由对话框零调用验证）。
7. 用户在 Windows 资源管理器中手动把整个 MyNote 文件夹剪切/复制到另一块盘或不同用户名目录后直接运行 `MyNote.exe` 恢复草稿（自动化已通过把 `notes/`、`data/` 复制到新根并删除旧根后恢复验证路径解析；跨盘真实 Explorer 操作未手做）。
8. 真实物理断电/操作系统蓝屏发生在原子替换瞬间的掉电持久性（自动化已用提交前钩子模拟中断断言正式 JSON 始终为完整旧版或完整新版，并用 `Process.Kill` 强杀验证重启恢复；真实硬件断电未测）。
9. 纯 NTFS ACL 权限拒绝（非同名文件/目录占用、非独占文件锁）下的保存失败/笔记删除失败桌面弹窗（保存失败已通过真实 NTFS 独占文件锁 `FileShare.None` 验证旧文件不破坏与草稿保留；本机管理员账号未单独构造 ACL 拒绝手测）。
10. 干净无 .NET 与无 VC++ 可再发行组件的另一台物理 Windows 机器解压便携包运行（属于 M6 便携包干净环境验收范围；本机发布产物自带 .NET 10.0.16 已独立运行验证）。

## 8. 交付物与文件清单（纳入 M2 Git 提交）

- 修改的主工程文件：
  - `src/MyNote/Program.cs`（M2 DI 注册，正式 `WorkspaceViewModel` 替换 M0 冒烟构造）
  - `src/MyNote/ViewModels/EditorTabViewModel.cs`（相对路径/基准哈希、视图实时选区读取、关闭命令、草稿恢复基线、安全原子无 BOM 保存与保存状态标记）
  - `src/MyNote/ViewModels/WorkspaceViewModel.cs`（正式多 Tab、打开/保存/关闭/重命名/删除、三段回退导航、2 秒防抖、恢复与提示、格式化命令、退出全量写；保留 M0 测试兼容重载）
  - `src/MyNote/ViewModels/MainWindowViewModel.cs`（模型门禁通过后再初始化 M2 工作区，初始状态文案）
  - `src/MyNote/Views/MainWindow.axaml` 与 `src/MyNote/Views/MainWindow.axaml.cs`（左侧正式笔记列表与非搜索容器、11 项格式化工具栏、Tab 关闭按钮、恢复非阻塞提示条、空工作区占位、实时选区同步与退出延迟全量写）
- 新增主工程源码：
  - `src/MyNote/Models/NoteModels.cs`
  - `src/MyNote/Models/WorkspaceDraftState.cs`
  - `src/MyNote/Services/INoteChangeNotifier.cs`
  - `src/MyNote/Services/NoteFileService.cs`
  - `src/MyNote/Services/SafeFileWriter.cs`
  - `src/MyNote/Services/DraftStore.cs`
  - `src/MyNote/Services/MarkdownFormattingService.cs`
  - `src/MyNote/Services/INoteDialogService.cs`
  - `src/MyNote/ViewModels/NotesListViewModel.cs`
  - `src/MyNote/Views/NoteDialogService.cs`
- 新增测试（34 个测试用例）：
  - `tests/MyNote.Tests/M2TestHelpers.cs`
  - `tests/MyNote.Tests/NoteFileServiceTests.cs`
  - `tests/MyNote.Tests/DraftStoreTests.cs`
  - `tests/MyNote.Tests/MarkdownFormattingServiceTests.cs`
  - `tests/MyNote.Tests/WorkspaceFeatureTests.cs`
  - `tests/MyNote.Tests/M2WorkspaceUiTests.cs`
- 验收工具与证据：
  - `tools/smoke_m2_publish.py`（M2 自包含发布 exe 进程级真实 UI/输入/剪贴板/强杀恢复端到端冒烟脚本，纯标准库 + PowerShell UIA）
  - `specs/verification/M2_REPORT.md`

`publish/`、`bin/`、`obj/`、根 `/models/`、临时硬链接目录与测试临时笔记/缓存均已按 `.gitignore` 与验收规则排除或清理，不进入 Git 提交；仓库根唯一长期开发基准模型 `models/bge-small-zh-v1.5/` 保持完整未动。
