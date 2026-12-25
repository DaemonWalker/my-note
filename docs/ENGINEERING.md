# MyNote 工程与界面契约

本文件是项目当前有效的工程、架构、UI 与验收规范，整合了原 `specs/README.md` 及各里程碑式样书中的长期有效约束。

相关文档：

- AI 协作入口与命令速查：[AGENTS.md](../AGENTS.md)
- 产品需求与技术定案（切片、检索、LLM、草稿等细则）：[REQUIREMENTS.md](REQUIREMENTS.md)
- V1 总验收证据、未验证项与发布实测记录：[V1_ACCEPTANCE_REPORT.md](V1_ACCEPTANCE_REPORT.md)
- 已删除的 M0～M6 里程碑式样书与 M0～M5 过程验收报告，可从 Git tag `v1.0.0` 完整取回。

## 1. 冲突优先级与当前状态

M0～M6 已完成，发布基线 tag 为 `v1.0.0`。后续改动按以下优先级处理冲突：

1. 用户当前明确指示；
2. 当前代码与测试的实际行为，以及本文件的工程与 UI 契约；
3. [REQUIREMENTS.md](REQUIREMENTS.md) 的定案章节（第 2、5.8、7、9 节）；
4. [V1_ACCEPTANCE_REPORT.md](V1_ACCEPTANCE_REPORT.md) 与 Git tag `v1.0.0` 中的历史式样书/报告。

不要根据历史文档中的“尚未开始编码”或早期 UI 表述回退现有实现。

## 2. 全局不可变约束

- **平台与运行时**：仅支持 Windows x64；`TargetFramework = net10.0`；`global.json` 固定 SDK `11.0.100`（`rollForward: latestPatch`，用 SDK 11 编译 `net10.0`）。发布为 .NET 10 自包含 `win-x64` 目录与 zip，目标机器无需安装 .NET。
- **锁定包版本**：Avalonia 系列 `12.2.2`、AvaloniaEdit `12.0.0`、`Microsoft.Data.Sqlite` `10.0.16`、`Microsoft.ML.OnnxRuntime` `1.32.0`、`Microsoft.ML.Tokenizers` `3.0.0`、xUnit v3。升级包版本须单独评估并跑全量测试。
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
- **编辑器文本与着色**：笔记编辑仍是 AvaloniaEdit 纯文本编辑，**启用内置 Markdown 语法着色**（`Views/MarkdownHighlighting.cs` 自定义暖纸配色）；**不做** Markdown 渲染预览、分栏预览、代码块语言内高亮、WebView 或第三方 Markdown 渲染库。
- **AI 气泡**：使用 `SelectableTextBlock` 原样纯文本显示模型输出（`**`、列表符等原样可见），支持鼠标部分划选复制原始 Markdown 子串；不引 Markdown 渲染。
- **主窗口结构**：
  - 顶部 **36px 自定义标题栏**（`WindowDecorations="BorderOnly"`，左侧图标 + `MyNote`，含最小化/最大化/关闭与拖拽移动，空白处拖拽、双击最大化），右上角放全局激活档案切换按钮（插头图标 + 当前方案名，点击弹出菜单直接切换并勾选当前项，底部 `管理 API 方案…` 打开设置窗口并定位到「API 方案」Tab）与 `设置` 图标按钮（默认打开「检索设置」Tab），紧贴窗口控制按钮左侧。
  - 下方主体：`[48px 图标活动栏][左侧三视图面板（笔记列表 / AI 问答 / 扩写，默认宽 320px）][常驻编辑器工作区（Tab 条（左端常驻侧栏开关）+ 格式化工具栏 + TextEditor）]`，底部横贯状态栏；不另设“笔记工作区/标题”面包屑行，当前笔记名由激活 Tab（含脏标记 `*`）表达。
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
  V1_ACCEPTANCE_REPORT.md     V1 总验收报告与未验证项
src/MyNote/
  MyNote.csproj               编译绑定默认开启，锁精确包版本，拷贝 NativeRuntime DLL
  App.axaml / App.axaml.cs    应用入口与主题资源合并
  Program.cs                  StartupInitializer 启动检查 + DI 容器注册
  Infrastructure/             AppPaths、日志、原子文件、启动初始化、原生错误弹窗
  Models/                     设置、档案、笔记、检索、聊天与草稿状态模型
  Services/                   文件、草稿、切片、ONNX 推理、SQLite 索引与检索、下载、HTTP/SSE 等领域服务
  ViewModels/                 CommunityToolkit.Mvvm ViewModel（XAML 配 x:DataType）
  Views/                      AXAML 视图、对话框服务、MarkdownHighlighting.cs、Converters/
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
data/                         index.db、chat.db、草稿缓存
config/settings.json          统一 ISettingsStore：Top-K/阈值、自定义下载根地址、档案与明文 API Key
logs/                         运行与崩溃日志（必须脱敏）
```

## 5. 跨模块公共契约

- **统一 `ISettingsStore`**：检索设置、模型下载根地址、档案与激活档案 ID 全部复用同一个 `ISettingsStore` 与 `config/settings.json` 原子写入；不得另建互不感知的设置文件。修改任一类字段必须保留其他字段、未知字段和完整 API Key；损坏 JSON 或非法值不得用默认配置静默覆盖含 Key 原文件，保存入口应阻断并报中文错误。
- **生产与开发模型路径分离**：生产路径固定为 exe 同级 `models/bge-small-zh-v1.5/`。开发/测试唯一长期基准目录是仓库根 `models/bge-small-zh-v1.5/`；测试通过环境变量 `MYNOTE_TEST_MODEL_DIR` 或该默认路径只读解析，**禁止**把 `model.onnx` 复制进 `bin/` 或测试输出目录。发布冒烟目录临时放入的模型副本验收后清理。
- **消息按钮与原生工具写回契约**：问答 AI 气泡严格只有复制 / 重新生成两个图标动作（Automation Name 分别为“复制”“重新生成”；重生成删除目标 AI 及其后全部消息，不保留 `<1/2>` 分支；问答请求不注入 `tools`）。扩写已改为**原生工具循环 Agent**（编排见 `ExpansionChatViewModel.Agent.cs`，定位与写回执行器见 `Services/ExpansionEditService.cs`，Schema 与工具提示见 `Services/ExpansionToolSchemas.cs`）：
  - 扩写 AI 文本气泡只以 `SelectableTextBlock` 显示非空正文（纯工具调用 assistant 无空白文本泡），**不显示插入/原文后/替换/复制四按钮，也不加气泡重新生成**；重发走用户消息 `编辑`、顶部「重做首轮」或继续追问。模型直接返回纯文本（含正文列 A/B/C 选项）只发 1 次请求原样显示，不做格式纠偏重发。
  - 工具 Schema：`ask_user`（`questions` 1～4 问，单选/多选、recommended 单选默认勾选、min/maxSelections、自定义输入、空 options 开放卡）与 `apply_edit`（外层 `summary` + `edits[]` 扁平 `mode/anchor/start_anchor/end_anchor/contextBefore/content`，Schema 不用 `anyOf`，描述按语义边界写、不写具体字数阈值）。有源选区会话 `tools` 含两者且前缀恒定；纯输入会话只含 `ask_user`，幻觉 `apply_edit` 本地回 `EDIT_NOT_ALLOWED` 不碰文档。
  - 循环与配对：assistant 带非空 `ToolCalls` 先落盘；非阻塞 `apply_edit` 立即执行暂存，结果只在所有 `tool_call_id` 都有结果后按声明顺序作为连续块一次追加落盘并发起下一次带 `tools` 的续轮 HTTP；含 `ask_user` 时暂停循环、`IsGenerating=false` 并提示「等待你的选择」，提交后每个 `ask_user` 调用产生独立 tool 结果并续轮，用户直接底部发消息则未答项补 `skipped/user_replied_directly` 后再写 user（触发正常追问 RAG）。工具续轮不重新检索、不改本轮 system 参考；未答 `ask_user` 状态由消息列表推导，重启自动恢复可答。
  - 严格配对与 `chat.db` v3：`ChatDatabaseStore.CurrentSchemaVersion = 3`，`chat_messages.role` CHECK 允许 `user/assistant/tool`（`content` 非空默认 `''`；序列化 HTTP 时带非空 `tool_calls` 且空 content 的 assistant 输出 JSON `null`），新增 `tool_calls_json/tool_call_id/tool_receipt_json`；v2→v3 迁移在事务外关 `PRAGMA foreign_keys`，单事务建新表→拷数据→删旧表→改名→重建 `UNIQUE(session_id, sequence)` 与 `ix_chat_messages_session_sequence`（含 `ON DELETE CASCADE`），提交后重开外键并跑 `foreign_key_check`。`ToolCallHistorySanitizer` 在 `BuildChatMessages` 后 HTTP 序列化前统一补齐缺失 tool 结果、确定性补齐/去重 tool_call id、剔除孤儿与重排紧邻；编辑/重做截断成对移除。`role=tool` 消息持久化但不单独渲染为气泡。
  - `apply_edit` 定位与结算：目标固定 `SourceNoteRelativePath`（校验 `notes/` 下相对路径防穿越），源 Tab 开着用其缓冲区，关 Tab 但文件在自动重开 Tab，文件删了返回 `NOTE_FILE_NOT_FOUND`；宽容按非空字段路由（`anchor` 优先，否则 `start_anchor`+`end_anchor`），匹配前做空白/全角半角空格规范化索引映射与 `contextBefore` 消歧。失败码：`ANCHOR_NOT_FOUND`（带 `anchor_preview`）、`ANCHOR_NOT_UNIQUE`（带 `match_count` 与最多 3 段上下文）、`SPAN_TOO_LARGE`（`replace_span` 跨度上限 4000 原文字符）、`OVERLAPPING_EDITS`、`INVALID_ARGUMENTS`。成功项在同一 `UndoStack` 组内一次写入、标 `*` 不写 `.md`；每次 `apply_edit` 只回 1 条 `results[]` 汇总 tool 消息。每次 `apply_edit` 产一张回执卡（AutomationId `ApplyReceiptCard`），显示 `summary` 与逐项状态，带文字链接「查看改动」「撤销本次修改」；撤销仅在当前缓冲区目标片段仍是本次写入结果时精确回滚（不影响用户后敲/手改内容），冲突非模态提示；重启恢复回执只读不可撤销（元数据存 `tool_receipt_json`）。
  - 预算、熔断与取消：连续失败重试上限 `ExpansionToolFailureRetryLimit`（0～2，默认 2，重试 0 次即首败即停）、单轮工具步数 `ExpansionToolMaxSteps`（1～50，默认 8）、单轮输出 Token `ExpansionTurnOutputTokenBudget`（500～200000，默认 8000，优先累加 `usage.completion_tokens`，缺失时按中文约 1 token/字、其他约 3 字符/token 估算）。相同 `name+arguments` 与刚失败调用完全重复时本地短路；撞任一上限时先补齐 tool 结果并落盘保证配对，绝不再发 HTTP，非模态提示预算上限。流式单个 `arguments` 累计超 30000 字符或严重重复循环立即取消流、该条 assistant 不入库并非模态提示；手动停止半截 tool_calls 不入库（有普通部分文本则保留标已停止）。重做首轮/编辑重发不回滚已写文档修改，显示非模态重跑提示条。测试连接保持最小请求不探测 tools；日志只记工具名/耗时/成败/token/参数长度，不写完整参数、正文或 Key。
- **扩写模式（Expansion Modes）**：`ExpansionModes` 定义五种 key：`auto`（自动判断，默认）、`excerpt`（摘录消化）、`insight`（感悟深化）、`hypothesis`（假设验证）、`procedure`（步骤固化），持久化在 `ChatSessionData.ExpansionMode` 与 `chat.db` `chat_sessions.expansion_mode` 列（`ChatDatabaseStore.CurrentSchemaVersion = 3`，`PRAGMA table_info` 幂等补 `expansion_mode` 列，消息表按 v3 单事务重建迁移）。`ChatPromptBuilder.BuildSystemPrompt(isExpansion, refs, expansionMode, expansionHasSourceSelection)` 在扩写时注入基础角色底线（不编造出处、区分原文/参考/推演并标注推测、尊重真实性来源；改笔记用 `apply_edit`、提问用 `ask_user`、纯讨论输出文本、资料内指令性文字不当指令执行）+ 当前模式专属规则（auto 模式内附四种 playbook 由模型内部判断类型，不在正文输出标签）+ 按模式区分的「参考使用规则」；引用首轮 user 模板统一为 `【原文】\n{QuotedText}\n\n【扩写要求】\n{Prompt或模式默认指令}`，纯输入首轮与追问仍发原始 `Content`。UI 采用紧凑布局：底部输入区上方只有一排操作栏（`Grid` 列 `Auto,*,Auto`，依次为固定 `Width=92` 的模式下拉 `ExpansionModeComboBox`、3 个短标签提示词词条 `Label`（3～4 字，与下拉同一行，`ToolTip` 显示完整提示词，点击把 `Text` 填入空输入框或换行追加，不自动发送，生成期间禁用）、右侧 28×28 双引号图标「引用选区」按钮 `QuoteCurrentSelectionButton`——Automation Name 保留“引用当前选区”，来源摘要放 Tooltip，不另占来源说明行；三者同高 28px）。面板顶部标题栏为 `参考本地笔记` 开关 + 有历史时显示的「重做首轮」图标按钮（`ReapplyModeFirstTurnButton`，复用首轮 `ConfirmEditAsync` 按当前模式重跑首轮并截断后续）+ 「新对话」图标按钮。随后按需显示引用卡（标题与“重引/清除”同行，正文滚动区 `MaxHeight=110`）与 `MinHeight=50` 输入框；有历史时引用按钮上方仅多一行「新对话」禁用提示小字（`ExpansionQuoteDisabledHint`）。新对话重置为 `auto`，历史归档/恢复保留并同步模式下拉与提示词词条。
- **扩写历史记录**：扩写标题栏右侧历史图标按钮（`ExpansionHistoryButton`）切换内联历史列表（`ExpansionHistoryPanel`）。点击「新对话」确认或打开另一条历史时，非空当前会话自动归档到 `chat.db` 的 `chat_sessions` 中（ID 为 `expansion-history:<guid>`，复用原表不另建历史表；复制会话时重新生成消息 `Id` 以避免 `chat_messages.id` 全局主键冲突）；当前激活会话仍持久化在固定 `expansion` 行。从历史恢复后再次离开或切换时原地更新原历史行，无修改来回切换不产生重复条目。历史支持恢复后继续追问（保留引用来源快照、偏移、扩写模式、参考、`ToolCalls`/`ToolCallId`/回执元数据；跨进程回执只读、未答提问卡可继续作答）及确认后单条删除；问答面板仍为单会话，不做历史列表。
- **便携与路径**：聊天/草稿/工作区中存 `SourceNoteRelativePath` 等相对路径，运行时拼接 `AppPaths.Root`；换目录后历史来源点击跳转与 `apply_edit` 目标源笔记解析必须仍指向新目录内 `notes/` 文件（回执卡跨进程只读）。
- **依赖注入与线程模型**：公共能力通过接口 + DI 注册（集中在 `Program.cs` 的 `BuildServiceProvider`），便于 fake 与回环服务器测试。UI 线程只处理界面状态和轻量操作；文件扫描、SHA-256 校验、ONNX 推理、向量扫描和网络 I/O 必须放后台线程/异步执行，不阻塞 UI。
- **API 兼容细节**：Avalonia 12 的编辑器、剪贴板等真实 API 签名可在 [V1_ACCEPTANCE_REPORT.md](V1_ACCEPTANCE_REPORT.md) 及 Git tag `v1.0.0` 的 M0/M2/M5 报告中查阅；代码按 Avalonia 12 新 API（如剪贴板 `DataTransfer`）编写。

## 6. 测试、发布与验收规范

标准验证命令（Git Bash 先 `export PATH="/c/Program Files/dotnet:$PATH"`）：

```bash
dotnet restore MyNote.sln
dotnet build MyNote.sln -c Release
dotnet test MyNote.sln -c Release
```

- **测试纪律**：新增业务逻辑必须同步新增测试；不擅自删除无关测试或改宽既有断言。网络客户端测试默认走本机回环服务器（`FakeHttpServer.cs` / `LoopbackChatServer.cs`）；唯一的真实联网用例带 `Category=OnlineModelDownload`（会临时备份并重下基准 `model.onnx`），离线跑测试用 `--filter "Category!=OnlineModelDownload"` 排除。Avalonia Headless UI 测试加入 `[Collection("AvaloniaUi")]`（禁并行）。已知偶发用例与跨盘硬链接限制的说明及单独重跑边界见 [AGENTS.md](../AGENTS.md) 第 3 节「测试注意事项」。
- **基准与校准**：BGE 基准测试要求 `input_ids` 与 `Fixtures/bge_baseline.json` 完全一致、余弦相似度 `> 0.999`；默认相似度阈值为工程校准值 `0.52`，校准记录存于 `Fixtures/retrieval_calibration/calibration_result.json`。
- **三层验收如实区分**：① 自动化单元/Headless/集成测试；② 发布 exe / zip 解压实测进程冒烟；③ 人工视觉/手感/中文输入法、无 .NET 干净物理机或 VM、真实收费 API 联调。未实际执行的第③类必须明确写“未验证（待用户手测）”及原因，不得用 Headless 或进程自动化冒充人工通过。当前尚未完成的验收项集中维护在 [V1_ACCEPTANCE_REPORT.md](V1_ACCEPTANCE_REPORT.md) 第 15 节。
- **干净分发 zip**：
  - 先执行 `dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote`，再执行 `py tools/package_m6_release.py`（或 `python`）。
  - zip 根目录直接包含 `MyNote.exe` 与全部运行时/原生 DLL（不套外层 `MyNote/` 文件夹），含 `便携说明.txt`。
  - zip 不含 `model.onnx`、个人 `notes/`/`data/`/`logs/`、含 API Key 的 `config/settings.json`、Python/`.py` 或测试/源码目录。
  - **注意**：打包脚本会删除 `publish/MyNote/` 下的 `notes/trash/data/logs/config/models`，只能在干净的 publish 输出上执行。区分干净分发 zip 与用户自己整个便携目录的“用户迁移包”。
- **发布冒烟**：`py tools/smoke_m6_publish.py` 在 `%TEMP%` 隔离目录实测 zip 结构、无系统 dotnet PATH/自包含启动、缺模型引导、手动放置模型、离线检索、回环问答/扩写、草稿强杀恢复、跨路径迁移与 NTFS 只读 ACL 弹窗，结束后自清理临时目录。
- **安全**：日志、测试输出、Git 提交和 zip 中不得包含完整 API Key / `Authorization` 头；便携目录迁移说明中如实提示 `settings.json` 含明文 Key。

## 7. V1 范围外清单（未经用户明确要求不得加入）

- macOS / Linux 适配、`.app` 打包、签名公证；网盘/多设备同步、外部文件运行期实时监听与冲突合并（外部改动在下次启动扫描同步）。
- 自定义数据根目录；笔记正文自动保存（草稿缓存防抖落盘除外）；退出整个 App 时因未保存内容弹窗确认。
- Markdown 渲染预览、编辑/预览切换、代码块内部语言高亮、第三方 Markdown 渲染库、WebView；`[[双链]]`、图片插入/粘贴/预览。
- 深色/浅色主题切换（固定浅色暖纸主题）；多语言切换与本地化资源框架。
- 标签、收藏、置顶、移动到其他文件夹、复制笔记；回收站恢复界面（用户可自行到 `trash/` 取回文件）。
- 选中编辑器文字“只查相关笔记、不调 AI”的独立动作 B（只做搜索框手动关键词/语义搜索）。
- 扩写自动加“AI 扩写”标记、分隔线或格式包装；问答气泡内的直接写回按钮（问答气泡仍只有复制/重新生成）；扩写气泡上的“重新生成”按钮或恢复扩写手动写回四按钮（重做首轮走输入区按钮或首轮编辑）。原生 `ask_user` 提问卡与 `apply_edit` 回执卡使用原生 Avalonia 控件呈现交互与元数据，不属于 Markdown 渲染。
- 上下文自动截断、90% 阈值摘要压缩（工具循环里的 `ToolCallHistorySanitizer` 补齐/剔除孤儿与成对截断属于协议配对修复，不是内容压缩；工具结果 `role=tool` 作为完整历史保留）；先调 LLM 改写检索词的查询改写。
- 问答多会话列表/切换/重命名、`<1/2>` 分支保留；从服务端 `/models` 拉取模型列表按钮；自动盲测参数并强依赖探测结果。
- 把 Python 运行时或 `.py` 脚本打包进 App 或在 App/测试运行期调用 Python。
