# AGENTS.md — MyNote 项目协作指南

本文件供 AI Coding 工具与新会话快速建立上下文：保留必须遵守的硬约束与常用命令，细节通过链接引用原始文档，避免全文重复阅读历史存档。

## 1. 项目定位与当前状态

- **MyNote V1**：Windows x64 本地优先个人学习笔记工具。纯文本 Markdown 文件是唯一正文事实来源，本地离线 BGE 向量检索（不调用 LLM），外加基于本地 RAG 的 AI 问答与上下文扩写。
- 技术栈：C# / `net10.0` / Avalonia `12.2.2` / AvaloniaEdit `12.0.0` / ONNX Runtime（FP32 `bge-small-zh-v1.5`）/ SQLite / xUnit v3 + Avalonia Headless。
- 交付形态：`win-x64` 自包含便携目录与 zip，目标机器无需安装 .NET。
- **进度**：M0～M6 全部完成，已打本地 tag `v1.0.0`（发布基线提交 `32e30bb`）。仓库当前仍可能存在未提交的新 UI/交互调整；动手前先执行 `git status` 并阅读相关代码与测试，**不要**轻信旧文档中的“尚未开始编码”描述，也不要覆盖用户未提交改动。

## 2. 文档地图与冲突优先级

| 资料 | 位置 | 作用与使用建议 |
|---|---|---|
| [README.md](README.md) | 根目录 | 人类开发者快速入口：功能简介、运行/构建/测试/打包命令与文档索引 |
| [docs/ENGINEERING.md](docs/ENGINEERING.md) | `docs/` | 现行工程架构、跨模块公共契约、最新 UI 契约（暖纸主题、语法着色、可收起侧栏、自定义标题栏）、V1 不做清单与验收规范 |
| [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) | `docs/` | 产品需求与技术定案原文：以 **2、5.8、7、9 节**为准；3、5.1～5.7、6、8 节为讨论存档；外观条款以 `ENGINEERING.md` 为准 |
| [docs/V1_ACCEPTANCE_REPORT.md](docs/V1_ACCEPTANCE_REPORT.md) | `docs/` | V1（tag `v1.0.0`）总验收证据、运行时/打包核对结果；**第 15 节列出仍需人工/跨机验证的事项** |

已删除的历史过程文档（原 `IMPLEMENTATION_PLAN.md`、原 `specs/` 下 M0～M6 式样书、M0～M5 过程报告）完整保存在 **Git tag `v1.0.0`** 中，需要追溯 Avalonia API 冒烟清单或历史拆分细节时通过 `git show v1.0.0:<旧路径>` 查看，不要恢复回工作区。

**冲突处理顺序**：用户当前明确指示 > 当前代码与测试的实际行为 + [docs/ENGINEERING.md](docs/ENGINEERING.md) > [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) 定案章节（2、5.8、9 节）> [docs/V1_ACCEPTANCE_REPORT.md](docs/V1_ACCEPTANCE_REPORT.md) 与 Git tag `v1.0.0` 中的历史描述。

已知的文档与现状差异（不要按旧文档“改回”）：

- 编辑器现在通过 [MarkdownHighlighting.cs](src/MyNote/Views/MarkdownHighlighting.cs) 启用 AvaloniaEdit 内置 Markdown 语法着色；早期文档的“无语法高亮”已过时。仍**不做** Markdown 预览、WebView 或 Markdown 渲染库。
- 主题为 Solarized Light 精修的暖纸浅色主题（[SolarizedLight.axaml](src/MyNote/Themes/SolarizedLight.axaml) + [ControlStyles.axaml](src/MyNote/Themes/ControlStyles.axaml)）；主窗口为 36px 自定义标题栏 + 可拖宽、可收起左侧栏（默认 320px，可拖范围 260～520px，宽度持久化到 `LeftPanelWidth`，双击分隔条恢复默认；`Ctrl+B` 或按钮收起为 0 宽但不销毁面板/编辑器状态）。

## 3. 构建、测试、运行与发布

本机 Git Bash 默认 `PATH` 不含 dotnet，先补 PATH（SDK 固定见 [global.json](global.json)：`11.0.100`，用 SDK 11 编译 `net10.0`）：

```bash
export PATH="/c/Program Files/dotnet:$PATH"
dotnet restore MyNote.sln
dotnet build MyNote.sln -c Release
dotnet test MyNote.sln -c Release
```

测试注意事项：

- 全量约 250 个用例、耗时约 1.5 分钟。其中 `ModelDownloadServiceTests.RealModelDownload_FromModelScopeCommit_ToDevBaseline_ThenReusesWithoutNetwork`（`Category=OnlineModelDownload`）**会真实联网**从 ModelScope 下载约 95 MB 模型到仓库根 `models/bge-small-zh-v1.5/`，测试内会移走并恢复正式 `model.onnx`。离线环境使用：
  `dotnet test MyNote.sln -c Release --filter "Category!=OnlineModelDownload"`。
- 无本地基准模型时可进一步排除真实模型用例：`--filter "Category!=RequiresModel"`（正式验收不应跳过模型基准）。
- UI 测试用 `Avalonia.Headless.XUnit`；涉及 Avalonia UI 的测试类加入 `[Collection("AvaloniaUi")]`（定义见 [AvaloniaUiCollection.cs](tests/MyNote.Tests/AvaloniaUiCollection.cs)），该集合禁止并行。
- **已知测试偶发（仅限指定时序断言）**：`SqliteIndexStoreTests.ParallelReaders_SeeImmutableConsistentSnapshots_AndIncrementalUpdateDoesNotReadDbBlobs` 不在 `AvaloniaUi` 集合中，会与其他非 UI 测试并行执行；全量跑 CPU/线程池繁忙时，25 轮数据库更新可能在后台 4 个读取线程首次被调度前完成并 `stop.Cancel()`，导致 `readerChecks > 0` 断言失败。仅当失败为该 `readerChecks > 0` 时序断言时，单独重跑该用例即可（通过即视为通过，无需重跑全量）：
  `dotnet test tests/MyNote.Tests -c Release --filter "FullyQualifiedName~SqliteIndexStoreTests.ParallelReaders_SeeImmutableConsistentSnapshots_AndIncrementalUpdateDoesNotReadDbBlobs"`。
  若失败来自 `invalidReads != 0`、快照内容/偏移一致性或增量 BLOB 重读断言，属于真实一致性/并发问题，必须排查代码，不得靠重跑放过。
- `M6SettingsTests.RecheckModel_RealIntegrityCheck_...` 使用硬链接复用基准模型，硬链接不能跨磁盘卷，因此该用例临时目录放在测试输出目录（与仓库基准模型同卷）并在 `finally` 清理，不要改回 `Path.GetTempPath()`。
- 测试**绝不调用 Python**；网络客户端测试用本机回环服务（`FakeHttpServer.cs` / `LoopbackChatServer.cs`）。

本地运行与发布：

- 生产数据目录严格取 **exe 所在目录**（[AppPaths.cs](src/MyNote/Infrastructure/AppPaths.cs)）。直接 `dotnet run` 会把 `notes/`、`data/`、`config/` 写到 `bin/.../` 下且找不到根目录模型，不推荐用于日常体验。
- 日常 Debug 调试启动：运行根目录 [start-app.cmd](start-app.cmd)（执行 `dotnet build -c Debug`，将 `src/MyNote/bin/Debug/net10.0/win-x64/models` 目录联接（`mklink /J`）到仓库根 `models/` 后启动该输出目录下的 `MyNote.exe`；该目录下会生成独立的 `notes/`、`data/`、`config/`）。
- 标准发布与干净分发 zip：

```bash
dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote
py tools/package_m6_release.py   # 也可用 python；仅开发期打包使用，App/测试不调用
```

- 发布冒烟：`py tools/smoke_m6_publish.py`（全流程 zip 解压实测；另有 `smoke_m0_publish.py`～`smoke_m5_publish.py` 对应早期里程碑冒烟）。
- **警告**：[package_m6_release.py](tools/package_m6_release.py) 会删除 `publish/MyNote/` 下的 `notes/trash/data/logs/config/models` 子目录以保证 zip 干净，只在干净 publish 输出上运行，勿在装有用户数据的目录上执行。
- 干净 zip 根目录必须直接是 `MyNote.exe` 和全部运行时 DLL（不套外层 `MyNote/` 文件夹），不含 `model.onnx`、个人数据、API Key、Python 或 `.py`。

## 4. 工程结构与数据路径

- 入口与 DI：[Program.cs](src/MyNote/Program.cs)（`StartupInitializer` 先做目录/写权限/日志检查，失败用 Win32 原生中文弹窗并报退出码；`BuildServiceProvider` 集中注册单例/服务）。
- 代码分层（`src/MyNote/`）：
  - `Infrastructure/`：`AppPaths`、文件日志、原生错误弹窗、启动初始化
  - `Models/`：设置、档案、笔记、检索、聊天与草稿状态模型
  - `Services/`：文件、草稿、切片、ONNX 推理、SQLite 索引与检索、下载、HTTP/SSE `ChatClient`、提示词组装（接口与实现同目录）
  - `ViewModels/`：CommunityToolkit.Mvvm ViewModel（编译绑定已默认开启，XAML 必须写 `x:DataType`）
  - `Views/`：AXAML 视图、对话框服务、`MarkdownHighlighting.cs`
  - `Themes/`：暖纸主题资源与控件样式
  - `NativeRuntime/win-x64/`：**6 个微软签名 VC++ CRT DLL**（`concrt140`/`msvcp140*`/`vcruntime140*`），由 csproj 自动拷入输出与发布根目录，不可删除
- 测试：`tests/MyNote.Tests/`；离线基准 JSON 与检索校准集在 `tests/MyNote.Tests/Fixtures/`（须入库，勿加入 `.gitignore`）。
- 开发基准模型：仓库根 `models/bge-small-zh-v1.5/` 是唯一长期保留的开发/测试模型目录（整目录已被 git 忽略）。测试通过环境变量 `MYNOTE_TEST_MODEL_DIR` 或该默认路径只读定位（[TestModelPaths.cs](tests/MyNote.Tests/TestModelPaths.cs)），**禁止**把 `model.onnx` 复制进 `bin/`。

exe 目录下的运行时布局（生产固定，不开放自定义数据根目录）：

```text
notes/YYYY-MM/*.md        UTF-8 笔记正文（事实来源）
trash/                    删除的 .md（不显示、不入索引，重名加时间戳）
models/bge-small-zh-v1.5/ model.onnx + vocab.txt + config.json + tokenizer_config.json + special_tokens_map.json
data/                     index.db（向量索引）、chat.db（问答/扩写会话）、草稿缓存
config/settings.json      统一 ISettingsStore：检索设置、下载源、档案与明文 API Key（不加密）
logs/                     运行与崩溃日志（必须脱敏，不写完整 ApiKey/Authorization）
```

所有内部持久化路径（笔记路径、来源路径等）存**相对路径**并在运行时基于当前 exe 根目录解析，保证整个目录跨路径/跨机器复制后仍可用。设置统一走同一个 `ISettingsStore`（原子写），不得另建配置文件；损坏 JSON 不得用默认值静默覆盖含 Key 的原文件。

## 5. 核心业务硬约束（改动前必须核对）

详细定案见 [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) 第 2、5.8、9 节；以下为最容易改错的底线：

### 笔记、保存与草稿

- 仅新建/编辑/删除/重命名；同月文件名不区分大小写唯一（不同月可同名）；新建默认当月（列表选中某月则放该月）；月份倒序、月内修改时间倒序。
- 正文只手动 `Ctrl+S` 保存（UTF-8，去 `*`），**绝不自动保存 `.md`**；保存后立即返回 UI，后台异步更新索引。
- 删除先确认再移入 `trash/`，同步关闭对应 Tab 并丢弃草稿；带 `*` 的笔记重命名提示先保存、不执行。
- 草稿缓存允许防抖自动落盘，但必须满足：**原子写 + 单写者串行队列 + 单调 `generation` 丢弃晚到旧写**；只在①保存成功②手动关闭脏 Tab 选“不保存关闭”③删除笔记三处清除对应草稿；**正常退出全量写草稿后绝不清空**。基准哈希为落盘 UTF-8 字节 SHA-256；外部变动或原文件缺失时照常恢复并给非模态提示。退出整个 App 不弹确认框；手动关单个脏 Tab 弹三按钮（保存并关闭/不保存关闭/取消）。

### 切片、向量与检索

- 规则 A：不跨标题合并；短段合并阈值 `<80`、并入后上限 `350`；正文硬上限 `450`；标题前缀上限 `50`；相邻重叠 `0`；以上计长均不含特殊 Token，最终含 `[CLS]/[SEP]` ≤ `512`。
- 向量输入 `{笔记标题}\n{上级标题路径}\n{片段正文}`（路径用 ` > ` 连接，无路径省略该行）；**哈希只对片段正文原文计算**，重命名/改标题但正文不变时复用向量零推理。标题行不单独成片，高亮范围也不含标题路径。
- Tokenizer：`BertTokenizer` + `LowerCaseBeforeTokenization = false`，显式命名参数传 `addSpecialTokens`；池化取第 0 位 `[CLS]` + L2 归一化；仅查询侧加前缀 `为这个句子生成表示以用于检索相关文章：`。
- 语义搜索等待发起时已入队最大序号 `barrier`（不被后续保存无限拖延，可取消）；相邻/重叠命中先合并、单篇最多占 Top-K 的 2 条，初始候选窗口约 `4×Top-K`、不足则扩大窗口递补；排除过滤器在合并与占位**之前**执行；低分列表从 `< threshold` 独立候选池计算。关键词/语义模式各自保留查询与结果状态，共用 `ISettingsStore` 的 Top-K 与阈值（默认阈值 `0.52`，支持关闭阈值限制；低分展开文案用实际 K 替换数字）。点击结果统一走编辑器原生 `Selection`（偏移→行号→原文回退定位），持续保留选中供 `Ctrl+C`。

### 模型档案与 LLM HTTP/SSE

- 预制厂商只有 DeepSeek（`https://api.deepseek.com/v1`）与 Kimi（`https://api.moonshot.cn/v1`）+ 不限量自定义档案（一档案一模型）；全局单一激活档案由问答与扩写共用，下一轮请求生效。
- 自定义档案的 4 个快捷按钮（Ollama / llama.cpp / Strata / Basalt）只填入含 `/v1` 的 BaseUrl，不加 `/models` 拉取按钮。URL 拼接只去尾 `/` 并补 `/chat/completions`（已是该后缀不重复补），**不自动补 `/v1`**。
- `HttpClient` + `System.Text.Json` + 手写 SSE，**不引 OpenAI SDK**；`HttpClient.Timeout = InfiniteTimeSpan`，空闲超时（默认 60s）靠底层字节 `Stream.ReadAsync` 每次读到任意字节（含 `: keep-alive`）重置计时。
- 自定义额外 JSON 做顶层浅覆盖，以覆盖后的最终 `stream` 决定流式/非流式解析（含“测试连接”）；自定义 Header 用 `TryAddWithoutValidation` 并正确路由内容头；`ApiKey` 非空才默认发 `Authorization: Bearer`，自定义同名 Header 可覆盖。非 2xx 展示状态码与服务端原始错误 message（脱敏后写日志）。`ChatClient` 支持 `tools` 与流式/非流式 `tool_calls` 拼装（即使 `finish_reason="stop"` 有非空 tool_calls 也按工具处理），默认不发 `stream_options`；`ExtraJson` 顶层浅覆盖仍最后生效（含覆盖 `tools`/`stream`），`max_tokens` 仍严格按勾选发送；测试连接保持最小请求不带 tools。问答请求不注入扩写工具。

### 问答与扩写边界

- AI 气泡统一 `SelectableTextBlock` 纯文本原样显示，支持划选原始 Markdown 子串复制。
- 问答气泡严格只有复制 / 重新生成两个动作（现用图标按钮，Automation Name 保留原动作名；重生成删除目标 AI 及其后全部消息后重发，不重复插 user）；顶部新对话动作（现用图标按钮，原“清空/新对话”确认逻辑不变）；单会话 SQLite 持久化恢复。
- **扩写为原生工具循环 Agent，移除气泡四按钮**：扩写 AI 文本气泡只用 `SelectableTextBlock` 显示非空普通正文（纯工具调用 assistant 不渲染空白文本泡），**无插入/原文后/替换/复制四按钮、无气泡重新生成**；修改笔记由模型调用 `apply_edit`、向用户提问给选项由模型调用 `ask_user`（实现见 `ExpansionChatViewModel.Agent.cs`、`ExpansionEditService.cs`、`ExpansionToolSchemas.cs`、`ToolCallHistorySanitizer.cs`）。返回纯文本（即使正文列了 A/B/C 选项）原样显示并结束本轮，**绝不自动重发请求纠格式**。`chat.db` schema 为 **v3**（`CurrentSchemaVersion=3`）：`chat_messages.role` 允许 `user/assistant/tool`，含 `tool_calls_json`、`tool_call_id`、`tool_receipt_json`；v2/v1 迁移用关外键约束后的单事务建新表→拷数据→删旧表→改名→重建索引与 `UNIQUE(session_id,sequence)`，重启后跑 `PRAGMA foreign_key_check`；`tool` 消息落库但不作为独立聊天气泡显示，历史归档/恢复同步携带新字段。续轮消息 `assistant.tool_calls` 与后续连续 `role:"tool"` 块严格配对：`ToolCallHistorySanitizer` 在 HTTP 序列化前（以及 VM 调客户端前）统一补齐缺失 ID（`cancelled`）、补全/去重空 id 与重复 id、剔除孤儿并恢复声明顺序；用户当场写干净——答卡按序写各 tool 结果，未答卡直接在底部发消息先补 `{"status":"skipped","reason":"user_replied_directly"}`（已执行的非阻塞工具结果保留在对应块内）再写 user，编辑/重做首轮截断按成对规则。未答 `ask_user` 卡由消息列表推导，重启恢复可继续作答。
- `apply_edit` 与回执规则：目标锁定会话 `SourceNoteRelativePath`（拒绝路径穿越，参数不接受磁盘路径）；源 Tab 已开用当前缓冲区，源 Tab 已关但 `.md` 还在则自动 `OpenNoteAsync` 重开再写，文件已删返回 `NOTE_FILE_NOT_FOUND`。按非空字段宽容路由（`anchor` 优先；否则 `start_anchor`+`end_anchor`），匹配前做空白/全角半角空格规范化索引映射与 `contextBefore` 消歧；0 匹配 `ANCHOR_NOT_FOUND`、多匹配 `ANCHOR_NOT_UNIQUE`（`match_count` + 最多 3 处上下文）、`replace_span` 超 4000 原文字符 `SPAN_TOO_LARGE`、同批重叠项 `OVERLAPPING_EDITS` 不写。合法项写入同一个 `UndoStack` 组（`Ctrl+Z` 一步撤销），只改缓冲区标 `*` 绝不写 `.md`；每次调用只回一条汇总 JSON tool 消息并按项结算，产一张回执卡（`summary`、逐项状态、「查看改动」「撤销本次修改」文字链接）。回执撤销仅回滚当前缓冲区仍是该次 AI 写入的位置，不覆盖用户后敲/手改内容，冲突非模态提示；重启后回执只读不可跨进程撤销。纯输入会话请求 `tools` **只放 `ask_user`**，system 声明不改笔记，模型幻觉调 `apply_edit` 本地回 `EDIT_NOT_ALLOWED` 不碰文档；源选区会话 tools 前缀恒定。流式 `arguments` 单调用累计 >30000 字符或严重重复循环立即取消 HTTP 流，该条未完成 assistant 不入库并非模态提示；手动停止半截 tool_calls 同样不入库（有已输出普通文本则按原规则保留标已停止）。单轮预算设置（`ISettingsStore`：`ExpansionToolFailureRetryLimit` 默认 2 范围 0～2、`ExpansionToolMaxSteps` 默认 8 范围 1～50、`ExpansionTurnOutputTokenBudget` 默认 8000 范围 500～200000）：相同 name+arguments 紧接上次失败短路；撞预算/重试/步数上限时补齐 tool 结果并落盘、不再发新 HTTP、非模态提示接手。重做首轮/编辑重发默认**不回滚**已写文档修改，显示非模态重跑提示条；工具续轮不新检索、不改本轮 system 参考。日志只记工具名、耗时、成败、token 与参数长度，不写完整 arguments/正文/Key。
- 扩写模式（`ExpansionModes`）：`auto`（默认）/`excerpt`（摘录消化）/`insight`（感悟深化）/`hypothesis`（假设验证）/`procedure`（步骤固化），存于 `ChatSessionData.ExpansionMode` 与 `chat.db` `chat_sessions.expansion_mode` 列（v2 库已有列保留，整体 `user_version=3`）。`ChatPromptBuilder.BuildSystemPrompt` 注入角色底线（不编造出处、区分原文/参考/推测、尊重真实性来源）、模式专属规则与参考使用规则（四种模式正文规则保留，auto 内附四种 playbook 不输出类型标签）及工具使用/提示注入防护规则。底部输入区上方只有一排紧凑操作栏（`Auto,*,Auto`：92px 模式下拉 `ExpansionModeComboBox` + 3 个 3～4 字短标签模式词条 `Label` + 右侧引用选区双引号图标按钮 `QuoteCurrentSelectionButton`，全部同高 28px 同一行；词条悬停看完整提示词，点击填入或换行追加、不自动发送）；「重做首轮」图标按钮放面板顶部标题栏（`参考本地笔记` 开关右侧、新对话左侧，仅 `HasHistory` 显示），来源摘要与禁用说明走 Tooltip 或按需小字。新对话重置模式为 `auto`，历史归档与恢复保留模式。
- 输入区进行中 `发送` 切 `停止生成`：流式有文本保留部分文本并标“已停止”（标记不入 `Content`）计入历史；非流式零文本取消只留 user、不插空 assistant、不弹错误框。生成期间禁止并发发送/编辑/重生成。
- 每次报文 `messages = [system: 角色说明 + 本轮生效本地参考] + 完整线性历史`；历史参考快照仅供 UI 展示，不重复注入后续 system。检索取最近 2 轮完整对话 + 当前问题；**不截断历史、不做摘要压缩**，超限明确报错。
- 编辑用户消息：截断该条之后全部历史（扩写成对移除工具调用与 tool 结果）并重新检索生成。扩写引用卡仅空白会话可生成且不随光标变化；`新对话` 确认后清空当前扩写会话视图与草稿（非空旧会话先自动归档到扩写历史，当前激活会话仍存 `chat.db` 的 `expansion` 行，历史存 `expansion-history:*` 行）。扩写标题栏右侧历史图标按钮可查看/恢复/删除历史，恢复后可继续追问（新工具调用基于最新文档定位，旧回执跨进程只读）。参考本地笔记默认开：首轮排除源选区自身（合并前过滤）但允许同笔记其他段落；后续追问去重追加（每轮 `ceil(Top-K/2)`，累计上限 20），首轮原始参考始终保留；开关关闭当轮不新检索但保留已有参考。带引用首轮编辑只改 Prompt（引用快照不变），纯输入首轮改全文，后续追问编辑回滚该轮起的追加参考。

### 当前 UI 契约（以 [docs/ENGINEERING.md](docs/ENGINEERING.md) 第 3 节和代码为准）

- 固定浅色暖纸主题、简体中文硬编码文案（不做主题/语言切换框架）；48px 矢量活动栏三项（笔记列表/AI 问答/扩写）。
- 主窗口顶部 36px 自定义标题栏（`WindowDecorations="BorderOnly"`，右上角放全局激活档案切换按钮（插头图标 + 当前方案名，弹出菜单切换，底部「管理 API 方案…」直达设置 API 方案 Tab）与设置图标按钮），下方 `[48px 活动栏（底部 << 收起 / >> 展开按钮互斥同位）][左侧三视图面板（默认 320px，分隔条可拖宽 260～520px，可收起为 0 宽）][常驻编辑器工作区（Tab 条（左端侧栏开关）在上、格式化工具栏居中、TextEditor 在下，无“笔记工作区”面包屑行）]`，底部状态栏；切换左栏、拖宽或收起面板**不销毁/重建**编辑器与输入状态。笔记列表采用可展开月份（含数量）、文件名 + 修改时间两行条目；新建从顶部 `＋` 展开内联输入，重命名/删除在条目 `…` 菜单。搜索、新建、刷新、设置、新对话、复制、重生成、编辑等高频明确动作用矢量图标（保留 Tooltip 与 Automation Name），保存/发送为图标 + 文字，扩写 AI 文本气泡无写回四按钮，修改结果以原生回执卡（文字链接「查看改动」「撤销本次修改」）与提问卡（`AskUserSubmitButton`）呈现。主窗口与设置窗口关闭统一走 `Close()` 以触发原有关闭/草稿保存流程。
- 右上角全局激活档案下拉 + `设置` 按钮打开同一个统一设置窗口（含自定义标题栏，内分「检索设置」默认、「本地模型与下载」、「API 方案」三个 Tab，三个 Tab 名称与默认选中不变）；「扩写工具循环」预算组放在「检索设置」Tab 底部，跟随全局「保存设置」原子持久化；自定义模型下载根地址只在统一设置页的「本地模型与下载」Tab 提供，首启阻塞下载引导页不放该输入框。API 方案 Tab 为方案列表 + 编辑详情，高级设置默认折叠，底部「保存设置」统一保存当前方案，切换/关闭有未保存修改时三按钮确认。

## 6. 工作纪律与验收要求

- **先查现状再改**：查看 `git status`、相关源码与测试；不擅自回滚用户未提交改动，不顺手修复无关缺陷或改宽既有断言。
- **V1 不做项**（除非用户明确要求扩展，完整清单见 [docs/ENGINEERING.md](docs/ENGINEERING.md) 第 7 节）：macOS/Linux、云同步/多设备、自定义数据根目录、正文自动保存、Markdown 预览/WebView、`[[双链]]`/图片、深色主题切换、多语言框架、标签/收藏/移动/复制/回收站恢复界面、查询改写、上下文自动压缩、问答多会话管理（扩写历史归档/恢复已实现）、Python 运行时。
- **新逻辑配测试**：沿用 xUnit v3 + Headless + 回环 HTTP 测试模式。日志、报告、提交与 zip 中不得泄露真实 API Key。
- **三层验收如实区分**：① 自动化单元/Headless/集成测试；② 发布 exe / zip 进程级冒烟；③ 真人视觉、手感、跨干净物理机、真实收费 API 联调。未实际执行的第③类必须标“未验证（待用户手测）”，不得冒充已验证。历史遗留未验证项清单见 [docs/V1_ACCEPTANCE_REPORT.md 第 15 节](docs/V1_ACCEPTANCE_REPORT.md)。
- **模型与发布清理**：仓库长期只保留根 `models/` 一份基准权重；发布冒烟或测试放入 `publish/` 或 `bin/` 的临时模型副本验收后清理。交付干净 zip 前确认不含个人 `notes/`、`config/settings.json`、`data/`、`logs/`。
