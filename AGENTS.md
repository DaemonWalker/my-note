# AGENTS.md — MyNote 项目协作指南

本文件供 AI Coding 工具与新会话快速建立上下文：保留必须遵守的硬约束与常用命令，细节通过链接引用原始文档，避免全文重复阅读历史存档。

## 1. 项目定位与当前状态

- **MyNote V1**：Windows x64 本地优先个人学习笔记工具。纯文本 Markdown 文件是唯一正文事实来源，本地离线 BGE 向量检索（不调用 LLM），外加基于本地 RAG 的 AI 问答与上下文扩写。
- 技术栈：C# / `net10.0` / Avalonia `12.2.2` / AvaloniaEdit `12.0.0` / Markdig `1.3.2` / `Avalonia.Controls.WebView` `12.1.2`（WebView2）/ ONNX Runtime（FP32 `bge-small-zh-v1.5`）/ SQLite / xUnit v3 + Avalonia Headless。
- 交付形态：`win-x64` 自包含便携目录与 zip，目标机器无需安装 .NET。
- **进度**：M0～M6 全部完成，已打本地 tag `v1.0.0`（发布基线提交 `32e30bb`）。仓库当前仍可能存在未提交的新 UI/交互调整；动手前先执行 `git status` 并阅读相关代码与测试，**不要**轻信旧文档中的“尚未开始编码”描述，也不要覆盖用户未提交改动。

## 2. 文档地图与冲突优先级

| 资料 | 位置 | 作用与使用建议 |
|---|---|---|
| [README.md](README.md) | 根目录 | 人类开发者快速入口：功能简介、运行/构建/测试/打包命令与文档索引 |
| [docs/ENGINEERING.md](docs/ENGINEERING.md) | `docs/` | 现行工程架构、跨模块公共契约、最新 UI 契约（暖纸主题、语法着色、可收起侧栏、自定义标题栏）、V1 不做清单与验收规范 |
| [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) | `docs/` | 产品需求与技术定案原文：以 **2、5.8、7、9 节**为准；3、5.1～5.7、6、8 节为讨论存档；外观条款以 `ENGINEERING.md` 为准 |
| [docs/V1_ACCEPTANCE_REPORT.md](docs/V1_ACCEPTANCE_REPORT.md) | `docs/` | V1（tag `v1.0.0`）总验收证据、运行时/打包核对结果；**第 15 节列出仍需人工/跨机验证的事项** |
| [docs/MARKDOWN_PREVIEW_SPEC.md](docs/MARKDOWN_PREVIEW_SPEC.md) | `docs/` | Post-V1 笔记单栏 Markdown 预览定稿契约、4 项追加确认决策、WebView 原型核实结论与安全/验收规则 |

已删除的历史过程文档（原 `IMPLEMENTATION_PLAN.md`、原 `specs/` 下 M0～M6 式样书、M0～M5 过程报告）完整保存在 **Git tag `v1.0.0`** 中，需要追溯 Avalonia API 冒烟清单或历史拆分细节时通过 `git show v1.0.0:<旧路径>` 查看，不要恢复回工作区。

**冲突处理顺序**：用户当前明确指示 > 当前代码与测试的实际行为 + [docs/ENGINEERING.md](docs/ENGINEERING.md) > [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) 定案章节（2、5.8、9 节）> [docs/V1_ACCEPTANCE_REPORT.md](docs/V1_ACCEPTANCE_REPORT.md) 与 Git tag `v1.0.0` 中的历史描述。

已知的文档与现状差异（不要按旧文档“改回”）：

- 编辑器默认通过 [MarkdownHighlighting.cs](src/MyNote/Views/MarkdownHighlighting.cs) 启用 AvaloniaEdit 内置 Markdown 语法着色；Post-V1 已按 [docs/MARKDOWN_PREVIEW_SPEC.md](docs/MARKDOWN_PREVIEW_SPEC.md) 解禁**笔记 Tab 内单栏只读 Markdown 预览**（工具栏最右 `PreviewModeToggleButton` 或 `Ctrl+E`，Markdig + 共享单 `NativeWebView`/WebView2）。仍**不做**左右分栏预览、独立预览 Tab、实时打字刷新预览或 AI 气泡 Markdown 渲染（AI 气泡仍 `SelectableTextBlock` 纯文本）。
- `src/MyNote/app.manifest` 已补 `supportedOS`（Win10/11 GUID `{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}`）：原生句柄 `NativeWebView` 在缺少该声明时创建子窗口会抛 `Unable to create child window for native control host`，不可删除该节点。预览依赖系统 WebView2 Runtime（不捆绑安装器），WebView2 `UserDataFolder` 固定在 `data/webview2/`。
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

- 排除联网下载过滤（`Category!=OnlineModelDownload`）当前共 364 个用例（含联网下载共 365 个）、耗时约 2～3 分钟。其中 `ModelDownloadServiceTests.RealModelDownload_FromModelScopeCommit_ToDevBaseline_ThenReusesWithoutNetwork`（`Category=OnlineModelDownload`）**会真实联网**从 ModelScope 下载约 95 MB 模型到仓库根 `models/bge-small-zh-v1.5/`，测试内会移走并恢复正式 `model.onnx`。离线环境使用：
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
data/                     index.db（向量索引）、chat.db（问答/扩写会话）、草稿缓存、webview2/（预览 WebView2 用户数据缓存）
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
- **扩写为原生工具循环 Agent，移除气泡四按钮**：扩写 AI 文本气泡只用 `SelectableTextBlock` 显示非空普通正文（纯工具调用 assistant 不渲染空白文本泡），**无插入/原文后/替换/复制四按钮、无气泡重新生成**；修改笔记由模型调用 `apply_edit`、向用户提问给选项由模型调用 `ask_user`（实现见 `ExpansionChatViewModel.Agent.cs`、`ExpansionEditService.cs`、`ExpansionToolSchemas.cs`、`ToolCallHistorySanitizer.cs`）。返回纯文本（即使正文列了 A/B/C 选项）原样显示并结束本轮，**绝不自动重发请求纠格式**。`chat.db` schema 为 **v4**（`CurrentSchemaVersion=4`）：消息表沿用 v3 的 `role(user/assistant/tool)` 与 `tool_calls_json/tool_call_id/tool_receipt_json`；v1/v2 消息表迁移仍用关外键约束后的单事务建新表→拷数据→删旧表→改名→重建索引与 `UNIQUE(session_id,sequence)`；v4 在 `PRAGMA table_info` 检查后幂等 `ALTER TABLE chat_sessions ADD COLUMN expansion_workflow_json TEXT NOT NULL DEFAULT ''`（非破坏、可重复初始化），并跑 `PRAGMA foreign_key_check`。`tool` 消息落库但不作为独立聊天气泡显示，历史归档/恢复同步携带消息字段与 `expansion_workflow_json` 快照。续轮消息 `assistant.tool_calls` 与后续连续 `role:"tool"` 块严格配对：`ToolCallHistorySanitizer` 在 HTTP 序列化前（以及 VM 调客户端前）统一补齐缺失 ID（`cancelled`）、补全/去重空 id 与重复 id、剔除孤儿并恢复声明顺序；用户当场写干净——答卡按序写各 tool 结果，未答卡直接在底部发消息先补 `{"status":"skipped","reason":"user_replied_directly"}`（已执行的非阻塞工具结果保留在对应块内）再写 user，编辑/重做首轮截断按成对规则。未答 `ask_user` 卡由消息列表推导，重启恢复可继续作答。
- `apply_edit` 与回执规则：目标锁定会话 `SourceNoteRelativePath`（拒绝路径穿越，参数不接受磁盘路径）；源 Tab 已开用当前缓冲区，源 Tab 已关但 `.md` 还在则自动 `OpenNoteAsync(..., ensureEditMode: false)` 后台语义重开再写（不强改既有预览模式），文件已删返回 `NOTE_FILE_NOT_FOUND`。`apply_edit` 与回执撤销的多项文档写入都包在 `_workspace.BeginPreviewUpdateBatch()` 中，预览态下整批完成后只做一次预览检查/渲染，中间 `TextChanged` 仅标脏。按非空字段宽容路由（`anchor` 优先；否则 `start_anchor`+`end_anchor`），匹配前做空白/全角半角空格规范化索引映射与 `contextBefore` 消歧；0 匹配 `ANCHOR_NOT_FOUND`、多匹配 `ANCHOR_NOT_UNIQUE`（`match_count` + 最多 3 处上下文）、`replace_span` 超 10000 原文字符 `SPAN_TOO_LARGE`、同批重叠项 `OVERLAPPING_EDITS` 不写。合法项写入同一个 `UndoStack` 组（`Ctrl+Z` 一步撤销），只改缓冲区标 `*` 绝不写 `.md`；每次调用只回一条汇总 JSON tool 消息并按项结算，产一张回执卡（`summary`、逐项状态、「查看改动」「撤销本次修改」文字链接）。回执撤销仅回滚当前缓冲区仍是该次 AI 写入的位置，不覆盖用户后敲/手改内容，冲突非模态提示；重启后回执只读不可跨进程撤销。纯输入会话请求 `tools` **只放 `ask_user`**，system 声明不改笔记，模型幻觉调 `apply_edit` 本地回 `EDIT_NOT_ALLOWED` 不碰文档；源选区会话 tools 前缀恒定。流式 `arguments` 单调用累计 >30000 字符或严重重复循环立即取消 HTTP 流，该条未完成 assistant 不入库并非模态提示；手动停止半截 tool_calls 同样不入库（有已输出普通文本则按原规则保留标已停止）。单轮预算设置（`ISettingsStore`：`ExpansionToolFailureRetryLimit` 默认 2 范围 0～2、`ExpansionToolMaxSteps` 默认 8 范围 1～50、`ExpansionTurnOutputTokenBudget` 默认 8000 范围 500～200000）：相同 name+arguments 紧接上次失败短路；撞预算/重试/步数上限时补齐 tool 结果并落盘、不再发新 HTTP、非模态提示接手。重做首轮/编辑重发默认**不回滚**已写文档修改，显示非模态重跑提示条；工具续轮不新检索、不改本轮 system 参考。日志只记工具名、耗时、成败、token 与参数长度，不写完整 arguments/正文/Key。
- **通用技术扩写 Agent 与扩写方向（2026-12-27 重设计取代旧五模式 playbook）**：`ExpansionModes` 五种通用方向 key 为 `auto`（自动判断，默认）/`concept`（解释概念）/`example`（补充示例）/`argument`（梳理论证）/`practice`（实践整理），存于 `ChatSessionData.ExpansionMode` 与 `chat_sessions.expansion_mode`；旧值加载时映射 `excerpt→concept`、`insight→auto`、`hypothesis→argument`、`procedure→practice`。底部操作栏仍为 `Auto,*,Auto`：96px `ExpansionModeComboBox`（Automation Name「扩写方向」）+ 3 个短词条 `PromptSuggestions` + 28×28 `QuoteCurrentSelectionButton`，同排 28px；顶部保留 `ReapplyModeFirstTurnButton`（按当前方向重做首轮）。新对话重置 `auto`，用户也可直接在输入框自由描述目的与期望效果。
- **ExpansionSpec、两级路由与三种执行模式**（`ExpansionWorkflowModels.cs`、`ExpansionIntentAnalyzer.cs`、`ExpansionPlanRuntime.cs`、`ExpansionReviewer.cs`、`ExpansionWorkflowPlanner.cs`、`ExpansionChatViewModel.Workflow.cs`）：每次扩写先形成 `ExpansionSpec`（`purpose/contentFocus/audience/depth/outputForm/allowResearch/source/assumptions`；`source=explicit/inferred/confirmed`），能推断就直接做并记录假设；仅当不同理解实质改变结果且未被用户要求“直接做”时，用原生 `ask_user` 一次集中追问（`StageSpecClarification`），答卡后标 `confirmed` 再继续。`ExecutionMode` 为 `lightweight`/`simplified-full`/`full`：先按意图/复杂度与显式指令分轻量或完整族；需要完整族时按**首轮实际源内容**（有选区取首轮 QuotedText/快照，纯输入取首轮输入，不含参考片段字数；后续追问结合首轮源长度）与预期输出长度细分——源内容 `<=2000` 字且输出适中走 `simplified-full`（`ExpansionExecutionModes.SimplifiedFull`），`>2000` 字走 `full`。显式“直接写/轻量模式/不要计划”优先 Lightweight；显式“简化完整流程”强制 SimplifiedFull；显式“完整工作流/完整流程”按上述长度选择 Full 类型；显式“逐任务完整流程/逐任务执行”或长文输出要求（万字、逐章长文、长篇正文等）即使源短也走 Full。轻量模式不创建 Plan/Outline，单 Agent 工具循环完成内闭环，纯文本仍 1 次主对话 HTTP；轻量自检强多目标缺口仍可升级（移除中间草稿气泡，不改变显式“直接写”首轮轻量优先级）：按同一 Full 类型规则分流——首轮源 `<=2000` 且非长文/逐任务要求升级 `simplified-full`，`>2000` 或明确长文/逐任务升级 `full`；SimplifiedFull 自身运行中**绝不自动升级 Full**、不静默切模式，编辑/重做首轮重新路由。
- **SimplifiedFull 固定轻完整流程**：本地当前笔记参考准备（Research，不单独 LLM）→ 1 次 LLM 同时产出覆盖清单 Plan + Outline（Plan 项只作覆盖清单，不逐任务发 LLM、不跑 DAG/parallelGroup、不做局部重规划）→ 1 次 LLM 直接产出完整草稿 `CurrentDraft` → 1 次 Reviewer → 仅 blocker/major 时最多 1 次整体修订（`SimplifiedRevisionPhaseMarker`，用完整草稿+结构化问题清单，不重跑 Reviewer LLM）→ 本地交付/写回。正常 3 次 LLM、修订最多 4 次。修订结算诚实：`Review.ActionTaken` 标记步骤完成但 `Passed` 按结果定——修订为空则保留修订前 `BestDraft` 与原 `UnresolvedIssues`/`BestUnresolvedIssues`、`Passed=false` 并给非模态提示；修订非空则用 `ExpansionReviewer.Review`（不携带旧模型问题、不发模型审查请求）做本地硬检查（口吻、联网声明、焦点等），仍有 blocker/major 时 `Passed=false`、`CurrentDraft` 与 `BestDraft` 均为该修订稿并同步保留真实未解决问题，本地硬检查通过才 `Passed=true` 并清空已解决项。`Passed=false` 时未解决问题展示在聊天/回执气泡说明中，写回笔记的正文始终干净；输出预算不足（如 `finish_reason=length`）保留 Plan/草稿并给非模态提示。交付：纯输入追加 AI 文本气泡；有源选区且未明确“只预览/只讨论/不要写回”时由 C# 调 `ExpansionEditExecutor.ExecuteLocalReplacementAsync` 直接整体替换源选区（不经 LLM 抄全文入 `apply_edit`，复用 `BeginPreviewUpdateBatch`、单 `UndoStack` 组、`ApplyEditReceiptData` 回执卡与精确撤销、`ANCHOR_NOT_FOUND`/`ANCHOR_NOT_UNIQUE` 等错误码，只改缓冲区标 `*` 绝不自动写 `.md`；失败时回执/提示并报错且候选正文保留在聊天气泡）。
- **Full（长文逐任务）与 Reviewer、口吻契约、持久化**：Full 保留原有 `plan→research→outline→tasks→synthesis→review` 逐任务 DAG 机制与局部 `AddTasks/AdjustTasks`/重规划；Plan 任务字段与状态同前，Outline 通过 `ApplyOutlineRevisionAsync` 独立修改不重置任务。Reviewer 维度为意图符合/原意/准确/完整/逻辑/重复/范围/术语/来源/口吻（10 维，`ExpansionReviewer.Dimensions` 另加本地元叙述正则兜底检查，危险字符串全局替换禁用），blocker/major 驱动修订/局部重规划，minor 不阻止交付；Full 默认最多 2 轮审查修订（钳制 1～3），撞上限输出 `BestDraft` 并在正文末尾列「未解决问题（已达修订上限）」（SimplifiedFull 只把未解决问题写进聊天交付文本，不污染写回笔记的正文）。**统一笔记正文口吻**：`ChatPromptBuilder.ExpansionVoiceInstruction` 注入所有扩写 system prompt（问答不注入）并在 `BuildTaskPhasePrompt`、`SynthesizeDraftAsync`、Reviewer 提示、`DeliverReviewedDraftAsync` 写回 guidance（要求 `apply_edit` content 原样保持正文口吻、严禁“原笔记认为/原文指出/作者提到/本文将扩写/改写后/参考某笔记可知”等元叙述与改写报告口吻）及 SimplifiedFull 各阶段用户提示中显式强调；用户明确要求点评/版本比较/改写说明时例外，保持原意/限定条件/术语/技术准确。内容来源五分法与 `SourceRecords` 不变。`ExpansionWorkflow` 快照（`ExecutionMode` 支持 `simplified-full`，`ActiveStage` 复用 plan/research/synthesis/review 阶段名）持久化到 `expansion_workflow_json`，跨重启与历史归档/恢复完整恢复；三模式阶段 `ask_user` 均原生卡暂停、重启提交后按 `ExecutionMode`+`ActiveStage` 精确续跑对应流程，不串到别的模式。`ExpansionWorkflowSummaryText` 区分「简化完整流程 / 完整流程 / 轻量自检」（无图形化 DAG）。
- 输入区进行中 `发送` 切 `停止生成`：流式有文本保留部分文本并标“已停止”（标记不入 `Content`）计入历史；非流式零文本取消只留 user、不插空 assistant、不弹错误框。生成期间禁止并发发送/编辑/重生成。
- 原生对话工具循环每次报文 `messages = [system: 角色说明 + ExpansionSpec/方向/来源规则 + 本轮生效本地参考] + 完整线性历史`；完整工作流的内部阶段调用同样携带该完整线性历史（经 Sanitizer 配对），把当前阶段任务提示附加在末尾 user 消息（末尾非 user 时追加 user 消息），阶段内部草稿只写 Plan 任务产物，不作为闲聊气泡插入历史。历史参考快照仅供 UI 展示；检索取最近 2 轮完整对话 + 当前问题；**不截断历史、不做摘要压缩**，超限明确报错。
- 编辑用户消息：截断该条之后全部历史（扩写成对移除工具调用与 tool 结果）并重新检索生成。扩写引用卡仅空白会话可生成且不随光标变化；`新对话` 不弹确认直接清空当前扩写会话视图与草稿（非空旧会话先自动归档到扩写历史，当前激活会话仍存 `chat.db` 的 `expansion` 行，历史存 `expansion-history:*` 行）。扩写标题栏右侧历史图标按钮可查看/恢复/删除历史，恢复后可继续追问（新工具调用基于最新文档定位，旧回执跨进程只读）。「参考当前笔记其他段落」开关（`ReferenceNotesToggle`，AutomationId 不变）默认开：**扩写参考仅限当前源笔记其他段落，绝不检索其他笔记**（QA 仍全库检索不变）——检索传 `SemanticSearchOptions.IncludedRelativePaths=[SourceNoteRelativePath]` 在 Top-K 与合并/占位之前过滤（单包含路径时放开单篇 2 条占位限制），VM 侧 `GetEffectiveExpansionReferences()` 对 `AccumulatedReferences` 也按当前笔记路径与源选区 `ChunkExclusion` 二次过滤，旧会话其他笔记参考只保留在存储/历史消息快照而不进新请求；纯输入（无 `SourceNoteRelativePath`）完全不做全库检索、有效参考为空。后续追问去重追加（每轮 `ceil(Top-K/2)`，累计上限 20），首轮原始参考保留；开关关闭当轮不新检索但保留已有当前笔记有效参考。Full Research 同样限当前笔记并清理非当前笔记 `ResearchNotes`。带引用首轮编辑只改 Prompt（引用快照不变），纯输入首轮改全文，后续追问编辑回滚该轮起的追加参考。

### 当前 UI 契约（以 [docs/ENGINEERING.md](docs/ENGINEERING.md) 第 3 节和代码为准）

- 固定浅色暖纸主题、简体中文硬编码文案（不做主题/语言切换框架）；48px 矢量活动栏三项（笔记列表/AI 问答/扩写）。
- **Markdown 单栏预览契约**（详见 [docs/MARKDOWN_PREVIEW_SPEC.md](docs/MARKDOWN_PREVIEW_SPEC.md)）：
  - `EditorTabViewModel.IsPreviewMode`（默认 false，仅存内存不持久化，重启恢复全为编辑态）控制同一编辑区 `TextEditor`（`IsEditorContentVisible`）与全局共享唯一预览控件 `MarkdownPreviewPresenter`（叠放在编辑区上层）互斥显示；格式化工具栏固定高度三列 `Grid`（左保存、中格式化按钮组、右切换按钮），预览态保存可见可用、格式化按钮 `IsVisible=false`。
  - 快捷键单通道：`Ctrl+E` 仅 Ctrl（排除 Shift/Alt）双向幂等切 `SetPreviewModeAsync(tab, target)`（内部不翻转两次）；预览焦点在 WebView 时由 `preview.js` 捕获阶段 `keydown`（忽略 `e.repeat`、仅 Ctrl 不带 Shift/Alt，`preventDefault`+`stopPropagation`）桥接 `togglePreview`/`save`/`toggleLeftPanel`，C# `MarkdownPreviewShortcutFilter` 再做 200ms 同动作去重；**关键**：`NativeWebView` 会把 WebView2 按键重定向为 Avalonia `KeyDownEvent` 冒泡到窗口隧道，故 `OnWindowKeyDownTunnel` 对 `e.Source` 属于 `NativeWebView`/`MarkdownPreviewPresenter`（含其视觉祖先链）的事件一律立即 return 且不置 `Handled`（实测不早退会导致 `Ctrl+B` 在隧道与桥各折叠一次而抵消）；`Ctrl+C` 完全不拦截（浏览器原生跨段落复制）；`Ctrl+Shift+V` 预览绝不占用，且因 AvaloniaEdit 默认只绑 `Ctrl+V`，已在每个 `TextEditor.KeyBindings` 显式补 `Ctrl+Shift+V` 纯文本剪贴板粘贴（单 Undo 组）。
  - 预览数据源为当前 `Document` 文本；纯内存 `LastRenderedSourceText`（成功生成 HTML 的快照）+ `CachedBodyHtml` + `GeneratedHtmlVersion` 与 Presenter 的 `CurrentTabId/CurrentHtmlVersion` 区分「文本未变/HTML 已生成/已上屏」。Markdig 解析在后台 `Task.Run` 执行、静态管道线程安全；快照先比 `Length` 再 `Ordinal` 比较，一致则不跑 Markdig；同 Tab 且共享视图已显示该版本时连视图方法都不调（图片文件 mtime/长度指纹变化时仅调 `RefreshImagesAsync` 更新 `img` 的 `iv` 查询参数，不换 DOM、不重跑 Markdig）；共享视图被别的预览 Tab 占用且本 Tab 快照未变时只重灌 `CachedBodyHtml`；上屏失败再次进入复用缓存 HTML 重试。严禁引入预览防抖 `DispatcherTimer`/`Task.Delay`；预览态独立 `TextChanged` 回调首行早退（不破坏 EditorTab 脏标记与 Workspace 草稿回调），批量改写由 `BeginPreviewUpdateBatch` + 合并后的 `DispatcherPriority.Background` 单次检查收敛，单 Tab `PreviewRenderGate` 串行并复读最新文本丢弃旧结果，非激活预览 Tab 不推送共享 WebView。
  - Markdig 管道固定 CommonMark + `UsePipeTables` + `UseTaskLists` + `UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)` + `UseAutoLinks` + **`UseFootnotes()`** + `DisableHtml()`（不开 Mathematics；脚注 HTML 正常渲染，脚注 `#fn:` 锚点点击同当前笔记 `#` 规则提示不支持定位）。代码块由自定义 `CodeBlockRenderer` 输出带语言标签和复制按钮的 DOM，本地内嵌 `highlight.js 11.13.0`（官方 `cdn-release` 构建，SHA-256 `06304a5d...92aba`，许可证为 **BSD-3-Clause**，随源码 `Assets/MarkdownPreview/highlightjs.LICENSE.txt`）离线高亮；复制代码经桥发给 C# 用 `IClipboardService` 写剪贴板。
  - 链接 JS 用 `getAttribute("href")` 保留原始目标。`http/https` 用系统默认浏览器外开（`IExternalLinkOpener`）；其余协议、`//` 网络路径给「仅支持打开 http/https 外部链接」状态提示不导航；本地 `.md` 支持相对路径和以 `/` 开头的 `notes/` 根路径，剥离 fragment 与 query（跨笔记 fragment 不滚动），`..` 越界/非 `.md`/不存在文件只发状态栏提示不开 Tab 不建文件；打开或复用互链目标统一 `OpenNoteAsync(..., ensureEditMode: true)` 回编辑态（未打开新建也是编辑态）。当前笔记内 `#标题` 链接**不跳转、不切编辑态、不碰 DOM**，仅状态栏提示「暂不支持笔记内标题定位」。`OpenNoteAsync` 默认 `ensureEditMode: true` 覆盖笔记列表、关键词（内容/纯文件名）与语义搜索定位、问答/扩写参考来源定位 `OpenReferenceAsync`；用户点 Tab 标签 `SelectTab` 保持各 Tab 原预览模式。
  - 图片仅限 `notes/` 目录内相对路径（解码后解析，`/` 开头根路径图片按不支持处理）、扩展白名单 `.png/.jpg/.jpeg/.gif/.webp/.bmp`（不含 `.svg`）；`http/https` 图片输出 `[网络图片]` span 不发请求，越界/盘符/非白名单输出占位 span，404/解码失败由 JS `error` 捕获替换为保留 alt 的占位。
  - 回环服务 `MarkdownPreviewLoopbackServer`（DI 单例懒启动、退出随 ServiceProvider 释放）：普通非管理员 `HttpListener` 仅绑显式空闲端口 `http://127.0.0.1:<port>/`（`127.0.0.1:0` 会报 87，实测不可写 0），128 位随机 token 首段校验，仅 `GET`（其余 405），解码段拒绝 `/ \ % :` 等绕过；固定路由 `/page`、`/assets/{style.css,preview.js,highlight.min.js}` 对应 `MyNote.dll` 内嵌 `EmbeddedResource`（固定映射 `Assembly.GetManifestResourceStream`，后台线程不依赖 UI 线程的 `AssetLoader`）及 `/image?src=` 白名单图片，严格 CSP（`script-src 'self'`，`connect-src 'none'` 等）+ 无 CORS 头 + 日志脱敏。
  - 宿主选型为公开 `NativeWebView` 默认原生 HWND（`ExperimentalOffscreen=false`）+ `AdapterPreference=[WebViewAdapterType.WebView2]`（禁止回退 WebView1），JS 桥统一 `invokeCSharpAction(JSON.stringify(obj))`（包内 WebView2 注入 `window.chrome.webview.postMessage` 包装函数），`NavigationStarted` 非骨架页一律 Cancel、`NewWindowRequested` 一律 Handled=true 并交统一链接处理。缺 WebView2 Runtime 或初始化失败时 Presenter 显示中文非模态兜底页（含「返回编辑」按钮），绝不崩溃或阻塞启动；模型缺失时构建 DI/首次切预览也不触发 ONNX 加载。
- 主窗口顶部 36px 自定义标题栏（`WindowDecorations="BorderOnly"`，右上角放全局激活档案切换按钮（插头图标 + 当前方案名，弹出菜单切换，底部「管理 API 方案…」直达设置 API 方案 Tab）与设置图标按钮），下方 `[48px 活动栏（底部 << 收起 / >> 展开按钮互斥同位）][左侧三视图面板（默认 320px，分隔条可拖宽 260～520px，可收起为 0 宽）][常驻编辑器工作区（Tab 条（左端侧栏开关）在上、格式化工具栏居中、TextEditor 在下，无“笔记工作区”面包屑行）]`，底部状态栏；切换左栏、拖宽或收起面板**不销毁/重建**编辑器与输入状态。笔记列表采用可展开月份（含数量）、文件名 + 修改时间两行条目；新建从顶部 `＋` 展开内联输入，重命名/删除在条目 `…` 菜单。搜索、新建、刷新、设置、新对话、复制、重生成、编辑等高频明确动作用矢量图标（保留 Tooltip 与 Automation Name），保存/发送为图标 + 文字，扩写 AI 文本气泡无写回四按钮，修改结果以原生回执卡（文字链接「查看改动」「撤销本次修改」）与提问卡（`AskUserSubmitButton`）呈现。主窗口与设置窗口关闭统一走 `Close()` 以触发原有关闭/草稿保存流程。
- 右上角全局激活档案下拉 + `设置` 按钮打开同一个统一设置窗口（含自定义标题栏，内分「检索设置」默认、「本地模型与下载」、「API 方案」三个 Tab，三个 Tab 名称与默认选中不变）；「扩写工具循环」预算组放在「检索设置」Tab 底部，跟随全局「保存设置」原子持久化；自定义模型下载根地址只在统一设置页的「本地模型与下载」Tab 提供，首启阻塞下载引导页不放该输入框。API 方案 Tab 为方案列表 + 编辑详情，高级设置默认折叠，底部「保存设置」统一保存当前方案，切换/关闭有未保存修改时三按钮确认。

## 6. 工作纪律与验收要求

- **先查现状再改**：查看 `git status`、相关源码与测试；不擅自回滚用户未提交改动，不顺手修复无关缺陷或改宽既有断言。
- **V1/当前范围外项**（除非用户明确要求扩展，完整清单见 [docs/ENGINEERING.md](docs/ENGINEERING.md) 第 7 节；笔记单栏 Markdown 预览已由用户解禁）：macOS/Linux 系统适配（预览层架构预留跨平台但 Mac 未实测）、云同步/多设备、自定义数据根目录、正文自动保存、左右分栏或独立 Tab 预览、AI 气泡 Markdown 渲染、`[[双链]]`/图片插入粘贴、Mermaid 图形化/数学公式排版/网络图片加载、深色主题切换、多语言框架、标签/收藏/移动/复制/回收站恢复界面、查询改写、上下文自动压缩、问答多会话管理（扩写历史归档/恢复已实现）、Python 运行时。
- **新逻辑配测试**：沿用 xUnit v3 + Headless + 回环 HTTP 测试模式。日志、报告、提交与 zip 中不得泄露真实 API Key。
- **三层验收如实区分**：① 自动化单元/Headless/集成测试；② 发布 exe / zip 进程级冒烟；③ 真人视觉、手感、跨干净物理机、真实收费 API 联调。未实际执行的第③类必须标“未验证（待用户手测）”，不得冒充已验证。历史遗留未验证项清单见 [docs/V1_ACCEPTANCE_REPORT.md 第 15 节](docs/V1_ACCEPTANCE_REPORT.md)。
- **模型与发布清理**：仓库长期只保留根 `models/` 一份基准权重；发布冒烟或测试放入 `publish/` 或 `bin/` 的临时模型副本验收后清理。交付干净 zip 前确认不含个人 `notes/`、`config/settings.json`、`data/`、`logs/`。
