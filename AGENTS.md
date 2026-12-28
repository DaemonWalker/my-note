# AGENTS.md — MyNote 项目协作指南

本文件只保留 AI Coding 新会话必需的入口、常用命令与不可违背的红线。详细参数与交互流程请按链接阅读对应章节，不要凭历史文档回退现状。

## 1. 项目定位与当前状态

- **MyNote V1**：Windows x64 本地优先学习笔记工具；纯文本 Markdown 是唯一正文事实来源，本地离线 BGE 向量检索（不调 LLM），外加基于本地 RAG 的 AI 问答与扩写 Agent。
- 技术栈：C# / `net10.0` / Avalonia `12.2.2` / AvaloniaEdit `12.0.0` / Markdig `1.3.2` / `Avalonia.Controls.WebView` `12.1.2`（WebView2）/ ONNX Runtime（FP32 `bge-small-zh-v1.5`）/ SQLite / xUnit v3 + Avalonia Headless；交付为免装 .NET 的 `win-x64` 自包含便携目录与 zip。
- M0～M6 已完成，发布基线 tag `v1.0.0`（`32e30bb`）。动手前先 `git status` 并阅读相关代码与测试；工作区可能存在未提交改动，**不要覆盖用户改动**，也不要轻信旧文档“尚未开始编码”的描述。

## 2. 文档地图与冲突优先级

| 资料 | 作用与章节索引 |
|---|---|
| [README.md](README.md) | 人类开发者快速入口：预览说明、`start-app.cmd` 运行、构建/打包命令 |
| [docs/ENGINEERING.md](docs/ENGINEERING.md) | **现行工程与 UI 契约**：§2 全局约束、§3 UI 布局、§4 目录结构、§5 跨模块/扩写 Agent 契约、§6 测试发布细则、§7 范围外清单、§8 Markdown 单栏预览完整契约 |
| [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) | **需求与技术定案**：以 **2、5.8、7、9 节**为准（笔记/草稿 §2.3 与 §9.2 第 4 项、切片 §5.8、检索 §9.4、LLM §2.9 与 §9.2～9.4）；外观条款以 `ENGINEERING.md` 为准 |
| [docs/ACCEPTANCE_REPORT.md](docs/ACCEPTANCE_REPORT.md) | **累计验收报告**（§1～§18 为 V1 基线存档，后续版本追加新节）；**§15 为待手测/跨机清单**；§19 为单栏预览验收证据 |

- **冲突顺序**：用户当前明确指示 > 当前代码与测试 + [ENGINEERING.md](docs/ENGINEERING.md) > [REQUIREMENTS.md](docs/REQUIREMENTS.md) 定案章节（2、5.8、7、9）> [ACCEPTANCE_REPORT.md](docs/ACCEPTANCE_REPORT.md) 与 tag `v1.0.0`。已删除的历史式样书用 `git show v1.0.0:<旧路径>` 查阅，不要恢复到工作区。
- **不要按旧文档改回**：编辑器已启用语法着色（[MarkdownHighlighting.cs](src/MyNote/Views/MarkdownHighlighting.cs)）并解禁**笔记 Tab 内单栏只读预览**（不做分栏/独立预览 Tab/打字实时刷新/AI 气泡 Markdown 渲染）；[app.manifest](src/MyNote/app.manifest) 的 `supportedOS`（`{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}`）是 `NativeWebView` 原生子窗口必需声明，**不可删除**；固定暖纸浅色主题 + 36px 自定义标题栏 + 可拖宽/收起侧栏，预览依赖系统 WebView2 Runtime、`UserDataFolder` 在 `data/webview2/`。

## 3. 构建、测试、运行与发布

本机 Git Bash 先补 dotnet 到 PATH（SDK 见 [global.json](global.json)：`11.0.100` 编译 `net10.0`）：

```bash
export PATH="/c/Program Files/dotnet:$PATH"
dotnet restore MyNote.sln
dotnet build MyNote.sln -c Release
dotnet test MyNote.sln -c Release --filter "Category!=OnlineModelDownload"

# 自包含发布、干净 zip 与进程级冒烟
dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote
py tools/package_m6_release.py
py tools/smoke_m6_publish.py
```

- **测试纪律**：UI 测试类加 `[Collection("AvaloniaUi")]`（禁并行）；测试绝不调用 Python，网络测试用本机回环服务（`FakeHttpServer.cs` / `LoopbackChatServer.cs`）。联网下载用例、`RequiresModel` 过滤、已知偶发用例仅 `readerChecks > 0` 失败时的单独重跑边界、跨盘硬链接限制见 [ENGINEERING.md §6](docs/ENGINEERING.md)。
- **本地运行**：日常 Debug 用根目录 [start-app.cmd](start-app.cmd)（自动把输出目录 `models` 联接到仓库根 `models/` 后启动 `MyNote.exe`）；不建议直接 `dotnet run`（见 `ENGINEERING.md` §6）。
- **打包安全**：`package_m6_release.py` 会删除 `publish/MyNote/` 下 `notes/trash/data/logs/config/models`，**只能在干净 publish 输出上运行**（或用 `--publish-dir` / `--zip-path` 隔离参数，见 `ENGINEERING.md` §6）。干净 zip 根直接放 `MyNote.exe` 与运行时 DLL（不套外层目录），不含 `model.onnx`、个人数据、API Key、Python 或 `.py`。

## 4. 核心硬约束速查（改相关模块前先读链接章节）

### 结构、路径与设置（[ENGINEERING.md §2、§4、§5](docs/ENGINEERING.md)，[REQUIREMENTS.md §9.2](docs/REQUIREMENTS.md)）

- 生产数据固定 **exe 同级** `notes/`、`trash/`、`models/`、`data/`、`config/`、`logs/`，不开放自定义数据根目录；内部持久化路径一律存**相对路径**，运行时基于 exe 根目录解析。
- 设置统一走同一个 `ISettingsStore` 原子写 `config/settings.json`，不得另建配置文件；损坏 JSON 不得用默认值静默覆盖含 Key 原文件；日志与报文错误展示必须脱敏。
- 开发基准模型只在仓库根 `models/bge-small-zh-v1.5/` 保留一份（Git 忽略），测试经 `MYNOTE_TEST_MODEL_DIR` 或默认路径只读加载，**禁止**把 `model.onnx` 复制进 `bin/`；`NativeRuntime/win-x64/` 的 6 个 VC++ CRT DLL 与 `Fixtures/` 基准/校准文件不可删除或漏提交。
- XAML 编译绑定必须写 `x:DataType`；公共能力经接口 + `Program.cs` DI 注册；文件扫描/SHA-256/ONNX/向量扫描/网络 I/O 放后台或异步，不阻塞 UI。

### 笔记与草稿（[REQUIREMENTS.md §2.3、§9.2 第 4 项](docs/REQUIREMENTS.md)）

- 仅新建/编辑/删除/重命名；同月文件名**不区分大小写**唯一（跨月可同名）；新建默认当月（选中月份分组则放该月）；月份与月内修改时间均倒序。
- 正文只手动 `Ctrl+S` 保存（UTF-8），**绝不自动保存 `.md`**；保存后立即返回 UI、后台异步更新索引。删除确认后移 `trash/` 并关 Tab 丢草稿；带 `*` 笔记重命名拒绝执行。
- 草稿缓存必须**原子写 + 单写者串行队列 + 单调 `generation` 丢弃旧写**；只在①保存成功②“不保存关闭”脏 Tab③删除笔记三处清除，**退出全量写草稿后绝不清空**；按落盘字节 SHA-256 检测外部变动/文件缺失，照常恢复并非模态提示。退出 App 不弹确认；关单个脏 Tab 弹三按钮。

### 切片、向量与检索（[REQUIREMENTS.md §2.5～2.6、§5.8、§9.2 第 6 项、§9.4 第 4 项](docs/REQUIREMENTS.md)）

- 规则 A 参数、向量输入前缀格式与 Tokenizer/池化/查询前缀口径严格按 §5.8、§9.2 执行（`<80` 合并、上限 `350`、硬上限 `450`、前缀 `50`、重叠 `0`、总长含特殊 Token ≤`512`）；**片段哈希只对正文原文计算**，改标题/文件名正文不变则复用向量。
- 语义搜索等待 `barrier`（可取消）；过滤条件在相邻合并与单篇占位**之前**生效；单篇默认最多占 Top-K 的 2 条、窗口不足扩大递补；低分列表从 `< threshold` 独立候选池计算；共用 `ISettingsStore` Top-K 与阈值（默认 `0.52`）。点击结果走原生 `Selection` 并持续保留选中供 `Ctrl+C`。

### 模型档案与 LLM（[REQUIREMENTS.md §2.9、§9.2 第 3 项、§9.3～9.4](docs/REQUIREMENTS.md)）

- 预制仅 DeepSeek 与 Kimi + 不限量自定义档案（一档案一模型），全局单一激活档案问答/扩写共用；URL 只去尾 `/` 补 `/chat/completions`，**不自动补 `/v1`**；快捷按钮只填含 `/v1` 的 BaseUrl，不加 `/models` 拉取按钮。
- 用 `HttpClient` + `System.Text.Json` + 手写 SSE，**不引 OpenAI SDK**；`Timeout.InfiniteTimeSpan`，空闲超时由底层 `Stream.ReadAsync` 读到任意字节（含心跳）重置。
- `ExtraJson` 顶层浅覆盖最后生效，按最终 `stream` 解析（含测试连接）；`stream_options` 仅对官方域名（`api.deepseek.com`/`api.moonshot.cn`/`api.moonshot.ai`）且最终 `stream=true` 且未在 `ExtraJson` 指定时默认补 `include_usage=true`（其余默认不发防本地端点 400）；每次 HTTP 调用的 token/缓存命中/思考 token/角色字符数/前缀哈希写入日志 `LLM Token 统计：` 行（仅日志，不上 UI）；自定义 Header 用 `TryAddWithoutValidation` 并区分内容头；`ApiKey` 非空才默认发 `Authorization: Bearer`。非 2xx 展示状态码与服务端原始 message。支持 `tool_calls` 拼装（`finish_reason="stop"` 但有非空 tool_calls 仍按工具处理）；测试连接最小请求不带 tools；问答不注入扩写工具。

### 问答与扩写 Agent（完整细则见 [ENGINEERING.md §5](docs/ENGINEERING.md) 与 [REQUIREMENTS.md §2.7～2.8.1](docs/REQUIREMENTS.md)）

- AI 气泡一律 `SelectableTextBlock` 纯文本原样显示；问答气泡严格只有**复制 / 重新生成**两动作，单会话 SQLite 持久化。进行中 `发送` 切 `停止生成`（流式部分文本保留并标“已停止”、标记不入 `Content`；非流式零文本取消不留空 assistant），生成期间禁止并发发送/编辑/重生成。
- **扩写是原生工具循环 Agent**：修改笔记由模型调 `apply_edit`、提问给选项调 `ask_user`；无写回四按钮、无气泡重生成；纯文本（含列 A/B/C）原样结束，**绝不自动重发纠格式**。`chat.db` 保持 schema **v4**；`tool` 消息落库但不单独成泡；`ToolCallHistorySanitizer` 在 HTTP 序列化前保证 `assistant.tool_calls` 与连续 `role:"tool"` 严格配对；未答卡重启可恢复，直接发消息先补 `skipped/user_replied_directly`。
- `apply_edit` 锁定会话源笔记相对路径，只改缓冲区标 `*` **绝不自动写 `.md`**（单 `UndoStack` 组、批量写入包 `BeginPreviewUpdateBatch`、每次调用一条汇总 tool 消息与一张回执卡；回执撤销只回滚未被用户改动的本次写入，重启后只读）。纯输入会话只发 `ask_user` 工具。预算/步数/重试上限、30000 字符参数流熔断、编辑/重做截断且默认不回滚已写文档修改等规则见 `ENGINEERING.md` §5。
- 模式下拉只含「AI 扩写」（`auto`，默认）与「AI 审计」（`review`），左侧栏标题为「AI 辅助」。旧 `concept/example/argument/practice` 与历史别名经 `ExpansionModes.Normalize` 归一为 `auto`；`ExpansionSpec` 澄清、三执行模式路由、SimplifiedFull/Full 流程与 `ExpansionVoiceInstruction` 只作用于扩写，跨重启按 `ExecutionMode + ActiveStage` 续跑。
- **AI 审计**：使用独立精简 prompt（不注入 `ExpansionSpec`、正文口吻、扩写结构或扩写路由）与原生 `submit_review`（只在该轮提交一次工具并暂停；首轮全量 `issues`、后续只提交本轮 `negotiating` ID 的新版本，不依赖 `response_format/json_schema`；纯文本原样显示不重发）。状态快照存 `chat_sessions.review_state_json`（保持 schema v4）：稳定 root id 追加版本、保留用户回复与决策历史，`pending/negotiating -> accepted/rejected`；已决定项对模型锁定，仅用户可在详情页改判或自定义回复重开。无「上一步」「撤销决策」或 undo 工具。汇总页分「将应用/不应用」，详情页未发送草稿持久化；停止只取消 HTTP，结束审计把未决项标 `skipped` 且不自动回写。只有显式点击「应用 N 项修改」后才把最新 `accepted` 交给 `apply_edit`（N 为意见数），读最新缓冲区并复用锚点/Undo 组/回执与精确撤销，绝不自动保存 `.md`。编辑器右键「AI 扩写」「AI 审计」在选区（无选区取含未保存改动的全文）自动归档旧会话、切到 AI 辅助建对应模式新会话并立即发送；空文档或正在生成时提示且不破坏当前会话。生成中、扩写未答卡或已有历史时禁止直接切换模式，审计工具阶段除显式回写外本地拒绝 `apply_edit`。
- **参考范围**：扩写参考**仅限当前源笔记其他段落**（`IncludedRelativePaths` 前置过滤 + `GetEffectiveExpansionReferences()` 二次过滤 + 源选区排除），纯输入不检索；QA 仍全库检索。历史**不截断、不做摘要压缩**（超限明确报错），工具循环与内部阶段报文均携带完整配对历史（格式见 `ENGINEERING.md` §5）。
- **上下文拼装、前缀缓存与请求可重建**：system prompt 只放会话内恒定内容（角色、方向、口吻、结构、工具与来源规则），**禁止**写入每轮检索参考、可变 `ExpansionSpec` 快照、审计状态/协商目标、工作流阶段指令或候选正文；这些易变内容冻结到当轮 user 消息的 `ModelContextText`（`chat_messages.model_context_text`，UI 仍只显示 `Content`），无新用户气泡的协商/回写轮或内部阶段则作为**新的尾部 user 消息**追加（绝不改写最后一条历史 user 消息），审计自由追问仍带 `GetReviewTools()` 保持工具 schema 恒定（仅显式回写 `apply_edit` 阶段切换工具集并记 `change`）。所有对话/工具循环/内部阶段请求统一走 `SendRecordedChatAsync`：纯函数 `BuildRequestMessages` 构建 → 追加全量 `ChatRequestHeaderRecord`（存 `chat_sessions.request_headers_json`）→ **`await PersistSessionAsync()` 先落库** → 才调 HTTP；事后可用 `RebuildRecordedRequest` + `MessagesSha256` 对未截断覆盖的历史逐字节重放。`chat.db` 保持 `PRAGMA user_version=4`（沿用幂等补列）。

### UI 与 Markdown 预览（[ENGINEERING.md §3、§5、§8](docs/ENGINEERING.md)）

- 固定暖纸浅色主题、简体中文硬编码；主窗口结构、图标/文字按钮与 Automation Name 规范、不销毁编辑器的侧栏收起/切换、三 Tab 统一设置窗口（名称与默认 Tab 不变、预算组位置、首启引导不放自定义下载源输入框）均以 `ENGINEERING.md` §3 为准；窗口关闭统一走 `Close()`。
- 预览 `IsPreviewMode` 仅存内存，`TextEditor` 与全局唯一共享 `MarkdownPreviewPresenter` 互斥；`Ctrl+E` 仅 Ctrl 幂等切换。**快捷键关键**：`OnWindowKeyDownTunnel` 对 `e.Source` 属于 `NativeWebView`/`MarkdownPreviewPresenter` 视觉链的事件必须立即 `return` 且不置 `Handled`（交给 `preview.js` 桥 + 200ms 去重），否则 `Ctrl+B` 双折叠抵消；`Ctrl+C` 不拦截，`Ctrl+Shift+V` 在编辑器显式绑定纯文本粘贴。
- 预览**禁止**引入防抖 `DispatcherTimer`/`Task.Delay`，按 `ENGINEERING.md` 第 8 节的快照比对、`BeginPreviewUpdateBatch` 合并与 `PreviewRenderGate` 串行机制执行；Markdig 管道、`DisableHtml`、本地 highlight.js、链接/图片白名单（仅 `notes/` 内位图）、回环 token/GET/CSP、`NativeWebView` 原生 HWND 仅 WebView2（不回退 WebView1）、缺运行时中文非模态兜底等安全底线不得放宽。

## 5. 工作纪律与验收

- **先查现状再改**：不擅自回滚用户改动、不顺手修无关缺陷或改宽断言；新逻辑同步配测试（xUnit v3 + Headless + 回环 HTTP）。
- **范围外项**（未经用户明确要求不做，完整清单见 [ENGINEERING.md §7](docs/ENGINEERING.md)）：macOS/Linux、云同步、自定义数据根目录、正文自动保存、分栏/独立 Tab/打字实时预览、AI 气泡 Markdown 渲染、`[[双链]]`/图片插入粘贴、Mermaid/公式/网络图片/SVG、深色主题、多语言、标签/收藏/移动/复制/回收站恢复界面、查询改写、上下文自动压缩、问答多会话、Python 运行时。
- **三层验收如实区分**：① 自动化测试；② 发布 exe / zip 进程级冒烟；③ 真人视觉/手感/输入法、干净物理机、真实收费 API。未实际执行的第③类必须标“**未验证（待用户手测）**”，不得冒充已验证（历史清单见 `ACCEPTANCE_REPORT.md` §15）。
- **安全与清理**：日志、报告、提交与 zip 不得泄露真实 API Key / `Authorization`；仓库只保留根 `models/` 一份基准权重，临时模型副本验收后清理；交付 zip 前确认不含个人 `notes/`、`config/settings.json`、`data/`、`logs/`。
