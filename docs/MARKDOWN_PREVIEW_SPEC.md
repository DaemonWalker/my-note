# Markdown 预览需求与技术设计文档（Post-V1）

- 日期：2026-12-27
- 阶段：V1 生命周期之后的新增特性。用户已明确解禁原 V1「不做 Markdown 渲染预览、分栏预览、第三方 Markdown 渲染库、WebView」的限制（仅针对本文定稿的单栏预览范围）。
- 状态：**已实现并完成第①层自动化测试、Win11 真机原型与真实 WebView2 端到端验证、隔离发布/干净 zip 进程冒烟**（第③层真人视觉/手感/跨干净物理机等项仍按第 6.3 节标“未验证（待用户手测）”）。
- 已纳入 2026-12-27 用户逐项确认的 4 个追加决策（见 3.2/3.5/3.7/3.8 与对应测试）：
  1. 文本不变但本地图片文件更新时，再次进入/激活预览显示新图；不重跑 Markdig、不替换正文 DOM，仅刷新图片缓存版本参数 `iv`。
  2. `.md` 互链同时支持相对路径和以 `/` 开头的 `notes/` 根目录路径（`//` 网络/UNC 形式拒绝）。
  3. 当前笔记内的 `#标题` 链接不跳转、不切编辑态、不碰视图，只给状态栏非模态提示「暂不支持笔记内标题定位」。
  4. 启用 Markdig `UseFootnotes()`，脚注正式纳入语法支持矩阵与自动化测试（脚注正文正常渲染；脚注内 `#fn:` / `#fnref:` 锚点点击同样遵循当前笔记内 `#` 规则提示暂不支持定位）。
- 事实核对勘误（以 NuGet 与官方源码实测为准）：
  - `Markdig` NuGet 当前最新稳定版为 **`1.3.2`**（不存在本文初稿误写的 `1.8.0`），实现锁定 `1.3.2`。
  - `Avalonia.Controls.WebView` 锁定 **`12.1.2`**（12.1.x 最新稳定版），nuspec 仅依赖 `Avalonia >=12.0.0`（实际解析 `12.2.2`），无 `AvaloniaUI.Licensing`、无付费 `Avalonia.Controls.Markdown` 依赖。
  - `highlight.js` 官方许可证为 **BSD-3-Clause**（初稿写 MIT 有误）：采用 `11.13.0` 官方 common 构建 `build/highlight.min.js`，来源 `highlightjs/cdn-release` tag `11.13.0`（与 cdnjs 11.13.0 哈希一致），SHA-256 `06304a5de1d3fa5b5d4029e6036b083d061e9f023f27e1ee9cc03a504fa92aba`，许可证全文随源码保存于 `src/MyNote/Assets/MarkdownPreview/highlightjs.LICENSE.txt`。
- 目标运行平台：当前交付 **Windows 11 x64**（WebView2）；预览架构与未来 **macOS** 兼容（届时底层使用系统自带 `WKWebView`，HTML/CSS/JS 预览层复用）。**本特性不面向 Linux 做 WebView 适配或承诺**；整个 App 移植 macOS 属于后续独立工程，不在本文实施范围内。
- 关联文档：[ENGINEERING.md](ENGINEERING.md)、[REQUIREMENTS.md](REQUIREMENTS.md)、根目录 `AGENTS.md`（其中「不做 Markdown 预览/WebView」的旧契约条款已同步修订）。

---

## 1. 背景与目标

原 V1 编辑器仅提供纯文本编辑与 AvaloniaEdit Markdown 语法着色（`MarkdownHighlighting.cs`），不提供渲染后的阅读视图。现进入 Post-V1 阶段，新增 Markdown 浏览能力。

核心目标：

1. 在**笔记编辑 Tab 内部单栏切换** `编辑 ↔ 预览`，不开左右分栏，不占用独立 Tab 页。
2. 预览**当前编辑器缓冲区文本**（含未保存的 `*` 修改），预览严格只读，不破坏「手动 `Ctrl+S` 保存、草稿缓存、索引更新」的既有底线。
3. **按需渲染 + 文本快照去重**：不做边打字边刷新的防抖实时预览，只在切换时按需渲染；内容未变时不重跑解析、不重刷视图，保留滚动位置。
4. 暖纸 Solarized Light 视觉统一，正文最大宽度 `860px` 居中，支持代码高亮、表格、本地图片与跨段落划选复制。
5. 外部链接安全外开，`.md` 笔记互链在编辑器 Tab 体系内按规则打开；搜索结果定位自动回编辑态。
6. 复用官方 MIT 的 `Avalonia.Controls.WebView`，避免付费授权与 Linux 内核依赖，为未来 macOS 移植预留同一套预览渲染层。

---

## 2. 本阶段范围边界（不做清单）

首版**明确不做**以下内容（除非用户后续再次明确要求扩展）：

- **Mermaid 图表**（先搁置；架构保留本地静态 JS/CSS 资源扩展位，未来加入官方 `mermaid.min.js` 即可，不改整体宿主方案）。
- **数学公式真排版**（不引入 KaTeX/MathJax 渲染，不启用 Markdig Mathematics 扩展；`$...$` 按普通文本原样展示）。
- **网络图片自动加载**：`http/https` 图片不发起外部请求，渲染为文字占位。
- **原始 HTML / JavaScript 执行**：通过 Markdig `.DisableHtml()` 将笔记中的原始 HTML 标签按纯文本转义输出，并配合页面 CSP 纵深防御。
- **左右分栏预览**、独立预览 Tab、AI 问答/扩写气泡渲染（AI 气泡继续使用 `SelectableTextBlock` 纯文本原样显示，支持划选复制原始 Markdown 子串）。
- **笔记互链强制重复开新 Tab**：同一文件已打开时复用已有 Tab，杜绝同一文件双缓冲未保存冲突。
- **SVG 图片**（首版不在图片格式白名单内，按加载失败占位处理）。
- **Linux WebView 适配**、整个 MyNote App 的 macOS 移植（系统路径、Win32 原生启动弹窗替换、`osx-arm64` 打包、快捷键 Cmd/Ctrl 适配等另立里程碑）。

---

## 3. 产品行为契约（需求定稿）

### 3.1 入口、形态与快捷键

- 形态：编辑器工作区内单栏切换，每个 `EditorTabViewModel` 独立持有布尔属性 `IsPreviewMode`（默认 `false`）。
- 按钮：格式化工具栏整行**最右侧**放切换按钮，视觉风格与现有「保存」按钮一致（图标 + 文字）：
  - 编辑态：文案「预览」。
  - 预览态：文案「返回编辑」。
  - 固定 `AutomationProperties.AutomationId="PreviewModeToggleButton"`，Automation Name 与可见文案一致，配 Tooltip。
- 快捷键：
  - **`Ctrl+E`**（仅 Ctrl，不带 Shift/Alt）在编辑态与预览态间双向切换。
  - **`Ctrl+Shift+V` 绝不占用**，保留给用户的无格式粘贴习惯；已实测 AvaloniaEdit `12.0.0` 默认 `Paste` 命令仅绑 `Ctrl+V`（未绑 `Ctrl+Shift+V`），因此已在 `MainWindow` 为每个 `TextEditor.KeyBindings` 显式添加 `Ctrl+Shift+V` 纯文本剪贴板粘贴命令（从剪贴板读取纯文本，单 `UndoStack` 组替换选区，不经过 HTML/富文本）。预览态也不占用 `Ctrl+Shift+V`。
  - 预览内 **`Ctrl+B`** 与 `Ctrl+E`/`Ctrl+S` 一样由页面 JS 桥处理（收起/展开左侧栏且不改变任何 Tab 的 `IsPreviewMode`）。
  - **`Ctrl+S`** 在预览态照常保存当前笔记（UTF-8 写盘、清 `*`、清除对应草稿缓存、后台更新索引）；保存不改变缓冲区文本，因此**不触发预览重新生成 HTML**。
- 侧栏 `Ctrl+B` 收起/展开、分隔条拖宽**不销毁**编辑器与预览状态，也不改变任何 Tab 的 `IsPreviewMode`。
- **快捷键单通道处理（E2E 实测修正后的硬契约）**：
  - `NativeWebView`（12.1.2）内部通过 `WithInputOnInput` 会把 WebView2 键盘输入重定向为 Avalonia `KeyDownEvent` 并在 Avalonia 视觉树隧穿/冒泡到主窗口；同时 WebView2 页面自身的 `keydown` JS 监听器也会触发。**实测若不做来源区分，`Ctrl+B` 会被窗口隧道和 JS 桥各执行一次而折叠两次抵消**。
  - 实现规则：
    1. `MainWindow.OnWindowKeyDownTunnel` 第一行判断 `IsPreviewWebViewKeySource(e.Source)`（来源是 `NativeWebView`、`MarkdownPreviewPresenter` 或其后代视觉元素）：若是则**立即 return，不设置 Handled、不执行任何命令**；预览 WebView 内的 `Ctrl+E`/`Ctrl+S`/`Ctrl+B` **只由页面 JS 桥处理**。
    2. 页面 `preview.js` 在捕获阶段注册 `keydown`：仅当 `ctrlKey && !altKey && !metaKey && !shiftKey` 且键为 `e`/`s`/`b` 时执行 `preventDefault()` + `stopPropagation()`；忽略 `e.repeat`；发送 `{"type":"shortcut","action":"togglePreview"|"save"|"toggleLeftPanel"}`。
    3. 编辑器/其他 Avalonia 控件焦点下由窗口隧道处理（`Ctrl+E` 严格仅 Ctrl 排除 Shift/Alt，置 `Handled=true`）。
    4. C# `WorkspaceViewModel.HandlePreviewShortcutAsync` 内置 `MarkdownPreviewShortcutFilter`（默认 200ms 同 action 窗口）丢弃传输层重复事件，并调用**幂等目标态方法** `SetPreviewModeAsync(tab, bool target)`（绝不内部自行翻转两次）。测试已覆盖「模拟 WebView 重定向 KeyDown 不再触发窗口隧道」和「连续两个重复桥接 togglePreview 只切换一次」。

### 3.2 预览数据源、渲染时机与快照比对（无防抖）

- 数据源：所属编辑 Tab 的编辑器缓冲区（`TextEditor.Document` 文本，与 `*` 脏标记同源），**不直接读磁盘文件作为预览源**。
- 预览严格只读：不写 `.md`、不清除 `*`、不改动草稿缓存文件或其单调 `generation`、不触发索引更新。外部文件变动与原文件缺失仍遵循现有缓冲区和草稿恢复契约，预览只是缓冲区的只读映射。
- **彻底不使用防抖定时器**（`DispatcherTimer` / `Task.Delay` 防抖均不引入）。只有以下三种情况会触发「检查是否需要生成预览」：
  1. 用户在该 Tab 主动从编辑态切入预览态。
  2. 某 Tab 处于预览态时重新成为激活 Tab（例如切到别的 Tab 后点 Tab 标签切回）。
  3. Tab 处于预览态期间，缓冲区被**程序逻辑**改写（典型如扩写 Agent `apply_edit` 写入源笔记缓冲区、外部变动重载缓冲区等）。
- **文本快照比对算法**：
  - 每个 Tab 在内存中保存 `LastRenderedSourceText`（上次成功生成预览 HTML 时的缓冲区文本快照）。
  - 比对当前缓冲区文本与快照：先比 `Length`，相等再做 `string.Equals(current, snapshot, StringComparison.Ordinal)`。
  - **禁止用文件修改时间（mtime）做未变更判断**：未按 `Ctrl+S` 的 `*` 修改不改变磁盘 mtime，必须比文本本身。
    - **快照一致**：不调用 Markdig、不调用 `UpdateBody` 等正文更新方法；若共享预览视图当前显示的正是该 Tab 对应版本，则连 `EnsurePageLoadedAsync` 也不调用（除图片指纹变化时单独 `RefreshImagesAsync` 外完全不碰 DOM），原预览滚动位置与选区原样保留。
  - **快照不一致**：在后台线程跑一次 Markdig 生成正文 HTML（`Task.Run`，不阻塞 UI），更新该 Tab 的 `CachedBodyHtml`、`LastRenderedSourceText` 与单调递增的 `GeneratedHtmlVersion`，并推送到预览视图（推送给 JS 时附带当前本地图片指纹版本 `iv` 参数）；恢复该 Tab 记录的预览滚动位置（钳制在新文档可滚动范围内）。
  - **本地图片更新但文本未变（追加决策 1）**：本地 `<img>` 带 `data-mynote-img="1"`，URL 指向回环 `/image?src=...`；`ComputeImageFingerprint` 汇总各图片文件的 `mtimeUtc` 与文件长度计算指纹。文本快照一致时：若共享视图当前显示的正是该 Tab 该版本 HTML，图片指纹也一致则**零视图调用**；图片指纹变化则仅调用 `RefreshImagesAsync(newVersion)`（JS 只改现有 `<img>` 节点的 `src` 中 `iv` 查询参数，不换 DOM、不重跑 Markdig、保留正文选区），图片请求带 `Cache-Control: no-cache` 保证加载新图。若共享视图已被其他预览 Tab 占用，只重灌本 Tab `CachedBodyHtml`（不重跑 Markdig）并在 `updateBody` 后附最新 `iv`。
  - **文本版本 / HTML 版本 / 上屏归属分离与异步防旧**：
    - Tab 侧：`LastRenderedSourceText`（最近成功生成 HTML 的文本）、`CachedBodyHtml`、`GeneratedHtmlVersion`（每次生成新 HTML 单调 +1）与 `LastRenderedImageFingerprint`。
    - Presenter 侧：`CurrentTabId` 与 `CurrentHtmlVersion`（仅在 `UpdateBodyAsync` 真正上屏成功后才更新；上屏失败保持旧值）以及 JS 内 `currentTabId`（滚动上报携带该标识）。
    - 每个 Tab 用 `PreviewRenderGate` 串行化渲染检查；后台 Markdig 完成后回到 UI 线程复读当前缓冲区文本，若快照在解析期间又变了则不推送旧 HTML 而重新检查（最多连续收敛 5 次，溢出则合并到下一次 Background 检查）；若该 Tab 已不再是激活预览 Tab（`SelectedTab != tab` 或 `IsPreviewMode == false`）则只更新自身缓存、**绝不推送共享 WebView**（跨 Tab 慢渲染乱序测试覆盖）。
    - **上屏失败重试**：HTML 已生成但 `UpdateBodyAsync` 返回 false 时，`CachedBodyHtml`/`LastRenderedSourceText` 已缓存且 `Presenter.CurrentHtmlVersion != tab.GeneratedHtmlVersion`；再次进入预览直接复用缓存 HTML 推送，不重跑 Markdig（已有测试验证）。
  - **批量程序改写只检查一次（无防抖）**：
    - 预览态缓冲区的 `TextChanged` 使用 `AttachTab` 中的**独立订阅**回调，第一行 `if (!tab.IsPreviewMode) return;`，只做 `tab.PreviewDirty = true` 与合并调度；原有 `EditorTabViewModel.OnDocumentTextChanged`（`_suppressDirty` 脏标记）与 `WorkspaceViewModel.OnTabDocumentTextChanged`（草稿防抖落盘）完全未改动（测试验证编辑态打字 100 次脏标记与草稿正常而预览零调用）。
    - `ExpansionEditExecutor.ExecuteAsync` 的 `ApplyDocumentEdits` 与 `UndoReceiptAsync` 的多项 `Document.Replace` 均包在 `_workspace.BeginPreviewUpdateBatch()` 内；批次结束或单次 `TextChanged` 后通过 `tab.PreviewCheckQueued` 布尔合并投递到 `DispatcherPriority.Background` 做**一次**检查，绝不使用 `DispatcherTimer` / `Task.Delay` 防抖。真实 `apply_edit` 3 项批量写入测试断言 Markdig 恰增 1 次，回执多项撤销后再恰增 1 次。
- 多 Tab 模式记忆：
  - Tab A 处于预览态时切到 Tab B，再切回 Tab A，A 仍保持预览态（文本未变则视图原样）。
  - 预览期间 `Document.TextChanged` 的回调第一行必须判断 `if (!IsPreviewMode) return;`，保证编辑态打字对预览逻辑零开销。
- 所有预览状态字段（`IsPreviewMode`、快照文本、`CachedBodyHtml`、预览滚动偏移）**仅存内存**：
  - 不写入现有工作区会话快照（`PersistWorkspaceSnapshotAsync` 持久化模型不新增这些字段），不写入 `ISettingsStore` / `config/settings.json`。
  - App 重启后恢复出的所有 Tab 一律为编辑态。

### 3.3 工具栏布局与预览态可用性

现状核对（`src/MyNote/Views/MainWindow.axaml`）：

- `FormattingToolbar`（第 1258 行附近）是 `WrapPanel`，第一个控件为 `SaveActiveButton`（图标+文字「保存」），其后为格式化按钮。
- 编辑区 `EditorsItemsControl` 在单个 `Panel` 内为每个 Tab 创建一个 `ae:TextEditor`，以 `IsVisible="{Binding IsActiveTab}"` 切换显示。

本特性改造契约：

- 工具栏布局改为**固定高度、不换行的容器**（推荐 3 列 `Grid` 或 `DockPanel`：左侧保留保存按钮，中间放格式化按钮组保持现有视觉顺序，右侧 `Auto` 列放切换按钮），保证窄窗口下右侧切换按钮不被挤到第二行，切换预览前后工具栏外框高度与上下边线不跳动。
- 预览态下：
  - **「保存」按钮保留可见且可用**（与 `Ctrl+S` 一致）。
  - 其余格式化按钮**隐藏**（`IsVisible=false`，避免误点修改隐藏编辑器的选区文本）。
  - 最右侧切换按钮显示「返回编辑」。
- 编辑态下恢复原有全部按钮显示。
- 无打开 Tab（`Workspace.HasNoTabs`）时，切换按钮禁用或隐藏（默认隐藏，保留现有空态提示）。

### 3.4 暖纸排版与视觉规格

- 配色以现有 `Themes/SolarizedLight.axaml` 与 `MarkdownHighlighting.cs` 暖纸色板为基准，用一套独立 CSS 变量维护：
  - 页面背景跟随编辑器工作区背景色（暖纸浅米色系），预览文字用主题正文深色。
  - 标题深蓝强调（参考 `#1B6BAB`）、正文加粗深色（参考 `#22323A`）、斜体暖褐（参考 `#6B5B45`）、行内代码红褐（参考 `#B34738`）、引用边线/文字青绿（参考 `#5A7A74`）、链接蓝（参考 `#1F74B8`），最终以与 `SolarizedLight.axaml` 资源协调的视觉验收为准。
- 排版容器 `<main class="markdown-body">`：
  - 外层页面水平居中，`max-width: 860px; margin: 0 auto;`，合理左右留白与上下内边距。
  - 字体栈：`-apple-system, BlinkMacSystemFont, "Segoe UI", "Microsoft YaHei", "PingFang SC", sans-serif`；正文约 `15px`、行高约 `1.6`。
  - 代码字体等宽栈：`Consolas, "Cascadia Code", "SF Mono", Menlo, monospace`。
- 表格：表头浅暖底色、细分隔线边框、单元格内边距；单元格文本正常自动换行（`overflow-wrap: anywhere`），外层包可横向滚动容器（`overflow-x: auto`），避免长 URL/英文标识符撑爆预览区。
- 代码块：外层容器带浅暖底色与圆角边框；顶部一行左侧语言标签（无语言或未知语言显示 `text`/原文标签）、右侧「复制代码」按钮；下方 `pre` 横向滚动（不强制折行破坏代码缩进）。
- 图片：`max-width: 100%; height: auto;` 自适应正文列宽，不放大超出原图清晰边界可由浏览器默认处理；加载失败显示占位块。

### 3.5 首版语法支持矩阵与 Markdig 配置

| 元素 | 首版行为 |
|---|---|
| 标题 H1～H6、段落、换行 | 标准渲染 |
| 粗体、斜体、删除线 | 支持（删除线走 GFM/强调扩展） |
| 引用块（含嵌套） | 支持，暖纸左边条样式 |
| 有序 / 无序 / 嵌套列表 | 支持 |
| 任务列表 `- [x]` / `- [ ]` | 渲染只读复选框（`disabled`），点击预览复选框**不回写缓冲区** |
| 分割线 `---` | 支持 |
| 行内代码 | 暖色等宽样式 |
| 围栏代码块 | `highlight.js` 本地离线高亮 + 语言标签 + 「复制代码」按钮；无语言或未知语言回退纯文本不报错 |
| 超链接 | 支持，点击行为见 3.7 |
| GFM 管道表格 | 支持（外层 `.table-scroll` 容器 `overflow-x: auto`） |
| 脚注 `[^label]` / `[^label]: ...` | **支持**（`UseFootnotes()` 已启用并纳入测试；脚注正文正常渲染在 `.footnotes` 区域；脚注 `#fn:`/`#fnref:` 锚点链接点击按当前笔记内 `#` 规则提示暂不支持定位，不滚动不跳转） |
| 本地图片 | 支持白名单扩展（见 3.7）；相对当前笔记目录解析 |
| 网络图片 `http/https` | **不加载**，渲染为 `<span class="image-placeholder">[网络图片] 替代文字</span>` 占位（alt 为空则显示 `[网络图片]`） |
| 数学公式 `$...$` | 原样文本显示，不转公式 HTML |
| 原始 HTML 标签 | `.DisableHtml()` 转义为纯文本显示，绝不执行 |
| Mermaid 围栏块 | 首版按**普通代码块**渲染（`language-mermaid`，带代码高亮回退纯文本与复制按钮），**不画流程图** |

**Markdig 管道配置硬约束**：

- 固定 `MarkdownPipeline` 单例缓存复用（线程安全）。
- **不要直接用 `UseAdvancedExtensions()` 一把梭**：该聚合扩展包含 Mathematics（会把 `$...$` 转成数学标签）等本阶段不需要的项。
- 改为**显式枚举所需扩展**：CommonMark 默认管道 + `UsePipeTables()`、`UseTaskLists()`、`UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)`（仅启用删除线，避免默认 `UseEmphasisExtras()` 附带开启下标 `~x~`/上标 `^x^`/高亮/mark）、`UseAutoLinks()`、`UseFootnotes()`（**正式启用**，非可选）。确保**不启用 Mathematics**。
- 链式调用 `.DisableHtml()`，使原始 HTML 按纯文本转义输出。

### 3.6 代码高亮、「复制代码」与划选复制

- 代码高亮：本地打包 `highlight.js 11.13.0`（**BSD-3-Clause**，官方 `highlight.min.js` common 构建覆盖主流约 40 种语言，固定来源与 SHA-256 已记录于本文开头勘误），**不使用 CDN、不访问外网**。资源作为 `EmbeddedResource`（固定 `LogicalName`）嵌入 `MyNote.dll` 程序集，由本机回环服务按固定路由白名单名提供，避免发布目录散落静态文件丢失与后台线程 `AssetLoader` 定位失败。
- 代码块外层 DOM 由 Markdig 自定义渲染器输出（不要靠脆弱正则去改 HTML 字符串）：
  - 外层 `<div class="code-block">`、顶部 `<div class="code-header">`（语言名 `<span>` + `<button type="button" class="copy-code">复制代码</button>`）+ `<pre><code class="language-xxx">转义后代码</code></pre>`。
  - 语言标签取自围栏 info string 首词（如 `csharp`、`cs`、`python`），CSS class 做安全字符过滤（仅允许 `[A-Za-z0-9_+#.-]`，其余忽略语言 class），源码文本 HTML 编码。
  - 事件绑定用 **document 级事件委托**（匹配 `.copy-code` 与 `a`），增量替换正文 innerHTML 后无需重绑监听器。
- 「复制代码」行为：
  - JS 点击按钮时读取对应块内 `<code>` 的纯文本（`textContent` / `innerText`，**不含 ``` 围栏、不含语言标签和行号**），通过消息桥发送给 C#。
  - **由 C# 统一写入应用剪贴板**（走项目现有剪贴板接口，避免浏览器剪贴板权限弹窗），不用 JS 直接调 `navigator.clipboard` 碰权限策略。
  - 点击后按钮文案立即变为「已复制」，约 `1.5s` 后恢复「复制代码」；C# 写剪贴板异常时状态栏非模态提示，日志脱敏。
- 划选复制：
  - 支持浏览器原生**跨段落连续拖选**与 `Ctrl+C` 复制选区文本（页面 `Ctrl+C` 不拦截、不劫持）。
  - 需要代码侧触发复制时，`TryGetCommandManager().Copy()` 在 Windows 与 macOS 均受支持（仅作辅助手段，主路径靠浏览器原生复制）。

### 3.7 链接、`.md` 互链与打开入口规则

**外部链接**：
- 仅放行 `http://` 与 `https://`（大小写不敏感），使用系统默认浏览器打开（`Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })` 或封装平台打开器）。
- 其余协议（`javascript:`、`data:`、`file:`、`mailto:` 等）首版一律不导航；如点击给出状态栏提示「仅支持打开 http/https 外部链接」。

**预览页自身绝不跳走（三重保险）**：
1. 页面 JS 在捕获阶段委托拦截所有 `<a>` 点击：`e.preventDefault(); e.stopPropagation();`，提取 `href` 发消息给 C# 处理。
2. 订阅 `NativeWebView.NavigationStarted`（参数类型 `WebViewNavigationStartingEventArgs`，含 `Cancel` 属性）：除内部骨架页首次/必要加载地址外，所有主文档导航一律 `e.Cancel = true` 并交由统一链接处理器判定。
3. 订阅 `NewWindowRequested`（`WebViewNewWindowRequestedEventArgs.Handled = true`）：阻止弹出新 WebView 窗口，目标 URL 走同一链接处理器（外部 `http/https` 交系统浏览器）。

**`.md` 笔记互链**：
- 从链接 `href` 剥离 `#fragment` 并做 URL 解码（中文、空格 `%20`）后判断是否为本笔记库内的 `.md` 链接：
  - `http/https` 链接即使路径以 `.md` 结尾也按外链处理（用系统浏览器打开）。
  - 本地相对路径以**当前预览源笔记所在目录**为基准（如 `notes/2026-12/a.md` 中写 `b.md` 指向 `notes/2026-12/b.md`，写 `../2026-11/c.md` 指向跨月笔记）；**追加决策 2**：以单个 `/` 开头的写法按 `notes/` 根目录解释（如 `/2026-11/c.md` → `<exe>/notes/2026-11/c.md`，不支持带 `/notes/` 前缀的写法也不映射盘根）；支持反斜杠规范化与正斜杠混用。
  - **边缘形式最小安全行为（已定案并测试）**：
    - 当前笔记 `#...`（原始 `href` trim 后以 `#` 开头，含百分号编码前已带 `#` 或纯 `#`）：不跳转、不切编辑态、不调 Presenter，状态栏提示「暂不支持笔记内标题定位」（追加决策 3）。
    - 跨笔记 `.md#fragment`：剥掉 fragment 后只定位打开目标 `.md` 文件并回编辑态，不做目标文件内标题滚动。
    - 本地链接带 `?query`（如 `b.md?x=1#h`）：先剥离 `#` fragment、再剥离 `?` query（避免把 `%23` 文件名中的 `#` 误当 fragment，剥离后才做 `Uri.UnescapeDataString` 一次解码），按路径定位本地 `.md`。不支持将 query 作为文件名字符查找。
    - `//host/path` 协议相对网络路径、`mailto:`/`file:`/`javascript:`/`data:` 等其它协议：报「仅支持打开 http/https 外部链接」，不导航、不外开。非 `.md` 本地文件（如 `.txt`）、盘符路径、解码后含 `:` 或 NUL、越界或非存在文件：统一状态栏提示 `链接目标笔记不存在或不在笔记库内：{显示文本}`，不弹模态框、不自动建文件。
    - `http/https`（大小写不敏感）即使路径以 `.md` 结尾也交系统默认浏览器外开，预览页 URL 保持不变。
- 安全边界：`Path.GetFullPath` 解析后的目标路径必须满足：
  - 位于 `AppPaths.NotesDirectory` 目录内（通过统一相对路径工具/路径前缀校验，防止 `../..` 逃逸到 `trash/`、`config/` 或磁盘任意位置）；
  - 扩展名为 `.md`（大小写不敏感）；
  - 物理文件存在（`File.Exists`）。目录不存在、越界、非 `.md` 或文件不存在均走状态栏非模态提示（如 `链接目标笔记不存在或不在笔记库内：{显示文本}`），**不弹模态框、不自动创建空文件**。
- 打开规则（复用 `WorkspaceViewModel.OpenNoteAsync` 语义）：
  - **目标未在 `Tabs` 中打开**：新建编辑器 Tab，默认 **`IsPreviewMode = false`（编辑态）**。`OpenNoteAsync` 签名为 `OpenNoteAsync(string notePath, CancellationToken cancellationToken = default, bool ensureEditMode = true)`。
  - **目标已在 `Tabs` 中打开**：选中该已有 Tab，**强制 `IsPreviewMode = false`（切回编辑态）** 并聚焦编辑器，不新建重复 Tab。
  - 首版链接中的 `#标题锚点` 只用于定位到目标文件，**不做文件内标题滚动定位**（剥掉 fragment 即可）。

**外部入口打开已存在的预览态 Tab 统一回编辑态**：
- 用户**直接点击 Tab 标签**切换：保持目标 Tab 原有模式（预览态仍是预览态，触发快照检查）。
- 以下来源的「打开/定位笔记」动作，若目标 Tab 已存在且 `IsPreviewMode == true`，**一律先切回编辑态再执行原有逻辑**：
  1. 左侧笔记列表点击打开（`OpenNoteAsync` 调用点）。
  2. 关键词/语义搜索结果点击定位（定位到原生 Selection：偏移→行号→原文回退定位逻辑不变，持续保留选中供 `Ctrl+C`）。
  3. 预览区 `.md` 互链跳转。
  4. 其他外部显式打开笔记的入口（如启动恢复后首次打开等，按 `ensureEditMode` 语义梳理全部 `OpenNoteAsync` 调用点）。
- 实现与全调用点核对结果：`OpenNoteAsync` 已实现可选参数 `bool ensureEditMode = true`，`OpenNoteAndSelectAsync` 同步增加 `bool ensureEditMode = true` 透传：
  - 使用 `ensureEditMode: true`：左侧 `NotesListViewModel.OpenItemAsync`（及新建笔记后打开）、`SearchViewModel` 关键词内容命中（`OpenNoteAndSelectAsync`）与纯文件名命中分支（显式传 `ensureEditMode: true`）、语义结果 `OpenSemanticResultAsync`（走 `OpenNoteAndSelectAsync`）、`ChatPanelViewModelBase.OpenReferenceAsync`（参考来源定位，显式传 `ensureEditMode: true`）、预览 `.md` 互链（显式传 `ensureEditMode: true`）。目标 Tab 若已在预览态，先切回编辑态再执行选中/定位/聚焦；已有 Selection 偏移→行号→原文回退逻辑不变。
  - 使用 `ensureEditMode: false`（纯后台语义）：`ExpansionEditService` 源 Tab 未打开但 `.md` 还在时自动重开（`OpenNoteAsync(fullPath, cancellationToken, ensureEditMode: false)`）——保持后台重开语义，不强改既有 Tab 的预览模式。
  - 用户直接点击 Tab 标签调用 `SelectTab(tab)`：保留目标 Tab 原有模式，若切回的是预览态 Tab 则触发快照/图片检查。工作区启动恢复 `InitializeWorkspaceAsync` 创建的所有 Tab 一律 `IsPreviewMode == false`。
  - 脏 Tab 关闭三按钮、重命名（带 `*` 拦截）、删除移入 `trash/` 并同步关 Tab 丢弃草稿的规则完全不变。

### 3.8 本地图片支持细则

- 支持相对路径图片：`![](img.png)`、`![](images/pic.jpg)`、`![](../assets/a.png)`，相对于当前预览源 `.md` 所在目录解析；同时支持正斜杠/反斜杠规范化与 URL 解码。
- 允许目录范围：解析后的完整路径必须位于 **`AppPaths.NotesDirectory`（即 exe 下 `notes/`）之内**（若未来允许 `assets/` 全局图库需用户另行拍板，首版严格限 `notes/`）。
- 允许扩展名白名单（大小写不敏感）：`.png`、`.jpg`、`.jpeg`、`.gif`、`.webp`、`.bmp`。**不含 `.svg`**，不含 `.ico` 等其他格式。
- 禁止项：绝对盘符路径、**以 `/` 开头的根路径图片**（追加决策 2 的 `/` notes 根形式仅对 `.md` 互链开放；图片仍要求相对源笔记目录的相对路径，`/` 或 `\` 开头按不支持处理并测试）、`file:///` 任意本地路径、路径越界（`..` 解析后逃逸 `notes/`）、非白名单扩展（含 `.svg`）一律不输出本地图片地址，渲染为加载失败占位（`[图片无法加载或格式不支持]` 加转义后的 alt）。图片 URL 的 `#fragment` 与 `?query` 同样剥离后再做文件解析。
- 显示与失败占位：正常 `<img src="本机回环地址" alt="..." loading="lazy">`；图片 404、文件读取失败或解码失败时由 `error` 事件替换为占位元素（保留 alt 文本），不中断页面其余内容渲染。

---

## 4. 技术架构设计

### 4.1 依赖与包选型

在 `src/MyNote/MyNote.csproj` 新增两个 MIT 开源 NuGet 引用（固定版本）：

| 包 | 版本 | 用途与说明 |
|---|---|---|
| `Markdig` | `1.3.2`（NuGet 实测最新稳定版；初稿 1.8.0 不存在） | MIT 纯 C# Markdown → HTML 解析器；支持 CommonMark + 显式 GFM 扩展、自定义块/行内渲染器、`.DisableHtml()` |
| `Avalonia.Controls.WebView` | `12.1.2`（NuGet 实测最新稳定版） | 官方开源 MIT `NativeWebView` 跨平台控件；依赖 Avalonia `>=12.0.0`，实测 `deps.json` 解析 `Avalonia/12.2.2`；Windows 底层 WebView2，macOS 底层 `WKWebView` |

核对事项：
- 不引入 `AvaloniaUI.Licensing`（`Avalonia.Controls.WebView` 12.1.2 nuspec 仅依赖 `Avalonia`，无授权包依赖；**严禁误装官方付费的 `Avalonia.Controls.Markdown`**，后者属于 Avalonia Pro 需 License Key）。
- 项目已启用 `<BuiltInComInteropSupport>true</BuiltInComInteropSupport>` 且非 NativeAOT 发布，Windows WebView2 COM 互操作可用。
- `Avalonia.Controls.WebView` 包内含 `staticwebassets/av-webview.mjs` 与对应 MSBuild props（仅浏览器 `ShouldIncludeAvaloniaStaticAssets=True` 时复制）：实测 `dotnet publish -c Release -r win-x64 --self-contained true` 后 `Avalonia.Controls.WebView.dll`、`Markdig.dll` 正确进入发布根目录，`deps.json` 为 `Avalonia.Controls.WebView/12.1.2`、`Markdig/1.3.2`、`Avalonia/12.2.2`，无 `Licensing` 包；干净 zip 根目录直接 `MyNote.exe` 可运行，不套外层目录，未产生 `av-webview.mjs` 松散中间文件或 `.py`。
- 预览静态资源（`shell.html`、`style.css`、`preview.js`、`highlight.min.js`）以 **`<EmbeddedResource>` 固定 `LogicalName`** 内嵌在 `MyNote.dll`（`MyNote.MarkdownPreview.*`），回环服务用硬编码字典映射 `Assembly.GetManifestResourceStream` 读取，**不映射调用方传入的任意资源路径**。调整原因：实测 Avalonia `AssetLoader` 依赖 `IAssetLoader` 定位器，在非 UI 线程/纯 HTTP 后台处理线程调用会抛 `InvalidOperationException: Unable to locate 'Avalonia.Platform.IAssetLoader'`；改用标准 .NET `EmbeddedResource` 后纯 C# Services 层在后台线程安全读取且可用普通 `[Fact]` 完整做真实 HTTP 测试。

### 4.2 分层与可测试解耦

为避免 VM 直接依赖 WebView 控件导致现有 Avalonia Headless 测试无法覆盖，按四层拆分：

1. **`MarkdownPreviewHtmlRenderer`**（纯 C#，Services 层）
   - 持有静态 `MarkdownPipeline`；方法 `string RenderBodyHtml(string markdownText, string sourceNoteDirectory)`。
   - 自定义代码块渲染器与图片链接渲染（本地白名单图改写为回环 URL、外链图改占位 span）。
   - 完全同步或纯内存计算，不碰 WebView、不写文件、不访问外网；接口 `IMarkdownPreviewHtmlRenderer.RenderBodyHtml(markdownText, sourceNoteDirectory, loopbackBaseUrl = null)`；单测直接断言 HTML 字符串（`ReplaceOrAdd<CodeBlockRenderer>` 与 `ReplaceOrAdd<LinkInlineRenderer>` 注册自定义渲染器，`ObjectWriteBefore/After` 包 `.table-scroll`，语言 class 仅允许 `[A-Za-z0-9_+#.-]`）。Markdig 解析由调用方放在 `Task.Run` 后台线程执行（测试断言渲染器执行时 `Dispatcher.UIThread.CheckAccess() == false`）。
2. **`MarkdownPreviewLoopbackServer`**（纯 C# `HttpListener`，Services 层，DI 单例 + `IDisposable`）
   - 懒启动：首次有 Tab 进入预览时才启动；进程内全局仅 1 个实例。
   - 暴露当前基址 `http://127.0.0.1:<port>/<token>/`（供渲染器拼接图片 URL 与 Presenter 加载骨架页）。
   - 负责静态 CSS / JS / 骨架页与本地白名单图片的字节流输出；App 退出时释放停止。
3. **`IMarkdownPreviewPresenter`**（View 层实现 `MarkdownPreviewPresenter` / 用户控件，管理**全局唯一共享**的 WebView 实例）
   - 职责：持有并懒初始化唯一的 `NativeWebView`（或原型选定的宿主控件）；骨架页加载一次；调 JS `renderBody(html)` 更新正文片段；订阅并转发 `NavigationStarted`、`NewWindowRequested`、`WebMessageReceived`；接收并分发快捷键、互链点击、复制代码、滚动位置变更事件。
   - 维护「当前预览内容归属的 Tab 标识 + 当前已上屏的 HTML 引用」，供上层判断能否零操作直接显示。
   - 单测用**记录型 Fake Presenter**（记录 `UpdateBody` 调用次数、参数和触发的回调事件）替换，测试快照去重与联动规则时完全不需要真实 WebView。
4. **`EditorTabViewModel` / `WorkspaceViewModel`**（ViewModel 层，状态与规则源）
   - 持有 `IsPreviewMode`、`LastRenderedSourceText`、`CachedBodyHtml`、`PreviewScrollTop`（全部仅内存，不参与会话快照序列化）。
   - `WorkspaceViewModel` 提供 `SetPreviewModeAsync(EditorTabViewModel tab, bool preview)` 等幂等方法，协调快照比对、调用 HTML Renderer 与 Presenter；订阅激活 Tab 变化与预览态 Tab 的 `Document.TextChanged`（非预览态立即返回）。

**单 WebView 共享视图在不同 Tab 间切换的行为矩阵**（兼顾内存与免重绘）：

同一时刻编辑器区最多只显示一个 Tab 的内容，因此全应用只创建 1 个共享预览 WebView 控件（覆盖在编辑器内容区 `Grid.Row=3` 的合适层级，`IsVisible` 控制显示）：

| 场景 | 行为 |
|---|---|
| 切到某预览 Tab，且共享视图当前显示的就是该 Tab、快照未变 | **完全不碰 WebView / DOM**（不解析、不灌 HTML），原滚动与选区原样保留 |
| 切到某预览 Tab，共享视图之前被别的预览 Tab 占用，但本 Tab 快照未变 | **不重跑 Markdig**，直接把本 Tab 缓存的 `CachedBodyHtml` 传给 JS 更新正文片段，并恢复本 Tab 记录的 `PreviewScrollTop` |
| 目标 Tab 缓冲区快照已变化（或首次预览） | 重新跑一次 Markdig 生成 HTML → 更新缓存与快照 → 推送视图并恢复滚动位置 |

为减少后台隐藏 WebView 内存与避免多实例管理复杂度，不为每个 Tab 各建一个常驻 WebView；打开 Tab 再多，预览 WebView 实例数恒为 1。

### 4.3 本机回环资源服务安全设计（关键底线）

设计原因：官方跨平台统一的「自定义 scheme 注册 + 拦截请求回传文件流」API 在 `Avalonia.Controls.WebView` `12.1.2` 中**尚未合并**（对应上游 PR #99 仍为 open），`file://` 加载在 WebView2 与 WKWebView 下存在不同的本地跨域限制。本机回环 HTTP 是标准 Web origin，CSS/字体/JS/图片加载行为两端一致，实现简单且不访问外网（符合离线优先）。

`MarkdownPreviewLoopbackServer` 强制遵守以下安全规则：

1. **绑定地址**：仅监听 `127.0.0.1`（`IPAddress.Loopback`），**禁止绑定 `0.0.0.0`、`+` 或局域网网卡地址**。**非管理员原型实测结论**：普通 `asInvoker` 非管理员进程下 `HttpListener` 前缀写 `http://127.0.0.1:0/` 启动会报 `HttpListenerException (87) 参数错误`，无需 URL ACL 或管理员权限的正确做法是先用 `TcpListener(IPAddress.Loopback, 0)` 向系统申请临时空闲端口并立即释放，再用显式端口 `http://127.0.0.1:<port>/` 启动 `HttpListener`，冲突时最多重试 15 个候选端口。实现与测试均在本机非管理员会话实测通过。
2. **随机 token 前缀**：每次启动生成不可猜测的随机 token（如 128 位随机数十六进制字符串），所有合法路由必须位于 `/<token>/` 路径下；请求 URL 解码后首段不等于 token 一律返回 `404`（不泄露存在性）。
3. **方法限制**：仅允许 `GET`，其余方法一律 `405 Method Not Allowed`。
4. **防路径穿越**：所有路径段先 `Uri.UnescapeDataString`（必要时二次检查编码绕过），拒绝包含 `..`、盘符 `:`、反斜杠 `\`、空字节或规范化后越界的输入。**绝不把请求原始路径直接拼接成任意磁盘文件路径读取**。
5. **固定路由白名单**（静态资源只允许白名单键映射到嵌入资源流，不映射任意文件）：
   - `GET /<token>/page` → 骨架 HTML（也可返回无正文骨架，正文由 JS 注入）。
   - `GET /<token>/assets/style.css` → 暖纸 Markdown CSS（嵌入资源）。
   - `GET /<token>/assets/highlight.min.js` → 本地 highlight.js（嵌入资源）。
   - `GET /<token>/assets/preview.js` → 页面交互、事件委托、键盘桥、DOM 更新逻辑（嵌入资源，**外置 JS 使 CSP 无需放开内联脚本**）。
   - `GET /<token>/image?src=<notes相对图片路径>`（实现采用单一 `src` notes 相对路径参数，URL 编码一次；服务端只解码一次）→ 校验：
     a. 解析后的图片完整路径 `Path.GetFullPath` 必须位于 `AppPaths.NotesDirectory` 内（规范化后仍以笔记根目录加目录分隔符开头，防同前缀目录名欺骗）；
     b. 扩展名必须在 `.png/.jpg/.jpeg/.gif/.webp/.bmp` 白名单内；
     c. 文件存在且普通文件可读。
     满足才返回字节与对应只读 MIME（`image/png`、`image/jpeg`、`image/gif`、`image/webp`、`image/bmp`）；否则返回 `404`/`403`。**由此从服务端硬保证 `config/settings.json`（明文 API Key）、`data/*.db`、`trash/` 和磁盘其他任意文件绝不可能被该服务读出**。
6. **HTTP 缓存策略**：HTML 与图片可返回 `Cache-Control: no-cache`（本地读取开销极小，避免脏读旧图；同名图片内容更新后切回预览能反映新图，快照变化时强制刷新 `<img>` 加版本查询参数或 no-cache 均可，实现时保证改图后能看到新图即可）。
7. **日志脱敏**：日志仅记录服务启动/停止、端口与异常类型/状态码；**不记录请求完整路径中的笔记内容、不记录返回正文或图片字节、不记录任何 Key**。
8. **CSP 纵深防御**：骨架 HTML 响应头或 `<meta>` 配置严格 Content-Security-Policy（骨架只含外置本地脚本，无需 `'unsafe-inline'` script）：
   - `default-src 'none'`
   - `script-src 'self'`
   - `style-src 'self' 'unsafe-inline'`（代码高亮内联样式若需要则允许 `'unsafe-inline'` 样式，高亮库运行本身不需要 `'unsafe-eval'`）
   - `img-src 'self' data:`（外网图片即使漏改写也加载不出来，离线硬保证）
   - `connect-src 'none'`（页面内 JS 不发任何 HTTP/fetch 外连；与 C# 通信走 WebView 原生消息桥而非 fetch）
   - `object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'`
   注意：骨架页自身必须从内网回环 origin 加载（`http://127.0.0.1:...`），若 CSP 用响应头下发需确保 `style-src` 等来源匹配 `'self'`；实施时在原型阶段用 WebView2 DevTools 控制台确认 CSP 无违规阻断后再锁定（`EnableDevTools` 在开发原型期开启，正式默认关闭）。
9. **端口参数与外部访问隔离**：由于只监听 `127.0.0.1` 且有随机 token 路径，外部网页无法跨域读取带 token 的本地路径内容（CORS 默认同源策略阻止跨源读取；服务端不输出 `Access-Control-Allow-Origin: *`）。
10. **生命周期**：随 DI 单例在 App 正常退出流程中释放（`Stop()`/`Close()` + `Dispose()`），退出后不残留本应用拉起的后台监听端口。

### 4.4 页面骨架、增量 DOM 更新与滚动恢复

- 骨架页通过 `Navigate` 加载一次 `http://127.0.0.1:<port>/<token>/page`（首次使用或内部异常恢复时重新加载），**正文内容不在每次按键时走 `NavigateToString` 整页重载**。
- 页面 `<body>` 结构固定为 `<main id="content" class="markdown-body"></main>`。
- 外置 `preview.js` 暴露全局方法（示意）：
  - `window.mynotePreview.updateBody(htmlString, scrollTopNumber?)`：
    1. 若未显式传 `scrollTopNumber`，调用前记录当前 `window.scrollY`（用于文本变化后尽量保留原位置）；
    2. 将 `#content.innerHTML = htmlString`（HTML 字符串由 Markdig 生成且已 `.DisableHtml()`、代码块与图片 src 已安全转义/改写）；
    3. 对新增的 `pre code` 节点逐个调用 `hljs.highlightElement(el)`（跳过已带 `data-highlighted` 的节点或仅处理新节点）；
    4. `requestAnimationFrame` 中恢复滚动位置并钳制到 `[0, document.documentElement.scrollHeight - innerHeight]`。
  - 图片失败兜底：事件委托或 `error` 捕获（`addEventListener('error', handler, true)`）把失败的 `<img>` 替换为占位文本节点，防止重复触发。
- 滚动位置记录：
  - 页面 `scroll` 事件节流（约 150～200ms）通过消息桥上报当前 `scrollTop` 给 C#，写入对应预览 Tab 的 `PreviewScrollTop`（纯内存）；或 Presenter 在切走前读取当前值并缓存。采用节流上报可覆盖用户用鼠标滚轮浏览后再切 Tab 的场景，恢复时不丢位置。

### 4.5 JS ↔ C# 消息桥与链接/键盘转发

- **桥函数名核实结果（已读 12.1.2 包源码并在 Win11 实测）**：包内 `av-webview.mjs` 只用于浏览器 iframe 适配器，桌面端不看它。桌面 `WebViewHelper.BuildInvokeCSharpActionScript` 在文档创建时注入全局 **`function invokeCSharpAction(data)`**：
  - Windows WebView2 调用 `window.chrome.webview.postMessage`（`stringify: false`），`WebMessageReceived.Body` 直接是原始 JSON 字符串（实测 `e.Body` 为 `{"type":...}` 文本本身）。
  - macOS WKWebView 注入 `window.webkit.messageHandlers.postAvWebViewMessage`；`HeadlessWebViewAdapter` 才用 `window.external.invokeCSharpAction`。
  - 实现统一在 `preview.js` 的唯一 `sendToHost(obj)` 中优先调全局 `invokeCSharpAction(JSON.stringify(obj))`（另保留 `chrome.webview.postMessage` 与 `webkit.messageHandlers.postAvWebViewMessage` 兜底），其余业务代码不直接碰桥函数。
- 消息信封统一 JSON，限定类型白名单与长度上限（单条消息超过如 `1 MB` 直接忽略并记一条脱敏警告日志）：
  - `{"type":"openLink","href":"...","label":"..."}`：链接点击，`href` 来自 `getAttribute("href")`（实测返回原始 `../b.md` 而不是回环 origin 绝对 URL）。长度上限 8,192 字符。
  - `{"type":"copyCode","code":"..."}`：复制代码块纯文本（上限 200,000 字符，JS 与 C# 双重防御；由 C# `IClipboardService.SetTextAsync` 写剪贴板，成功给状态栏反馈，异常时状态栏非模态提示且日志只记异常类型不记代码正文）。
  - `{"type":"shortcut","action":"togglePreview"}` / `"save"` / `"toggleLeftPanel"`：页面内快捷键（白名单外 action 直接丢弃，再经 200ms 同动作过滤）。
  - `{"type":"scroll","scrollTop":123.4,"tabId":"..."}`：节流（180ms）滚动位置上报（C# 与 Presenter 均忽略非当前 `CurrentTabId` 或非当前激活预览 Tab 的迟到滚动更新）。所有消息经过 `MarkdownPreviewBridgeMessageParser.TryParse` 校验（单条信封 >1 MB 或非法 JSON/未知 type 忽略；超信封上限仅记脱敏 Warn 日志）。
- C# 处理全部回到 Avalonia UI 线程（`Dispatcher.UIThread.InvokeAsync`）后分发到 `WorkspaceViewModel` / 当前预览 Tab 方法；异步打开笔记互链时做好并发防重入与目标状态校验（例如打开期间 Tab 已关闭则放弃后续定位）。
- `EnvironmentRequested` 配置（事件参数类型 `WebViewEnvironmentRequestedEventArgs`，Windows）：
  - `e is WindowsWebView2EnvironmentRequestedEventArgs wv2`（命名空间 `Avalonia.Platform`，已从 `12.1.2` 源码核实属性）：
    - `wv2.UserDataFolder = Path.Combine(appPaths.DataDirectory, "webview2");`（对应 `<exe>/data/webview2/`）。
    - `wv2.Language = "zh-CN";`（让浏览器原生右键菜单/对话框语言尽量为简体中文）。
    - `e.EnableDevTools = false;`（发布默认关闭 DevTools 入口；开发调试期可临时打开）。
  - 非 Windows 平台不做 `wv2` 强制转换，未来 macOS 自然走 `AppleWKWebViewEnvironmentRequestedEventArgs` 默认分支。
  - `MarkdownPreviewPresenter` 在 Windows 额外设置 `AdapterPreference = [WebViewAdapterType.WebView2]`（`WebViewAdapter.WindowsDefaultOrder` 默认是 `[WebView2, WebView1]`，不设此属性会在 WebView2 不可用时悄悄回退到旧 WebView1，绕过 UserDataFolder 与兜底契约）。
  - 目录清理与打包：`tools/package_m6_release.py` 默认会清理 `publish/MyNote` 下的 `data/` 等运行时子目录；本次已给脚本新增断言：zip 不含 `data/webview2`、根目录必含 `Markdig.dll` 与 `Avalonia.Controls.WebView.dll`，`便携说明.txt` 补充说明 WebView2 Runtime 依赖与 `data\webview2\` 目录。**安全保护**：因实测仓库 `publish/MyNote` 中存在 2026-12-24 遗留的 `data/*.db`、`draft-cache.json`、`logs/` 与模型目录联接，本次打包未对默认目录执行清理，而是给脚本新增可选 `--publish-dir` 与 `--zip-path` 参数，在全新临时隔离目录发布与打包（默认参数行为保持兼容）。

### 4.6 宿主控件选型与缺运行时兜底（原型阶段拍板项）

`Avalonia.Controls.WebView` 12.1.2 提供两类嵌入宿主及平台开关，原型阶段（约 0.5 天）在真实 Win11 窗口下对比后选定并回写 `docs/ENGINEERING.md`：

1. `NativeWebView`（原生句柄嵌入）与 `NativeWebViewCompositorHost`（离屏合成宿主）。**源码核实结论**：`NativeWebViewCompositorHost` 是 `internal` 类，不能直接从 XAML/代码实例化；公开入口只有 `NativeWebView`，设置 `wv2.ExperimentalOffscreen = true` 时内部自动改用 `NativeWebViewCompositorHost`（走离屏适配器工厂）。
2. Windows 环境参数 `wv2.ExperimentalOffscreen`（源码注释说明基于 `ICoreWebView2CompositionController`，用于规避 airspace 遮挡问题，属性名带 Experimental，稳定性需原型实测）。

原型必须实测的场景：
- 预览态下切换不同 Tab（编辑 Tab ↔ 预览 Tab ↔ 另一个预览 Tab）连续 50 次无异常、无明显黑屏/白屏/残影，预览内容和滚动位置恢复正确。
- `Ctrl+B` 收起/展开左侧栏、拖动分隔条改宽、窗口缩放时预览尺寸跟随且不被裁剪。
- 在预览上方打开弹窗/Flyout/下拉菜单（如右上角激活档案切换、笔记条目 `…` 菜单）时不被 WebView 遮挡穿透；若原生嵌入遮挡严重则切换宿主或开关解决。
- JS ↔ C# 双向消息在首次加载完成前后到达时序可靠（页面脚本未就绪前 C# 推 HTML 需缓存待发队列，在 `NavigationCompleted` 后再推送）。
- 本地图片经回环服务正常显示；`.md` 互链点击后 C# 打开新 Tab/切已有 Tab，WebView 页面不跳转；外链点击由系统浏览器打开。
- 关闭主窗口退出后，`MyNote.exe` 退出，本应用 UserDataFolder 拉起的 WebView2 子进程不残留为孤儿进程。

**原型实测结果与最终选型（已在真实 Win11 非管理员窗口下完成）**：

- **最终选定：公开 `NativeWebView` 默认原生 HWND 宿主（`ExperimentalOffscreen = false`）+ `AdapterPreference = [WebView2]`**。
  - 原生模式依赖 `app.manifest` 声明 `compatibility/supportedOS`：MyNote 原 manifest 只有 PerMonitorV2 与 `asInvoker`，原型实测未加 `supportedOS` 时原生 `NativeControlHost` 直接抛 `InvalidOperationException: Unable to create child window for native control host. Application manifest with supported OS list might be required.`。已在 `src/MyNote/app.manifest` 补上 Win10/11 GUID `{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}`（保留原有 DPI 与权限声明）。
  - 不选离屏 `ExperimentalOffscreen` 的理由：离屏实现源码内部使用未文档化的 `CompositionCapture` 测试接口 + CPU 位图拷贝（源码注释自带 resize/重建队列风险 TODO），且 `WebView2CompAdapter.KeyInput` 直接 `return true` 桩实现，标记为 Experimental；原生 HWND 模式在本次 Win11 实测中键盘、剪贴板、`IsVisible=false` 隐藏、弹层遮挡与 50 次显隐切换全部通过且硬件加速。
- **原型与最终代码实测清单**：
  - 严格 CSP（`script-src 'self'`、无内联脚本、`connect-src 'none'`）下，外置 `highlight.min.js` 与 `preview.js`、CSS 与回环本地 PNG 全部正常加载（`naturalWidth` 正确，csharp 代码生成 `.hljs-keyword` 高亮 span）。
  - `Ctrl+E`、`Ctrl+S`、`Ctrl+B` 在预览 WebView 内由页面 JS 桥可靠送达 C#；真实物理键事件（`keybd_event`）实测 `Ctrl+E` WebView→编辑、编辑（编辑器焦点/窗口隧道）→预览双向切换、`Ctrl+S` 保存且不重跑 Markdig、`Ctrl+B` 折叠侧栏并保持预览（修复 `WithInputOnInput` 双通道后单次生效）。预览内 `Ctrl+C` 物理键事件成功将跨段落/行内选区文本写入剪贴板（`TryGetCommandManager().Copy()` 在 12.1.2 对 WebView2 走内部 `GenericCommands` 回退即 `document.execCommand('copy')`，仅作辅助，主路径靠原生复制）。
  - `IsVisible=false` 完全隐藏预览内容，不会遮挡编辑器；Avalonia Flyout/弹层在截图中显示于预览上方不被遮挡。
  - 连续 50 次 Tab 显隐切换后预览仍正常；切回同一预览 Tab 零 DOM 变化（DOM 节点引用 `===` 保持）；被其他预览 Tab 占用后切回仅重灌缓存 HTML。
  - 退出与端口/子进程清理：正常关闭窗口与退出生命周期后，回环 `HttpListener` 停止（端口立即连接失败），`Program.Main` 的 `using ServiceProvider` 释放 DI 单例 `MarkdownPreviewLoopbackServer`；原型进程退出后按命令行 `UserDataFolder` 过滤的 `msedgewebview2.exe` 子进程残留数为 **0**。
  - 另注：`NativeWebView` 的原生 HWND 在从视觉树移除时会销毁底层适配器（除非 `BeginReparenting`），因此本实现将全局唯一的 `MarkdownPreviewPresenter` 常驻在编辑区 `Grid` 中仅用 `IsVisible` 控制显隐，不随 Tab 切换重建。

**缺 WebView2 Runtime 或非预期初始化失败兜底（已实现）**：
- 使用包内 `WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebView2)` 能力检测（`DetailedWebViewAdapterInfo.IsInstalled/IsSupported`）+ `AdapterCreated`/`AdapterDestroyed`/`NavigationCompleted(IsSuccess)`/`ProcessTerminated` 与 15 秒一次性初始化看门狗超时（该超时仅用于首次环境初始化失败兜底，不是正文预览防抖）。
- 失败时在预览区显示中文非模态占位说明（「Markdown 预览不可用：未检测到可用的 WebView2 运行时或初始化失败，可继续使用纯文本编辑与 Ctrl+S 保存。」）并隐藏 WebView 宿主，附「返回编辑」按钮；工具栏切换按钮与 `Ctrl+E` 同样可返回编辑态。绝不导致 App 崩溃、不阻塞 `StartupInitializer` 主窗口启动。已通过注入返回 false 的运行时探针在 Headless 测试验证兜底面板显示与「返回编辑」按钮事件；真实无 WebView2 的物理机/虚拟机未执行（见 6.3）。

---

## 5. 代码改动范围预估（实施时对照，不绑定死行号）

以下为实际落地清单（均已完成）：

- `src/MyNote/MyNote.csproj`：新增 `Markdig 1.3.2`、`Avalonia.Controls.WebView 12.1.2`；4 个静态资源以 `EmbeddedResource` 固定 `LogicalName` 内嵌；`highlight.min.js` 与 `highlightjs.LICENSE.txt` 已随源码入库且未被 `.gitignore` 忽略。
- `src/MyNote/app.manifest`：新增 Win10/11 `supportedOS` GUID（原生句柄宿主必需）。
- `src/MyNote/Assets/MarkdownPreview/`：`shell.html`、`style.css`、`preview.js`、`highlight.min.js`、`highlightjs.LICENSE.txt`。
- `src/MyNote/Services/`（接口与实现同目录或同文件）：
  - `MarkdownPreviewHtmlRenderer.cs`（`IMarkdownPreviewHtmlRenderer` + 实现 + 图片指纹 `ComputeImageFingerprint`）。
  - `MarkdownPreviewLinkResolver.cs`（互链与边界解析，含 `/` notes 根、query/fragment 规则、`#` 当前锚点分类）。
  - `MarkdownPreviewLoopbackServer.cs`（`IMarkdownPreviewLoopbackServer` + 回环 HTTP 服务，`IDisposable`）。
  - `IMarkdownPreviewPresenter.cs`（Presenter 接口、桥事件参数、`MarkdownPreviewBridgeMessageParser`、`MarkdownPreviewShortcutFilter`）。
  - `ExternalLinkOpener.cs`（`IExternalLinkOpener` + `SystemExternalLinkOpener`）。
- `src/MyNote/ViewModels/`：
  - `EditorTabViewModel.cs`：`IsPreviewMode`、`IsEditorContentVisible`、`IsPreviewContentVisible` 及纯内存缓存/版本字段；原有脏标记回调未变。
  - `WorkspaceViewModel.cs`：构造函数可选注入预览依赖、UI 计算属性、`SelectTab`/`OpenNoteAsync`/`OpenNoteAndSelectAsync`（`ensureEditMode`）、独立预览 `TextChanged` 订阅（与原有草稿/脏回调并存）与释放清理。
  - `WorkspaceViewModel.Preview.cs`（新增分部文件）：`SetPreviewModeAsync`、幂等切换、快照与版本状态机、`RefreshPreviewCoreAsync`、`BeginPreviewUpdateBatch`、桥接链接/快捷键/复制代码/滚动处理。
  - `ExpansionEditService.cs`：`apply_edit` 重开传 `ensureEditMode: false`，写入与回执撤销包 `BeginPreviewUpdateBatch()`。
  - `NotesListViewModel.cs`、`SearchViewModel.cs`、`ChatPanelViewModelBase.cs`：显式 `ensureEditMode: true`。
- `src/MyNote/Views/`：
  - `MarkdownPreviewPresenter.axaml` + `.cs`：封装共享单 `NativeWebView` 与中文非模态兜底面板。
  - `MainWindow.axaml`：固定高度三列 `FormattingToolbar` `Grid`、`PreviewModeToggleButton`、编辑 `TextEditor` 绑定 `IsEditorContentVisible`、叠放共享 `MarkdownPreviewPresenter`。
  - `MainWindow.axaml.cs`：窗口隧道 `Ctrl+E`（严格仅 Ctrl）及 `IsPreviewWebViewKeySource` 单通道分流、`Ctrl+Shift+V` 显式纯文本粘贴命令、Presenter 事件转发与关闭释放。
- `src/MyNote/Program.cs`：DI 注册 `IMarkdownPreviewHtmlRenderer` 单例、`IMarkdownPreviewLoopbackServer` 单例、`IExternalLinkOpener` 单例并注入 `WorkspaceViewModel`；模型缺失时不触发 ONNX 加载或 WebView 初始化。
- 测试：`MarkdownPreviewLogicTests.cs`、`MarkdownPreviewLoopbackServerTests.cs`、`MarkdownPreviewWorkspaceTests.cs`、`MarkdownPreviewUiTests.cs`（共 31 个新增预览测试用例）；`M2TestHelpers.cs` 增加可选注入参数；`M2WorkspaceUiTests.cs` 与 `MainWindowShellTests.cs` 对 `FormattingToolbar` 的容器类型引用由 `WrapPanel` 同步为 `Panel`（保留全部按钮归属与布局语义断言）。
- 文档与打包：`docs/MARKDOWN_PREVIEW_SPEC.md`（本文件）、`docs/ENGINEERING.md`、`docs/REQUIREMENTS.md`、`AGENTS.md`、`README.md` 与 `tools/package_m6_release.py`（便携说明 WebView2 依赖、`data/webview2`、zip 必需 DLL 断言、`--publish-dir`/`--zip-path` 隔离打包参数）。

---

## 6. 测试与验收方案（严格区分三层）

### 6.1 第①层：自动化单元 / Headless 测试（xUnit v3 + Avalonia.Headless.XUnit）

沿用现有规范：涉及 Avalonia UI 的测试类加入 `[Collection("AvaloniaUi")]`，网络测试用本机回环服务，**绝不调用 Python**。

1. **HTML 渲染纯单测（`MarkdownPreviewHtmlRenderer`）**：
   - GFM 表格、任务列表（`disabled` 复选框）、删除线、代码围栏正常输出。
   - `<script>alert(1)</script>`、`<img src=x onerror=alert(1)>`、`<style>` 均被转义为纯文本，不出现在可执行标签中。
   - `$E=mc^2$` 与 `$$...$$` **不被转成数学公式 HTML 标签**，原样保留文本。
   - 代码块语言 class 白名单过滤（恶意 info string 不注入属性）、代码内 `<>&"` 正确转义、带复制按钮 DOM 结构。
   - `http/https` 图片输出占位 `<span class="image-placeholder">`，HTML 中**不含指向外网的 `<img src="http`**；本地相对图片输出回环地址；越界路径与非白名单扩展（`.svg`、`.json`）输出失败占位。
2. **路径解析与互链规则单测**：
   - 同月相对、跨月 `../2026-11/x.md`、中文与 `%20` 空格解码、`#fragment` 剥离、反斜杠规范化。
   - 拒绝越界 `../../config/settings.json`、越界进 `trash/`、绝对盘符路径、非 `.md` 扩展、不存在文件；失败只发状态栏提示且不创建文件、不弹模态框。
   - 目标未打开 → 新建 Tab 且 `IsPreviewMode == false`；目标已打开且在预览态 → 复用原 Tab、强制 `IsPreviewMode == false`、不重复入 `Tabs`。
3. **VM 预览状态机与快照去重测试（用 Fake `IMarkdownPreviewPresenter`）**：
   - 首次进入预览：渲染 1 次，`UpdateBody` 调用 1 次。
   - 切到别的 Tab 再切回（文本未改）：Markdig 调用次数与 `UpdateBody` 调用次数均**不增加**；如共享视图被别的预览占用，只重灌缓存 HTML 而 Markdig 调用次数不增加。
   - 修改缓冲区（模拟 `*` 未保存改动）后切回：文本变化被检出并只重渲染 1 次。
   - 编辑态连续打字 100 次：`TextChanged` 不触发任何 Markdig / `UpdateBody` 调用（验证无防抖后台任务与零开销早退）。
   - 预览态下模拟 `apply_edit` 改缓冲区：触发 1 次自动重渲染；文本内容仍与快照一致时不重复渲染。
   - `Ctrl+S` 在预览态保存：文件 UTF-8 落盘、`*` 清除、草稿按既有规则清除，预览不重新生成 HTML。
   - 重启快照持久化/恢复模型中不含 `IsPreviewMode`，恢复出的 Tab 全部为编辑态。
4. **打开入口回归测试**：
   - 左侧列表、搜索结果、互链打开已存在的预览态 Tab → 切回编辑态；搜索结果仍正确执行 Selection 选中定位且可 `Ctrl+C`。
   - 用户手动切换 Tab 标签 → 保留预览态。
   - `Ctrl+Shift+V` 未被预览绑定占用；`Ctrl+E` 双向幂等切换（模拟连续收到两次同方向请求不会翻错状态）。
5. **UI 布局 Headless 测试（1280×780 与 1024×640）**：
   - `PreviewModeToggleButton` 存在且位于工具栏最右侧；编辑态与预览态切换前后工具栏外框高度一致；预览态 `SaveActiveButton` 可见可用、格式化按钮隐藏；切换按钮窄宽度下不换行。
6. **回环服务真实本机 HTTP 安全测试**：
   - 不带 token 或错误 token 访问 → `404`；`POST` → `405`。
   - URL 编码路径穿越（`%2e%2e%2f` 等）→ 非 200；请求映射 `config/settings.json`、`.md`、`.db`、`.svg` → 非 200 且响应体绝不含文件内容。
   - 合法 `notes/.../test.png`（白名单扩展测试小图字节）→ `200`、正确 MIME、字节一致。
7. **模型缺失隔离测试**：无 `model.onnx` 时生产 DI 仍能构建 `MainWindow` 与编辑/预览 VM，首次切预览也不触发 ONNX 加载（延续懒加载门禁）。
8. **补充回归（针对审查结论）**：同一 Tab 零 DOM 与被他 Tab 占用重灌缓存 HTML 分别断言；`apply_edit` 多项批量与回执撤销各只渲染一次；图片文件更新但文本不变时仅刷新图片（真实 WebView E2E 还验证了同一个 `<img>` DOM 节点引用不变）；`OpenNoteAsync` 各真实调用点 `ensureEditMode`；WebView 重定向 KeyEvent 不重复触发窗口隧道；注入缺 WebView2 探针验证非模态兜底与「返回编辑」；慢渲染跨 Tab 乱序不覆盖共享 Presenter；Markdig 在后台线程执行；上屏失败重试复用缓存 HTML。

**第①层已执行结果（2026-12-27）**：
- 命令（Git Bash 先 `export PATH="/c/Program Files/dotnet:$PATH"`）：
  `dotnet restore MyNote.sln`（成功）→ `dotnet build MyNote.sln -c Release`（**0 警告 0 错误**）→ `dotnet test MyNote.sln -c Release`（全量未跳过 `OnlineModelDownload` 或 `RequiresModel`）。
- 最终结果：**总计 345，通过 345，失败 0，跳过 0**（耗时约 2 分 47 秒；其中新增 Markdown 预览相关测试 31 个全部通过；未出现 `readerChecks` 偶发断言失败）。测试绝不调用 Python，回环测试全部使用本机 `127.0.0.1`。
- 另跑过 Windows 非管理员进程 `HttpListener` 绑定显式回环端口原型验证（非 URL ACL 配置）以及真实 Win11 窗口下 `NativeWebView` 与 `ExperimentalOffscreen` 两种模式对比原型。

已知偶发纪律沿用：全量测试若仅 `SqliteIndexStoreTests.ParallelReaders_...` 的 `readerChecks > 0` 时序断言失败，按 `AGENTS.md` 规则单独重跑该用例；真实一致性断言失败必须排查。

### 6.2 第②层：Win11 发布 exe / 干净 zip 进程级冒烟

- 按标准命令发布自包含 `win-x64` 到干净目录并打包 zip；核对：
  - zip 根直接是 `MyNote.exe` 与运行时 DLL，`Avalonia.Controls.WebView` 及其依赖正确入包；
  - 不含 `model.onnx`、个人 `notes/`、`config/settings.json`、`data/`（含 `data/webview2/`）、`logs/`、Python 文件。
- 真实解压到全新深层路径启动（含模拟无 `DOTNET_ROOT`、剔除 `PATH` dotnet 环境），验证：
  - 无模型首启引导正常（预览初始化不导致提前崩溃）；放入/连接测试模型后打开带表格、代码块和本地图片的笔记，切预览渲染成功；
  - WebView2 `UserDataFolder` 落在当前 exe 目录下 `data/webview2/`，不写 exe 目录外；
  - 点击外链后预览页 URL 未改变（外部浏览器拉起可用桩或进程观测验证）；点击 `.md` 互链在应用内按规则开/切编辑 Tab；
  - 正常关闭后 `MyNote.exe` 与本实例专属 WebView2 子进程退出，监听端口关闭。

**第②层已执行结果（2026-12-27）**：
- **隔离发布与打包**：因仓库 `publish/MyNote` 存有 12-24 遗留运行时数据（`chat.db` 等）且根 `publish/MyNote-win-x64.zip` 是已有产物，本次全部使用隔离输出目录，未对默认 `publish` 目录执行清理或覆盖（事后核对 `publish/MyNote/data/chat.db` 与 `publish/MyNote-win-x64.zip` 时间戳仍为 12-24 原值）：
  - `dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o <临时隔离目录>/publish` 成功。
  - `py tools/package_m6_release.py --publish-dir <临时隔离目录>/publish --zip-path <临时隔离目录>/MyNote-win-x64.zip` 输出 `[PASS]` 与全部结构断言通过：zip 251 个文件、约 88.57 MB、SHA-256 `a9ec38396c7a625f79e9e1525e00bbcc075527c6428a9de95118dad88baa8f08`（隔离临时验收产物，非仓库提交基线）；根目录直接含 `MyNote.exe`、`Markdig.dll`、`Avalonia.Controls.WebView.dll`、`便携说明.txt` 与 6 个 VC++ CRT DLL；不含 `model.onnx`、`notes/`、`data/`（含 `data/webview2`）、`config/settings.json`、`logs/`、`.py` 或外层 `MyNote/` 目录。`deps.json` 确认无 `AvaloniaUI.Licensing` / 付费 `Avalonia.Controls.Markdown`。
- **zip 深路径无模型进程冒烟**：将 zip 解压到 `%TEMP%\...\a\b\c\d\app` 深层全新目录，剔除 `DOTNET_ROOT`、将 `PATH` 设为仅 `C:\Windows\System32;C:\Windows` 后启动 `MyNote.exe`：8 秒后进程存活、`MainWindowHandle` 有效且窗口标题为 `MyNote`（正常显示无模型下载引导）；`CloseMainWindow()` 后 12 秒内正常退出，无残留 `MyNote.exe` 进程；运行时在 exe 同级创建了 `notes/trash/models/data/config/logs`；日志确认**模型就绪前未启动预览回环服务**，且未进入预览前未创建 `data/webview2` 目录（懒初始化验证通过）。
- **zip 内真实 `MyNote.exe` 的 WebView2 预览进程级冒烟（UI Automation 实测）**：另解压全新 zip 到隔离深路径，在该解压目录内用 NTFS 目录联接（`mklink /J`，非复制权重、不改 zip）挂接仓库只读模型目录使其进入主界面，用 Windows UI Automation 点击笔记条目打开含表格的测试笔记并物理鼠标点击 `AutomationId=PreviewModeToggleButton` 按钮：
  - 预览成功在打包后的真实 exe 内渲染：UIA 能读取到 WebView 渲染出的标题文本（`uiaRenderedHeading=True`），切换按钮的 UIA Name 更新为 `返回编辑`（`uiaBackToEditBtn=True`）。
  - WebView2 `UserDataFolder` 创建在解压应用的 `data/webview2` 内；日志记录的 `127.0.0.1` 回环端口在运行期可连接（`loopbackPortOpen=True`）。
  - `CloseMainWindow()` 正常关闭退出后：回环端口立即不可连接（`LOOPBACK_PORT_STILL_OPEN_AFTER_EXIT=False`），残留 `MyNote.exe` 为 0，命令行带本实例路径的残留 `msedgewebview2.exe` 为 0。目录联接已用非递归 `Directory.Delete` 安全移除，仓库根模型原样完好。
- **Release 构建产品 `MainWindow` 真实 WebView2 端到端实测（非 Headless）**：在临时真实 Win11 窗口宿主中运行产品 `MainWindow` + 真实 `MarkdownPreviewPresenter` + 真实 `MarkdownPreviewLoopbackServer` + 真实 Markdig 渲染器，全部 17 项检查 PASS（150% DPI 实机截图人工查看确认暖纸视觉与右上角「返回编辑」按钮正常）：
  - highlight.js 在 CSP 下生成语法高亮 span、本地 PNG `naturalWidth` 正确、表格/脚注/转义 `<script>`/原样 `$E=mc^2$` 均符合；
  - 图片文件更新但文本不变：退出预览再进预览后，`<img>` 的 DOM 节点对象引用 `===` 保持不变、`GeneratedHtmlVersion` 不变（不重跑 Markdig），图片 `naturalWidth` 更新为新尺寸（追加决策 1 实测通过）；
  - 外链经打开器外开且页面 URL 不变、当前笔记 `#标题` 点击只给「暂不支持笔记内标题定位」状态提示且页面 URL/预览态不变、复制代码按钮把纯代码文本写入系统剪贴板且按钮 1.5s 内从「已复制」恢复「复制代码」、`.md` 互链打开目标编辑 Tab 且 WebView 页面 URL 不变、切回同一预览 Tab 原 DOM 节点保留；
  - 物理键盘 `keybd_event` 在 WebView 内按 `Ctrl+E` 返回编辑、再按 `Ctrl+E` 进入预览、WebView 内 `Ctrl+S` 保存未落盘改动且 `GeneratedHtmlVersion` 不变、WebView 内 `Ctrl+B` 折叠侧栏且保持预览；50 次快速切换预览 Tab 后预览仍就绪；关闭后回环服务停止且按 `UserDataFolder` 过滤的 WebView2 残留进程为 0。

### 6.3 第③层：真人手测（未执行时必须标「未验证（待用户手测）」）

以下不得用自动化结果冒充已验证（第①层 Headless 断言、第②层进程/UIA/自动化截图与一次性 Win11 实机脚本化窗口检查已完成，但不能替代真人长期手感与跨机测试）：

- **未验证（待用户手测）**：暖纸主题下各元素配色的长期肉眼阅读美感与多主题视觉细节微调（已有一张 150% DPI 自动化窗口截图核对整体布局正常，未做审美验收）；125% DPI 下的肉眼阅读拥挤度。
- **未验证（待用户手测）**：用户日常连续快速操作下（手动滚轮/鼠标拖拽窗口边缘/分隔条连续拖动/同时弹菜单）是否有偶发闪烁、黑边或残影；多显示器跨屏拖动与 DPI 动态切换手感。
- **未验证（待用户手测）**：鼠标跨段落连续划选手感、`Ctrl+C` 复制手感与「复制代码」悬停手感（脚本化点击复制与 1.5s 文案恢复已通过进程测试）。
- **未验证（待用户手测）**：预览切回编辑器后中文输入法（IME）组合输入是否正常；用户在真实键鼠习惯下 `Ctrl+Shift+V` 无格式粘贴习惯确认（Headless 已验证显式 KeyBinding 与纯文本写入）。
- **未验证（待用户手测）**：在未安装 WebView2 Runtime 的真实干净物理机/虚拟机/Win10 老镜像上的真实缺运行时表现（Headless 已通过注入运行时不可用探针验证兜底面板，系统 WebView2 Runtime 无法在本机安全卸载做真机卸载测试）；跨干净物理机复制便携目录后整体运行表现。
- **未验证（待后续 macOS 移植阶段）**：macOS 真机 `WKWebView` 表现。

---

## 7. 实施顺序与里程碑拆分（已全部执行完成）

1. **M-Preview-0：契约文档同步 + 0.5 天原型（Spike）**
   - 先更新 `docs/ENGINEERING.md`、`AGENTS.md` 预览契约（或在契约中注明以本文档为基准）。
   - 在独立最小测试分支/临时原型页验证第 4.6 节全部场景（宿主选型、CSP、桥函数名、回环图片、快捷键焦点、退出清理）。
   - 原型发现 `NativeWebView` 在 Win11 存在无法绕过的阻断缺陷时，停下来向用户如实汇报证据，不擅自改走付费控件或强行绕过；macOS 真机表现当前无设备验证时如实标注「Mac 实测未验证（待后续跨机验证）」。
2. **M-Preview-1：纯逻辑层 + 单测**
   - 引入 `Markdig`，实现 `MarkdownPreviewHtmlRenderer`、本地静态资源（含 `highlight.min.js` 与许可证入库）与 `MarkdownPreviewLoopbackServer`，配齐纯单测与回环安全测试。
3. **M-Preview-2：编辑区单栏切换 + VM 状态机 + 链接/搜索联动**
   - 实现 `EditorTabViewModel` / `WorkspaceViewModel` 预览状态、快照去重、幂等切换、工具栏布局与 `ensureEditMode` 规则；用 Fake Presenter 跑通全部 Headless 状态测试与既有回归。
4. **M-Preview-3：接入真实 `NativeWebView` Presenter + 联调 + 发布验收**
   - 落地 `IMarkdownPreviewPresenter` 真实实现、环境参数、CSP、消息桥与兜底页；跑全量离线测试、发布打包、zip 进程冒烟与文档/清理核对；输出三层验收报告（人工项如实列未验证）。
5. **后续独立增强（本需求之外）**：Mermaid、本地 KaTeX 公式、导出 PNG/HTML 等，届时另行确认范围与预算。

---

## 8. 原未决事项的最终核实结论汇总

1. **桥函数名与就绪时机**：桌面 WebView2 在文档创建时注入 `window.invokeCSharpAction`（内部调用 `chrome.webview.postMessage`），与页面 `<script src="preview.js">` 执行先后顺序无关——`preview.js` 只在用户交互或 C# 已收到 `NavigationCompleted` 后才调用桥。macOS 对应 `webkit.messageHandlers.postAvWebViewMessage`，包内同样包装为 `invokeCSharpAction`。`av-webview.mjs` 只用于浏览器 iframe 后端，桌面不使用。
2. **宿主择优**：选公开 `NativeWebView` + `ExperimentalOffscreen=false` + `AdapterPreference=[WebView2]`；需 `app.manifest` 的 `supportedOS`（已补）；原生模式 `IsVisible=false` 正常隐藏，弹层不遮挡，物理快捷键与剪贴板正常，50 次切换与退出子进程回收均通过。
3. **CSP**：严格策略（`default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'`，响应头与 `<meta>` 双下发）下，`highlight.min.js`（本地 11.13.0 common）与 `preview.js` 正常执行，`hljs` 代码高亮实测生效，无 `'unsafe-inline'` 脚本、无 `unsafe-eval` 需求；表格内联 `style="text-align:..."` 依赖 `style-src` 的 `'unsafe-inline'`（与原文档一致）。
4. **发布落盘**：自包含 `win-x64` 发布根目录与 zip 根目录直接包含 `Avalonia.Controls.WebView.dll` 与 `Markdig.dll`（外加 `MyNote.exe`、自包含运行时与原有依赖）；`deps.json` 解析 `Avalonia.Controls.WebView/12.1.2`、`Markdig/1.3.2`、`Avalonia/12.2.2`，无 `AvaloniaUI.Licensing`、无付费 `Avalonia.Controls.Markdown`；没有 `av-webview.mjs` 或 `.py` 混入 zip 根，预览的 4 个静态文件作为 `EmbeddedResource` 内嵌在 `MyNote.dll` 内（发布目录无散落静态文件丢失风险）。
5. **macOS 上的表现**：代码在平台分支上使用跨平台 `NativeWebView`/`EnvironmentRequested`（非 Windows 不设置 WebView2 专属参数与 `AdapterPreference`），`preview.js` 的 `sendToHost` 保留了 WKWebView 兜底；**Mac 真机运行验证未执行（待未来 macOS 移植阶段验证）**。
