# MyNote V1 — M3 里程碑验收报告

- 里程碑范围：`specs/M3_INDEX_AND_SEARCH.md`（M3-1 SQLite 与内存向量快照、M3-2 后台队列与启动对账、M3-3 语义检索核心、M3-4 搜索 UI 与检索设置/校准）。
- 验收环境：Windows x64，Git Bash；`global.json` SDK `11.0.100`（本机解析 `11.0.101`），目标框架 `net10.0`，自包含运行时 `.NET 10.0.16`；固定 Avalonia `12.2.2`、AvaloniaEdit `12.0.0`、OnnxRuntime `1.32.0`、Tokenizers `3.0.0`。
- 本报告全部命令均在 `export PATH="/c/Program Files/dotnet:$PATH"` 后于仓库根目录 `C:\Users\21513\workspace\my-note` 实际执行，App 与测试执行零 Python 调用。

## 1. 依赖版本核对（新增 `Microsoft.Data.Sqlite`）

- 精确版本锁定（无浮动版本）：`Microsoft.Data.Sqlite` = **`10.0.16`**（NuGet `10.x` 最新稳定版，`11.x` 不采用以符合规格）。查询源 `https://api.nuget.org/v3-flatcontainer/microsoft.data.sqlite/index.json` 核对 10.x 稳定列表最大值为 `10.0.16`。
- 传递依赖核对（`dotnet list src/MyNote/MyNote.csproj package --include-transitive` 实测）：
  - `Microsoft.Data.Sqlite.Core` = `10.0.16`
  - `SQLitePCLRaw.bundle_e_sqlite3` / `SQLitePCLRaw.core` / `SQLitePCLRaw.lib.e_sqlite3` / `SQLitePCLRaw.provider.e_sqlite3` = `2.1.14`
  - `System.Numerics.Tensors` = `9.0.0`（余弦扫描使用 `System.Numerics.Tensors.TensorPrimitives.Dot(ReadOnlySpan<float>, ReadOnlySpan<float>)`）
  - `Microsoft.Extensions.DependencyInjection` 同为 `10.0.16`，无包版本冲突、无 OpenAI SDK、无向量数据库包。
- 自包含发布目录核对（`publish/MyNote/`）：含 `Microsoft.Data.Sqlite.dll`、`e_sqlite3.dll`、`onnxruntime.dll`（1.32.0，20,602,168 字节）、VC CRT 运行库 DLL；**不含** `model.onnx`、任何模型权重、`tokenizer.json`、`bge_baseline.json`、Python 文件及 `notes/trash/models/data/config/logs` 运行时目录。测试与 Debug `bin` 下也**不含** `model.onnx`。

## 2. M3-1～M3-4 完成项摘要与实现口径

### 2.1 M3-1 SQLite 表结构、事务与不可变内存向量快照

实现文件：`src/MyNote/Services/SqliteIndexStore.cs`、`src/MyNote/Services/IndexSnapshot.cs`、`src/MyNote/Models/RetrievalModels.cs`。

- 数据库位置：exe/应用根下 `data/index.db`（`AppPaths.IndexDatabaseFile` 既有字段）。连接集中在 `SqliteIndexStore` 单实例持有的一条私有连接（`Pooling=false`、`Cache=Private`），全部读写由 `SemaphoreSlim(1,1)` 串行保护。初始化与每次打开连接均设置：
  - `PRAGMA journal_mode=WAL;`、`PRAGMA synchronous=NORMAL;`、`PRAGMA foreign_keys=ON;`、`PRAGMA busy_timeout=10000;`、`PRAGMA user_version=1`。
- Schema（`CurrentSchemaVersion = 1`，`CREATE TABLE/INDEX IF NOT EXISTS` 幂等建表）：
  - `files(id INTEGER PK AUTOINCREMENT, relative_path TEXT, path_key TEXT, title TEXT, month TEXT, content_hash TEXT, length INTEGER, write_time_utc_ticks INTEGER, indexed_revision INTEGER, indexed_text TEXT)`；唯一索引 `ux_files_path_key(path_key)`（`path_key = relative_path` 反斜杠转正斜杠后 `ToUpperInvariant()`，兼顾 Windows 大小写不敏感与中文/非 ASCII 大小写）。`indexed_text` 存索引时完整 UTF-16 原文字符串供合并按偏移截取。
  - `chunks(id INTEGER PK AUTOINCREMENT, file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE, ordinal INTEGER, start_offset INTEGER, end_offset INTEGER, content_text TEXT, content_hash TEXT, heading_path TEXT, embedding BLOB NOT NULL CHECK (length(embedding) = 2048))`；索引 `ux_chunks_file_ordinal(file_id, ordinal)` 与 `ix_chunks_content_hash(content_hash)`。
- 向量与 BLOB 精确往返：512 维 `float` 按小端字节序 `Buffer.BlockCopy` 为 **2048 字节 BLOB**，表约束 `CHECK (length(embedding)=2048)`，读取校验字节数。
- 快照结构 `IndexSnapshot`：不可变对象，持有按 `(FileId, Ordinal)` 排序的 `IndexedChunkSnapshot` 列表、文件表与 `IndexedText` 字典、以及连续 `float[]` 向量缓冲（每条向量占 512 float，通过 `VectorOffset` 定位）。一次搜索只读取一次 `CurrentSnapshot` 引用，遍历期间不会被并发写修改。
- 原子替换与增量组装：
  - 每次单文件 upsert / delete 在一个 SQLite 事务内完成（upsert 同时支持 `replaceOldRelativePath` 原子替换旧路径行实现重命名事务），提交成功后才组装并原子替换 `_snapshot`；事务失败（含 `BeforeCommitForTests` 测试注入异常）回滚且**不替换快照引用**。
  - **常规增量更新只读取该文件旧片段（用于哈希配对）**，新快照在上一版快照基础上移除目标/旧文件片段、复用未变片段的内存向量切片拷贝与新算向量拼装新不可变数组，**不从 SQLite 重读任何向量 BLOB**。专项测试直接断言 25 轮并发更新前后 `DatabaseBlobReadCount` 完全不变。
  - 快照加载/构建均通过 `IsIndexableRelativePath`（必须为 `YYYY-MM/*.md` 且通过 `NotePathUtility.ValidateRelativePath`）过滤，`trash/`、`..` 逃逸或非法目录记录永不进入搜索快照。

### 2.2 M3-2 后台索引队列、哈希复用与启动全量对账

实现文件：`src/MyNote/Services/NoteIndexCoordinator.cs`、`src/MyNote/Services/IIndexCoordinator.cs`、`src/MyNote/Services/ITextEmbedder.cs`。

- 唯一入口协调：订阅 `INoteChangeNotifier.NoteSaved` / `NoteRenamed` / `NoteDeleted`（只接收 `notes/` 下合法 `YYYY-MM/*.md` 相对路径，trash 或越界路径直接忽略）。仅索引已写盘 `.md`，未保存脏草稿永不入索引（专项测试验证 `draft-cache.json` 更新时快照不含未保存文本，`Ctrl+S` 后才入索引）。
- 统一后台单消费者 `Channel<IndexWorkItem>` + `Task.Run` 工作循环：
  - 入队在 `_enqueueSync` 锁内原子分配单调递增 `sequence`（`1,2,3…`）、更新每路径最新版本 `_pathVersions`、递增 `_pendingCount` 并写入 FIFO Channel；UI 保存事件回调只入队立即返回，不等待索引。
  - 所有切片（`RuleAChunker`）、SHA-256、ONNX 推理、SQLite 写库均在后台线程执行。每文件失败按 `MaxAttemptsPerFile`（默认 2，重试间隔默认 150ms）重试，仍失败记录日志与失败表 `_failedPaths`，**不阻塞后续队列**；下次保存成功自动清除失败状态。每个任务完成后（无论成功、跳过、合并或失败）推进 `_lastCompletedSequence` 并唤醒屏障等待者。
  - **快存合并与过期拦截**：任务开始前检查 `_pathVersions` 是否有更新序号任务已入队，若有则直接合并跳过（计入 `CoalescedWorkItemCount`）；执行中重读最新落盘文件并记录版本，提交前再次检查旧路径与新路径版本，若已过期则**不写库**（计入 `DroppedStaleResultCount`），且单写者 FIFO 保证旧任务不可能在新任务之后写库。因为旧任务丢弃写库也完成其序号，而同一批早于 barrier 入队的最后一次保存序号仍 `<= barrier`，barrier 内最终一定对应最新落盘内容。
  - **正文哈希复用与重复正文稳定配对**：先取该文件（或重命名前旧路径）旧片段，按 `ContentHash`（只对片段正文原文的 UTF-8 SHA-256）分桶并各桶内按 `(StartOffset, Ordinal)` 出现次序排队 `Queue<float[]>`；按新切片顺序依次弹出配对复用向量，未配对的新正文片段调用 `ITextEmbedder.EmbedDocumentAsync(nc.EmbeddingInput)`（`EmbeddingInput` 即 `{笔记标题}\n{标题路径}\n{片段正文}`，前缀最多 50 Token 由 M1 切片器截断），同步把 `content_hash`、精确偏移、完整合并组正文（`content_text`）、最新 `heading_path` 和文件 `indexed_text` 写入 DB 与快照。重命名在同一事务删除旧路径行、复用旧路径片段配对池。
- 启动全量对账（`StartAsync` 自动入队一个 `ReconcileAll` 批次任务，序号参与 barrier）：
  - 后台扫描 `notes/` 全部合法月份目录 `*.md`，与 `files` 表比对：磁盘已不存在或不在合法 notes 相对路径下的 DB 记录批量事务清除；逐文件计算文件 SHA-256 与 `title/month/relative_path` 比对，未变化文件跳过重切和推理（`ReconcileSkippedUnchangedCount`），新增或变化文件用正文哈希配对增量索引。reconcile 期间若有更新序号保存任务入队则跳过对应文件交给后续保存任务。
  - 底部状态栏文案：有待处理文件时发 `正在建立索引 X / N…`（`…` 为 Unicode 省略号），`X` 从 0 递增到 `N`；全部完成或 0 待处理文件时恢复常态 **`索引已就绪`**（存在未解决失败时显示 `部分笔记索引失败（K 个文件）`）。普通保存批次同样报告 `正在建立索引 X / N…` 后恢复常态。状态经 `StatusTextChanged` 事件封送到 UI 线程更新底部 `IndexStatusTextBlock`。
- 未做运行期外部文件监听（定案不做项），外部改动在下一次启动全量对账同步。

### 2.3 M3-3 语义检索核心（供 UI 与 M5 直接复用）

实现文件：`src/MyNote/Services/SemanticSearchService.cs`、`src/MyNote/Models/RetrievalModels.cs`。

- 查询前缀：查询经 `ITextEmbedder.EmbedQueryAsync(queryText)` -> `BgeTextEmbedder` -> `BgeEmbeddingService.EncodeQueryAsync` -> `BgeTextEncoder.EncodeQuery` 自动加 `BgeTextEncoder.QueryInstructionPrefix`（`为这个句子生成表示以用于检索相关文章：`）；文档片段侧不加。真实模型测试断言 `EmbedQueryAsync` 向量与 `EncodeQuery` 余弦 `>0.9999`、与不加前缀的 `EncodeDocument` 余弦 `<0.999`。
- 序列屏障与失败策略（写死口径）：
  - `SearchAsync` 发起时读取 `barrier = _coordinator.CurrentSequence`（原子最大已入队序号）。若屏障尚未完成，通过 `IProgress<string>` 报告 **`正在等待索引更新…`** 并调用 `WaitForBarrierAsync(barrier, ct)` —— 实现按 `_lastCompletedSequence >= barrier` 循环等待，**只等序号 `<= barrier` 的任务（含启动对账批次）**，后续持续新保存高序号任务不阻塞本次搜索。
  - 若 `sequence <= barrier` 的失败记录非空（且该路径后续尚未重试成功），立即返回 `SemanticSearchStatus.IndexFailed`：`ErrorMessage` 含 **`部分笔记索引更新失败`** 及失败文件相对路径列表，`FailedNotePaths` 给出失败路径，`MainResults` 与 `LowScoreResults` 均为空（绝不返回不完整快照或旧快照冒充最新结果），后台队列继续运行。
  - 用户取消（`cancellationToken`）只取消本次等待、查询编码与向量扫描，捕获 `OperationCanceledException` 后返回 `SemanticSearchStatus.Canceled` 且结果列表为空；**后台索引协调器使用独立 `_lifetimeCts.Token` 不受搜索取消影响**，取消后文件继续完成入库（有专项断言）。
- 候选窗口、排除、合并、单篇占位与低分独立池（常量集中在 `SearchConstants`：`InitialWindowMultiplier = 4`、`MaxPerNoteResults = 2`、`EmbeddingDimension = 512`）：
  - 对快照全部片段用 `TensorPrimitives.Dot` 在后台线程（`Task.Run`）计算余弦得分，按分数降序（同分按 `FileId/StartOffset/Ordinal` 稳定排序）。
  - 主池：`thresholdOrNull == null` 时取全部有序流；开启时取 `score >= thresholdOrNull` 的有序流（恰好等于阈值进入主池）。低分池：**仅**在阈值开启时单独取 `score < thresholdOrNull` 的降序流，与主池完全分离（阈值关闭时低分池为空）。
  - `SelectFromPool`：初始 `windowSize = 4 * Top-K`，循环取前 `windowSize` 项 -> **先应用 `options.Exclusions`（AND 规则：`ChunkExclusion.Matches` 路径 `OrdinalIgnoreCase` 匹配，且指定范围 `[Start, End)` 与原片段 `[StartOffset, EndOffset)` 相交，且指定哈希相等）** -> 再合并同笔记（按 `FileId` 且组间存在 `|ordinal差|==1` 或偏移区间相交的片段，迭代连通合并成组） -> 组范围 `min Start`～`max End`、代表分 `max(Score)`、保留按偏移排序的 `SourceChunks` -> 按代表分降序选择、单篇 `FileId` 最多 **2** 个名额、满 2 跳过继续递补 -> 若结果不足 `TopK` 且 `windowSize < pool.Count`（全库池内仍有未扫描候选）则 `windowSize *= 2` 重试，直到凑满或池耗尽。每次循环检查取消令牌。
  - `Text` 统一用本次检索捕获的一致快照 `snapshot.ExtractOriginalText(fileId, MergedStartOffset, MergedEndOffset)`（即从该文件 `indexed_text` 按 `Substring` 截取），保证向量、偏移与文本同版本，不把标题前缀混入正文，也不受磁盘外部临时改动影响。`LineHint` 为 1 起始行号（由 `indexed_text` 前缀 `\n` 数计算）。
- 点击结果统一交 M2 `WorkspaceViewModel.OpenNoteAndSelectAsync(NotePath绝对路径, MergedStartOffset, Length, Text, LineHint)` 做偏移核对→行号提示→片段原文回退→原生 Selection；失败时仅显示返回提示，不随意选中整篇。主/低分结果合并展示与送 M5 LLM 使用同一个 `SearchResultItem` 结果对象。

### 2.4 M3-4 搜索 UI、关键词模式、检索设置同步与阈值校准

实现文件：`src/MyNote/ViewModels/SearchViewModel.cs`、`src/MyNote/Views/MainWindow.axaml`（及 `.cs`）、`src/MyNote/ViewModels/SettingsViewModel.cs`、`src/MyNote/Models/AppSettings.cs`、`src/MyNote/Program.cs`。

- 入口：左侧【笔记列表】顶部单个 `NotesSearchBox` + 分段按钮 `关键词`（`KeywordModeButton`）| `语义`（`SemanticModeButton`）+ `搜索`、`清空`、`检索设置`、`取消搜索` 按钮；Enter 键触发搜索（`OnNotesSearchBoxKeyDown`）。`MainWindowViewModel.NotesSearchInput` 转发到 `SearchPanel.CurrentQuery`，保留 M0 输入框行为与测试契约。
- 双模式状态隔离：`KeywordQuery` 与 `SemanticQuery`、`KeywordResults` 与 `SemanticResults`/`SemanticLowScoreResults`、`SelectedKeywordResult`/`SelectedSemanticResult`/`SelectedLowScoreResult`、`IsLowScoreExpanded`、各自状态文案分别保存；切换模式只切显示状态并同步普通月份列表可见性（`Workspace.Notes.IsNoteListContainerVisible`），互不覆盖。清空查询立即返回普通月份列表。重复搜索清空旧集合重新填充不叠加。关键词模式完全不触碰 `ITextEmbedder` 与任何 LLM 接口（测试断言 `Embedder.QueryCallCount == 0`、关键词重复搜索文档推理计数零增长）。
- 关键词检索（`KeywordSearchService`）：后台扫描 `notes/` 下 `.md` 读 UTF-8，`IndexOf(term, StringComparison.OrdinalIgnoreCase)` 同时匹配文件名/标题与正文，英文忽略大小写、中文连续子串命中；结果项显示文件名、`YYYY-MM` 与前后摘要（仅文件名命中显示 `文件名命中：...`）。正文命中点击调 `OpenNoteAndSelectAsync` 选中首个正文匹配词；仅文件名命中点击只调 `OpenNoteAsync` 打开/聚焦 Tab，`SelectionLength == 0` 不选正文。
- 语义 UI：
  - 状态文案覆盖等待队列（`正在等待索引更新…`）、编码检索中、检索完成（明确标注未调用大模型）、无结果、取消（`已取消本次搜索`）与索引部分失败错误。
  - 主列表为空且语义搜索成功时显示 `SemanticEmptyStateText` = **`没有找到达到相似度阈值的结果`**。
  - 低分展开按钮 `LowScoreToggleButton` 文案为 `string.Format(SearchConstants.LowScoreTemplate, result.TopK)`（模板 `查看最接近的 {0} 条低分结果`），K 替换为本次实际生效的 Top-K 数值（TopK=5 时 `查看最接近的 5 条低分结果`，TopK=7 时 `查看最接近的 7 条低分结果`）；阈值开启且语义结果可见时显示展开区。点击主结果或低分结果都走 `OpenNoteAndSelectAsync` 原生 Selection，选中持续保留不自动消失，可直接 `Ctrl+C` 复制。
- 检索设置两处同源即时同步：
  - 搜索栏 `检索设置` 可折叠面板（`RetrievalSettingsPanel`）与右上角 `设置` 打开的 `SettingsWindow` 检索区**直接绑定同一个 DI 单例 `SettingsViewModel`**（`SearchPanel.Settings`），并读写同一个 `ISettingsStore`（`SettingsStore` 原子写 `config/settings.json`）。任一处 TextBox 输入立即通过 `INotifyPropertyChanged` 同步另一处；弹层“应用检索设置”调用 `SaveRetrievalSettingsCommand`（只更新 TopK 与阈值字段，保留自定义模型源），设置页保存按钮同样原子写同一文件并回读刷新。
  - 校验规则：Top-K 必须 `>= 1` 的正整数（非法 `0`/负数/`abc` 不写入存储或文件）；阈值开启时合法范围 **`[-1.0, 1.0]`**（UI 文案 `阈值范围 -1.0～1.0` 同步提示），越界或 NaN/非数字拒绝写入并保留最后有效值；阈值关闭（`SimilarityThresholdEnabled=false`）时不限制检索且不强求阈值文本合法（保留存储中最后合法阈值数值）。
  - M4 扩展档案写入同一 `ISettingsStore` 后，检索字段（TopK、阈值及启用标志）保持不变（专项测试与 `AppSettings` 既有字段/`[JsonExtensionData]` 保证）。

## 3. 跨里程碑实测发现并修复的问题（M3 集成/发布冒烟暴露）

1. **发布版 ONNX 原生库加载失败 + 缺 VC CRT 运行库（M1 遗留隐患，M3 首次在发布 exe 真正跑推理时暴露）**
   - 现象：M3 进程冒烟中发布版 `MyNote.exe` 启动索引时报 `TypeInitializationException`，内层 `DllNotFoundException` 指向 `onnxruntime_providers_shared.dll` 依赖解析失败。根因有二：
     - 本机 `C:\Windows\System32` 缺少 `msvcp140.dll`（M1 报告第 23、290 行已指出本机缺系统 VC 运行库，测试 bin 当时是手工放置 VC DLL，而发布目录未带）；M1 `OnnxRuntimeNativeLoader` 先 `NativeLibrary.Load(providers_shared)` 再加载 `onnxruntime.dll`，按完整路径加载时 Windows 依赖搜索不包含被加载 DLL 所在目录。
     - `ModelDownloadService` 仅在自建 `HttpClient` 分支设置 `User-Agent`，外部注入 `HttpClient` 时不带 UA，导致 ModelScope CDN `cdn-lfs-cn-1.modelscope.cn` 返回 **HTTP 403 Forbidden**（实测同机同 URL 裸 `HttpClient` 无 UA 得 403，加 `User-Agent: MyNote/1.0` 后 HTTP 200，1.69 秒下满 94,851,877 字节达 53.22MB/s）。这曾导致 `RealModelDownload` 失败并在 `finally` 清理备份使开发模型缺失（已恢复并通过 SHA-256 校验）。
   - 修复（代码已纳入仓库，非手工复制到 bin）：
     - 将 M1 测试输出中已验证、经 PowerShell `Get-AuthenticodeSignature` 核对签名状态 **Valid** 的 6 个微软官方 VC++ 14.51.36247.0 x64 CRT DLL（`vcruntime140.dll`、`vcruntime140_1.dll`、`concrt140.dll`、`msvcp140.dll`、`msvcp140_1.dll`、`msvcp140_2.dll`）纳入 `src/MyNote/NativeRuntime/win-x64/` 提交 Git，并在 `MyNote.csproj` 用 `<Content Include="NativeRuntime\win-x64\*.dll" Link="%(FileName)%(Extension)" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />` 平坦复制到 Debug/Release 输出与自包含发布根目录（比 95MB 模型小得多，总计约 1.5MB，且在缺系统 `msvcp140.dll` 的本机隔离临时目录发布冒烟中实测跑通真实 ONNX 推理）。
     - `OnnxRuntimeNativeLoader.EnsureLoaded()` 改为 Win32 `LoadLibraryEx(..., LOAD_WITH_ALTERED_SEARCH_PATH)` 并按 **`vcruntime140*` / `concrt140` → `msvcp140*` → `onnxruntime.dll` 主库 → `onnxruntime_providers_shared.dll`** 顺序加载，另调 `AddDllDirectory(nativeDir)`；保留拒绝加载 System32 旧版 `onnxruntime.dll` 与 `LoadedOnnxRuntimePath` 断言（M1 基准测试全绿）。Win32 失败抛出带 Win32Error 的中文 `DllNotFoundException`。
     - `ModelDownloadService` 在每次 `HttpRequestMessage` 上 `TryAddWithoutValidation("User-Agent", "MyNote/1.0")`（自建与注入 `HttpClient` 均生效）。
2. **流式下载 `.part` 缓冲未刷导致断点文件长度滞后（M1 测试间歇 10s 超时根因）**
   - 现象：`ModelDownloadServiceTests.Cancellation_StopsBackgroundWrites_KeepsPart_AndRetryResumes` 间歇在 `part.Length >= 262144` 处超时。捕获现场：`exists=True len=196608 taskStatus=WaitingForActivation`（恰好 `3 × 65536` 字节）——第 4 个 64KB 块仍在 `FileStream` 托管缓冲中，因服务端发完 262,144 字节后挂起 15s，读循环阻塞在 `ReadAsync` 上而循环结束才 `FlushAsync`。单测独立循环约 1/50 概率复现。
   - 修复：每次 `WriteAsync` 后调用 `await fileStream.FlushAsync(cancellationToken)`（仅刷托管缓冲与异步写，非每次 fsync，最后的 `Flush(true)` 持久化保留）。修复后该用例连续运行 **80 次 0 失败**，随后两次全量 `dotnet test` 均 128/128 通过。同时在测试超时分支保留现场状态诊断信息便于溯源。
3. **未打开过笔记新建 Tab 时原生 Selection 未落到 `TextEditor`（M2 时序缺陷影响 M3 搜索点击/M5 定位）**
   - 修复：`WorkspaceViewModel.OpenNoteAndSelectAsync` 在 `OpenNoteAsync` 后等待 `DispatcherPriority.Loaded` 布局完成再定位；`EditorTabViewModel.AttachViewHandlers` 在挂接时若已有非空 `SelectionLength` 则同步到原生视图。M2 全部相关测试无回归，M3 Headless 与真实 exe 冒烟均验证未打开笔记点击搜索项后原生选区与剪贴板一致。
4. **日志脱敏保留内部异常链**：`FileLogger` 原先只记录外层异常消息（`TypeInitializationException` 看不出内层 Win32 错误），现追加最多 4 层 `Inner` 异常类型与脱敏消息。

## 4. 自动化测试与推理计数断言证据

### 4.1 测试规模与全量结果

- M0+M1+M2 前序基数为 98 项（见 `M2_REPORT.md`）。本次新增 **30 个测试方法**（无 `[Theory]` 展开，全部 1 方法 = 1 用例），全量合计 **128 项**。
- 新增测试类与数量分布：

| 测试类 | 用例数 | 覆盖重点 |
|---|---|---|
| `SqliteIndexStoreTests` | 5 | Schema 幂等/重开保留、`ON DELETE CASCADE` 外键级联与 2048B BLOB、精确 512 float 往返、事务失败快照不变、4 并行读者+25 轮写一致快照且增量零 BLOB 重读、trash/非 notes 路径拒绝与过滤 |
| `NoteIndexCoordinatorTests` | 8 | 修改一片只推理一片/合并组整组重算、重命名与只改标题 0 推理复用、同文重复片段稳定 2 条配对、连续 6 次快存旧在途结果被丢弃、未保存脏草稿不入索引、在途慢推理期间删除/重命名旧路径失效、启动对账增/改/不变/磁盘缺失清理与进度状态恢复、失败文件重试次数与队列继续/barrier 失败报错/再次保存恢复 |
| `SemanticSearchCoreTests` | 9 | `ChunkExclusion` 路径+范围+哈希 AND 与源笔记范围限定、排除在合并前执行并递补 Top-K、ordinal 相邻与偏移重叠合并/最大代表分/`indexed_text` 截取、非相邻不合并、单篇最多 2 名额+窗口翻倍补足与池耗尽停止、合并消耗窗口后扩窗、低分独立池（0.59/0.58/0.57 而非主池余项）与阈值关闭/等阈值边界、合并原文与行号、barrier 只等 `<=` 不被后续卡住任务拖延+等待提示、取消只取消本次搜索后台索引继续入库 |
| `KeywordAndSearchUiTests` | 4 | 关键词大小写/中文子串/摘要/正文命中首个 Selection/仅文件名命中不选正文；双模式查询/结果/选中/低分展开隔离与不触发推理；等待提示/空主列表精确文案/低分 K 数字替换与忽略大小写模板/点击持续 Selection 并 Ctrl+C/取消按钮不取消索引；弹层与全局设置窗口双向即时同步、非法值不落盘、阈值关闭、重启加载与 M4 档案写入字段不丢 |
| `RealBgeIndexAndSearchIntegrationTests`（`RequiresModel`） | 2 | 真实 BGE 查询前缀验证、语义 Top-K 相关排序、真实 ONNX 增量计数、重命名 0 推理、删除 trash 不入结果；未打开笔记语义点击原生 Selection 与合并原文一致 |
| `RetrievalCalibrationTests`（含 1 项 `RequiresModel`） | 2 | 固定非隐私校准集规模/标注完整性、校准 JSON 与 `AppSettings` 默认值一致；真实 BGE 复跑扫描指标与落盘记录逐项一致 |

### 4.2 推理计数精确断言摘录（非耗时推测）

- `IncrementalSave_OnlyChangedChunkInferred_MergedGroupRecomputedAsWhole_WithExactCounts`（`FakeEmbedder.DocumentCallCount` 精确计数）：
  - 初始两小节（小节一 45+45 合并为 1 组，小节二 130 字独立 1 片）索引后调用 **2 次**；
  - 只修改小节二正文再保存后总调用 **3 次**（增量仅 1 次，且最后调用输入含新正文 `p3New`），未改合并组向量与初始向量逐元素相等；
  - 再修改合并组内一段 `p1` 后总调用 **4 次**（增量仅 1 次，针对合并后完整组正文），DB 片段正文为完整 `p1New + "\n\n" + p2`，其 `ContentHash` 与手算合并正文 SHA-256 一致。
- `RenameAndHeadingOnlyChange_...`：初始 **1 次**推理后，经 `NoteFileService.RenameAsync` 重命名总调用仍为 **1 次**（0 次新推理）；再把 `# 一级标题` 改为 `## 修改后二级标题` 后仍为 **1 次**，`HeadingPath` 更新、偏移等于新正文在文件中的 `IndexOf`、`ContentHash` 与向量均不变。
- `DuplicateBodyChunks_...`：两个相同正文片段分别位于不同标题小节，初始 **3 次**推理后只改第三段，重扫后总 **4 次**推理，相同哈希仍保持 2 条独立 `ChunkId` 记录与各自精确位置。
- `StartupReconcile_...`：3 个磁盘文件初次索引 `FakeEmbedder` 调用 3 次；外部改 1 文件、删 1 文件、加 1 文件后换全新协调器与新 `FakeEmbedder` 启动对账，新实例总调用 **2 次**（只推理变化+新增两篇，不变文件 `ReconcileSkippedUnchangedCount >= 1` 且 0 推理），磁盘已删文件 DB 记录清除；无待处理文件再次对账调用数**零增长**且状态为 `索引已就绪`。
- `FailingFile_...`：恒失败文件在 `MaxAttemptsPerFile = 2` 下精确尝试 **2 次**推理后标记失败，后续好文件照常入库（队列不阻塞）；`SearchAsync` 返回 `IndexFailed` 且 `ErrorMessage` 含 `部分笔记索引更新失败`、`FailedNotePaths` 含坏文件路径、`MainResults` 为空；故障恢复并再次保存后搜索恢复 `Success`。
- 真实 BGE（`CountingRealEmbedder` 包装真实 `BgeTextEmbedder`）：`RealBge_QueryPrefix_...` 中重命名 SQLite 笔记后 `DocumentOnlyCalls == 0`；只改咖啡小节 `DocumentOnlyCalls >= 1` 且 `<= 2`（对应切片段数），其余文件片段向量保持不变。

### 4.3 标准命令原始结果（最终代码树实测）

| 命令 | 实测结果 |
|---|---|
| `dotnet restore MyNote.sln` | 退出码 0，正常还原 `src/MyNote` 与 `tests/MyNote.Tests` |
| `dotnet build MyNote.sln -c Debug` | 退出码 0：`已成功生成。0 个警告，0 个错误` |
| `dotnet test MyNote.sln -c Debug`（无过滤器，最终代码树） | 退出码 0，原始汇总：`已通过! - 失败:     0，通过:   128，已跳过:     0，总计:   128，持续时间: 41 s - MyNote.Tests.dll (net10.0)`（含 46 项离线模型基准、真实 ModelScope 模型下载与复用测试、真实 BGE 集成与校准扫描复跑） |
| `dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote` | 退出码 0：`MyNote -> publish\MyNote\`；发布目录含 `coreclr.dll`、`.NET 10.0.16` 运行时、`onnxruntime.dll`、`e_sqlite3.dll` 与 6 个随包 VC CRT DLL；`model.onnx` 计数 0 |

开发基准模型最终核对：`models/bge-small-zh-v1.5/model.onnx` 大小 `94,851,877` 字节，SHA-256 `69a0b846f4f116b5e6aabf9546ea6754d02264f3211a13a1bd69b31b8040749a`（5 文件全部通过 `ModelIntegrityChecker` 与冒烟前后哈希校验）。长期开发模型只有仓库根这一份，`bin/` 与 `publish/` 无模型权重副本。测试过程曾因中断手动清理过临时 `.part`/备份文件并重新从官方 ModelScope 固定 revision URL 下载恢复，最终文件 SHA-256 与内置清单完全一致，仓库内无残留 `.part`/临时测试笔记。

## 5. 默认相似度阈值校准（真实 BGE）

### 5.1 校准集与指标定义

- 数据目录：`tests/MyNote.Tests/Fixtures/retrieval_calibration/`（全部为非个人隐私公开通用知识文本，随测试复制到输出且读源路径运行）：
  - `notes/2026-12/*.md`：**10 篇**不同主题笔记（SQLite/WAL、JS 事件循环、咖啡烘焙、马拉松训练、宋代山水皴法、冰川冰碛湖、Docker 网络命名空间、脾胃食疗、猫咪行为、光伏 MPPT），经真实 `RuleAChunker` + 真实 `BgeEmbeddingService` 索引得到 **50 个片段**。
  - `queries.json`：**16 条人工标注正样本自然语言查询**（每条标注 `expectedRelativePath` + 唯一锁定目标片段的 `expectedChunkKeywords` 集合，测试断言每组合在目标笔记中唯一对应 1 个真实片段）+ **4 条域外查询**（火箭涡轮泵动平衡、圣书体语法、大提琴松香、深海化能合成，笔记集中无相关主题）。
  - `candidateThresholds`：16 个候选阈值（`0.20～0.52` 及 `0.53/0.54/0.55/0.60/0.65/0.70` 细扫悬崖区）；`TopK = 5`。
- 指标口径（`CalibrationRunner.RunAsync` 直接调用正式 `SemanticSearchService.SearchAsync`，查询向量经缓存复用真实 BGE 推理结果）：
  - `Recall@5`：16 条正样本查询中，主结果包含目标片段（路径匹配且 `Text` 含全部标注关键词）的比例；
  - `误召回项占比`：所有正样本查询主结果中非目标片段数 / 返回主结果总项数；
  - `平均非目标项/查询`：正样本查询平均每条带出的非目标片段个数；
  - `域外误召回率`：4 条域外查询中主结果非空的查询比例。

### 5.2 阈值扫描实测表（`calibration_result.json` 持久化，测试复跑一致）

不加阈值时正样本 `Recall@5 = 1.0000`（16/16 目标均已在自然 Top-5 内）。

| 阈值 t | Recall@5（命中数/16） | 主结果误召回项占比 | 平均非目标项/查询 | 域外误召回率 |
|---|---|---|---|---|
| 0.20 | 1.0000 (16/16) | 0.8000 | 4.0000 | 1.0000 |
| 0.25 | 1.0000 (16/16) | 0.8000 | 4.0000 | 1.0000 |
| 0.30 | 1.0000 (16/16) | 0.7975 | 3.9375 | 1.0000 |
| 0.35 | 1.0000 (16/16) | 0.7538 | 3.0625 | 0.7500 |
| 0.40 | 1.0000 (16/16) | 0.6863 | 2.1875 | 0.5000 |
| 0.45 | 1.0000 (16/16) | 0.5556 | 1.2500 | 0.0000 |
| 0.46 | 1.0000 (16/16) | 0.5000 | 1.0000 | 0.0000 |
| 0.48 | 1.0000 (16/16) | 0.3846 | 0.6250 | 0.0000 |
| 0.50 | 1.0000 (16/16) | 0.3333 | 0.5000 | 0.0000 |
| **0.52（选定）** | **1.0000 (16/16)** | **0.1579** | **0.1875** | **0.0000** |
| 0.53 | 0.9375 (15/16) | 0.2500 | 0.3125 | 0.0000 |
| 0.54 | 0.9375 (15/16) | 0.2857 | 0.3750 | 0.0000 |
| 0.55 | 0.8750 (14/16) | 0.2632 | 0.3125 | 0.0000 |
| 0.60 | 0.8750 (14/16) | 0.2632 | 0.3125 | 0.0000 |
| 0.65 | 0.6875 (11/16) | 0.0000 | 0.0000 | 0.0000 |
| 0.70 | 0.3125 (5/16) | 0.1667 | 0.0625 | 0.0000 |

### 5.3 分数分布与选定默认阈值

- 16 条正样本最佳目标片段分数分布：`min=0.5441`、`P10=0.6002`、`median=0.6772`、`mean=0.6680`、`P90=0.7257`、`max=0.7478`。
- 4 条域外查询 Top-1 分数分布：`min=0.3079`、`P10=0.3275`、`median=0.4004`、`mean=0.3851`、`P90=0.4304`、`max=0.4318`。
- 不加阈值正样本 Top-5 中 64 个非目标片段分数分布：`min=0.2978`、`median=0.3993`、`mean=0.4043`、`P90=0.4874`、`max=0.5934`。

**选定默认阈值：`0.52`**（`SimilarityThresholdEnabled` 默认 `true`）。

- 依据：**0.52 是保持 16/16 全量 `Recall@5 = 1.0000` 的最高候选阈值**（紧挨下一个候选 0.53 召回即跌至 0.9375，存在清晰分界）；相比 0.50 同召回下误召回项占比从 `0.3333` 降至 `0.1579`（平均每条查询仅多带 0.1875 个非目标项）；域外 4 条查询在该阈值下主结果全部为空（域外误召回率 `0.0000`，域外最高 Top-1 分数 `0.4318` 远低于阈值）。
- 这是**基于固定校准集在真实 BGE 上的工程校准值**，不是用户拍死或永久写死的产品常数；用户可在全局设置页或搜索栏“检索设置”中修改或关闭阈值。
- 落盘位置：`src/MyNote/Models/AppSettings.cs` 的 `DefaultSimilarityThresholdValue = 0.52`（`SimilarityThreshold` 初值引用该常量）与 `tests/MyNote.Tests/Fixtures/retrieval_calibration/calibration_result.json`（含完整扫描表与中文校准说明 `selectionRationale`）。测试双向断言：新 `AppSettings().SimilarityThreshold == 0.52` == 记录文件 `selectedThreshold`，且真实 BGE 复跑扫描的各阈值 Recall/误召回/域外指标与记录文件一致。M0 `SettingsStoreTests` 默认值断言已同步为引用 `AppSettings.DefaultSimilarityThresholdValue`。

## 6. 自包含发布与进程级冒烟证据

全部冒烟都在 `%TEMP%` 独立隔离目录硬链接 `publish/MyNote` 二进制和开发基准模型 5 文件（模型文件在临时目录中只做硬链接，不改原文件），结束后统一清理临时目录，脚本断言 `publish/MyNote` 前后均无运行时目录、无模型权重，开发基准模型 SHA-256 保持不变。冒烟脚本均为开发期 Python 脚本（App 与测试从不调用 Python）。

| 冒烟命令 | 退出码 | 输出结论 |
|---|---|---|
| `py tools/smoke_m0_publish.py` | 0 | `[PASS] M0 发布进程冒烟全部通过`（含目录不可写中文原生弹窗回归） |
| `py tools/smoke_m1_publish.py` | 0 | `[PASS] M1 发布进程模型门禁冒烟全部通过` |
| `py tools/smoke_m2_publish.py` | 0 | `[PASS] M2 发布进程级端到端冒烟全部通过`（新建/Ctrl+S/重命名/删除 trash/强杀草稿恢复/正常退出全量写） |
| `py tools/smoke_m3_publish.py`（新增） | 0 | `[PASS] M3 发布进程级索引与双搜索冒烟全部通过` |

`tools/smoke_m3_publish.py` 最终一轮实测关键结果（完整 JSON 写入脚本输出与 `%TEMP%/mynote-m3-publish-smoke-result.json`）：

- **启动对账与底部状态栏**：预置 11 篇 `.md` 到 `notes/2026-12/`，真实发布进程 1.5 秒左右完成索引；UIA 轮询 `IndexStatusTextBlock` 捕获状态序列 `['正在建立索引 8 / 11…', '正在建立索引 10 / 11…', '索引已就绪']`（正则 `^正在建立索引 \d+ / \d+…$` 命中且最终恢复 `索引已就绪`）。
- **SQLite 落库与 BLOB**：`data/index.db` 与 `index.db-wal` 存在，`files` 行数 = 11，`chunks` 片段数 = 52，`SELECT DISTINCT length(embedding)` = `[2048]`（全为 2048 字节 float32 BLOB）。
- **手动保存后台增量与 UI 响应**：UI 新建 `运行时增量笔记.md` 并输入含唯一标记 `ZebraCrossingWALRuntime` 的正文，`Ctrl+S` 写盘后 `files.indexed_text` 在后台包含该标记（直接查 SQLite 验证）；同时 `NotesSearchBox` 设置文本回读精确一致，UI 索引期间响应正常。
- **语义搜索与原生 Selection**：切到语义模式查询 `SQLite WAL 预写日志在断电后如何恢复已提交事务`，返回 3 条主结果 `['SQLite预写日志专题.md', 'SQLite与WAL日志.md', 'JavaScript事件循环与Promise.md']`（相邻片段合并去重生效），`SemanticStatusTextBlock` = `检索完成：主结果 3 条（未调用大模型）`。点击 `SQLite预写日志专题.md` 结果按钮后该笔记 Tab 打开，发送 `Ctrl+C` 剪贴板得到 **152 字符**片段原文（预览 `在 SQLite 数据库的 WAL 预写日志模式下，事务提交先把修改页追加写入日志文件…`），归一换行后是该 `.md` 文件的精确连续子串。
- **关键词英文忽略大小写**：切到关键词输入小写 `wal` 返回 3 条结果，点击 `SQLite预写日志专题.md` 后 `Ctrl+C` 剪贴板精确等于 **`WAL`**（长度 3，正文首个匹配词被原生选中）。
- **设置弹层与全局设置同步/持久化**：弹层 TopK 设 `7`、阈值设 `0.52` 保存后，右上角打开 `设置` 窗口读取 `TopKTextBox = "7"`、`SimilarityThresholdTextBox = "0.52"`；`config/settings.json` 解析为 `TopK: 7`、`SimilarityThreshold: 0.52`。
- **重命名、删除与 trash 隔离**：`运行时增量笔记.md` 重命名为 `增量改名后标题.md` 后，SQLite `files` 旧路径计数 0、新路径计数 1；删除并点 `移入 trash` 后原文件消失、`trash/` 中 `.md` 存在（1 个时间戳后缀文件）、DB 新路径行清除为 0；再搜 `ZebraCrossingWALRuntime 增量正文` 返回按钮列表 `[]`，trash 文件未进入搜索结果。
- **重启持久化与未变化文件零重复索引**：进程 1 `WM_CLOSE` 退出码 `0`；进程 2 重启后弹层 `RetrievalTopKBox` 回读为 `"7"`，状态栏只观测到 `索引已就绪`（无 `正在建立索引` 进度，未变化文件跳过重切与推理），`files` 计数与现存磁盘笔记数一致；进程 2 正常退出码 `0`。`smoke_root_cleaned = true`，`publish_runtime_dirs_cleaned = true`，`dev_baseline_model_still_valid = true`。

## 7. 定案边界与不做项核查

- 未引入向量数据库、FAISS、SQLite-vec 扩展或云端 Embedding；向量存 SQLite 本地 2048 字节 BLOB，扫描在内存快照用 `TensorPrimitives` 后台执行。
- 未做运行期外部文件系统监听（无 `FileSystemWatcher` 监听索引）；外部修改仅在下次启动对账同步，且不自动刷新编辑器缓冲区。
- 笔记正文仍仅手动保存；草稿缓存写 `data/draft-cache.json` 不入索引（专项测试证明）。
- 关键词和语义搜索均**不调用 LLM**，无查询改写，无“选中文字只查相关笔记”动作 B；未实现问答/扩写 UI（属 M5 范围），仅交付可供 M5 直接调用的检索核心与设置共用。
- 未引入 Markdown 渲染/WebView、主题切换或多语言框架；固定 Solarized Light、简体中文文案、原生 `Selection` 持续保留不自动消失。

## 8. 未验证（待用户手测）清单

以下第③类人工项本次未执行实际手工鼠标/跨机操作，如实标记“未验证（待用户手测）”（自动化 Headless 或进程 UIA 已覆盖的部分见上文）：

1. 真实鼠标点击分段按钮、搜索输入框内中文输入法组合态（IME 候选窗口内回车不应误触发搜索）及弹层视觉排版间距 —— **未验证（待用户手测）**（代码在 `SearchAsync` 仅处理 `Key.Enter`，IME 组合中是否 `Handled` 需真机输入法确认）。
2. 不同窗口宽度/缩放 DPI（125%/150%）下左侧结果卡片摘要换行、低分展开区与新建/重命名输入区是否拥挤 —— **未验证（待用户手测）**（默认 1280×780 Headless 布局无异常已验证）。
3. 其他未安装 VC++ 可再发行组件且无 System32 `msvcp140.dll` 的独立干净 Windows 10/11 机器上解压便携包直接运行 —— **未验证（待干净机器手测）**。已在本机（System32 本身缺 `msvcp140.dll`）的隔离临时目录用随包 6 个微软签名 VC DLL 实测真实 ONNX 推理与索引通过。
4. 数千至数万片段的大规模个人库下每次 `Ctrl+S` 增量快照全量内存数组重建的内存峰值手感 —— **未验证（待用户大库实测）**（按式样书要求已做到不全表重读 SQLite BLOB，仅内存数组复制）。

## 9. 供 M4 / M5 直接复用的公共 API 签名清单

以下签名均来自当前编译通过的源码，命名空间为 `MyNote.Services`、`MyNote.Models`、`MyNote.ViewModels`。

### 9.1 语义检索入口（M5 问答 RAG 与扩写参考直接调用）

```csharp
public interface ISemanticSearchService
{
    Task<SemanticSearchResult> SearchAsync(
        string queryText,
        int topK,
        double? thresholdOrNull,                       // null = 阈值关闭/不限制；开启时合法 [-1.0, 1.0]
        SemanticSearchOptions? options = null,         // options.Exclusions 在合并与单篇占位前执行并递补
        CancellationToken cancellationToken = default,
        IProgress<string>? progress = null);           // 回报 "正在等待索引更新…" / "正在编码查询并检索…"
}

public sealed class SemanticSearchService : ISemanticSearchService
{
    public SemanticSearchService(IIndexCoordinator coordinator, ITextEmbedder embedder, AppPaths? paths = null, ISettingsStore? settingsStore = null);
    public SemanticSearchService(IIndexCoordinator coordinator, Func<ITextEmbedder> embedderFactory, AppPaths? paths = null, ISettingsStore? settingsStore = null);
    public Task<SemanticSearchResult> SearchWithSettingsAsync(string queryText, SemanticSearchOptions? options = null, CancellationToken cancellationToken = default, IProgress<string>? progress = null); // 内部自动读同一 ISettingsStore 的 TopK/阈值启用与阈值
}
```

- 参数与返回值契约（M5 注意）：
  - `topK` 必须 `>= 1`；问答 RAG 只用 `result.MainResults`（已合并相邻/重叠片段、去重、`SourceChunks` 溯源、单篇最多 2 条），扩写传 `Exclusions` 排除源选区自身后同样只用 `MainResults`。
  - `result.Status`：`SemanticSearchStatus.Success`（正常，`MainResults` 与 `LowScoreResults` 可用）、`Canceled`（已取消，`MainResults` 为空）、`IndexFailed`（部分索引失败，`ErrorMessage` 与 `FailedNotePaths` 含错误详情与失败文件，M5 应展示错误，不使用不完整参考）。`Result.ThresholdEnabled`、`Result.TopK` 返回本次实际生效参数。
  - M5 共用 TopK/阈值方式：`var s = settingsStore.Current; double? t = s.SimilarityThresholdEnabled ? s.SimilarityThreshold : null;`，或注入 `SemanticSearchService` 调 `SearchWithSettingsAsync`。

```csharp
public sealed record SemanticSearchOptions(IReadOnlyList<ChunkExclusion>? Exclusions = null)
{
    public static readonly SemanticSearchOptions Default { get; }
}

public sealed record ChunkExclusion
{
    public ChunkExclusion(string relativePath, int? startOffset = null, int? endOffset = null, string? contentHash = null);
    public string RelativePath { get; }            // notes/ 相对路径（自动 \ -> /，匹配 OrdinalIgnoreCase）
    public int? StartOffset { get; }               // 与原片段 [StartOffset, EndOffset) 相交判定；null 不限
    public int? EndOffset { get; }
    public string? ContentHash { get; }            // 片段正文 SHA-256；null 不限
    public bool Matches(string relativePath, int chunkStartOffset, int chunkEndOffset, string chunkContentHash);
}

public enum SemanticSearchStatus { Success, Canceled, IndexFailed }

public sealed record SourceChunkInfo(
    long ChunkId, long FileId, string RelativePath, int Ordinal,
    int StartOffset, int EndOffset, string ContentHash, string HeadingPath, double Score);

public sealed record SearchResultItem
{
    public required string NotePath { get; init; }          // 规范化绝对路径，直接传给 OpenNoteAndSelectAsync
    public required string RelativePath { get; init; }      // notes/ 相对路径（YYYY-MM/xxx.md，供 M5 持久化 SourceNoteRelativePath）
    public required string NoteTitle { get; init; }         // 文件名去 .md
    public required string Month { get; init; }             // YYYY-MM
    public required int MergedStartOffset { get; init; }    // 合并后起始偏移（UTF-16 字符索引，不含标题前缀）
    public required int MergedEndOffset { get; init; }      // 合并后结束偏移（排他）
    public required string Text { get; init; }              // 索引时完整原文 Substring(MergedStartOffset, Length)，供送 LLM 与 Selection 回退
    public required string Summary { get; init; }           // 展示用单行压缩摘要（<=161 字符）
    public required string HeadingPath { get; init; }       // 代表片段所属章节标题路径
    public required double RepresentativeScore { get; init; } // 组内最高相似度分数（不是概率，不建议乘 100% 展示）
    public required IReadOnlyList<SourceChunkInfo> SourceChunks { get; init; } // 供 M5 去重与来源溯源
    public required int LineHint { get; init; }             // 1 起始行号提示
    public int Length { get; }                              // MergedEndOffset - MergedStartOffset
}

public sealed record SemanticSearchResult(
    SemanticSearchStatus Status,
    IReadOnlyList<SearchResultItem> MainResults,
    IReadOnlyList<SearchResultItem> LowScoreResults,
    bool ThresholdEnabled,
    int TopK,
    string? ErrorMessage = null,
    IReadOnlyList<string>? FailedNotePaths = null,
    double? QueryScoreMax = null);
```

- M5 点击来源跳转统一写法：`await workspace.OpenNoteAndSelectAsync(item.NotePath, item.MergedStartOffset, item.Length, item.Text, item.LineHint);`（M2 `OpenNoteAndSelectAsync` 已修复新打开 Tab 的原生 Selection 时序，可直接 `await` 后使用 `result.Success` 判断定位是否成功）。
- 扩写构造源选区排除示例：`new ChunkExclusion(sourceRelativePath, selectionStart, selectionEnd, sourceContentHash)`（或只传源笔记范围 `startOffset`/`endOffset`），内容哈希/范围过滤仅在 `sourceRelativePath` 指定笔记内生效。`SearchConstants` 常量：`InitialWindowMultiplier=4`、`MaxPerNoteResults=2`、`EmbeddingDimension=512`、`DefaultTopK=5`、`LowScoreTemplate="查看最接近的 {0} 条低分结果"`、`NoAboveThresholdMessage="没有找到达到相似度阈值的结果"`、`WaitingForIndexMessage="正在等待索引更新…"`、`PartialIndexFailureMessage="部分笔记索引更新失败"`。

### 9.2 关键词检索、Embedding 抽象与索引协调器

```csharp
public interface IKeywordSearchService
{
    Task<IReadOnlyList<KeywordSearchResultItem>> SearchAsync(string query, CancellationToken cancellationToken = default);
}

public sealed record KeywordSearchResultItem(
    string FilePath, string RelativePath, string FileName, string NoteTitle, string Month,
    bool FileNameMatched, bool ContentMatched, int FirstMatchOffset, string MatchedText, int LineHint, string Snippet)
{
    public string SnippetDisplayText { get; }   // 仅文件名命中时以 "文件名命中：" 开头
}

public interface ITextEmbedder
{
    int Dimension { get; }   // 512
    Task<float[]> EmbedQueryAsync(string queryText, CancellationToken cancellationToken = default);             // 内部已加 BGE 查询前缀
    Task<float[]> EmbedDocumentAsync(string documentEmbeddingInput, CancellationToken cancellationToken = default); // 传切片器 EmbeddingInput（含前缀）
}

public interface IIndexCoordinator
{
    long CurrentSequence { get; }
    IndexSnapshot CurrentSnapshot { get; }
    string CurrentStatusText { get; }
    event EventHandler<string>? StatusTextChanged;
    Task<long> StartAsync(CancellationToken cancellationToken = default);
    bool IsBarrierCompleted(long sequence);
    Task<IndexBarrierResult> WaitForBarrierAsync(long sequence, CancellationToken cancellationToken = default);
    Task WaitForIdleAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default);
}

public sealed record IndexBarrierResult(IReadOnlyList<string> FailedRelativePaths) { public bool HasFailures { get; } }
```

`NoteIndexCoordinator`（DI 单例 `IIndexCoordinator` / `NoteIndexCoordinator`，`IDisposable`）额外公开方法（供测试/管理对账）：`EnqueueIndexFile(string)` -> `long`（序号）、`EnqueueRename(string oldRel, string newRel)` -> `long`、`EnqueueDelete(string rel)` -> `long`、`EnqueueStartupReconcile()` -> `long`、`ReconcileNowAsync(CancellationToken)` -> `Task<long>`、`SqliteIndexStore Store { get; }` 与统计计数（`CoalescedWorkItemCount`、`DroppedStaleResultCount`、`SkippedUnchangedFileCount`、`ReconcileSkippedUnchangedCount`、`IndexedFileCount`、`ReconcileBatchCount`、`PendingCount`）。

### 9.3 DI 与设置共享（M4 扩展时注意）

- `Program.BuildServiceProvider` 已注册单例：`IIndexCoordinator -> NoteIndexCoordinator`（惰性工厂在模型门禁通过后首次解析并启动）、`SqliteIndexStore`、`ISemanticSearchService`、`IKeywordSearchService`、`SearchViewModel`（`indexCoordinatorFactory` 与 `semanticSearchFactory` 惰性解析，避免下载引导阶段加载 ONNX），`BgeTextEncoder` / `BgeEmbeddingService` 为 DI 单例（门禁通过后首次请求时构造）。
- `MainWindowViewModel.InitializeAsync` 在模型门禁通过且工作区初始化后后台启动索引协调器（不等全量对账完成即显示主界面，状态栏实时显示进度）；`SettingsViewModel` 为 DI 单例，被全局设置窗口与搜索栏检索设置弹层共享。
- `AppSettings` 保留 JSON 字段名 `TopK`、`SimilarityThresholdEnabled`、`SimilarityThreshold`、`CustomModelDownloadBaseUrl`、`Profiles`、`ActiveProfileId` 与 `[JsonExtensionData]`。M4 扩展档案时只改 `Profiles` / `ActiveProfileId`（或新增扩展字段），不要改阈值合法范围 `[-1.0, 1.0]` 与校准默认常量 `AppSettings.DefaultSimilarityThresholdValue = 0.52`。

## 10. 交付物与 Git 提交文件清单

- 新增生产代码：
  - `src/MyNote/Models/RetrievalModels.cs`
  - `src/MyNote/Services/ITextEmbedder.cs`、`SqliteIndexStore.cs`、`IndexSnapshot.cs`、`IIndexCoordinator.cs`、`NoteIndexCoordinator.cs`、`SemanticSearchService.cs`、`KeywordSearchService.cs`
  - `src/MyNote/ViewModels/SearchViewModel.cs`
  - `src/MyNote/NativeRuntime/win-x64/`（6 个微软官方签名 VC++ CRT 14.51.36247.0 x64 运行库 DLL，随构建/发布平坦分发）
- 修改生产代码：
  - `src/MyNote/MyNote.csproj`（`Microsoft.Data.Sqlite 10.0.16` 与 VC DLL 内容项）
  - `src/MyNote/Models/AppSettings.cs`（阈值范围 `[-1.0, 1.0]`、TopK 正整数、默认阈值常量 `0.52`）
  - `src/MyNote/Services/SettingsStore` 无改动（复用 M0 原子写入）；`SettingsViewModel.cs`、`SettingsWindow.axaml`（检索设置校验、范围提示、独立保存命令、AutomationId）
  - `src/MyNote/Services/BgeEmbeddingService.cs`（`OnnxRuntimeNativeLoader` 正确加载顺序与 `LoadLibraryEx`/`AddDllDirectory`）
  - `src/MyNote/Services/ModelDownloadService.cs`（注入 `HttpClient` 也带 `User-Agent`；流式写 `.part` 每次 `FlushAsync` 修复断点文件缓冲滞后）
  - `src/MyNote/Infrastructure/FileLogger.cs`（内层异常链脱敏记录）
  - `src/MyNote/ViewModels/WorkspaceViewModel.cs`（`OpenNoteAndSelectAsync` 新 Tab 布局等待、内部 `Paths` 只读属性）、`EditorTabViewModel.cs`（视图挂接同步已有选区）
  - `src/MyNote/ViewModels/MainWindowViewModel.cs`、`src/MyNote/Views/MainWindow.axaml`、`.axaml.cs`、`src/MyNote/Program.cs`（UI、搜索栏、状态栏、DI 接线与模型门禁后索引启动）
- 新增测试与校准数据：
  - `tests/MyNote.Tests/M3TestHelpers.cs`
  - `SqliteIndexStoreTests.cs`、`NoteIndexCoordinatorTests.cs`、`SemanticSearchCoreTests.cs`、`KeywordAndSearchUiTests.cs`、`RealBgeIndexAndSearchIntegrationTests.cs`、`CalibrationRunner.cs`、`RetrievalCalibrationTests.cs`
  - `tests/MyNote.Tests/Fixtures/retrieval_calibration/`（`notes/2026-12/` 10 篇 `.md`、`queries.json`、`calibration_result.json`）
- 修改测试与脚本：`tests/MyNote.Tests/MyNote.Tests.csproj`（校准集复制）、`tests/MyNote.Tests/SettingsStoreTests.cs`（默认阈值常量断言）、`tests/MyNote.Tests/ModelDownloadServiceTests.cs`（超时现场诊断信息）、`tools/smoke_m3_publish.py`、本报告 `specs/verification/M3_REPORT.md`。
