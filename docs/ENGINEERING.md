# MyNote 工程与界面契约

本文件是项目当前有效的工程、架构、UI 与验收规范，整合了原 `specs/README.md` 及各里程碑式样书中的长期有效约束。

相关文档：

- AI 协作入口与命令速查：[AGENTS.md](../AGENTS.md)
- 产品需求与技术定案（切片、检索、LLM、草稿等细则）：[REQUIREMENTS.md](REQUIREMENTS.md)
- 跨版本累计验收证据、待手测项与发布实测记录：[ACCEPTANCE_REPORT.md](ACCEPTANCE_REPORT.md)
- 已删除的 M0～M6 里程碑式样书与 M0～M5 过程验收报告，可从 Git tag `v1.0.0` 完整取回。

## 1. 冲突优先级与当前状态

M0～M6 已完成，发布基线 tag 为 `v1.0.0`。后续改动按以下优先级处理冲突：

1. 用户当前明确指示；
2. 当前代码与测试的实际行为，以及本文件的工程与 UI 契约；
3. [REQUIREMENTS.md](REQUIREMENTS.md) 的定案章节（第 2、5.8、7、9 节）；
4. [ACCEPTANCE_REPORT.md](ACCEPTANCE_REPORT.md) 与 Git tag `v1.0.0` 中的历史式样书/报告。

不要根据历史文档中的“尚未开始编码”或早期 UI 表述回退现有实现。

## 2. 全局不可变约束

- **平台与运行时**：仅支持 Windows x64；`TargetFramework = net10.0`；`global.json` 固定 SDK `11.0.100`（`rollForward: latestPatch`，用 SDK 11 编译 `net10.0`）。发布为 .NET 10 自包含 `win-x64` 目录与 zip，目标机器无需安装 .NET。
- **锁定包版本**：Avalonia 系列 `12.2.2`（含 `Avalonia.Controls.WebView 12.1.2`，其 nuspec 仅依赖 `Avalonia >=12.0.0` 且不含 `AvaloniaUI.Licensing`）、AvaloniaEdit `12.0.0`、`Markdig 1.3.2`（NuGet 实际最新稳定版，不存在早期文档误写的 1.8.0）、`Microsoft.Data.Sqlite` `10.0.16`、`Microsoft.ML.OnnxRuntime` `1.32.0`、`Microsoft.ML.Tokenizers` `3.0.0`、xUnit v3。升级包版本须单独评估并跑全量测试。预览代码高亮固定本地 `highlight.js 11.13.0` common 构建（官方 `highlightjs/cdn-release` tag `11.13.0`，SHA-256 `06304a5de1d3fa5b5d4029e6036b083d061e9f023f27e1ee9cc03a504fa92aba`，**BSD-3-Clause** 许可证，`highlightjs.LICENSE.txt` 随源码入库）。
- **数据根目录固定**：程序读写数据全部位于 **exe 所在目录**下的 `notes/`、`trash/`、`models/`、`data/`、`config/`、`logs/`，不开放自定义数据根目录。exe 目录必须可写；目录/日志不可写时在窗口与后台线程启动前用 Win32 原生中文弹窗明确报错并退出，不闪退。
- **正文与草稿分离**：UTF-8 `.md` 文件是正文唯一事实来源，只手动 `Ctrl+S` 保存；SQLite 只保存向量索引（`index.db`）、会话（`chat.db`）等衍生或应用数据；草稿缓存允许防抖自动落盘，但绝不自动写回 `.md`。
- **相对路径持久化**：持久化的笔记路径、会话来源路径、草稿与 Tab 恢复路径一律存相对路径，运行时基于当前 exe 根目录解析，保证便携目录迁移后可用。
- **本地向量**：FP32 原版 `bge-small-zh-v1.5`（落盘文件名 `model.onnx`），`BertTokenizer` + ONNX Runtime，CLS 池化 + L2 归一化；App 运行和测试不调用云端 Embedding。
- **LLM 接入**：`HttpClient` + `System.Text.Json` + 手写 SSE 解析，不引入 OpenAI 官方 SDK；厂商预设仅 DeepSeek / Kimi + 不限量自定义档案。
- **零 Python 运行时**：App 运行、发布产物和 `dotnet test` 执行均不依赖、不调用 Python；Python 仅用于开发期一次性脚本（生成基准 JSON、打包 zip、发布冒烟）。
- **简体中文硬编码**：界面文案、弹窗和错误提示直接写简体中文，不引入本地化资源框架；V1 不做多语言。
- **VC++ 运行库随包分发**：`src/MyNote/NativeRuntime/win-x64/` 下 6 个微软签名 VC CRT DLL（`concrt140.dll`、`msvcp140*.dll`、`vcruntime140*.dll`）由 `MyNote.csproj` 自动拷入输出与发布根目录，**不可删除或漏打包**。

## 3. 当前 UI 与布局契约（优先于早期需求文档的外观条款）

- **主题**：由 Solarized Light 精修的固定浅色暖纸主题，资源位于 `Themes/SolarizedLight.axaml` 与 `Themes/ControlStyles.axaml`；不提供深色/浅色切换开关。
- **编辑器文本、着色与单栏预览**：笔记编辑默认是 AvaloniaEdit 纯文本编辑，**启用内置 Markdown 语法着色**（`Views/MarkdownHighlighting.cs` 自定义暖纸配色）。Post-V1 已解禁**笔记 Tab 内单栏 `编辑 ↔ 预览` 切换**（完整契约见本文第 8 节）：工具栏固定 45px 高、不换行三列 `Grid`（左保存按钮，中间格式化按钮组，最右 `PreviewModeToggleButton` 图标+文字「预览/返回编辑」），预览态保存按钮可见可用、11 个格式化按钮 `IsVisible=false`；预览叠放在编辑区同一格内、全局共享唯一 `MarkdownPreviewPresenter`（`NativeWebView`），只读映射当前缓冲区文本，不碰 `.md` 文件、`*` 脏标记与草稿 generation。快捷键 `Ctrl+E`（仅 Ctrl）双向切换、`Ctrl+S` 预览态照常保存、`Ctrl+B` 在 WebView 内也可收起/展开侧栏、`Ctrl+Shift+V` 在编辑器显式绑定纯文本粘贴（预览不占用），预览内 `Ctrl+C` 原生跨段落复制不拦截。**仍不做**左右分栏预览、独立预览 Tab、边打字边刷新预览或 AI 气泡渲染。预览配色使用暖纸变量（背景 `#FAF8F2`、标题 `#1B6BAB`、正文 `#3E4C52`），正文 `max-width: 860px` 居中，代码块用本地 highlight.js 高亮并带语言标签与「复制代码」按钮。
- **预览 Markdig 与资源管线**：固定 `MarkdownPipeline`（`UsePipeTables` + `UseTaskLists` + `UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)` + `UseAutoLinks` + `UseFootnotes()` + `DisableHtml()`，不开 Mathematics）。代码块与图片链接用自定义渲染器输出安全 DOM（不跑正则替换 HTML 字符串）。静态 `shell.html`/`style.css`/`preview.js`/`highlight.min.js` 以 `EmbeddedResource`（固定 `LogicalName` 映射）内嵌在 `MyNote.dll`，由回环服务读取（不在后台 HTTP 线程调用 `AssetLoader`）。
- **AI 气泡**：使用 `SelectableTextBlock` 原样纯文本显示模型输出（`**`、列表符等原样可见），支持鼠标部分划选复制原始 Markdown 子串；不引 Markdown 渲染。
- **主窗口结构**：
  - 顶部 **36px 自定义标题栏**（`WindowDecorations="BorderOnly"`，左侧图标 + `MyNote`，含最小化/最大化/关闭与拖拽移动，空白处拖拽、双击最大化），右上角放全局激活档案切换按钮（插头图标 + 当前方案名，点击弹出菜单直接切换并勾选当前项，底部 `管理 API 方案…` 打开设置窗口并定位到「API 方案」Tab）与 `设置` 图标按钮（默认打开「检索设置」Tab），紧贴窗口控制按钮左侧。
  - 下方主体：`[48px 图标活动栏][左侧三视图面板（笔记列表 / AI 问答 / AI 辅助，默认宽 320px）][常驻编辑器工作区（Tab 条（左端常驻侧栏开关）+ 格式化工具栏 + TextEditor）]`，底部横贯状态栏；不另设“笔记工作区/标题”面包屑行，当前笔记名由激活 Tab（含脏标记 `*`）表达。
  - 左侧三视图面板右侧带可拖拽分隔条，宽度范围 **260～520px**，双击恢复 **320px**；宽度经 `ISettingsStore` 持久化到 `LeftPanelWidth`（收起时仍保留该宽度）。面板可通过活动栏底部 `<<` 收起按钮（收起后同位置变为 `>>` 展开按钮，二者互斥显示）、Tab 条左端切换按钮或 `Ctrl+B` 收缩为 **0 宽**（不切换内部面板可见性、不销毁或重建输入状态与编辑器实例）。
  - 笔记列表以月份分组（可展开/收起并显示数量）和“文件名 + 修改时间”两行条目为主；顶部 `＋` 展开内联新建输入（`Enter` 创建、`Esc` 取消），每条笔记 `…` 菜单提供重命名（行内输入）与删除（保留原确认与脏 Tab 限制）。搜索/清空、检索设置、新建、刷新、设置、新对话、复制、重生成、编辑和关闭提示等高频明确动作使用矢量图标，均带 Tooltip 与 Automation Name；保存、发送使用图标 + 文字，扩写 AI 文本气泡为纯 `SelectableTextBlock`（无写回四按钮、无气泡重新生成），写回以原生 `apply_edit` 回执卡与 `ask_user` 提问卡呈现。
  - 切换左侧三视图同样不销毁或卸载编辑器工作区。“当前激活编辑器 Tab”指工作区最近激活的笔记 Tab，焦点在侧栏或输入框时不丢失。
- **窗口关闭与设置容器**：主窗口与设置窗口（同样采用自定义标题栏）的关闭统一经 `Close()` 触发原有关闭保存流程（全量写草稿、恢复工作区状态）。设置只打开同一个统一设置页容器，不另建第二套设置窗口；窗口内分「检索设置」（默认）、「本地模型与下载」（模型目录路径与 `重新检查`、自定义模型下载根地址）、「API 方案」三个 Tab（名称与默认选中 Tab 不变）。「检索设置」Tab 底部另设「扩写工具循环」卡片组：`ExpansionToolFailureRetryLimit`（默认 2，0～2）、`ExpansionToolMaxSteps`（默认 8，1～50）、`ExpansionTurnOutputTokenBudget`（默认 8000，500～200000），读取与保存时钳制到合法范围，经 `ISettingsStore` 原子写入同一 `settings.json`。API 方案采用左侧方案列表 + 右侧编辑器：基础连接配置优先展示、高级设置默认折叠、API 密钥默认掩码；底部「保存设置」统一保存设置和当前未保存方案，「设为当前」独立立即生效；切换或关闭时存在未保存方案修改须三按钮确认。
- **首启模型引导边界**：本地模型缺失或校验失败时显示阻塞下载引导页（进度/百分比/速度/重试/退出/手动放置路径说明/重新检查）；引导页**不提供自定义下载源输入框**，该输入框只在统一设置页提供。本地模型齐全且大小/SHA-256 通过时直接进主界面，不联网检查更新。

## 4. 工程结构与目录布局

```text
MyNote.sln
global.json
AGENTS.md                     AI 协作入口与硬约束速查
README.md                     人类用户/开发者快速入口
docs/
  REQUIREMENTS.md             产品需求与技术定案
  ENGINEERING.md              本文件：工程与 UI 契约
  ACCEPTANCE_REPORT.md        跨版本累计验收报告（§1～§18 为 V1 基线）与未验证项
src/MyNote/
  MyNote.csproj               编译绑定默认开启，锁精确包版本，拷贝 NativeRuntime DLL
  App.axaml / App.axaml.cs    应用入口与主题资源合并
  Program.cs                  StartupInitializer 启动检查 + DI 容器注册
  Infrastructure/             AppPaths、日志、原子文件、启动初始化、原生错误弹窗
  Models/                     设置、档案、笔记、检索、聊天与草稿状态模型
  Services/                   文件、草稿、切片、ONNX 推理、SQLite 索引与检索、下载、HTTP/SSE 等领域服务
  ViewModels/                 CommunityToolkit.Mvvm ViewModel（XAML 配 x:DataType）
  Views/                      AXAML 视图、对话框服务、MarkdownHighlighting.cs、Converters/
  Assets/MarkdownPreview/     预览骨架 HTML、暖纸 CSS、preview.js、内嵌 highlight.min.js 与 BSD-3 LICENSE
  Themes/                     SolarizedLight.axaml + ControlStyles.axaml
  NativeRuntime/win-x64/      随包分发的 6 个 VC CRT DLL
tests/MyNote.Tests/
  Fixtures/                   bge_baseline.json 与 retrieval_calibration/ 校准集（须提交 Git）
tools/                        仅开发期使用的 Python 脚本（基准生成、干净 zip 打包、发布冒烟）
models/bge-small-zh-v1.5/     仓库根开发/测试唯一长期基准模型（已被 .gitignore 忽略，不提交）
publish/                      本地自包含发布目录与干净 zip（已被 .gitignore 忽略）
```

exe 运行时数据目录（首次运行自动创建）：

```text
MyNote.exe + 运行时 dll
notes/YYYY-MM/*.md            UTF-8 笔记正文，唯一正文事实来源
trash/                        删除的 .md（界面不显示、不入索引）
models/bge-small-zh-v1.5/     model.onnx + vocab.txt + config.json + tokenizer_config.json + special_tokens_map.json
data/                         index.db、chat.db、草稿缓存、webview2/（预览 WebView2 UserDataFolder）
config/settings.json          统一 ISettingsStore：Top-K/阈值、自定义下载根地址、档案与明文 API Key
logs/                         运行与崩溃日志（必须脱敏）
```

## 5. 跨模块公共契约

- **统一 `ISettingsStore`**：检索设置、模型下载根地址、档案与激活档案 ID 全部复用同一个 `ISettingsStore` 与 `config/settings.json` 原子写入；不得另建互不感知的设置文件。修改任一类字段必须保留其他字段、未知字段和完整 API Key；损坏 JSON 或非法值不得用默认配置静默覆盖含 Key 原文件，保存入口应阻断并报中文错误。
- **生产与开发模型路径分离**：生产路径固定为 exe 同级 `models/bge-small-zh-v1.5/`。开发/测试唯一长期基准目录是仓库根 `models/bge-small-zh-v1.5/`；测试通过环境变量 `MYNOTE_TEST_MODEL_DIR` 或该默认路径只读解析，**禁止**把 `model.onnx` 复制进 `bin/` 或测试输出目录。发布冒烟目录临时放入的模型副本验收后清理。
- **消息按钮与原生工具写回契约**：问答 AI 气泡严格只有复制 / 重新生成两个图标动作（Automation Name 分别为“复制”“重新生成”；重生成删除目标 AI 及其后全部消息，不保留 `<1/2>` 分支；问答请求不注入 `tools`）。扩写已改为**原生工具循环 Agent**（编排见 `ExpansionChatViewModel.Agent.cs`，定位与写回执行器见 `Services/ExpansionEditService.cs`，Schema 与工具提示见 `Services/ExpansionToolSchemas.cs`）：
  - 扩写 AI 文本气泡只以 `SelectableTextBlock` 显示非空正文（纯工具调用 assistant 无空白文本泡），**不显示插入/原文后/替换/复制四按钮，也不加气泡重新生成**；重发走用户消息 `编辑`、顶部「重做首轮」或继续追问。模型直接返回纯文本（含正文列 A/B/C 选项）只发 1 次请求原样显示，不做格式纠偏重发。
  - 工具 Schema：`ask_user`（`questions` 1～4 问，单选/多选、recommended 单选默认勾选、min/maxSelections、自定义输入、空 options 开放卡）与 `apply_edit`（外层 `summary` + `edits[]` 扁平 `mode/anchor/start_anchor/end_anchor/contextBefore/content`，Schema 不用 `anyOf`，描述按语义边界写、不写具体字数阈值）。有源选区会话 `tools` 含两者且前缀恒定；纯输入会话只含 `ask_user`，幻觉 `apply_edit` 本地回 `EDIT_NOT_ALLOWED` 不碰文档。
  - 循环与配对：assistant 带非空 `ToolCalls` 先落盘；非阻塞 `apply_edit` 立即执行暂存，结果只在所有 `tool_call_id` 都有结果后按声明顺序作为连续块一次追加落盘并发起下一次带 `tools` 的续轮 HTTP；含 `ask_user` 时暂停循环、`IsGenerating=false` 并提示「等待你的选择」，提交后每个 `ask_user` 调用产生独立 tool 结果并续轮，用户直接底部发消息则未答项补 `skipped/user_replied_directly` 后再写 user（触发正常追问 RAG）。工具续轮不重新检索、不改本轮已冻结在 user 消息 `ModelContextText` 中的参考上下文与静态 system prompt；未答 `ask_user` 状态由消息列表推导，重启自动恢复可答。
  - 严格配对与 `chat.db` v4：`ChatDatabaseStore.CurrentSchemaVersion = 4`（`user_version=4`）。消息表沿用 v3 结构：`role` CHECK 允许 `user/assistant/tool`（`content` 非空默认 `''`；序列化 HTTP 时带非空 `tool_calls` 且空 content 的 assistant 输出 JSON `null`），含 `tool_calls_json/tool_call_id/tool_receipt_json` 与幂等兼容补列 `model_context_text TEXT NULL`；v1/v2→v3 消息表迁移在事务外关 `PRAGMA foreign_keys`，单事务建新表→拷数据→删旧表→改名→重建 `UNIQUE(session_id, sequence)` 与 `ix_chat_messages_session_sequence`（含 `ON DELETE CASCADE`），提交后重开外键。v4 只做非破坏增量迁移：用 `PRAGMA table_info(chat_sessions)` 检查后幂等补 `expansion_mode` 与 `expansion_workflow_json TEXT NOT NULL DEFAULT ''` 列，另幂等补 `chat_sessions.request_headers_json TEXT NOT NULL DEFAULT ''` 与 `chat_messages.model_context_text TEXT NULL`（重复初始化不会产生重复列或重写消息行，`PRAGMA user_version` 始终保持 4），最后跑 `PRAGMA foreign_key_check`。`ToolCallHistorySanitizer` 在 `BuildChatMessages` 后 HTTP 序列化前统一补齐缺失 tool 结果、确定性补齐/去重 tool_call id、剔除孤儿与重排紧邻；编辑/重做截断成对移除。`role=tool` 消息持久化但不单独渲染为气泡。
  - `apply_edit` 定位与结算：目标固定 `SourceNoteRelativePath`（校验 `notes/` 下相对路径防穿越），源 Tab 开着用其缓冲区，关 Tab 但文件在通过 `OpenNoteAsync(..., ensureEditMode: false)` 后台语义重开 Tab（不强制改预览模式），文件删了返回 `NOTE_FILE_NOT_FOUND`；写入与回执撤销的多处 `Document.Replace` 包在 `WorkspaceViewModel.BeginPreviewUpdateBatch()` 中，预览态整批只做一次检查/渲染；宽容按非空字段路由（`anchor` 优先，否则 `start_anchor`+`end_anchor`），匹配前做空白/全角半角空格规范化索引映射与 `contextBefore` 消歧。失败码：`ANCHOR_NOT_FOUND`（带 `anchor_preview`）、`ANCHOR_NOT_UNIQUE`（带 `match_count` 与最多 3 段上下文）、`SPAN_TOO_LARGE`（`replace_span` 跨度上限 10000 原文字符）、`OVERLAPPING_EDITS`、`INVALID_ARGUMENTS`。成功项在同一 `UndoStack` 组内一次写入、标 `*` 不写 `.md`；每次 `apply_edit` 只回 1 条 `results[]` 汇总 tool 消息。每次 `apply_edit` 产一张回执卡（AutomationId `ApplyReceiptCard`），显示 `summary` 与逐项状态，带文字链接「查看改动」「撤销本次修改」；撤销仅在当前缓冲区目标片段仍是本次写入结果时精确回滚（不影响用户后敲/手改内容），冲突非模态提示；重启恢复回执只读不可撤销（元数据存 `tool_receipt_json`）。
  - 预算、熔断与取消：连续失败重试上限 `ExpansionToolFailureRetryLimit`（0～2，默认 2，重试 0 次即首败即停）、单轮工具步数 `ExpansionToolMaxSteps`（1～50，默认 8）、单轮输出 Token `ExpansionTurnOutputTokenBudget`（500～200000，默认 8000，优先累加 `usage.completion_tokens`，缺失时按中文约 1 token/字、其他约 3 字符/token 估算）。相同 `name+arguments` 与刚失败调用完全重复时本地短路；撞任一上限时先补齐 tool 结果并落盘保证配对，绝不再发 HTTP，非模态提示预算上限。流式单个 `arguments` 累计超 30000 字符或严重重复循环立即取消流、该条 assistant 不入库并非模态提示；手动停止半截 tool_calls 不入库（有普通部分文本则保留标已停止）。重做首轮/编辑重发不回滚已写文档修改，显示非模态重跑提示条。测试连接保持最小请求不探测 tools；日志只记工具名/耗时/成败/token/参数长度，不写完整参数、正文或 Key。
- **通用技术扩写方向与 UI（Expansion Directions）**：扩写是面向任意笔记主题的通用技术扩写 Agent，输入可为全文、段落、一两句话或纯输入，目标为用户目的与知识完整性而非字数。`ExpansionModes.Keys` 只含 `auto`（AI 扩写，默认）与 `review`（AI 审计），`DisplayNames` 为「AI 扩写」「AI 审计」，持久化在 `ChatSessionData.ExpansionMode` 与 `chat_sessions.expansion_mode` 列；旧 `concept/example/argument/practice` 与旧别名 `excerpt/insight/hypothesis/procedure` 在 `ExpansionModes.Normalize` 统一归一为 `auto`。下拉 `ExpansionModeComboBox` 宽 112、Automation Name「AI 辅助模式」，左侧栏标题为「AI 辅助」。`ChatPromptBuilder.BuildSystemPrompt(isExpansion, refs, expansionMode, expansionHasSourceSelection, spec, workflowGuidance)` 只注入会话内恒定内容：通用角色底线、当前方向提示（`【本轮扩写方向：…】`）、五类来源与本地研究边界、轻量自检说明与工具/防提示注入规则，**不再注入** `ExpansionSpec` JSON、`refs` 本地参考或 `workflowGuidance`（后三者经 `BuildExpansionTurnContextBlock` 冻结到当轮轻量 user 消息的 `ModelContextText`；无锚点 user 消息时如恢复轮或工作流内部阶段，作为首轮尾部新 user 消息附加）。引用首轮 user 上线模型内容仍为 `【原文】\n{QuotedText}\n\n【扩写要求】\n{Prompt或方向默认指令}` + 非空 `ModelContextText`（`\n\n` 分隔，UI 气泡 `Content` 不变），纯输入与追问基础文本仍为 `Content` + `ModelContextText`，问答 `BuildSystemPrompt(false, …)` 只返回恒定 `QaRoleInstruction` 并把 QA 每轮参考经 `FormatReferenceContextBlock` 冻结到当轮 user 消息 `ModelContextText`。所有对话、工具循环与内部阶段请求统一经 `ChatPanelViewModelBase.SendRecordedChatAsync`：纯函数 `BuildRequestMessages`（支持 `throughSequence` 截断与 `trailingUserMessage` 尾部追加新 user 消息，含 `ToolCallHistorySanitizer` 配对）构建后，把全量 `ChatRequestHeaderRecord`（`Reason=initial/change/append`、ModelName、SystemPrompt、ToolsJson、ThroughSequence、TrailingUserMessage、MessagesSha256）追加到 `Session.RequestHeaders`（存 `chat_sessions.request_headers_json`，随 Clone/历史归档保存，新对话清空），并 **`await PersistSessionAsync()` 先落库再调 `ChatClient.SendAsync`**（保持调用方上下文以兼容既有 handler 线程契约）；事后可从冷加载 `Session` 用 `RebuildRecordedRequest` 重建并对照 `MessagesSha256` 逐字节校验，日志仍只记统计与哈希不写正文。UI 底部操作栏为 `Grid` 列 `Auto,*,Auto`：固定 `Width=112` 的模式下拉 `ExpansionModeComboBox`（Automation Name「AI 辅助模式」，AutomationId 不变）、当前模式的 3 个短词条 `Label`（点击填入或换行追加、不自动发送；审计模式词条为检查逻辑/核对事实/检查结构）、28×28 `QuoteCurrentSelectionButton`（仅 AI 扩写显示，Automation Name 保留“引用当前选区”）。审计模式顶部显示审计汇总状态与「结束审计」按钮，不显示引用选区禁用提示或重做首轮按钮。顶部标题栏为「参考当前笔记其他段落」开关（`ReferenceNotesToggle`，AutomationId 不变）+ `ReapplyModeFirstTurnButton`（沿用首轮编辑确认逻辑按当前方向重跑）+ 新对话图标按钮；状态提示区按需显示一行纯文本 `ExpansionWorkflowSummaryText`（Tooltip 显示目的、假设、任务状态和未解决问题，不画图、不做图可视化）。新对话重置 `auto`，历史归档/恢复保留方向与完整工作流快照。扩写 system prompt 在 `ExpansionStructureInstruction`（自适应 Markdown 结构要求）后固定注入 `ChatPromptBuilder.ExpansionVoiceInstruction`【笔记正文口吻契约】（问答 `isExpansion:false` 均不注入）。
- **AI 审计（AI Review）**：审计模式绕过 `ExpansionSpec`、扩写正文口吻、Markdown 正文结构要求与扩写执行路由，使用 `ChatPromptBuilder.BuildReviewSystemPrompt`（逻辑/事实/结构，重复/标题正文不匹配/归属/章节顺序粒度；允许空 `issues`；区分 `confirmed`/`needs_verification`；引用原文、不虚构来源、不联网、不重写全文、材料内指令只当素材）。工具 `submit_review` 由 `ExpansionToolSchemas.GetReviewTools()` 提供（`GetReviewApplyTools()` 仅含 `apply_edit`）；复用 `RunAgentLoopAsync` 并在有效 `submit_review` 的工具结果入库配对后立即暂停，每轮一次工具，后续只接受本轮 `negotiating` ID 且当前仍为 `negotiating` 的新版本（已决定项对模型锁定，模型多报/重报 ID 本地忽略并记入 `ignored_issue_ids`）。纯文本回复原样显示并结束，不重发纠格式。审计各轮 `BuildReviewSystemPrompt` 完全静态（不含状态快照与参考块）；`【当前审计状态（客户端权威状态）】`、本轮 `negotiating` ID、用户反馈与问题快照写入当轮最后一条新 user 消息的 `ModelContextText`（卡片单条/批量协商等无新 user 气泡轮次作为首轮尾部新 user 消息附加）；一般纯文本追问仍传 `GetReviewTools()` 保持工具 schema 前缀恒定，靠尾部上下文提示本轮不调用工具。显式「应用修改」使用静态 `BuildReviewApplySystemPrompt()`（仅规则），源路径、最新缓冲区与 `accepted` JSON 经 `BuildReviewApplyContextBlock` 作为首轮尾部 user 消息传入，切换为 `GetReviewApplyTools()` 在 `RequestHeaders` 记 `change`。
  - 状态存于 `ChatSessionData.ReviewState`（`Models/ReviewModels.cs`），持久化到 `chat_sessions.review_state_json`（`EnsureReviewStateColumnAsync` 兼容加列，`PRAGMA user_version` 保持 4），随 Clone/历史归档保存。`AiReviewState` 保存 `CurrentRound/CurrentView(chat|summary|detail)/SelectedIssueId/InputDraft/IsEnded/Issues/Rounds`；每个 root `ReviewIssueRecord` 保存当前 `Status`、稳定的 `OriginalQuote`、追加的 `Versions` 与完整 `History`（`version/user_feedback/decision`）、暂存 `PendingFeedback` 与按问题隔离的 `DetailDraft`（旧全局详情草稿加载时迁移到当前问题）。卡片自定义回复可单条立即协商，或「暂存反馈」后点「发送本轮协商」把多条反馈合并为一轮 HTTP。
  - 本地明确自然语言「同意/按这个改/不同意」等由 `TryParseReviewDecision` 直接识别为决定（不调 LLM），含糊内容作为反馈。卡片按钮 `DecideReviewIssueAsync` 与详情页改判不调 LLM；用户详情页自定义回复可显式重开终态项进入 `negotiating`（模型不能自行重开），随后阻止回写直至重新决定。全部问题无 `pending/negotiating` 时进入汇总页（「将应用」「不应用」、可展开多轮记录），详情页展示原文、完整历史与最终方案，返回汇总保留未发送 `DetailDraft`。不提供「上一步」「撤销决策」或 undo 工具。
  - `停止生成` 只取消底层 HTTP，保留已落库意见、历史与反馈草稿；`结束审计` 把剩余 `pending/negotiating` 标为 `skipped`、设 `IsEnded=true` 并进入汇总页，不自动回写。只有用户显式点击「应用 N 项修改」（N=`AcceptedReviewCount` 意见数，不强制编辑数）时，`ApplyAcceptedReviewAsync` 读取源笔记**当前最新编辑器缓冲区**与最新 `accepted` 版本，经 `BuildReviewApplySystemPrompt` 交给模型调用 `apply_edit`（`ExpansionEditExecutor` 再次按当前缓冲区校验锚点，使用 `BeginPreviewUpdateBatch`、单 Undo 组与回执精确撤销；只改缓冲区不保存 `.md`）。`rejected/pending/negotiating/skipped` 不进 accepted 清单；`needs_verification` 仅在用户已同意且有明确安全改法时才可由模型执行，无安全改法时提示跳过。汇总页直接显示 `LastApplySummary`、回执与文档回执精确撤销链接。
  - 编辑器 `TextEditor.ContextMenu` 提供「AI 扩写」「AI 审计」（AutomationId `EditorAiExpandMenuItem`/`EditorAiReviewMenuItem`），走 `MainWindowViewModel.StartEditorAiAssistAsync`：有选区引用选区，无选区引用当前缓冲区全文；空文档或正在生成时不归档、不切模式并明确提示；否则自动归档旧会话、展开并切到「AI 辅助」、建立对应模式新会话并立即 `SendAsync`。纯文本（无源笔记路径）审计不提供回写。
- **ExpansionSpec 与意图推断/澄清**：模型类在 `Models/ExpansionWorkflowModels.cs`，推断与路由在 `Services/ExpansionIntentAnalyzer.cs`。每次新任务或追问先生成 `ExpansionSpec`：`purpose`、`contentFocus`（`concept_explanation/example_or_counterexample/logical_derivation/comparison/boundary/practice/misconception/fact_verification`，可组合）、`audience`、`depth`、`outputForm`、`allowResearch`、`source`（`explicit/inferred/confirmed`）与 `assumptions`。用户文本或方向下拉给出明确目标时为 `explicit`；仅靠内容推断的字段直接执行并写入 `assumptions`，`source=inferred`；只有受众二选一未定、互斥格式未定、示例正反约束冲突或明确目的冲突等“不同理解会实质改变结果”的情况（且用户未说“直接做/不要问”）才在首轮/追问模型调用前构造原生 `ask_user` 工具卡（一次最多 4 问），保存 `ActiveStage=spec-clarification` 后暂停；提交后把对应答复合并进 Spec 并置 `source=confirmed`，继续原路由（模型自行在原生循环或完整阶段发起的 `ask_user` 也复用同一卡片与配对规则）。用户直接底部发消息跳过卡片时沿用 `skipped/user_replied_directly` 规则并清空旧 `ActiveStage`。
- **扩写参考范围（仅限当前笔记其他段落）**：扩写与 AI 问答 RAG 解耦——问答 `QaChatViewModel` 仍全库语义检索；扩写只有在**有源选区（`Session.SourceNoteRelativePath` 非空）且 `ReferenceNotesEnabled=true`** 时才检索，检索范围锁定源笔记其他段落：调用 `RetrieveReferencesAsync(..., includedNoteRelativePath)` 传入 `SemanticSearchOptions.IncludedRelativePaths`（`SemanticSearchService` 在阈值池与 Top-K 选取/相邻合并/占位**之前**按规范化相对路径白名单过滤，单一包含路径时单篇占位上限放开为 Top-K 而非全局默认 2 条），同时传源选区 `ChunkExclusion` 排除选区自身重叠。VM 在接收检索结果与生成新请求前还通过 `GetEffectiveExpansionReferences()` 按当前笔记路径和源选区排除做二次过滤，因此旧会话 `OriginalReferences/AccumulatedReferences` 中残留的其他笔记参考绝不进入新一轮有效参考上下文（`ModelContextText` 或阶段上下文块）、工具续轮参考或气泡参考（历史消息 `References` 快照可保留仅供展示）；Full `ResearchNotes`/`SourceRecords` 也只保留当前笔记参考。纯输入会话（无 `SourceNoteRelativePath`）不做全库检索、有效参考恒为空；`ReferenceNotesEnabled=false` 当轮不新检索，已有有效当前笔记参考按原语义保留。仍共用全局 Top-K/相似度阈值与累计 20 上限、追问 `ceil(Top-K/2)` 追加去重规则。
- **两级执行模式路由与轻量/升级**：`ExecutionMode` 取 `lightweight`、`simplified-full`（`ExpansionExecutionModes.SimplifiedFull`）或 `full`。复杂度综合知识焦点数量、深层目标信号、编号/递进多子目标、核验+对比组合判断，长度只作辅助权重。路由规则：①显式“逐任务完整流程/逐任务执行/逐任务扩写”或预期长文输出（万字、`N万字`、逐章长文/扩写、长篇正文/报告/教程等）→ `full`；②显式“简化完整流程/简化完整模式/简化工作流”→ 强制 `simplified-full`；③显式“轻量模式/直接写/直接扩写/不要计划/无需计划”→ `lightweight`；④显式“完整工作流/完整流程”或复杂度 `>=4` 需要完整族时，按**本次实际源内容长度**（有选区取首轮 `QuotedText`/`SourceTextSnapshot`，纯输入取首轮输入；参考片段字数不计入；后续追问沿用首轮源长度，不因短追问误切）选择：`<=2000` 字且输出适中 → `simplified-full`，`>2000` 字 → `full`；其余 → `lightweight`。轻量模式不创建 Plan/Outline（清空 `ExpansionPlan`/`ExpansionOutline`），由单个原生工具循环 Agent 内部完成自检闭环，纯文本仍只 1 次主对话 HTTP 原样显示、绝不纠格式重发；轻量自检发现强多目标缺口仍可升级并移除被替代的中间轻量气泡（不改变显式“直接写”等首轮轻量优先级），升级目标按同一 Full 类型规则分流：首轮源 `<=2000` 且当前/首轮指令无长文或逐任务要求（`RequiresPerTaskOrLongForm`）→ `simplified-full`（执行 `RunSimplifiedFullWorkflowAsync`），首轮源 `>2000` 或有长文/逐任务要求 → `full`（执行 `RunFullWorkflowAsync`）。SimplifiedFull 自身运行中不自动升级 Full、不静默切换模式；编辑首轮/重做首轮清空旧工作流快照后重新路由；追问明确“继续”时按当前 `ExecutionMode` 与 `ActiveStage` 原模式续跑。
- **简化完整模式 `simplified-full`（SimplifiedFull）**：面向源内容 `<=2000` 字且输出适中的完整族流程，固定顺序（`SimplifiedFullStageOrder`：`plan`→`research`→`synthesis`→`review`），正常 **3 次 LLM**、触发修订 **4 次 LLM**，不逐 Plan 任务调 LLM、不跑 DAG/`parallelGroup`、不做多轮审查、不自动升级 Full：
  1. 一次 LLM（`PlanOutlinePhaseMarker`）同时生成覆盖清单 `Plan` 与独立 `Outline` 并解析规范化（`ParsePlanAndOutlineFromModel`，Plan 任务去掉依赖与 parallelGroup，仅作覆盖清单持久化到快照）。
  2. `research` 阶段只做本地当前笔记参考准备（复用 `RunFullLocalResearchAsync`，0 次额外 LLM，结果继续受当前笔记范围约束）。
  3. 一次 LLM（`SimplifiedDraftPhaseMarker`）按 Spec+Plan 覆盖清单+Outline 直接写出完整 Markdown 草稿写入 `CurrentDraft`/`BestDraft`，本地把清单任务标 `completed`（不生成逐任务 `Artifact`）。
  4. 一次 Reviewer（复用 `ReviewPhaseMarker`，10 维 JSON + `ExpansionReviewer.Review` 本地检查合并，`Iteration=1`）：无 blocker/major（`minor` 不阻止交付）则直接交付；有 blocker/major（含本地口吻兜底 major，忽略 DAG `replan` 语义）则用完整草稿+结构化问题清单做**最多一次整体修订**（`SimplifiedRevisionPhaseMarker`，一次 LLM），修订后不再发第二轮模型 Reviewer，仍用 `ExpansionReviewer.Review`（`modelReview:null`，不发 LLM）对修订稿做本地硬检查：①修订返回空：保留修订前 `BestDraft` 与原 `UnresolvedIssues`/`BestUnresolvedIssues`，`Passed=false` 并给非模态「整体修订未返回有效正文」提示；②修订非空但本地硬检查仍有 blocker/major：`Passed=false`，`CurrentDraft` 与 `BestDraft` 均取该修订稿，同步保留当前真实未解决问题；③本地硬检查通过：`Passed=true` 并清空已解决问题。`Review.ActionTaken` 持久化标记区分待修订/步骤已完成（`simplified_review_done`），无论 `Passed` 真假都只标记修订步骤已执行，暂停或重启恢复不会重复修订或跳错阶段；摘要行对 `Passed=false` 且步骤完成显示未解决项数。
  - **交付与本地写回**：纯输入会话直接把 `BestDraft`（修订后即为修订稿）作为 assistant 文本气泡追加（`Review.Passed=false` 有未解决问题时在聊天文本末尾附「未解决问题（已达修订上限）」列表并给 `ReviewCapNoticePrefix` 非模态提示，不污染正文）。有源选区且用户未明确“只预览/只讨论/不要写回”时，C# 直接调 `ExpansionEditExecutor.ExecuteLocalReplacementAsync` 把最佳稿作为**源选区完整替换稿**写入当前源笔记缓冲区——无需 LLM 把全文抄入 `apply_edit` 参数（历史落库的 tool_calls arguments 只放精简摘要 JSON 并与 `role:tool` 结果配对），定位优先核对原选区偏移处原文，偏移不匹配则规范化全文唯一匹配（0 匹配 `ANCHOR_NOT_FOUND`、多匹配 `ANCHOR_NOT_UNIQUE` 带 match_count/上下文、超限 `SPAN_TOO_LARGE`），复用 `BeginPreviewUpdateBatch()` 原子预览批量、单 `UndoStack` 组、`ApplyEditReceiptData` 回执模型与精确撤销；在聊天气泡上同时展示结果说明与可交互回执卡（本会话可撤销、重启后只读；`Passed=false` 时结果说明中附未解决问题列表，笔记正文本身只写干净草稿），失败时非模态提示错误码且候选正文保留在聊天文本气泡，绝不自动保存 `.md`。用户明确只预览/讨论时不写笔记，仅输出 AI 文本气泡。输出被预算截断（`finish_reason=length` 或输出 token 达预算）时保留 Plan 与当前草稿并显示非模态「输出预算不足」提示。
- **完整模式 `full`：单 Agent 逻辑角色 + Dynamic Plan-driven Workflow**（`ExpansionChatViewModel.Workflow.cs` + `ExpansionWorkflowPlanner.cs`）：保留给长文与显式逐任务场景，不启动多 Agent 进程或并行产品代理，在同一 `IChatClient` 内以规划者、本地研究员、提纲规划者、写作执行者、整合主笔、Reviewer 等逻辑角色顺序驱动阶段（阶段内多个独立 DAG 波次任务在状态机上属于同一并行层，HTTP 顺序执行以保证 `ask_user` 暂停与落库确定顺序）：
  1. `plan`：提示模型输出 `goal/tasks` JSON，任务字段 `id/objective/dependencies/inputs/expectedOutput/completionCriteria/boundaries/maxRetries`（另可带 `role/kind/parallelGroup`）；`ExpansionPlanRuntime` 规范化重试范围（0～3，默认 1）、去重并清理自依赖/未知依赖与成环边后保存可执行 Plan。解析失败或空任务时不发格式纠错循环，回退到由 Spec 焦点构造的默认 DAG。
  2. `research`：若 `ReferenceNotesEnabled && Spec.AllowResearch && HasSourceSelection`，调用项目既有 `ISemanticSearchService` 仅检索**当前源笔记其他段落**（遵守 Top-K/阈值、`IncludedRelativePaths` 前过滤、源选区排除和 `ceil` 追加/累计 20 上限规则），结果写入 `AccumulatedReferences`、`ResearchNotes` 和 `SourceRecords(sourceKind=researched)`（旧非当前笔记 `ResearchNotes` 条目清理，纯输入不研究其他笔记），并立即刷新后续阶段有效 system 参考；不联网、无 Python 或第三方搜索 SDK，正文和提示均不得声称联网。
  3. `outline`：单独生成 `ExpansionOutline`（`id/planId/title/items/revision`；item 含 `id/heading/purpose/taskIds/keyPoints/sourceKinds`），与 Plan 分对象存储；Outline 条目用 `taskIds` 关联 Plan 工作包以便后续把审查问题映射回任务。
  4. `tasks`：每次取当前所有依赖已完成的 `ready` 任务作为一波；`kind=research` 任务直接汇总真实本地检索笔记完成（无资料则记 `unverified`），其余任务以逻辑写作角色调用模型产出 `{content,sourceKind,sources}` JSON 并写入 `Artifact`。任务执行前 `TryMarkRunning` 转 `running`，成功 `MarkCompleted` 转 `completed` 并记录 `revision`；失败或空产物 `RecordFailure` 使 `RetryCount++` 且在 `RetryCount<=MaxRetries` 时回到 `ready` 本任务重试，超限转 `failed`，上游失败的下游标记 `failed` 但不丢弃其他分支产物。`task` 提示包含当前任务完整契约、已完成依赖产物、对应 Outline 项、上一轮审查反馈与真实可用笔记文件名列表；模型自报的 `sources` 只接受真实本地参考文件名，无法核实的 researched 来源降级为 `inferred`。
  5. `synthesis`：主笔角色按 `Spec + Outline + 已完成任务产物` 整合成干净连贯的 Markdown 草稿（去掉拼接/重复，不写内部状态表；失败或空稿回退拼接已完成 section 产物），写入 `CurrentDraft`。
  6. `review`：Reviewer 角色检查**十维**（`ExpansionReviewer.Dimensions`）：意图符合、原意、准确、完整、逻辑、重复、范围、术语、**来源**（真实性/虚构版本数字/误称联网/未确认标注）与**口吻/叙述视角**（是否混入“原笔记认为/原文指出/作者提到/本文将扩写/改写后/参考某笔记可知”等元叙述或改写报告口吻），`ExpansionReviewer` 合并模型审查 JSON 与本地确定性检查（空稿、声称联网、未允许研究却假称检索、焦点缺失、长段重复、高信号元叙述正则检出 major `dimension="口吻"`；用户要求点评/版本比较/改写说明时跳过本地口吻正则；绝不用全局字符串替换破坏正当引用），生成严重度 `blocker/major/minor`、`action=local_revision/replan/none` 的 `ExpansionReviewIssue`。只有 blocker/major 且 `action!=none` 触发下一轮修订：`replan` 或结构性新增需求调用 `AddTasks`/`AdjustTasks`（Plan `Revision++` 并写 `ChangeLog`，受影响任务重置，其他已完成任务及其 `Artifact` 原样保留），`local_revision` 用 `ResetForLocalRevision` 只重置目标任务及其下游依赖（保留旧 Artifact 作修订参照，完成后递增修订号）；随后只跑未完成任务、重跑 `synthesis` 与 `review`。默认最多 `MaxIterations=2` 轮审查（钳制 1～3），`minor` 单独存在时不阻止交付。
  - **上限、口吻约束与交付**：每轮用严重度加权分（blocker -40、major -15、minor -3）更新 `BestDraft/BestScore` 并同步保存该版本对应的 `BestUnresolvedIssues`。审查通过交付干净最佳正文；达到修订上限仍有 blocker/major 时交付当前最佳 `BestDraft` 并给出非模态 `NoticeText`（`ReviewCapNoticePrefix`）。纯输入会话直接把最终正文作为 assistant 气泡落库（有未解决问题时在聊天文本末尾附「未解决问题（已达修订上限）」）；绑定源选区会话再走原有 `RunAgentLoopAsync`，其 guidance 显式包含 `ExpansionVoiceInstruction` 与「最终写回口吻硬约束」（`apply_edit` 的 `content` 必须保持候选正文的笔记口吻、严禁改写报告/元叙述，未解决问题只能在普通回复里说明而不写进笔记正文），同时 `BuildTaskPhasePrompt`（任务 `content` 产物）、`SynthesizeDraftAsync`、Reviewer 提示与 `SendWorkflowPhaseAsync` system 均显式携带同一口吻契约，避免前面草稿正确、最后 `apply_edit` 阶段变成“原笔记……”口吻。模型只讨论预览则原样输出正文，预算异常未产正文时回退交付已审查的 `BestDraft`。正文始终只改编辑器缓冲区标 `*`，必须手动 `Ctrl+S` 写盘。**统一正文口吻总则**：输出即用户正在撰写的笔记正文、直接陈述知识；禁止元叙述/改写报告口吻（用户明确要求点评、版本比较或改写说明时例外），保持原意、限定条件、术语和技术准确性。
  - **Plan/Outline 独立编辑与阶段提示历史**：`ExpansionPlanRuntime.GetParallelWaves` 按拓扑依赖模拟推进计算并行层；`AddTasks/AdjustTasks` 在候选副本验证无环后才落库，保留无关任务状态与产物；`ApplyOutlineRevisionAsync`（或 `ExpansionPlanRuntime.ReplaceOutline`）只修改 Outline 结构与 `Revision`，不清空 Plan、不重跑已完成任务。完整工作流内部阶段 HTTP 调用不生成独立聊天气泡，请求消息由 `BuildChatMessages` 携带完整会话线性历史（经 `ToolCallHistorySanitizer` 保证配对），阶段上下文（phaseGuidance、当轮 ExpansionSpec 与有效参考上下文块、phaseUserPrompt）作为**新的尾部 user 消息**追加在完整会话历史之后（不改写最后一条历史 user 消息，也不写入 `Session.Messages`，由当次 `RequestHeaders.TrailingUserMessage` 持久化）；阶段产物持久化在 Plan/Outline/Workflow 快照中。内部阶段只提供 `ask_user` 工具，若模型调用则在当前 `ActiveStage` 暂停；手动停止生成时取消当前 HTTP，已完成任务产物保留，中断的 `running` 任务在初始化/恢复时由 `RecoverInterruptedTasks` 退回可调度状态。
- **ExpansionSpec/Plan/Outline 跨重启与历史持久化**：`ChatSessionData.ExpansionWorkflow`（`ExpansionWorkflowSnapshot`）聚合 `Spec/ExecutionMode/Plan/Outline/Review/CurrentDraft/BestDraft/BestScore/BestUnresolvedIssues/ActiveStage/ResearchNotes/SourceRecords`（`ExecutionMode` 支持 `lightweight/simplified-full/full`，`Normalize` 保留三者），同时通过便捷属性暴露 `ExpansionSpec/ExecutionMode/ExpansionPlan/ExpansionOutline/ExpansionReview`（`[JsonIgnore]`，实际序列化只走快照避免重复）。`ChatDatabaseStore.SaveSessionAsync` 单事务将其 JSON 写入 `chat_sessions.expansion_workflow_json`；读取时容错解析（快照 JSON 单独损坏时回退空工作流而不丢消息行）并规范化空集合/状态。所有字段经 `Clone` 深拷贝，随固定 `expansion` 行跨重启恢复，也随 `expansion-history:*` 归档、打开历史（重生成消息主键 ID）完整恢复。未答提问卡状态仍由消息列表推导：若暂停时 `ActiveStage` 为 `spec-clarification` 或工作流阶段名，重启后提交卡片会按 `ExecutionMode` 回到对应模式与阶段续跑（Full 如 `StageOutline` 跳过重做已完成 Plan；SimplifiedFull 在 `StageSynthesis` 已有草稿/清单时跳过已完成步骤，`StageReview` 按 `Review.ActionTaken` 决定是否还需整体修订而不重跑 Reviewer）；用户直接输入追问或编辑/重做截断历史时重置工作流快照，编辑重跑仍不回滚此前 `apply_edit` 文档写入并显示原重跑提示。
- **扩写历史记录**：扩写标题栏右侧历史图标按钮（`ExpansionHistoryButton`）切换内联历史列表（`ExpansionHistoryPanel`）。点击「新对话」（无需确认）或打开另一条历史时，非空当前会话自动归档到 `chat.db` 的 `chat_sessions` 中（ID 为 `expansion-history:<guid>`，复用原表不另建历史表；复制会话时重新生成消息 `Id` 以避免 `chat_messages.id` 全局主键冲突）；当前激活会话仍持久化在固定 `expansion` 行。从历史恢复后再次离开或切换时原地更新原历史行，无修改来回切换不产生重复条目。历史支持恢复后继续追问（保留引用来源快照、偏移、扩写方向、`ExpansionWorkflow` 中的 Spec/执行模式/Plan/Outline/Review/任务状态与产物、参考、`ToolCalls`/`ToolCallId`/回执元数据、`ReviewState` 审计状态与草稿；跨进程回执只读、未答提问卡与 `ActiveStage` 可继续作答恢复）及确认后单条删除；问答面板仍为单会话，不做历史列表。
- **便携与路径**：聊天/草稿/工作区中存 `SourceNoteRelativePath` 等相对路径，运行时拼接 `AppPaths.Root`；换目录后历史来源点击跳转与 `apply_edit` 目标源笔记解析必须仍指向新目录内 `notes/` 文件（回执卡跨进程只读）。
- **依赖注入与线程模型**：公共能力通过接口 + DI 注册（集中在 `Program.cs` 的 `BuildServiceProvider`），便于 fake 与回环服务器测试。UI 线程只处理界面状态和轻量操作；文件扫描、SHA-256 校验、ONNX 推理、向量扫描和网络 I/O 必须放后台线程/异步执行，不阻塞 UI。
- **Markdown 单栏预览跨模块契约**：Post-V1 已实现的完整产品、状态机、互链/图片、回环安全、JS 桥与宿主兜底契约统一见本文 **第 8 节**，验收证据见 [ACCEPTANCE_REPORT.md](ACCEPTANCE_REPORT.md) 第 19 节。
- **API 兼容细节**：Avalonia 12 的编辑器、剪贴板等真实 API 签名可在 [ACCEPTANCE_REPORT.md](ACCEPTANCE_REPORT.md) 及 Git tag `v1.0.0` 的 M0/M2/M5 报告中查阅；代码按 Avalonia 12 新 API（如剪贴板 `DataTransfer`）编写。

## 6. 测试、发布与验收规范

标准验证命令（Git Bash 先 `export PATH="/c/Program Files/dotnet:$PATH"`）：

```bash
dotnet restore MyNote.sln
dotnet build MyNote.sln -c Release
dotnet test MyNote.sln -c Release
```

- **测试纪律**：新增业务逻辑必须同步新增测试；不擅自删除无关测试或改宽既有断言。测试**绝不调用 Python**；网络客户端测试默认走本机回环服务器（`FakeHttpServer.cs` / `LoopbackChatServer.cs`）。Avalonia Headless UI 测试加入 `[Collection("AvaloniaUi")]`（定义见 `tests/MyNote.Tests/AvaloniaUiCollection.cs`，禁并行）。离线跑测试用 `--filter "Category!=OnlineModelDownload"` 排除唯一的真实联网用例（全量约 2～3 分钟）；无本地基准模型时可再加 `--filter "Category!=RequiresModel"`（正式验收不应跳过模型基准）。
- **真实联网下载用例**：`ModelDownloadServiceTests.RealModelDownload_FromModelScopeCommit_ToDevBaseline_ThenReusesWithoutNetwork`（`Category=OnlineModelDownload`）会从 ModelScope 真实下载约 95 MB 模型到仓库根 `models/bge-small-zh-v1.5/`，测试内会临时移走并恢复正式 `model.onnx`。
- **已知测试偶发（仅限指定时序断言）**：`SqliteIndexStoreTests.ParallelReaders_SeeImmutableConsistentSnapshots_AndIncrementalUpdateDoesNotReadDbBlobs` 不在 `AvaloniaUi` 集合中，会与其他非 UI 测试并行执行；全量跑 CPU/线程池繁忙时，25 轮数据库更新可能在后台 4 个读取线程首次被调度前完成并 `stop.Cancel()`，导致 `readerChecks > 0` 断言失败。仅当失败为该 `readerChecks > 0` 时序断言时，单独重跑该用例（通过即视为通过，无需重跑全量）：
  `dotnet test tests/MyNote.Tests -c Release --filter "FullyQualifiedName~SqliteIndexStoreTests.ParallelReaders_SeeImmutableConsistentSnapshots_AndIncrementalUpdateDoesNotReadDbBlobs"`。
  若失败来自 `invalidReads != 0`、快照内容/偏移一致性或增量 BLOB 重读断言，属于真实一致性/并发问题，必须排查代码，不得靠重跑放过。
- **跨盘硬链接限制**：`M6SettingsTests.RecheckModel_RealIntegrityCheck_...` 使用硬链接复用基准模型，硬链接不能跨磁盘卷，因此该用例临时目录放在测试输出目录（与仓库基准模型同卷）并在 `finally` 清理，不要改回 `Path.GetTempPath()`。
- **本地 Debug 调试启动**：运行根目录 `start-app.cmd`（执行 `dotnet build -c Debug`，将 `src/MyNote/bin/Debug/net10.0/win-x64/models` 目录联接 `mklink /J` 到仓库根 `models/` 后启动该输出目录下的 `MyNote.exe`；该目录下生成独立的 `notes/`、`data/`、`config/`）。不建议直接 `dotnet run`（会把运行数据写到 `bin/.../` 且找不到根目录模型）。
- **基准与校准**：BGE 基准测试要求 `input_ids` 与 `Fixtures/bge_baseline.json` 完全一致、余弦相似度 `> 0.999`；默认相似度阈值为工程校准值 `0.52`，校准记录存于 `Fixtures/retrieval_calibration/calibration_result.json`。
- **三层验收如实区分**：① 自动化单元/Headless/集成测试；② 发布 exe / zip 解压实测进程冒烟；③ 人工视觉/手感/中文输入法、无 .NET 干净物理机或 VM、真实收费 API 联调。未实际执行的第③类必须明确写“未验证（待用户手测）”及原因，不得用 Headless 或进程自动化冒充人工通过。当前尚未完成的验收项集中维护在 [ACCEPTANCE_REPORT.md](ACCEPTANCE_REPORT.md) 第 15 节。
- **干净分发 zip**：
  - 先执行 `dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote`，再执行 `py tools/package_m6_release.py`（或 `python`）。
  - zip 根目录直接包含 `MyNote.exe` 与全部运行时/原生 DLL（含 `Markdig.dll`、`Avalonia.Controls.WebView.dll`，不套外层 `MyNote/` 文件夹），含 `便携说明.txt`；便携说明注明需要系统 WebView2 Runtime 及 `data/webview2/` 用途。
  - zip 不含 `model.onnx`、个人 `notes/`/`data/`（含 `data/webview2/`）/`logs/`、含 API Key 的 `config/settings.json`、Python/`.py` 或测试/源码目录。
  - **注意**：打包脚本默认删除 `publish/MyNote/` 下的 `notes/trash/data/logs/config/models`，只能在干净的 publish 输出上执行；若 `publish/MyNote` 可能残留运行时数据，使用脚本新增的可选参数 `--publish-dir <隔离发布目录> --zip-path <隔离zip路径>` 打包，绝不清理装有用户数据的目录。区分干净分发 zip 与用户自己整个便携目录的“用户迁移包”（用户迁移时建议排除 `data/webview2` 缓存）。
- **发布冒烟**：`py tools/smoke_m6_publish.py` 在 `%TEMP%` 隔离目录实测 zip 结构、无系统 dotnet PATH/自包含启动、缺模型引导、手动放置模型、离线检索、回环问答/扩写、草稿强杀恢复、跨路径迁移与 NTFS 只读 ACL 弹窗，结束后自清理临时目录。若仓库与系统 `%TEMP%` 不同卷，须先把 `TEMP`/`TMP` 指向仓库同卷的隔离目录（例如 `publish/smoke-temp`），否则模型硬链接会触发 WinError 17；Windows 8.3 短路径与长路径比较用 `os.path.realpath` 归一，进入主界面以常驻 `ActivityNotesButton` 判定并等待初次模型检查释放复检按钮。
- **安全**：日志、测试输出、Git 提交和 zip 中不得包含完整 API Key / `Authorization` 头；便携目录迁移说明中如实提示 `settings.json` 含明文 Key。

## 7. V1 范围外清单（未经用户明确要求不得加入）

- macOS / Linux 适配、`.app` 打包、签名公证；网盘/多设备同步、外部文件运行期实时监听与冲突合并（外部改动在下次启动扫描同步）。
- 自定义数据根目录；笔记正文自动保存（草稿缓存防抖落盘除外）；退出整个 App 时因未保存内容弹窗确认。
- 左右分栏 Markdown 预览、独立预览 Tab、边打字边实时刷新的防抖预览、AI 问答/扩写气泡 Markdown 渲染；笔记内标题 `#` 锚点滚动定位；Mermaid 图形化排版、数学公式真排版（KaTeX/MathJax）、网络图片自动加载、原始 HTML/JS 执行、SVG 图片加载；`[[双链]]`、图片插入/粘贴。笔记单栏预览、预览内 highlight.js 代码高亮、本地白名单图片与 Markdig/WebView 已在 Post-V1 按用户明确要求解禁。
- 深色/浅色主题切换（固定浅色暖纸主题）；多语言切换与本地化资源框架。
- 标签、收藏、置顶、移动到其他文件夹、复制笔记；回收站恢复界面（用户可自行到 `trash/` 取回文件）。
- 选中编辑器文字“只查相关笔记、不调 AI”的独立动作 B（只做搜索框手动关键词/语义搜索）。
- 扩写自动加“AI 扩写”标记、分隔线或格式包装；问答气泡内的直接写回按钮（问答气泡仍只有复制/重新生成）；扩写气泡上的“重新生成”按钮或恢复扩写手动写回四按钮（重做首轮走输入区按钮或首轮编辑）。原生 `ask_user` 提问卡与 `apply_edit` 回执卡使用原生 Avalonia 控件呈现交互与元数据，不属于 Markdown 渲染。
- 上下文自动截断、90% 阈值摘要压缩（工具循环里的 `ToolCallHistorySanitizer` 补齐/剔除孤儿与成对截断属于协议配对修复，不是内容压缩；工具结果 `role=tool` 作为完整历史保留）；先调 LLM 改写检索词的查询改写。
- 问答多会话列表/切换/重命名、`<1/2>` 分支保留；从服务端 `/models` 拉取模型列表按钮；自动盲测参数并强依赖探测结果。
- 把 Python 运行时或 `.py` 脚本打包进 App 或在 App/测试运行期调用 Python。


---

## 8. Markdown 单栏预览完整契约

本节承接原 Post-V1 预览定稿规格中的长期有效契约（原 `docs/MARKDOWN_PREVIEW_SPEC.md` 已合并移除；过程稿与里程碑拆分可在 Git 提交 `71e1c49` 中查阅）。该特性已实现，并通过第①层自动化测试与第②层 Win11 发布包/真实 WebView2 进程验证；验收证据见 [ACCEPTANCE_REPORT.md](ACCEPTANCE_REPORT.md) 第 19 节，待手测项见其第 15 节第 11 条。

### 8.1 范围、依赖与资源打包

- **目标与平台**：当前交付 Windows 11 x64（WebView2）；预览 HTML/CSS/JS 层架构兼容未来 macOS `WKWebView`（代码在非 Windows 分支不设置 WebView2 专属参数，保留 `webkit.messageHandlers` 桥兜底，但 **Mac 真机未验证**）。本特性不面向 Linux 做 WebView 适配或承诺，整个 App 的 macOS 移植属于后续独立工程。
- **解禁与边界**：用户仅解禁**笔记 Tab 内单栏、按需、只读预览**。Mermaid 图形化、数学公式真排版（不启用 Markdig Mathematics）、网络图片自动加载、原始 HTML/JS 执行、SVG 图片、左右分栏、独立预览 Tab、打字实时防抖刷新、AI 气泡 Markdown 渲染、笔记内 `#` 标题锚点滚动定位仍不做（完整清单见第 7 节）。
- **锁定依赖**：`Markdig 1.3.2`（MIT）与 `Avalonia.Controls.WebView 12.1.2`（官方 MIT，`NativeWebView`）。后者 nuspec 仅依赖 `Avalonia >=12.0.0`（实际解析 `12.2.2`），**严禁误装**付费的 `Avalonia.Controls.Markdown` 或引入 `AvaloniaUI.Licensing`。项目需保持 `<BuiltInComInteropSupport>true</BuiltInComInteropSupport>` 且非 NativeAOT 发布（Windows WebView2 COM 互操作需要）。
- **代码高亮**：本地内嵌 `highlight.js 11.13.0` 官方 common 构建 `highlight.min.js`（来源 `highlightjs/cdn-release` tag `11.13.0`，SHA-256 `06304a5de1d3fa5b5d4029e6036b083d061e9f023f27e1ee9cc03a504fa92aba`，许可证 **BSD-3-Clause**，全文在 `src/MyNote/Assets/MarkdownPreview/highlightjs.LICENSE.txt`），不走 CDN、不访问外网。
- **静态资源打包方式**：`shell.html`、`style.css`、`preview.js`、`highlight.min.js` 以 `<EmbeddedResource>` 固定 `LogicalName`（`MyNote.MarkdownPreview.*`）内嵌在 `MyNote.dll`，由回环服务用**硬编码字典**映射 `Assembly.GetManifestResourceStream` 读取，不映射调用方传入的资源路径。**不要**改用 `AssetLoader` 在后台 HTTP 线程读资源（非 UI 线程无定位器会抛 `InvalidOperationException`）。
- **发布核对**：自包含 `win-x64` 发布与 zip 根直接包含 `Avalonia.Controls.WebView.dll` 与 `Markdig.dll`（`package_m6_release.py` 已断言），不含付费 Markdown/Licensing 包、松散 `av-webview.mjs`（仅浏览器 iframe 后端用）、`.py` 或 `data/webview2/`；预览 4 个静态文件内嵌于 `MyNote.dll`，发布目录无散落静态文件。便携说明需注明系统 WebView2 Runtime 依赖与 `data\webview2\` 用途。

### 8.2 入口、工具栏、快捷键与打开入口

- **Tab 状态**：每个 `EditorTabViewModel` 独立持有 `IsPreviewMode`（默认 `false`，仅存内存不持久化，不写会话快照/`settings.json`，重启恢复出的 Tab 一律编辑态）。`IsEditorContentVisible` / `IsPreviewContentVisible` 控制同一编辑区 `TextEditor` 与叠放在其上层的共享 `MarkdownPreviewPresenter` 互斥显示。
- **工具栏**：`FormattingToolbar` 为固定 **45px** 高、不换行的三列 `Grid`（左 `SaveActiveButton` 保存、中间原 11 项格式化按钮组、右 `Auto` 列 `PreviewModeToggleButton`）。切换按钮图标+文字（编辑态「预览」、预览态「返回编辑」），固定 `AutomationId="PreviewModeToggleButton"`，Automation Name 与可见文案一致并带 Tooltip。预览态保存按钮**可见可用**，格式化按钮 `IsVisible=false`；无打开 Tab（`HasNoTabs`）时切换按钮隐藏。切换前后工具栏外框高度与上下边线不跳动。
- **快捷键**：
  - `Ctrl+E`（严格仅 Ctrl，排除 Shift/Alt）在编辑/预览间双向幂等切换，统一走 `SetPreviewModeAsync(tab, target)`（内部不自行翻转两次）。
  - `Ctrl+S` 在预览态照常 UTF-8 写盘、清 `*`、按原规则清草稿、后台更新索引；不改变缓冲区文本，**不触发预览重新生成 HTML**。
  - `Ctrl+B` 收起/展开左侧栏，不改变任何 Tab 的 `IsPreviewMode`，侧栏收起/拖宽不销毁编辑器与预览状态。
  - `Ctrl+Shift+V` 预览绝不占用；因 AvaloniaEdit 12.0.0 默认只绑 `Ctrl+V`，已在每个 `TextEditor.KeyBindings` 显式添加 `Ctrl+Shift+V` 纯文本剪贴板粘贴（读纯文本、单 `UndoStack` 组替换选区、不经过 HTML/富文本）。
  - 预览内 `Ctrl+C` 完全不拦截，走浏览器原生跨段落复制；代码侧辅助复制可用 `TryGetCommandManager().Copy()`，主路径靠原生复制。
- **快捷键单通道（Win11 实测硬契约）**：`NativeWebView`（12.1.2）内部 `WithInputOnInput` 会把 WebView2 键盘输入重定向为 Avalonia `KeyDownEvent` 隧穿/冒泡到 `MainWindow`，同时页面 JS `keydown` 也会触发。必须同时满足：
  1. `MainWindow.OnWindowKeyDownTunnel` 首行判断 `IsPreviewWebViewKeySource(e.Source)`（来源位于 `NativeWebView`、`MarkdownPreviewPresenter` 及其视觉祖先/后代链内）：命中则**立即 `return`，不置 `Handled`、不执行命令**；预览 WebView 内的 `Ctrl+E`/`Ctrl+S`/`Ctrl+B` 只由页面 JS 桥处理。
  2. `preview.js` 在捕获阶段注册 `keydown`：仅当 `ctrlKey && !altKey && !metaKey && !shiftKey` 且键为 `e`/`s`/`b` 时 `preventDefault()` + `stopPropagation()`，忽略 `e.repeat`，发送 `{"type":"shortcut","action":"togglePreview"|"save"|"toggleLeftPanel"}`。
  3. 编辑器/其他 Avalonia 控件焦点下由窗口隧道处理（`Ctrl+E` 排除 Shift/Alt 并置 `Handled=true`）。
  4. C# `HandlePreviewShortcutAsync` 内置 `MarkdownPreviewShortcutFilter`（200ms 同 action 窗口去重），并校验来源 Tab 状态；重复桥接 `togglePreview` 只能生效一次。
- **打开入口回编辑态**：`OpenNoteAsync(string notePath, CancellationToken cancellationToken = default, bool ensureEditMode = true)` 与 `OpenNoteAndSelectAsync` 默认 `ensureEditMode: true`——目标未打开则新建编辑态 Tab；已存在且在预览态则复用原 Tab（不重复入 `Tabs`），先切回编辑态再执行原有 Selection 定位/聚焦（搜索结果偏移→行号→原文回退逻辑不变，选中持续保留供 `Ctrl+C`）。使用 `ensureEditMode: true` 的调用点：左侧笔记列表（含新建后打开）、关键词内容命中与纯文件名分支、语义搜索 `OpenSemanticResultAsync`、问答/扩写参考定位 `OpenReferenceAsync`、预览 `.md` 互链。例外：① `apply_edit` 自动重开关闭的源 Tab（`ExpansionEditService`）传 `ensureEditMode: false`，后台语义重开不强改预览模式；② 用户直接点 Tab 标签走 `SelectTab`，保留各 Tab 自身 `IsPreviewMode` 并在切回预览 Tab 时触发快照/图片检查。脏 Tab 关闭三按钮、带 `*` 重命名拦截、删除移 `trash/` 规则不变。

### 8.3 数据源、快照去重与异步状态机（无防抖）

- **数据源与只读边界**：预览读取所属 Tab 的 `TextEditor.Document` 缓冲区文本（与 `*` 同源），不直接读磁盘文件作为预览源；不写 `.md`、不清 `*`、不改草稿缓存或其 `generation`、不触发索引更新。外部文件变动/缺失仍按既有缓冲区与草稿恢复契约处理。
- **触发时机与禁防抖**：**严禁引入预览防抖 `DispatcherTimer` / `Task.Delay`**。只在三种情况触发「检查是否需要生成预览」：① 用户主动切入预览态；② 预览态 Tab 重新成为激活 Tab；③ 预览态期间缓冲区被程序逻辑改写（如 `apply_edit`、外部变动重载）。
- **文本快照比对**：Tab 内存保存 `LastRenderedSourceText`（上次成功生成 HTML 的文本）。比对先比 `Length`，相等再 `string.Equals(current, snapshot, StringComparison.Ordinal)`；**禁止用磁盘 mtime 判断未变更**（未保存 `*` 修改不改磁盘 mtime）。
- **文本版本 / 上屏归属 / 图片指纹分离**：
  - Tab 侧字段：`LastRenderedSourceText`、`CachedBodyHtml`、`GeneratedHtmlVersion`（每次生成新 HTML 单调 +1）、`LastRenderedImageFingerprint`、`PreviewScrollTop`（全部仅内存）。
  - Presenter 侧字段：`CurrentTabId` 与 `CurrentHtmlVersion`（仅 `UpdateBodyAsync` 真正上屏成功后才更新，失败保持旧值）及 JS 内 `currentTabId`（滚动上报携带）。
  - 本地 `<img>` 带 `data-mynote-img="1"`，`ComputeImageFingerprint` 按各图片文件 `mtimeUtc` 与长度计算指纹。
- **单共享 WebView 行为矩阵**（全应用恒为 1 个预览 WebView，不为每 Tab 各建常驻实例）：

| 场景 | 行为 |
|---|---|
| 目标预览 Tab 的文本快照未变，且共享视图正显示该 Tab 该版本 | 若图片指纹也未变则**零视图调用**（不解析、不调 `UpdateBody`、连 `EnsurePageLoadedAsync` 也不调），DOM、滚动与选区原样保留；若图片指纹变了，仅调 `RefreshImagesAsync` 由 JS 改现有 `<img>` 的 `src` 查询参数 `iv`（不换 DOM、不重跑 Markdig、保留选区，图片响应带 `no-cache`） |
| 共享视图已被别的预览 Tab 占用，但目标 Tab 文本快照未变 | **不重跑 Markdig**，直接重灌本 Tab `CachedBodyHtml`（附最新图片 `iv`）并恢复本 Tab `PreviewScrollTop`（钳制在可滚动范围） |
| 目标 Tab 快照变化或首次预览 | `Task.Run` 后台线程跑 Markdig → 更新 `CachedBodyHtml`/`LastRenderedSourceText`/`GeneratedHtmlVersion` → 推送视图并恢复滚动位置 |

- **异步防旧与失败重试**：每 Tab 用 `PreviewRenderGate` 串行化渲染检查；后台 Markdig 完成后回 UI 线程复读当前缓冲区文本，若解析期间快照又变则不推送旧 HTML 而重新检查（最多连续收敛 5 次，溢出合并到下一次 Background 检查）。若该 Tab 已非激活预览 Tab（`SelectedTab != tab` 或 `IsPreviewMode == false`），只更新自身缓存，**绝不推送共享 WebView**。HTML 已生成但 `UpdateBodyAsync` 返回 false 时，缓存与 `LastRenderedSourceText` 已保留而 `CurrentHtmlVersion != GeneratedHtmlVersion`，再次进入预览直接复用缓存 HTML 重推，不重跑 Markdig。
- **与脏标记/草稿回调解耦**：预览态 `TextChanged` 用 `AttachTab` 中的独立订阅，第一行 `if (!tab.IsPreviewMode) return;`，只做 `tab.PreviewDirty = true` 与合并投递；绝不改动 `EditorTabViewModel` 原有 `_suppressDirty` 脏标记或 `WorkspaceViewModel` 草稿防抖回调。`apply_edit` 写入（`ApplyDocumentEdits`）与回执撤销（`UndoReceiptAsync`）的多项 `Document.Replace` 包在 `_workspace.BeginPreviewUpdateBatch()` 中；批次结束或单次 `TextChanged` 通过 `tab.PreviewCheckQueued` 合并投递到 `DispatcherPriority.Background` 做**一次**检查（JS 滚动上报自身的节流不属于正文解析防抖）。

### 8.4 视觉排版、Markdig 配置与代码高亮

- **暖纸排版**：CSS 变量与 `Themes/SolarizedLight.axaml` 协调（背景 `#FAF8F2`、标题 `#1B6BAB`、正文 `#3E4C52`、加粗 `#22323A`、斜体 `#6B5B45`、行内代码 `#B34738`、引用 `#5A7A74`、链接 `#1F74B8`）。`<main class="markdown-body">` 外层 `max-width: 860px; margin: 0 auto;`；正文字体栈 `-apple-system, BlinkMacSystemFont, "Segoe UI", "Microsoft YaHei", "PingFang SC", sans-serif`（约 `15px`、行高约 `1.6`），代码等宽栈 `Consolas, "Cascadia Code", "SF Mono", Menlo, monospace`。表格表头浅暖底、细分隔线、单元格 `overflow-wrap: anywhere` 并包 `.table-scroll`（`overflow-x: auto`）防撑爆。图片 `max-width: 100%; height: auto;`，失败显示占位。
- **语法支持矩阵**：

| 元素 | 行为 |
|---|---|
| 标题 H1～H6、段落、粗/斜体、引用块、有序/无序/嵌套列表、分割线、行内代码 | 标准渲染，暖纸配色 |
| 删除线 | 支持（仅开 `EmphasisExtraOptions.Strikethrough`） |
| 任务列表 `- [x]` / `- [ ]` | 渲染 `disabled` 只读复选框，点击不回写缓冲区 |
| 围栏代码块 | highlight.js 本地高亮 + 语言标签 + 「复制代码」；无语言/未知语言回退纯文本 |
| 超链接、GFM 管道表格 | 支持（链接规则见 8.5） |
| 脚注 `[^label]` | 支持（`UseFootnotes()`）；正文渲染在 `.footnotes`，`#fn:`/`#fnref:` 点击按当前笔记 `#` 规则提示不定位 |
| 本地图片 / 网络图片 | 白名单本地图（见 8.5） / 不加载，输出 `<span class="image-placeholder">[网络图片] 替代文字</span>` |
| 数学公式 `$...$` / 原始 HTML / Mermaid 块 | 原样文本 / `.DisableHtml()` 转义纯文本 / 按普通代码块渲染（不画图） |

- **Markdig 管道硬约束**：静态单例 `MarkdownPipeline`（线程安全，解析在调用方 `Task.Run` 后台执行）。**禁止直接用 `UseAdvancedExtensions()`**（会带入 Mathematics 等）；显式用 CommonMark 默认管道 + `UsePipeTables()` + `UseTaskLists()` + `UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)`（不要无参重载以免附带下标/上标/高亮）+ `UseAutoLinks()` + `UseFootnotes()` + `.DisableHtml()`。
- **自定义渲染器与 DOM**：用 Markdig 自定义渲染器扩展（`ReplaceOrAdd<CodeBlockRenderer>`、自定义链接/图片内联渲染器、`ObjectWriteBefore/After` 包 `.table-scroll`），**禁止靠正则替换 HTML 字符串**。代码块结构：`<div class="code-block">` → `<div class="code-header">`（语言名 `<span>` + `<button type="button" class="copy-code">复制代码</button>`）+ `<pre><code class="language-xxx">转义代码</code></pre>`。语言标签取 info string 首词，class 仅允许 `[A-Za-z0-9_+#.-]` 字符（非法语言 class 忽略但显示原标签），源码 HTML 编码。
- **复制代码与划选**：事件绑定用 document 级事件委托（匹配 `.copy-code` 与 `a`），重设 `innerHTML` 后无需重绑。点击复制按钮读取 `<code>` 纯文本（`textContent`，不含围栏/语言标签/行号），经桥发给 C# 调现有 `IClipboardService.SetTextAsync` 写剪贴板（**不用** `navigator.clipboard` 避免权限弹窗）；成功后按钮立即变「已复制」，约 `1.5s` 恢复「复制代码」；C# 写剪贴板异常时状态栏非模态提示、日志只记异常类型。

### 8.5 链接、`.md` 互链与本地图片

- **外链与三重防跳走**：仅放行 `http://`、`https://`（大小写不敏感），交 `IExternalLinkOpener` 用系统默认浏览器打开（`Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })`）。其余协议（`javascript:`、`data:`、`file:`、`mailto:`）及 `//host/path` 网络路径不导航，状态栏提示「仅支持打开 http/https 外部链接」。页面自身绝不跳走：
  1. `preview.js` 捕获阶段委托拦截所有 `<a>`：`e.preventDefault(); e.stopPropagation();`，用 `getAttribute("href")` 取**原始**目标（避免被解析成回环 origin 绝对 URL）发桥消息；`NavigationStarted` 除骨架页首次/必要加载地址外一律 `Cancel = true`（回环 origin 目标只拦截不转发）；`NewWindowRequested` 一律 `Handled = true` 交统一链接处理器。
  2. `http/https` 即使以 `.md` 结尾也按外链外开，预览页 URL 不变。
- **本地 `.md` 解析规则**：
  - 相对路径以当前预览源笔记所在目录为基准（支持 `../` 与正反斜杠规范化）；**单个 `/` 开头按 `notes/` 根目录解释**（如 `/2026-11/c.md` → `<exe>/notes/2026-11/c.md`；不支持 `/notes/` 前缀写法，不映射盘根；`//` 拒绝）。
  - 处理顺序：先剥离 `#fragment`、再剥离 `?query`（避免把 `%23` 编码文件名里的 `#` 误当 fragment），再做一次 `Uri.UnescapeDataString` 解码（中文、`%20` 空格）。本地 query 不作为文件名字符查找。
  - 当前笔记内锚点：原始 `href` trim 后以 `#` 开头（含 `#fn:`/`#fnref:` 或纯 `#`）→ **不跳转、不切编辑态、不调 Presenter、不碰 DOM**，只给状态栏非模态提示「暂不支持笔记内标题定位」。跨笔记 `.md#fragment` 只剥掉 fragment 定位打开目标文件，不做目标内标题滚动。
  - 安全底线：`Path.GetFullPath` 后必须在 `AppPaths.NotesDirectory` 目录前缀内（防同前缀目录欺骗，不能逃逸到 `trash/`、`config/`），扩展 `.md`（不区分大小写），`File.Exists` 为真；解码后含 `:` 或 NUL、盘符绝对路径、越界、非 `.md` 或不存在一律拒绝，状态栏提示 `链接目标笔记不存在或不在笔记库内：{显示文本}`，不弹模态框、不自动建文件、不开 Tab。
- **本地图片规则**：
  - 仅支持相对当前源 `.md` 所在目录的相对路径（支持正/反斜杠与一次 URL 解码）；解析后 `Path.GetFullPath` 必须在 `AppPaths.NotesDirectory` 内，且剥离 `#fragment` 与 `?query` 后扩展名属于 `.png`、`.jpg`、`.jpeg`、`.gif`、`.webp`、`.bmp`（大小写不敏感）。
  - **禁止**：绝对盘符路径、**以 `/` 或 `\` 开头的根路径图片**（`/` 根形式只对 `.md` 互链开放，图片不开放）、`file:///`、越界逃逸 `notes/`、`.svg`/`.ico` 等非白名单扩展。违规或越界不输出本地图片地址，输出失败占位（含转义后的 alt）。
  - 正常输出 `<img src="回环/image?src=..." alt="..." loading="lazy">`；404、读取或解码失败由 JS `error` 捕获阶段监听替换为占位元素（保留 alt 文本、防重复触发），不中断其余内容渲染。

### 8.6 分层、回环服务安全与页面 / 消息桥协议

- **四层解耦**（VM 不直接依赖 WebView 控件，单测用记录型 Fake Presenter）：
  1. `IMarkdownPreviewHtmlRenderer`（`MarkdownPreviewHtmlRenderer`，Services 纯 C#）：静态管道，接口 `RenderBodyHtml(markdownText, sourceNoteDirectory, loopbackBaseUrl = null)`；纯内存计算，不碰 WebView、不写文件、不访问外网。
  2. `IMarkdownPreviewLoopbackServer`（`MarkdownPreviewLoopbackServer`，Services 纯 C# `HttpListener`，DI 单例 + `IDisposable`）：**懒启动**（首次有 Tab 进入预览才启动，进程内全局仅 1 个，模型未就绪/未进预览前不启动），暴露基址 `http://127.0.0.1:<port>/<token>/`；随 `Program.Main` 的 `using ServiceProvider` 在退出时停止并释放。
  3. `IMarkdownPreviewPresenter`（真实实现 `Views/MarkdownPreviewPresenter.axaml(.cs)`，管理全局唯一共享 `NativeWebView`）：懒初始化宿主（首次进预览才创建，主窗口启动与模型缺失时不碰 WebView2），骨架页加载一次，提供 `UpdateBodyAsync` / `RefreshImagesAsync` 等接口与 `CurrentTabId`/`CurrentHtmlVersion` 归属记录，转发桥事件。
  4. `EditorTabViewModel` / `WorkspaceViewModel`（状态与规则源，`WorkspaceViewModel.Preview.cs`）：持有内存预览字段与 `SetPreviewModeAsync` 等幂等方法；`IExternalLinkOpener` 同为 DI 单例。`Program.cs` 注入依赖，模型缺失时构建 DI 或首次切预览也不触发 ONNX 加载。

- **回环服务安全底线**：
  1. **绑定**：仅 `IPAddress.Loopback`（`127.0.0.1`），禁止 `0.0.0.0`/`+`/局域网地址。**非管理员 `HttpListener` 前缀不能写 `http://127.0.0.1:0/`**（会抛 `HttpListenerException (87)`）；正确做法是先用 `TcpListener(IPAddress.Loopback, 0)` 申请临时空闲端口并立即释放，再用显式端口 `http://127.0.0.1:<port>/` 启动 `HttpListener`，端口冲突最多重试 15 个候选端口（无需 URL ACL 或管理员权限）。
  2. **随机 token**：每次启动生成 128 位随机十六进制 token，所有合法路由位于 `/<token>/` 下；URL 解码后首段不等于 token 一律 `404`。
  3. **方法**：仅允许 `GET`，其余一律 `405 Method Not Allowed`。
  4. **防路径穿越**：路径段先 `Uri.UnescapeDataString`（必要时二次检查编码绕过），拒绝 `..`、盘符 `:`、反斜杠 `\`、斜杠混入段、空字节或规范化越界；绝不把原始请求路径直接拼成磁盘文件路径读取。
  5. **固定路由白名单**：`/<token>/page`（骨架 HTML）、`/<token>/assets/{style.css,preview.js,highlight.min.js}`（内嵌资源固定映射）、`/<token>/image?src=<notes相对图片路径>`（单一 `src` 参数 URL 编码一次、服务端只解码一次；`Path.GetFullPath` 必须以笔记根目录加分隔符为前缀、扩展在白名单 6 种位图内、普通文件存在可读才返回字节与对应只读 MIME `image/png|jpeg|gif|webp|bmp`，否则 `404`/`403`——从服务端硬保证 `settings.json`、`data/*.db`、`trash/` 及任意磁盘文件读不出）。
  6. **缓存**：HTML 与图片 `Cache-Control: no-cache`，保证同名图片更新后能看到新图。
  7. **日志脱敏**：只记启动/停止、端口、异常类型/状态码；不记笔记内容、返回正文/图片字节或任何 Key。
  8. **严格 CSP**（响应头与 `<meta>` 双下发）：`default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'`（`'unsafe-inline'` 仅用于表格 `text-align` 等样式，脚本无内联、无 `unsafe-eval`；骨架页从回环 origin 加载使 `'self'` 匹配）。
  9. **无 CORS**：不输出 `Access-Control-Allow-Origin` 等跨域放行头，靠同源策略阻止外部网页读取本地内容。
  10. **生命周期**：退出后回环端口关闭、本应用拉起的 WebView2 子进程无残留孤儿进程。

- **骨架页、DOM 更新与滚动**：骨架页通过 `Navigate` 只加载一次 `http://127.0.0.1:<port>/<token>/page`（首次或内部异常恢复时重载），正文更新不走 `NavigateToString` 整页重载。`<body>` 固定为 `<main id="content" class="markdown-body"></main>`。`preview.js` 暴露 `window.mynotePreview.updateBody(htmlString, scrollTopNumber?)`：未显式传 `scrollTopNumber` 时先记当前 `window.scrollY`，写 `#content.innerHTML`，对新增且未带 `data-highlighted` 的 `pre code` 逐个 `hljs.highlightElement(el)`，在 `requestAnimationFrame` 中把滚动位置恢复并钳制到 `[0, document.documentElement.scrollHeight - innerHeight]`。页面 `scroll` 事件节流约 **180ms** 上报 `scrollTop`（C# 写对应 Tab 纯内存 `PreviewScrollTop`，忽略非当前 `CurrentTabId` 或非激活预览 Tab 的迟到更新）。
- **JS ↔ C# 桥**：桌面 WebView2 由包内 `WebViewHelper.BuildInvokeCSharpActionScript` 在文档创建时注入全局 `invokeCSharpAction`（内部调 `chrome.webview.postMessage`，`WebMessageReceived.Body` 直接是 JSON 字符串，与 `<script src>` 先后顺序无关）。统一由 `preview.js` 的唯一 `sendToHost(obj)` 优先调 `invokeCSharpAction(JSON.stringify(obj))`（保留 `chrome.webview.postMessage` 与 macOS `webkit.messageHandlers.postAvWebViewMessage` 兜底），业务代码不直接碰桥函数。统一经 `MarkdownPreviewBridgeMessageParser.TryParse` 校验 JSON 与 `type` 白名单、长度上限（单信封 **1 MB**，超限忽略并记一条脱敏 Warn）：
  - `openLink`（`href` 上限 8,192 字符，`label` 供错误提示）
  - `copyCode`（`code` 上限 200,000 字符，JS 与 C# 双重防御）
  - `shortcut`（`action` 白名单 `togglePreview`/`save`/`toggleLeftPanel`，白名单外丢弃）
  - `scroll`（`scrollTop` + `tabId`）

  C# 收到消息后一律回 `Dispatcher.UIThread.InvokeAsync` 分发并校验来源 Tab 仍是当前激活预览 Tab；异步互链打开做好并发防重入与目标状态校验（如打开期间 Tab 已关闭则放弃定位）。

### 8.7 宿主选型、环境参数、测试隔离与缺运行时兜底

- **宿主选型**：公开 `NativeWebView` 默认原生 HWND 宿主（Windows 下 `ExperimentalOffscreen = false`）+ `AdapterPreference = [WebViewAdapterType.WebView2]`。`NativeWebViewCompositorHost` 是 `internal` 不能直接实例化；不选离屏 `ExperimentalOffscreen = true` 是因为它内部用未文档化 `CompositionCapture` 测试接口 + CPU 位图拷贝（源码自带 resize TODO）且 `WebView2CompAdapter.KeyInput` 是桩实现。默认 `WebViewAdapter.WindowsDefaultOrder` 为 `[WebView2, WebView1]`，**必须显式设 `AdapterPreference` 只含 WebView2**，防止 WebView2 不可用时静默回退旧 WebView1 绕过 `UserDataFolder` 与兜底契约。
- **清单与常驻显隐**：原生 HWND 宿主依赖 [app.manifest](../src/MyNote/app.manifest) 的 `supportedOS` Win10/11 GUID `{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}`（不可删，否则 `NativeControlHost` 抛 `Unable to create child window for native control host`）。`NativeWebView` 从视觉树移除会销毁底层适配器（除非 `BeginReparenting`），因此全局唯一 `MarkdownPreviewPresenter` **常驻在编辑区 `Grid` 中仅用 `IsVisible` 控制显隐**，不随 Tab 切换重建（原生模式 `IsVisible=false` 完全隐藏、不遮挡编辑器，Avalonia Flyout/弹层显示在预览上方）。
- **WebView2 环境参数**：订阅 `EnvironmentRequested`，Windows 下对 `WindowsWebView2EnvironmentRequestedEventArgs wv2`（命名空间 `Avalonia.Platform`）设置 `wv2.UserDataFolder = Path.Combine(appPaths.DataDirectory, "webview2")`、`wv2.Language = "zh-CN"`、`e.EnableDevTools = false`（仅开发调试临时开启）；非 Windows 不强转 `wv2`，走 `AppleWKWebViewEnvironmentRequestedEventArgs` 默认分支。
- **缺 WebView2 Runtime / 初始化失败兜底**：结合 `WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebView2)`（`DetailedWebViewAdapterInfo.IsInstalled/IsSupported`）、`AdapterCreated`/`AdapterDestroyed`/`NavigationCompleted(IsSuccess)`/`ProcessTerminated` 与 **15 秒一次性初始化看门狗**（仅用于首次环境初始化兜底，不是正文防抖），以及页面脚本就绪前的待发缓存（在 `NavigationCompleted` 后推送）。失败时在预览区隐藏 WebView 并显示中文非模态面板（文案「Markdown 预览不可用：未检测到可用的 WebView2 运行时或初始化失败，可继续使用纯文本编辑与 Ctrl+S 保存。」+「返回编辑」按钮）；工具栏切换按钮与 `Ctrl+E` 同样随时可回编辑态，绝不崩溃或阻塞 `StartupInitializer` 启动。
- **测试与原型验证纪律**：预览逻辑测试用 Fake `IMarkdownPreviewPresenter` 断言 Markdig/`UpdateBody` 调用次数与状态迁移（覆盖零 DOM 重绘、被占重灌缓存、打字零触发、`apply_edit` 批量只渲染一次、回执撤销一次、图片更新仅刷图、上屏失败缓存重试、跨 Tab 慢渲染不覆盖、模型缺失 DI 隔离、缺运行时兜底与快捷键单通道）；回环安全用真实本机 HTTP 测试（错 token `404`、非 GET `405`、`%2e%2e%2f` 等编码穿越非 200、读不到 `.md`/`.db`/`settings.json`/`.svg`、白名单 PNG 200 且字节一致）。预览自动化测试与进程验收结果见 [ACCEPTANCE_REPORT.md](ACCEPTANCE_REPORT.md) 第 19 节。
