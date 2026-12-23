# M5 验收报告：AI 问答与上下文扩写完整闭环

- 里程碑范围：`specs/M5_CHAT_AND_EXPANSION.md`（M5-1 通用聊天组件与持久化、M5-2 AI 问答、M5-3 扩写 Tab、M5-4 扩写写回）。
- 前序基线：M0 `0e88793`、M1 `c92d625`、M2 `8befb8a`、M3 `a058050`、M4 `27e9a43` 已完成并通过验收；M5 开始前 `git status` 干净、基线 `dotnet test` 实测 **197/197 通过**。
- 执行环境：Windows x64，`export PATH="/c/Program Files/dotnet:$PATH"`，SDK `11.0.101`（`global.json` 固定 `11.0.100`），目标框架 `net10.0`，Avalonia `12.2.2`、AvaloniaEdit `12.0.0`。
- 包依赖：M5 新增 NuGet 包为 **0**；未引入 OpenAI 官方 SDK、Markdown 渲染库或 WebView；LLM 请求复用 M4 `IChatClient`（`HttpClient` + `System.Text.Json` + 手写 SSE）。
- 测试与收费 API 边界：App 运行与测试执行全程零 Python、零真实收费 API；M5 单元/Headless 测试使用 fake `IChatClient` / fake `ISemanticSearchService` 与 C# `TcpListener` 回环 HTTP/SSE 服务器（M4 既有 `LoopbackChatServer`）；真实 BGE 集成测试使用只读开发基准模型 `models/bge-small-zh-v1.5/`（不复制进 `bin`），LLM 走 C# 回环假服务。发布冒烟脚本 `tools/smoke_m5_publish.py` 仅在开发期人工执行，使用进程内 Python 标准库 `ThreadingHTTPServer` 模拟回环 OpenAI 服务，不被 App 或测试调用。

## 1. 范围完成项与定案边界核对

- **正式视图替换占位**：`MainWindow.axaml` 中 M0 的 AI 问答冒烟气泡与 M5 占位文字已替换为正式问答面板与扩写面板。保留 M0 外壳测试依赖的控件类型与名称（`StackPanel` 根 `ChatPanel`/`ExpansionPanel`、`TextBox` `ChatInputBox`/`ExpansionInputBox`），输入草稿跨面板切换保持，常驻编辑器工作区与 `TextEditor` 实例不因切换左栏视图而重建。
- **气泡与引用卡**：正文与引用卡原文均用 `SelectableTextBlock`（设 `Background="Transparent"` 保证鼠标命中与划选手感）纯文本原样显示，`**`、`` ` ``、三反引号不渲染；`IsStopped` 仅以独立 `已停止` 标签呈现，不拼入 `Content`。带引用首轮 user 气泡上方显示只读引用卡（`引用自：文件名` + 引用原文），下方显示 `Content` Prompt（`Content` 为空时隐藏空白文本块但仍提供 `编辑` 按钮）；编辑态引用卡保持只读，内联框只编辑 `Content`。
- **气泡按钮精确边界**：
  - 问答 AI 气泡严格 2 个按钮：`复制`、`重新生成`；无插入、替换或写回按钮；`停止生成` 只在底部输入区原位替换 `发送`。生成期间 `发送` 切 `停止生成`，`重新生成`、`编辑`、`清空/新对话` 的 `IsEnabled` 与命令 `CanExecute` 均禁用（Avalonia 12 下 `Button` 不随 `Command.CanExecuteChanged` 自动改 `IsEnabled`，故所有需要禁用的按钮都显式绑定了 `IsEnabled`）。
  - 扩写 AI 气泡严格 3 个按钮：`插入到光标后`、`替换选中内容`、`复制 Markdown`；不新增第四个 `重新生成` 气泡按钮（扩写重发通过消息 `编辑` 或追问完成）。纯输入来源 `替换选中内容` 直接 `IsEnabled=false` 并带说明 Tooltip，命令 `CanExecute` 同样返回 false。
- **并发门禁**：`IsGenerating` 期间屏蔽并发 `SendAsync`，输入区 `停止生成` 只取消当前 `_activeCts` 令牌，不弹错误框（全界面所有提示/错误均为非模态内联条 `NoticeText` / `ErrorText`，唯一模态弹窗是扩写顶部 `新对话` 确认框）。

## 2. SQLite 会话 schema、事务与便携路径

- 存储文件：`data/chat.db`（与 `data/index.db` 分开），路径集中在 `AppPaths.ChatDatabaseFile`。DI 注册单例 `ChatDatabaseStore`（集中持有一条 `Pooling=false` 连接 + `SemaphoreSlim` 串行门），统一设置 `PRAGMA journal_mode=WAL; synchronous=NORMAL; foreign_keys=ON; busy_timeout=10000;`，`PRAGMA user_version = 1`，幂等 `CREATE TABLE IF NOT EXISTS`。
- 表结构（`CurrentSchemaVersion = 1`）：
  - `chat_sessions(id TEXT PK, updated_at TEXT NOT NULL, reference_notes_enabled INTEGER NOT NULL DEFAULT 1, initial_knowledge_text TEXT NOT NULL DEFAULT '', initial_prompt TEXT NOT NULL DEFAULT '', source_note_relative_path TEXT NULL, source_start_offset INTEGER NULL, source_end_offset INTEGER NULL, source_text_snapshot TEXT NULL, original_references_json TEXT NOT NULL DEFAULT '[]', accumulated_references_json TEXT NOT NULL DEFAULT '[]')`。问答与扩写各只有固定主键行（`'qa'`、`'expansion'`），不建会话列表。
  - `chat_messages(id TEXT PK, session_id TEXT NOT NULL REFERENCES chat_sessions(id) ON DELETE CASCADE, role TEXT NOT NULL CHECK(role IN ('user','assistant')), content TEXT NOT NULL, quoted_text TEXT NULL, has_source_selection INTEGER NOT NULL DEFAULT 0, source_note_relative_path TEXT NULL, source_start_offset INTEGER NULL, source_end_offset INTEGER NULL, source_text_snapshot TEXT NULL, sequence INTEGER NOT NULL, created_at TEXT NOT NULL, is_stopped INTEGER NOT NULL DEFAULT 0, references_json TEXT NOT NULL DEFAULT '[]', added_reference_ids_json TEXT NOT NULL DEFAULT '[]', UNIQUE(session_id, sequence))`；索引 `ix_chat_messages_session_sequence(session_id, sequence)`。
  - `added_reference_ids_json` 即每轮 user 消息对应的 `PerTurnAddedReferenceIds`（本轮实际追加进累计参考的 `ReferenceSnapshot.Id` 列表），与消息行同事务写入，供编辑后续轮精确回滚；`ReferenceSnapshot` 内含 `Id / NoteRelativePath / NoteTitle / HeadingPath / StartOffset / EndOffset / Text / Score / LineHint / ContentHash / SourceChunkIds`。
- 事务一致性：`SaveSessionAsync` 在单个 SQLite 事务内 upsert 会话行、删除该会话旧消息并按 `Sequence` 顺序写回当前保留的全部消息（消息 `Id` 为稳定 GUID，保留不变）。user 消息与截断/编辑/回滚先同事务落库，AI 完成或用户停止有部分非空文本后再把 AI（含 `IsStopped`）与该轮参考快照一起同事务落库一次；流式生成中的 UI 更新只替换同一活动气泡内存文本，不重复写库。
- 相对路径便携约定：会话与消息存 `SourceNoteRelativePath`（相对 `notes/` 的正斜杠路径，如 `2026-12/xxx.md`），参考快照存 `NoteRelativePath`；运行时用 `NotePathUtility.ResolveFromNotesRelativePath(Paths.NotesDirectory, ...)` 解析为当前根下规范化绝对路径，写入时用 `NotePathUtility.ToNotesRelativePath` 转成相对路径（不存绝对路径）。工作区草稿沿用 M2 已有的相对路径实现（`WorkspaceDraftEntry.RelativePath` 与 `ActiveNoteRelativePath`，`DraftStore` 写 `data/draft-cache.json`），测试断言 `draft-cache.json` 中不含绝对根路径。

## 3. 报文与检索精确契约实现

### 3.1 纯函数组装（`ChatPromptBuilder`）

- `BuildChatMessages(session, currentReferences, systemPrompt)` 纯函数：`messages[0]` 固定 `role="system"`，其后严格按 `Sequence` 拼接会话全部保留消息，不截断、不摘要。
  - 普通 user content = 原始 `Content`；assistant content = 原始 `Content`（不含“已停止”字样）。
  - 扩写首轮 `QuotedText` 非空 user content 精确模板：`【知识点原文】\n{QuotedText}\n\n【扩写要求】\n{Content 非空填 Content，否则填“请直接对以上知识点进行扩写。”}`。
  - 非流式取消留下的孤立 user（无后续 assistant）保留在 DB 和后续 `messages` 中按 Sequence 原样发送，不伪造回复。
- `BuildSystemPrompt(isExpansion, effectiveReferences)`：角色说明（问答基于问题与可选本地参考回答 / 扩写根据知识点与要求协助扩写修改）+ `【本轮本地参考上下文】`，每条参考用 `--- 参考 N ---` 分隔并标注来源文件名、章节路径与原文正文（不混入向量索引标题前缀格式）；无参考时明确写入 `本轮未检索到达到阈值的本地参考`。
- 参考选择：问答只注入本轮检索得到的 `MainResults` 为 `currentReferences`（历史各轮 `References` 仅用于 UI 来源展示、点击跳转与追溯，不重复注入后续轮 `system`；低分 `LowScoreResults` 从不注入）；扩写注入会话持久化的 `AccumulatedReferences`（开关关闭时仍照常注入）。

### 3.2 检索句、排除自身与追加/回滚规则

- 常量 `RecentTurnsForRetrieval = 2`。`BuildRetrievalQuery(messages, currentUser)` 只取当前 user（`Sequence < current.Sequence`）之前**最近 2 组紧邻完整 user–非空 assistant**（含被停止非空 assistant；孤立 user 不计入完整轮），再拼当前 user `Content`，各非空段用 `\n` 连接；历史中带引用 user 段用 `QuotedText + "\n" + Prompt` 完整知识/指令表示。扩写首轮检索段 = `QuotedText`（+ 非空 `Prompt`），或纯输入全文 `Content`。
- 共用参数：每次检索读取当前 `ISettingsStore.Current.TopK` 与 `SimilarityThresholdEnabled/SimilarityThreshold`，调 `ISemanticSearchService.SearchAsync`（内部走 M3 序列屏障、查询前缀、合并、单篇最多 2 名额）。
  - `SemanticSearchStatus.IndexFailed`：抛 `ChatIndexFailedException`，界面显示含 `部分笔记索引更新失败` 的错误详情，**不调用 LLM、不注入不完整参考**，已持久化 user 保留、历史一致。
  - 无达阈值参考：仍正常调用 LLM，模板写明本轮无达阈值参考。
- 排除自身 `Exclusions`：源选区会话在首轮与追问检索均传 `new ChunkExclusion(Session.SourceNoteRelativePath, SourceStartOffset, SourceEndOffset, contentHash: null)`。M3 `ChunkExclusion.Matches` 先做相对路径相等（仅原源笔记范围内）、再判 `[Start, End)` 区间相交，因此只在合并与单篇占位前排除与原选区范围相交的片段并递补，**不跨笔记误删相同文字，也不排除同笔记不相交的其他段落**；不传 selection 哈希作为 `ContentHash` 条件，避免长片段哈希不等于选区哈希而漏排（`ContentHash` 字段在 `ReferenceSnapshot` 中仍完整保存用于去重与追溯）。
- 扩写累计参考：
  - `OriginalReferences` 首轮开关开启时 = 首轮 `MainResults` 取前 `min(TopK 结果数, 20)`，全程不因追问替换；`AccumulatedReferences` 初始化为它。首轮开关关闭则两者均为空。
  - 追问开关开启时：按最近 2 完整轮 + 当前追问检索，与已有 `AccumulatedReferences` 按稳定身份去重（规范化路径 + 合并范围重叠 / 相同 SourceChunkId / 相同正文哈希），每轮最多追加 `ceil(TopK/2)` 条，累计封顶 **20**，实际新增 ID 记入该轮 `AddedReferenceIds`；开关关闭当轮不调检索、不新增参考但已存累计参考照常注入，重开继续按规则追加。
- 扩写编辑重发回滚（单事务持久化截断 + 参考状态）：
  - 编辑带引用首轮：只改 `Content` 与 `InitialPrompt`（`QuotedText` 只读不变，`InitialKnowledgeText` 仍为选区原文，Source 路径/起止/快照不动），重置 `OriginalReferences`/`AccumulatedReferences`，开关开启时按 `QuotedText + 新 Prompt` 与源选区 `Exclusions` 重检索初始参考，生成新回复。
  - 编辑纯输入首轮：更新 `Content` 与 `InitialKnowledgeText`，`InitialPrompt` 保持 `""`，重置并重检索初始参考。
  - 编辑后续追问：保留目标 user 并更新 `Content`、删除 `Sequence > 目标` 全部消息（同一事务落库）；`AccumulatedReferences` 回滚到该轮开始之前 = `OriginalReferences` + 所有幸存更早 user 轮的 `AddedReferenceIds`（按 Sequence 顺序去重恢复，精确剔除被编辑轮自身曾追加的项与后续轮追加项），再对编辑轮按 6.3 重新追加并记录新的 `AddedReferenceIds`。

## 4. 问答与扩写流程、停止/错误与三写回要点

- **激活档案**：每轮发送前调用 `ModelProfileManager.GetActiveProfile()`，为 `null` 或 `BaseUrl`/`ModelName` 空白时提示去右上角“设置”页配置且**不写 user、不检索、不发请求**（扩写首轮四分支空输入校验先于档案校验，确保“请先选中知识点或输入内容”提示精确触发；`ApiKey` 允许为空）。取发送时 profile 快照，切换激活下一轮生效、当前在途请求不被打断。
- **问答重新生成**：先校验 `!IsGenerating`、目标 AI 之前存在紧邻有效 user 上文（否则提示无法重新生成且不改数据）、激活档案有效；在生成门禁内删除 `Sequence >= 目标AI.Sequence` 的全部消息并持久化截断，不重复插入目标前 user，重新 RAG 并用 `system + 保留完整线性上文` 发送生成。
- **停止与关闭**：流式取消返回 `UserCancelled` 或抛取消 `OperationCanceledException` 时，非空部分文本保留为 assistant `Content`（`IsStopped=true`）落库并参与后续历史；非流式/零文本取消只保留 user、移除内存中的活动空气泡（DB 不写空 assistant），非模态显示精确 `已停止生成`。超时抛 `ChatClientException(Timeout)` 映射为含 `请求超时无响应` 的错误提示（与手动停止严格区分），`ContextLengthExceeded` 明确显示 `当前会话上下文已满，请新建会话或精简提问/参考内容`，错误不删历史、不伪造空 AI。窗口 `Closing` 先 `await ShutdownChatAsync()`（取消两个会话在途 CTS 并等待收尾落库）再写工作区草稿并正常关闭，进程退出码 0。
- **写回**：
  - `插入到光标后`：取点击那一刻 `Workspace.GetFormattingTargetTab()`（`RecentNoteTab ?? SelectedTab`，侧栏输入焦点不丢失）的实际选区起点光标（先 `SyncSelectionFromView()`），单 Undo 组 `Document.Replace(caret, 0, rawContent)`，只标 `*` 不保存、不触发索引、不加包装。选区来源原引用 Tab 已关闭则提示并中止；纯输入来源只要求存在最近激活编辑器，无打开 Tab 提示并中止。
  - `替换选中内容`：仅 `Session.HasSourceSelection` 启用；从 `SourceNoteRelativePath` 解析原笔记并确认打开 Tab 存在（关闭则中止），防越界后校验当前 `Substring(start, end-start)` 与 `SourceTextSnapshot` 完全一致（不一致则提示并中止，不搜索替换）；通过后用单 Undo 组替换原范围。
  - 一次 `Ctrl+Z` 完整撤销：写回只包一个 `UndoStack.StartUndoGroup()`/`EndUndoGroup()`；`EditorTabViewModel.UndoOnce()` 补充了 `IsDirty = !Document.UndoStack.IsOriginalFile` 同步，使撤销回原文件标记后 `*` 脏标记也符合 AvaloniaEdit 规则。
  - `复制 Markdown` 与问答 `复制` 均复制原始 `Content`（不含已停止状态字样）。
- **小范围防御性修正（非 M5 功能扩张）**：`SettingsViewModel.RefreshActiveMarkers` 改为 `ProfileItems.ToList()` 快照并跳过空项——全量跑批时发现 M4 测试 Cleanup 阶段由后台 `ModelProfileManager.Changed` 投递的 `ReloadProfilesCore` 回调在队列里晚执行偶发触发 `NullReferenceException`（`SettingsViewModel.cs:204`），快照保护消除该偶发空引用。

## 5. 自动化测试覆盖与结果

### 5.1 M5 新增测试清单与覆盖点

| 测试文件 / 测试类 | 用例数 | 覆盖重点 |
|---|---:|---|
| `M5PromptAndStoreTests` | 6 | 最近 2 完整轮检索句（跳过孤立 user、计入已停止部分回复、带引用首轮知识+指令表示）；`BuildChatMessages` 精确结构与模板（首轮默认指令/带 Prompt、原始 `Content` 不含“已停止”、纯函数断言）；无参考提示语；`chat.db` schema/WAL/重开往返全部字段/清空会话不影响另一会话；相对路径重解析到迁移新根 |
| `QaChatViewModelTests` | 12 | 无激活/BaseUrl 空/ModelName 空不写 user 不发请求；首轮 Top-K/阈值共用、只用 MainResults、system 注入当轮参考；多轮最近 2 完整轮、历史参考不重复注入 system、无参考仍调 LLM；`IndexFailed` 明确报错不发 LLM；编辑中间 user 截断内存+DB 且重启不复活；中间 AI 重新生成删除目标及之后不重复 user（含无 user 上文保护）；流式停止部分保留标已停止计入下轮报文与检索；非流式零文本取消只留 user、非模态“已停止生成”、下轮原样带孤儿 user；并发门禁禁用发送/编辑/重生成/清空；Timeout/ContextLengthExceeded/HTTP 错误历史完整；激活档案切换下轮生效；重启恢复停止状态/参考快照/来源跳转 Selection 与定位失败提示、清空不影响扩写 |
| `ExpansionChatViewModelTests` | 12 | 引用卡固定快照不随光标/选区/Tab 变、空选区提示、重引/清除、有历史禁用及精确提示；首轮严格四分支字段与报文、皆空精确提示不写库不检索；`新对话` 取消零变更/确认清内存+DB+草稿/空会话不弹窗/不影响问答；`ceil(TopK/2)` 每轮追加、去重、20 上限（含 19→20 只加 1 与 TopK>20 首轮 20 封顶）、开关关闭不检索仍注入/重开继续追加、开关状态重启恢复；首轮与追问源选区 `Exclusions` 传递（纯输入不传）；编辑带引用首轮只改 Prompt/重置重检索初始参考/快照不变；编辑纯输入首轮改全文与知识点；编辑后续追问精确回滚追加参考（区分编辑追问 1 与追问 2）；三写回插入目标 Tab/光标/原 Tab 关闭中止/替换成功与快照不一致中止/单步 Undo/磁盘 SHA 不变/零索引通知/复制精确；纯输入禁用替换与无编辑器插入中止；扩写重启完整恢复相对路径与写回 |
| `M5HeadlessUiTests` | 4 | Headless `MainWindow` 可视树实测：问答 AI 气泡严格 `复制`/`重新生成` 两按钮、`SelectableTextBlock` 原文显示、输入区 `发送`↔`停止生成` 原位切换与清空/重新生成禁用；气泡内鼠标拖拽部分划选 `SelectableTextBlock` 后 `Copy()` 剪贴板为精确原始子串、复制按钮与重新生成按钮实测；扩写 AI 气泡严格三按钮、纯输入 `替换选中内容` 按钮 `IsEnabled=false`、引用来源启用、有历史引用按钮禁用与提示可见、新对话清空后重新引用发送；用户气泡 `编辑` 按钮内联输入与确认截断重发 |
| `M5LoopbackIntegrationTests` | 4 | 真实 `ChatClient` + `TcpListener` 回环 HTTP/SSE：SSE 流式拼接与 Markdown 原文、报文 `messages` 角色与顺序/参数 `temperature`/`stream`/`model`、切换档案下一轮换模型、重启恢复；流式中途应用关闭 `ShutdownAsync` 取消累计部分按已停止落库；非流式响应头延迟中取消不写空 assistant 且提示“已停止生成”；真实 HTTP 空闲超时（`IdleTimeoutSeconds=1`）报“请求超时无响应”、HTTP 400 `context_length_exceeded` 报指定超限提示且历史不变；扩写经真实 SSE 输出后插入/替换/单步撤销/复制 Markdown |
| `M5RealBgeIntegrationTests`（`RequiresModel`，`BgeEmbeddingFixture` 共享模型） | 2 | 真实 BGE ONNX + `NoteIndexCoordinator` + `SemanticSearchService` + SQLite 索引 + 真实回环 HTTP LLM：选区引用首轮经 M3 `Exclusions` 在合并前排除源选区重叠片段且参考为相对路径，system 上下文含参考区；问答真实 RAG 结果注入 system、AI 回复持久化参考快照并点击来源经 `OpenNoteAndSelectAsync` 原生 Selection 精确选中片段 |
| `M5AdditionalContractTests` | 2 | 便携根目录整体复制迁移后 `chat.db` 相对路径解析到新根、`ResolveSourceNotePath` 指向新根、替换与参考来源跳转只作用于新根笔记；扩写输入区 `停止生成` 点击取消流式保留部分并计入下轮检索与报文 |
| **合计** | **42** | 前序 M0～M4 197 项保持通过，全量共 **239** 项 |

### 5.2 标准命令与最终实测结果（最终代码树实测）

```text
$ dotnet restore MyNote.sln --nologo
  已还原 C:\Users\21513\workspace\my-note\src\MyNote\MyNote.csproj (用时 34 毫秒)。
  1 个项目(共 2 个)是最新的，无法还原。  (退出码 0)

$ dotnet build MyNote.sln -c Debug --nologo
  已成功生成。
      0 个警告
      0 个错误

$ dotnet test MyNote.sln -c Debug --nologo
  已通过! - 失败:     0，通过:   239，已跳过:     0，总计:   239，持续时间: 1 m 2 s - MyNote.Tests.dll (net10.0)
```

- 测试构成：前序 M0～M4 共 **197** 项全部保持通过，M5 新增 **42** 项（全部为 1 方法 1 用例，无 Theory 展开），全量合计 **239** 项，`0 失败 / 0 跳过`。
- `dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote`：退出码 0，自包含 .NET 10.0.16 发布到 `publish/MyNote/`；发布目录不含 `model.onnx`、`tokenizer.json`、`bge_baseline.json` 或 Python 脚本，运行前无残留 `notes/trash/models/data/config/logs` 目录。
- 开发基准模型核对：`models/bge-small-zh-v1.5/` 5 个文件大小与 SHA-256 冒烟前后均通过 `EXPECTED_MODEL` 严格校验，仓库长期唯一模型目录不变；发布冒烟在 `%TEMP%` 隔离目录硬链接二进制与模型 5 文件，结束后临时目录清理（`smoke_root_cleaned=True`）。

## 6. 公共接口与编辑器 API 签名清单（供后续 M6 与审查复用）

### 6.1 M5 新增/扩展公共类型签名

```csharp
// src/MyNote/Infrastructure/AppPaths.cs（新增属性）
public string ChatDatabaseFile { get; } // Path.Combine(DataDirectory, "chat.db")

namespace MyNote.Models;

public static class ChatSessionIds { public const string Qa = "qa"; public const string Expansion = "expansion"; }
public static class ChatRoles { public const string User = "user"; public const string Assistant = "assistant"; }

public sealed class ReferenceSnapshot
{
    public string Id { get; set; }
    public string NoteRelativePath { get; set; }   // notes/ 相对路径（正斜杠）
    public string NoteTitle { get; set; }
    public string HeadingPath { get; set; }
    public int StartOffset { get; set; }           // 合并后 UTF-16 起止偏移
    public int EndOffset { get; set; }
    public int Length { get; }                     // EndOffset - StartOffset
    public string Text { get; set; }
    public double Score { get; set; }
    public int LineHint { get; set; }
    public string ContentHash { get; set; }
    public List<long> SourceChunkIds { get; set; }
    public string NoteFileName { get; }
    public static ReferenceSnapshot FromSearchItem(SearchResultItem item);
    public ReferenceSnapshot Clone();
}

public sealed class ChatMessageData
{
    public string Id { get; set; }
    public string SessionId { get; set; }
    public string Role { get; set; }               // "user" / "assistant"
    public string Content { get; set; }            // user 可编辑 Prompt/输入；assistant 原始模型输出（不含“已停止”）
    public string? QuotedText { get; set; }        // 仅扩写首轮选区引用非空
    public bool HasSourceSelection { get; set; }
    public string? SourceNoteRelativePath { get; set; }
    public int? SourceStartOffset { get; set; }
    public int? SourceEndOffset { get; set; }
    public string? SourceTextSnapshot { get; set; }
    public long Sequence { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public bool IsStopped { get; set; }
    public List<ReferenceSnapshot> References { get; set; }
    public List<string> AddedReferenceIds { get; set; } // 本轮 PerTurnAddedReferenceIds
    public bool IsUser { get; }
    public bool IsAssistant { get; }
    public ChatMessageData Clone();
}

public sealed class ChatSessionData
{
    public string SessionId { get; set; }
    public List<ChatMessageData> Messages { get; set; }
    public bool ReferenceNotesEnabled { get; set; } // 默认 true
    public string InitialKnowledgeText { get; set; }
    public string InitialPrompt { get; set; }
    public string? SourceNoteRelativePath { get; set; }
    public int? SourceStartOffset { get; set; }
    public int? SourceEndOffset { get; set; }
    public string? SourceTextSnapshot { get; set; }
    public List<ReferenceSnapshot> OriginalReferences { get; set; }
    public List<ReferenceSnapshot> AccumulatedReferences { get; set; }
    public bool HasSourceSelection { get; }
    public string? ResolveSourceNotePath(string notesDirectory);
    public void ClearExpansionHistoryAndSource(bool resetReferenceSwitch = true);
    public ChatSessionData Clone();
}

namespace MyNote.Services;

public sealed class ChatDatabaseStore : IDisposable
{
    public const int CurrentSchemaVersion = 1;
    public ChatDatabaseStore(string databasePath, IAppLogger? logger = null);
    public ChatDatabaseStore(AppPaths paths, IAppLogger? logger = null);
    public string DatabasePath { get; }
    public Task InitializeAsync(CancellationToken cancellationToken = default);
    public Task<ChatSessionData> LoadSessionAsync(string sessionId, CancellationToken cancellationToken = default);
    public Task SaveSessionAsync(ChatSessionData session, CancellationToken cancellationToken = default);
    public void Dispose();
}

public static class ChatPromptBuilder
{
    public const int RecentTurnsForRetrieval = 2;
    public const int MaxAccumulatedReferences = 20;
    public const string DefaultExpansionInstruction = "请直接对以上知识点进行扩写。";
    public const string NoAboveThresholdReferenceText = "本轮未检索到达到阈值的本地参考";
    public const string ContextFullMessage = "当前会话上下文已满，请新建会话或精简提问/参考内容";
    public const string TimeoutMessage = "请求超时无响应";
    public const string QaRoleInstruction = ...;
    public const string ExpansionRoleInstruction = ...;

    public static string GetRetrievalUserText(ChatMessageData userMessage);
    public static string BuildRetrievalQuery(IEnumerable<ChatMessageData> messages, ChatMessageData currentUserMessage);
    public static string BuildSystemPrompt(bool isExpansion, IReadOnlyList<ReferenceSnapshot> effectiveReferences);
    public static List<ChatMessage> BuildChatMessages(ChatSessionData session, IReadOnlyList<ReferenceSnapshot> currentReferences, string systemPrompt);
    public static List<ChatMessage> BuildChatMessages(ChatSessionData session, IReadOnlyList<ReferenceSnapshot> currentReferences, bool isExpansion);
    public static bool IsDuplicateReference(ReferenceSnapshot existing, ReferenceSnapshot candidate);
}

public interface IChatDialogService { Task<bool> ConfirmAsync(string title, string message); }
public sealed class NullChatDialogService : IChatDialogService { /* 默认确认 true，可配置 DefaultAnswer、记录次数与文案 */ }
namespace MyNote.Views { public sealed class ChatDialogService : IChatDialogService { public ChatDialogService(Func<Window?>? ownerProvider = null); } }

namespace MyNote.ViewModels;

public partial class QaChatViewModel : ChatPanelViewModelBase
{
    public QaChatViewModel(WorkspaceViewModel workspace, ChatDatabaseStore? store = null, ISemanticSearchService? searchService = null,
        IChatClient? chatClient = null, ModelProfileManager? profileManager = null, ISettingsStore? settingsStore = null,
        IClipboardService? clipboard = null, IAppLogger? logger = null, AppPaths? paths = null, IChatDialogService? dialogs = null);
    public override string SessionId { get; } // "qa"
    public override bool IsQaPanel { get; }    // true
    public override Task SendAsync();
    public override Task ConfirmEditAsync(ChatMessageItemViewModel item, string? newText);
    public override Task RegenerateAsync(ChatMessageItemViewModel item);
    public IAsyncRelayCommand SendCommand { get; }
    public Task ClearChatAsync();              // 生成 ClearChatCommand
}

public partial class ExpansionChatViewModel : ChatPanelViewModelBase
{
    public const string NewChatConfirmMessage = "开始新对话将清空当前扩写会话，是否继续？";
    public const string QuoteSelectionDisabledHint = "引用选区用于发起新扩写，请先点击顶部‘新对话’";
    // 构造签名与 QaChatViewModel 相同（最后一个参数 dialogs）
    public override string SessionId { get; }  // "expansion"
    public override bool IsQaPanel { get; }     // false
    public bool ReferenceNotesEnabled { get; set; }
    public bool HasDraftQuoteCard { get; }
    public string? DraftQuotedText { get; }
    public string? DraftSourceNoteRelativePath { get; }
    public int DraftSourceStartOffset { get; }
    public int DraftSourceEndOffset { get; }
    public string? DraftSourceTextSnapshot { get; }
    public bool HasHistory { get; }
    public bool CanQuoteSelection { get; }      // 空白会话且 !IsGenerating
    public bool ShowQuoteDisabledHint { get; }
    public bool SessionHasSourceSelection { get; }
    public IAsyncRelayCommand SendCommand { get; }
    public IRelayCommand RequoteCommand { get; }
    public override Task SendAsync();
    public void QuoteCurrentSelection();        // 生成 QuoteCurrentSelectionCommand
    public void ClearDraftQuote();              // 生成 ClearDraftQuoteCommand
    public Task NewConversationAsync();         // 生成 NewConversationCommand
    public override Task ConfirmEditAsync(ChatMessageItemViewModel item, string? newText);
    public override bool CanReplace(ChatMessageItemViewModel item);
    public Task InsertToCursorAsync(ChatMessageItemViewModel item);
    public Task ReplaceSelectedSourceAsync(ChatMessageItemViewModel item);
}

// 基类共有：
// ObservableCollection<ChatMessageItemViewModel> Messages
// bool IsGenerating / IsNotGenerating / CanInteract / HasErrorText / HasNoticeText
// string InputPrompt / ErrorText / NoticeText
// IRelayCommand StopGenerationCommand（执行 cts.Cancel()）
// Task InitializeAsync() / Task ShutdownAsync() / Task OpenReferenceAsync(ReferenceSnapshot)
// void BeginEdit(ChatMessageItemViewModel) / void CancelEdit(ChatMessageItemViewModel)
```

`ChatMessageItemViewModel` 关键命令（供模板与 Headless 测试）：`CopyCommand`、`RegenerateCommand`、`BeginEditCommand`、`ConfirmEditCommand`、`CancelEditCommand`、`InsertCommand`、`ReplaceSelectedCommand`；属性 `Content`、`IsStopped`、`IsEditing`、`EditDraft`、`HasQuotedText`、`QuotedText`、`ShowNormalBody`、`ShowEditor`、`CanReplaceSelected`、`ActionButtonsEnabled`、`References`。

### 6.2 本次复用/对接的 Avalonia 12 与 AvaloniaEdit 12 编辑器、剪贴板、UI 线程 API

- `Avalonia.Controls.SelectableTextBlock`（`TextBlock` 子类）：属性 `Text`（`string?`）、`TextWrapping`、`SelectionBrush`、`SelectionStart`（`int`）、`SelectionEnd`（`int`）、`SelectedText`（`string`）；方法 `Copy()` 把当前选区原始文本写入顶层剪贴板；`Background="Transparent"` 保证透明区鼠标命中。源码 `Avalonia.Controls.dll`。
- `AvaloniaEdit.TextEditor` 与 `TextDocument` / `UndoStack`：
  - `TextEditor.SelectionStart`、`TextEditor.SelectionLength`（UTF-16 字符索引，相对 `Document.Text`），`editor.Select(start, length)`，`editor.TextArea.SelectionChanged`（`EventHandler<EventArgs>`，参数为 `EventArgs`），`editor.TextArea.Focus(NavigationMethod, KeyModifiers)`。
  - `TextDocument.Text`、`TextDocument.TextLength`、`TextDocument.GetText(int offset, int length)`、`TextDocument.Replace(int offset, int count, string text)`。
  - `doc.UndoStack.StartUndoGroup()`（返回 `void`，`try/finally` 配对 `EndUndoGroup()`）、`doc.UndoStack.Undo()`、`doc.UndoStack.CanUndo`、`doc.UndoStack.IsOriginalFile`（撤销回原文件标记时同步 `IsDirty=false`）、`doc.UndoStack.MarkAsOriginalFile()`。
- M2 跨模块入口：`WorkspaceViewModel.GetFormattingTargetTab()`（`RecentNoteTab ?? SelectedTab`）、`WorkspaceViewModel.Tabs`、`EditorTabViewModel.SyncSelectionFromView()` / `SyncSelection(int,int)` / `SelectRangeAndFocus(int,int)` / `UndoOnce()` / `Document` / `FilePath` / `IsDirty` / `Title`，`WorkspaceViewModel.OpenNoteAndSelectAsync(string notePath, int startOffset, int length, string? fallbackText = null, int? lineHint = null, CancellationToken = default)` 返回 `NoteNavigationResult`（`Success`/`Opened`/`Located`/`Message`）。
- 剪贴板：M4/M0 `IClipboardService.SetTextAsync(string)`（Avalonia 12 内部用 `DataTransfer` + `DataTransferItem.CreateText`）；焦点事件 `EventHandler<FocusChangedEventArgs>`（`e.NewFocusedElement`）。UI 线程调度：`Avalonia.Threading.Dispatcher.UIThread.CheckAccess()`、`Post(action, DispatcherPriority)`、`InvokeAsync(action).GetTask()`；**所有 `Command.NotifyCanExecuteChanged()` 必须在持有按钮的 UI 线程执行**（本次发布冒烟实测验证）。

## 7. 真实发布 exe 进程级冒烟（脚本 `tools/smoke_m5_publish.py`）

- 运行方式（App 与测试零 Python；本脚本仅开发期人工执行）：
  ```bash
  export PATH="/c/Program Files/dotnet:$PATH"
  dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote
  py tools/smoke_m5_publish.py
  ```
- 隔离与清理：在 `%TEMP%\mynote-m5-process-smoke-*` 独立目录硬链接 `publish/MyNote` 二进制与仓库根开发基准模型 5 文件（模型完整性校验通过进主界面）；预置 `notes/2026-12/` 源笔记与参考笔记、`config/settings.json`（两套档案：`p-stream` 流式、`p-non` 非流式，TopK=5、阈值关闭）。Python 进程内标准库 `ThreadingHTTPServer` 在随机空闲端口提供真实 OpenAI 兼容 HTTP/SSE 接口并完整记录请求 JSON。跨进程驱动使用 PowerShell `UIAutomationClient` 与 Win32 `SendInput`。
- 进程 1 实测覆盖：
  - 问答首轮 RAG 完成流式回答，UIA 断言气泡按钮严格 `复制`/`重新生成`（`复制` 按钮剪贴板精确等于模型 Markdown 原文）；第二轮发送报文 `roles == [system, user, assistant, user]` 且完整携带上一轮 user/assistant 原文。
  - 点第一条 AI 的 `重新生成`：目标 AI 及其后所有消息被删除，`chat.db` 只剩原 `user1` 与新回复 2 行（user 未重复插入）。
  - 流式挂起请求中点输入区 `停止生成`：按钮原位切回 `发送`，`chat.db` 最新 assistant `is_stopped=1` 且 `content` 非空、不含“已停止”，界面显示 `已停止` 标签。
  - 右上角 `ActiveProfileComboBox` 切到非流式档案 `p-non`：`config/settings.json` 的 `ActiveProfileId` 持久化为 `p-non`；发送非流式挂起请求后点 `停止生成`，界面非模态提示精确为 `已停止生成`，DB 最后一条为 user 且无空 assistant；随后切回 `p-stream`。
  - `清空/新对话` 清空 `chat.db` 问答行后再发一轮留作重启比对。
  - 扩写：先切 `笔记列表` 打开源笔记并选中首行，再切 `扩写` 点 `引用当前选区` 固定卡片（卡片文本等于首行原文），发送后气泡严格三按钮 `插入到光标后`/`替换选中内容`/`复制 Markdown`；`chat.db` 存 `2026-12/...` 相对路径引用源且来源路径非绝对路径；有历史后引用按钮禁用且提示可见；`替换选中内容` 只改编辑器缓冲区（替换后 Ctrl+A/Ctrl+C 读出替换结果）而磁盘 `.md` SHA-256 不变，一次真实 `Ctrl+Z` 完整恢复原文；`插入到光标后` 插入并撤销验证通过。
  - `参考本地笔记` 开关切换写入 `chat.db` `reference_notes_enabled`（0/1 往返持久化）。
  - 顶部 `新对话` 弹模态确认：点 `取消` 后气泡不变；再点 `新对话` 点 `确认` 后 `chat.db` 扩写消息清零。随后发纯输入扩写并验证 `替换选中内容` UIA `IsEnabled=false`、`插入到光标后` `IsEnabled=true`。
  - `WM_CLOSE` 优雅退出进程 1：退出码 `0`，日志记录 `正常退出已完整写入全部干净/脏 Tab 与激活项` 与 `应用正常退出，退出码=0`。
- 进程 2 实测覆盖：重启后 AI 问答气泡恢复原文且与 `chat.db` 行精确一致；扩写恢复纯输入助手气泡且纯输入来源 `替换选中内容` 仍禁用；`WM_CLOSE` 退出码 `0`。清理后 `smoke_root_cleaned=True`、`publish_runtime_dirs_cleaned=True`、开发模型哈希不变。

### 7.2 冒烟最终一轮原始输出（退出码 0）

```text
[SMOKE] 回环 LLM 服务监听 http://127.0.0.1:55089/v1
[PASS] 发布 exe 启动模型门禁与索引就绪
[PASS] 问答 RAG 多轮完整历史报文 + 严格两按钮 + 复制精确原文 + 重新生成截断不重复 user
[PASS] 问答流式部分停止标已停止落库且 Content 不含已停止、非流式零文本取消不写空 assistant
[PASS] 右上角切换激活档案下一轮生效（settings.json 与模型请求同步）
[PASS] 扩写引用卡固定、严格三按钮写回、只改缓冲区标 * 不写盘、一次 Ctrl+Z 撤销、纯输入禁用替换
[PASS] 新对话弹窗取消/确认分支、参考开关落库、进程退出码 0、重启恢复两个会话
[PASS] M5 发布进程级端到端冒烟全部通过（smoke_root_cleaned=True）
```

关键结果 JSON 摘录（脚本同时写入 `%TEMP%/mynote-m5-publish-smoke-result.json`）：

```json
{
  "qa_first_turn": {
    "bubble_buttons_exactly_two": true,
    "raw_markdown_in_bubble": true,
    "copy_clipboard_exact": true,
    "reference_button_count": 2,
    "search_ref_paths_in_db": [["2026-12/M5问答参考笔记.md"]]
  },
  "qa_regenerate": { "only_one_user_kept": true, "message_rows_after": 2 },
  "qa_stream_stop": { "partial_content": "流式部分片段一", "is_stopped_column": 1, "content_has_no_stopped_word": true, "stopped_badge_visible": true },
  "qa_nonstream_stop": { "notice_text_exact": true, "last_row_role_user_only": true, "no_empty_assistant": true, "active_profile_switched": "p-non" },
  "expansion_first_turn_and_writeback": {
    "bubble_buttons_exactly_three": true,
    "source_note_relative_path_in_db": "2026-12/M5扩写源笔记.md",
    "replace_buffer_updated_without_save": true,
    "disk_sha_unchanged": true,
    "single_ctrl_z_restored_original": true,
    "insert_to_caret_worked": true,
    "quote_disabled_with_history": true
  },
  "restart_recovery": { "qa_db_exact_match": true, "exp_restored_contains_pure": true, "exp_pure_replace_still_disabled": true },
  "first_process_exit_code": 0,
  "second_process_exit_code": 0,
  "smoke_root_cleaned": true,
  "publish_runtime_dirs_cleaned": true,
  "dev_baseline_model_still_valid": true,
  "publish_forbidden_files_after": [],
  "passed": true
}
```

### 7.1 冒烟过程中实测发现并修复的 M5 真实缺陷

1. **冷启动后台线程通知 UI 命令（跨线程访问 Avalonia 控件）**：首轮真实发布冒烟在启动阶段报错 `The calling thread cannot access this object because a different thread owns it`，栈顶为 `ExpansionChatViewModel.NotifyPanelSpecificState()` -> `RelayCommand.NotifyCanExecuteChanged()` -> `Button.get_Command()`。原因：`ChatDatabaseStore.LoadSessionAsync` 带 `ConfigureAwait(false)` 完成后续在后台线程，初始化尾部在 UI 调度器返回后又调了一次命令通知。修复：所有 UI 属性与 `NotifyCanExecuteChanged` 统一放入 `WorkspaceViewModel.RunOnUiAsync` 调度块内执行（含扩写恢复的 `ReferenceNotesEnabled` 赋值）。修复后启动初始化、索引协调器启动和后续全流程正常。
2. 冒烟脚本自身的 UIA 适配修正（非产品缺陷）：`Border` 在 Avalonia 12 无默认 AutomationPeer，改以 `Button` 的 `AutomationId`/`Name` 断言；假服务流式停止分支改为首块后确定性挂起以抵消每次 PowerShell 启动耗时；打开笔记前先切回 `笔记列表` 面板；`M5_SMOKE_EXP_PURE` 标记分支排在 `M5_SMOKE_EXP` 之前避免子串先匹配。另补了 `launch_and_ready` 异常时立即杀子进程，防止临时硬链接目录中的残留进程占用 `publish/MyNote/MyNote.dll`。

## 8. 未验证（待用户手测 / 环境未具备）清单

以下第③类人工项目本次未实际执行手工鼠标/肉眼审查/真实收费账户联调，如实标记“未验证”：

1. **真实 DeepSeek / Kimi API 联调：未验证（未提供真实 Key，按定案不调用真实收费 API）**。所有端到端验收均使用回环假 OpenAI 服务；模型 ID/思考参数快照沿用 M4 的 `2026-12-23` 预设。
2. **真实本机 Ollama / llama.cpp / Strata / Basalt 服务联调：未验证（未在本机架设真实推理服务）**。已通过真实 `HttpClient` 回环 HTTP/SSE（含 `stream=true`/`false`、HTTP 400 上下文超限、空闲超时）覆盖协议层。
3. **真实桌面鼠标划选手感、选区视觉高亮配色、不同 DPI（125%/150%）与窗口缩放下的气泡/按钮换行和滚动舒适度、中文输入法（IME）组合输入体验：未验证（待用户手测）**。已用 Avalonia Headless 鼠标拖拽选区 + `Copy()`、真实发布 exe 跨进程 UIA 和剪贴板验证功能与原文一致性。
4. **真实键盘 Tab 焦点顺序与屏幕阅读器完整朗读顺序：未验证（待用户手测）**。关键控件已配 `AutomationProperties.AutomationId` 与中文 `Content`。

## 9. 交付文件清单

新增生产代码：
- `src/MyNote/Models/ChatSessionModels.cs`
- `src/MyNote/Services/ChatDatabaseStore.cs`
- `src/MyNote/Services/ChatPromptBuilder.cs`
- `src/MyNote/Services/IChatDialogService.cs`
- `src/MyNote/Views/ChatDialogService.cs`
- `src/MyNote/ViewModels/ChatMessageItemViewModel.cs`
- `src/MyNote/ViewModels/ChatPanelViewModelBase.cs`
- `src/MyNote/ViewModels/QaChatViewModel.cs`
- `src/MyNote/ViewModels/ExpansionChatViewModel.cs`

修改生产代码：
- `src/MyNote/Infrastructure/AppPaths.cs`（新增 `ChatDatabaseFile`）
- `src/MyNote/Program.cs`（DI 注册 `ChatDatabaseStore`、`IChatDialogService`、`QaChatViewModel`、`ExpansionChatViewModel`）
- `src/MyNote/ViewModels/MainWindowViewModel.cs`（挂载 `QaChat`/`ExpansionChat`、初始化与退出关闭取消收尾）
- `src/MyNote/ViewModels/EditorTabViewModel.cs`（`UndoOnce` 同步 `IsOriginalFile` 脏标记）
- `src/MyNote/ViewModels/SettingsViewModel.cs`（`RefreshActiveMarkers` 快照与空项防御）
- `src/MyNote/Views/MainWindow.axaml`（替换 AI 问答与扩写占位为正式三视图面板，补 `DraftQuoteTextBlock` AutomationId 与按钮显式 `IsEnabled`）
- `src/MyNote/Views/MainWindow.axaml.cs`（关闭时先 `ShutdownChatAsync` 取消并落库会话再写草稿退出）

新增测试（7 个测试类 42 个用例 + 1 个辅助文件）：
- `tests/MyNote.Tests/M5ChatTestHelpers.cs`
- `tests/MyNote.Tests/M5PromptAndStoreTests.cs`
- `tests/MyNote.Tests/QaChatViewModelTests.cs`
- `tests/MyNote.Tests/ExpansionChatViewModelTests.cs`
- `tests/MyNote.Tests/M5HeadlessUiTests.cs`
- `tests/MyNote.Tests/M5LoopbackIntegrationTests.cs`
- `tests/MyNote.Tests/M5RealBgeIntegrationTests.cs`
- `tests/MyNote.Tests/M5AdditionalContractTests.cs`

工具与报告：
- `tools/smoke_m5_publish.py`
- `specs/verification/M5_REPORT.md`

`publish/MyNote/` 自包含发布产物在 `.gitignore` 中排除；仓库根 `models/bge-small-zh-v1.5/` 为唯一长期模型目录；未新增任何 NuGet 包，无残留临时测试目录。

## 附：验收阶段追加修复（主 agent 独立验收发现）

- 全量并发跑批时发现 `NoteIndexCoordinator.WaitForIdleAsync` 偶发超时（报错时 `_pendingCount` 已为 0）。根因为 worker `finally` 中先 `SignalProgressLocked()`、后在锁外 `Interlocked.Decrement(ref _pendingCount)`，被唤醒的等待者仍看到 `_pendingCount=1` 后订阅新 TCS，队列已空再无信号导致丢失唤醒。
- 修复：`_lastCompletedSequence` 更新、`_pendingCount` 递减、状态栏文案计算与 `SignalProgressLocked()` 统一放入同一个 `_completionSync` 锁内原子完成。
- 验证：修复后连续两轮完整 `dotnet test MyNote.sln -c Debug` 均 `239/239` 通过；M5 发布进程冒烟通过。
