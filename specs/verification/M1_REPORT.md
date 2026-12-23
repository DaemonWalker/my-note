# MyNote V1 — M1 里程碑验收报告

- 验收日期：2026-12-23（本机 Windows x64，Git Bash 环境）
- 前序基线：M0 提交 `0e88793`（验收时工作区干净）
- 执行范围：严格仅 `specs/M1_EMBEDDING_AND_CHUNKING.md` 的 M1-1～M1-4。未实现 SQLite 索引、搜索 UI、问答、扩写、INT8 量化、云端 Embedding、在线模型更新检查、Markdown 渲染或主题切换；App 运行、自包含发布和 `dotnet test` 全程零 Python。

## 1. 环境与锁定依赖核对

| 项 | 实测结果 |
|---|---|
| `dotnet` / SDK | `C:\Program Files\dotnet\dotnet.exe`；`global.json` 固定 `11.0.100` + `latestPatch`，实际解析 `11.0.101` |
| 目标框架与自包含运行时 | `net10.0` / `win-x64` 自包含；发布 `runtimeconfig.json` 含 `Microsoft.NETCore.App` `10.0.16` |
| 新增 C# 顶层精确包版本 | `Microsoft.ML.OnnxRuntime` `1.32.0`、`Microsoft.ML.Tokenizers` `3.0.0` |
| 新增传递包 | `Microsoft.ML.OnnxRuntime.Managed` `1.32.0`、`System.Numerics.Tensors` `9.0.0` |
| 既有 Avalonia 系包 | 全部保持 `12.2.2` / `AvaloniaEdit` `12.0.0`（`Avalonia.BuildServices` `12.0.0`、`Avalonia.Angle.Windows.Natives` `2.1.27548.20260419`），依赖树无 Avalonia `11.x` |
| 开发期 Python 隔离环境 | 本机 `py` 为 Python 3.15.2（当时无可用 onnxruntime wheel），改用 NuGet 官方 `python` 包 `3.13.17` 解压到仓库外 `%LOCALAPPDATA%\MyNoteDev\python313` 并建独立 venv `%LOCALAPPDATA%\MyNoteDev\baseline-venv`（不进发布产物、不进测试输出） |
| Python 基准直装包 | `onnxruntime==1.23.2`、`tokenizers==0.22.1`（numpy `2.5.5` 为 ORT 依赖）；**未安装 torch / transformers**；另装 `msvc-runtime==14.51.36231` 仅用于在本机缺失系统 VC++ 运行库时让 Python 原生扩展加载 DLL |
| Python ORT 版本说明 | Python `onnxruntime 1.32.0` 在本机因缺系统 VC++ 运行库加载 DLL 失败，开发基准改用 `1.23.2` 生成参考向量；C# 侧使用 `1.32.0` 推理，两边最小余弦仍达 `0.9999999999992695` |

### 本机原生 DLL 踩坑与处理（实测）

1. `C:\Windows\System32\onnxruntime.dll` 存在 Windows 系统自带旧版（实测 `FileVersion=1.17.260914...`），默认 `DllImport("onnxruntime")` 会优先加载它并抛 `The native ONNX Runtime library does not support API version 31`。
2. 本机 `C:\Windows\System32` 缺少 `msvcp140.dll` 等 VC++ 2015-2022 运行库 DLL（NuGet Python 自带了 `vcruntime140*.dll` 但缺 `msvcp140.dll`）。
3. 解决（App 内实现 `src/MyNote/Services/BgeEmbeddingService.cs` 中 `OnnxRuntimeNativeLoader`）：在创建 `SessionOptions`/`InferenceSession` 前，从程序目录（或 `runtimes/win-x64/native`）用绝对路径 `NativeLibrary.Load` 预加载本地 VC 依赖 DLL、`onnxruntime_providers_shared.dll` 和随包 `onnxruntime.dll`（`1.32.0`，20,602,168 字节），拒绝误用 System32 旧库；若本目录无 VC DLL 再回退系统已安装的 `msvcp140.dll`。测试输出与自包含发布根目录在构建/发布后自带平坦的 `onnxruntime.dll`（1.32.0）；本机测试输出另放置了隔离提取的 VC DLL 使本机推理测试可运行。测试显式断言 `LoadedOnnxRuntimePath` **不在** `Environment.SystemDirectory` 下。

## 2. M1-1 固定模型清单、双源核对与下载服务

### 2.1 固定 5 文件清单（代码常量，`ModelManifest.BgeSmallZhV15`）

| 本地文件名 | 远端相对路径 | 大小（字节） | SHA-256（内置写死常量） | 启用断点续传 |
|---|---|---:|---|---|
| `model.onnx` | `onnx/model.onnx` | 94,851,877 | `69a0b846f4f116b5e6aabf9546ea6754d02264f3211a13a1bd69b31b8040749a` | 是（>10 MB） |
| `vocab.txt` | `vocab.txt` | 109,540 | `45bbac6b341c319adc98a532532882e91a9cefc0329aa57bac9ae761c27b291c` | 否（小文件整下） |
| `tokenizer_config.json` | `tokenizer_config.json` | 367 | `e6f3b96db926a37d4039995fbf5ad17de158dfb8f6343d607e4dbaad18d75f5a` | 否 |
| `special_tokens_map.json` | `special_tokens_map.json` | 125 | `b6d346be366a7d1d48332dbc9fdf3bf8960b5d879522b7799ddba59e76237ee3` | 否 |
| `config.json` | `config.json` | 716 | `d4193ead3a810fd694fa8a31d7fc72fbaebc0668b603e398734bf2f6538ff42f` | 否 |

本地落盘与启动检查文件集完全一致，均为上述 5 个文件（生产模型目录为 exe 同级 `models/bge-small-zh-v1.5/`，`model.onnx` 位于该目录根下）。

### 2.2 ModelScope 与 hf-mirror 逐字节核对与不可变 revision

- 核对时间：2026-12-23。
- ModelScope 上游分支：`master`，解析到仓库自身不可变 commit **`313386ad7ffad360a4870fd1910f8ecaf1a05151`**（ModelScope API `/commits/master` 实测）。
- HuggingFace / hf-mirror 上游分支：`main`，解析到 HF commit **`75c43b069aac4d136ba6bc1122f995fedcfd2781`**（hf-mirror API `/api/models/Xenova/bge-small-zh-v1.5` 的 `sha` 字段实测）。
- 两仓库各自 commit SHA 不同（ModelScope 镜像仓由同步账号另行提交），因此主备 URL **各自固定到自己的不可变 commit revision**（避免浮动 `master`/`main`，也不混用对方主机不存在的 commit SHA）：
  - 首选 ModelScope：`https://modelscope.cn/models/Xenova/bge-small-zh-v1.5/resolve/313386ad7ffad360a4870fd1910f8ecaf1a05151/`
  - 备用 hf-mirror：`https://hf-mirror.com/Xenova/bge-small-zh-v1.5/resolve/75c43b069aac4d136ba6bc1122f995fedcfd2781/`
- 3 个小 JSON（并顺带核对 `vocab.txt`）在 4 个 URL（ModelScope `master`、ModelScope commit、hf-mirror `main`、hf-mirror commit）下分别下载实测，**四份全部逐字节完全一致（大小与 SHA-256 相同，`ALL_EQUAL: True`）**，实测值即上表常量，未通过运行时网络请求动态获取期望值。
- 自定义下载根地址：读取统一 `ISettingsStore.CustomModelDownloadBaseUrl`（`Trim()` 后去末尾 `/`），追加第 3 顺位源，按 `<root>/onnx/model.onnx`、`<root>/vocab.txt` 等远端相对路径拼接；自定义源同样严格按内置大小与 SHA-256 校验，不开放改哈希。

### 2.3 完整性校验与原子下载/断点续传实现要点

- 完整性检查 `ModelIntegrityChecker.CheckAsync`：后台 `Task.Run` 执行、支持取消；先查存在性、再比 `FileInfo.Length`，最后流式 `SHA256.HashDataAsync` 计算哈希，不把 95 MB 文件一次性读入内存。逐文件返回 `Passed / Missing / SizeMismatch / HashMismatch` 与中文状态说明。
- 齐全复用：先本地校验；全部通过时直接返回成功，**不发出任何网络请求**（用计数 `DelegatingHandler` 和回环 TCP 假服务器双重断言请求数为 0），不重下、不联网检查更新。只补初始检查未通过的文件。
- 原子替换：所有下载先写同目录临时文件（大文件固定 `model.onnx.part` 作续传状态，小文件用唯一 `.<name>.<guid>.tmp` 临时文件），完整写完并 `Flush(true)` 后再次校验临时文件总长度与 SHA-256，全部通过才 `File.Move(temp, target, overwrite: true)` 原子替换；任务末尾再对全部 5 个正式文件做一次完整 `CheckAsync` 复检。测试在服务端写到一半时断言磁盘上的目标旧文件字节未变。
- Range 规则：
  - 仅 `ExpectedSize > 10 MB` 文件保留 `.part` 并发送 `Range: bytes=<已有字节数>-`。
  - 返回 206 且 `Content-Range.From` 等于请求偏移 -> 从偏移处追加写入；若 `Content-Range` 缺失或起点错误 -> 丢弃 `.part` 并重新整下。
  - 返回 200（忽略 Range）-> 覆盖重写 `.part` 从头下载。
  - `.part` 已超过期望大小或收到 416 -> 删除 `.part` 后整下。
  - 哈希不符 -> 删除被污染的 `.part`（防错误续传死循环）并切下一源；网络中断保留已有 `.part` 供下一源/重试续传；长度小于期望值的残缺文件不会被当作正式文件。
  - 小文件不发 `Range`，每次重试整文件重下，临时文件在 `finally` 清理。
- 源切换与错误上下文：默认按 ModelScope -> hf-mirror ->（非空时）自定义源顺序自动尝试；单源 HTTP 非 2xx、IO/网络中断、长度/哈希校验失败都会记录 `IAppLogger` 技术异常详情并切换下一源。全部失败时抛 `ModelDownloadException`（含中文可读提示与 `SourceErrors` 全源错误列表），旧目标文件不被破坏。UI 收到中文进度状态（如 `源 ... 失败，正在自动切换下一源重试…`）。
- 进度与速度：实时报告当前文件名、当前文件已完成/总字节、总体已完成/总字节、总进度百分比、当前文件百分比与实时速度；速度基于 `Stopwatch` 最近约 3 秒时间窗口内的实际字节差计算。
- 取消与退出：取消 `CancellationToken` 后流读写立即停止；未完成内容不会写成正式 `model.onnx`；小文件临时文件清理，大文件 `.part` 保留供续传（不会被误认作正式文件）。

### 2.4 下载与完整性自动化证据

测试文件：`tests/MyNote.Tests/ModelDownloadServiceTests.cs`（含基于 `TcpListener` 的真实 HTTP 回环假服务器 `FakeHttpServer.cs`，非仅内存 Mock）。覆盖：

- `Manifest_ContainsPinnedFiveFiles_Revisions_AndSourceOrder`：5 文件常量、>10MB 续传阈值、URL 固定 commit、默认双源顺序与自定义源去尾 `/` 拼接 `<root>/onnx/model.onnx`。
- `IntegrityChecker_ClassifiesMissingSizeHashAndPassed_Streaming`：四种状态分类正确。
- `CompleteFiles_ZeroNetworkRequests_AndTargetTimestampsUntouched`：正确文件齐全时 0 请求且修改时间不变。
- `Http200_DownloadsToTemp_ThenAtomicallyReplacesCorruptedTarget`：写入中途目标旧文件不变、完成后精确替换、无临时残留。
- `Range206_AppendsToExistingPart_AndVerifiesFinalHash`：真实 `Range` 请求头 `bytes=2097213-`、206 追加、`.part` 消失、SHA 通过。
- `RangeIgnoredBy200_OverwritesTempFileFromScratch`：预置错误内容 `.part` 时服务端忽略 Range 返回 200，从头覆盖成功。
- `OversizedPart_AndInvalid206Start_AreDiscardedAndRestartedFromZero`：`.part` 超长期望大小丢弃整下；206 起点错误（请求 1024、返回 `bytes 0-...`）丢弃后重发无 Range 整下。
- `CorruptedContentOrWrongLength_TriesAllSources_PreservesTargetAndContext`：SHA 损坏与长度不符两个源均失败后抛含 2 条源错误上下文的 `ModelDownloadException`，原目标字节保持不变，小文件不携带 `Range`。
- `PrimarySourceFails_FallsBackToSecondaryAutomatically`：主源 503 自动切备用源成功。
- `Cancellation_StopsBackgroundWrites_KeepsPart_AndRetryResumes`：取消后抛 `OperationCanceledException`、正式文件不生成、400ms 后 `.part` 长度不再变化（无后台继续写盘），重试带 `Range` 续传成功。
- `RealModelDownload_FromModelScopeCommit_ToDevBaseline_ThenReusesWithoutNetwork`（无 Skip）：
  - 目标目录固定为仓库根开发基准目录 `C:\Users\21513\workspace\my-note\models\bge-small-zh-v1.5`（非 bin）。先确认 5 文件本地校验通过，临时将 `model.onnx` 改名移出后用 `ModelDownloadService` 默认源顺序真实下载；断言只下载了 `model.onnx`（其余 4 文件未重下），HTTP 请求 URL 命中 `resolve/313386ad7ffad360a4870fd1910f8ecaf1a05151/onnx/model.onnx`，最终大小 `94,851,877`、SHA-256 `69a0b846...`，5 文件复检全部通过；随后再次调用 `DownloadMissingAsync` 断言 0 请求。`finally` 中清理备份文件并再次断言基准目录完整。
  - 本里程碑共实测运行该真实下载测试 **5 次全部通过**（xUnit 单次耗时实测约 `28s`、`2m49s`、`1m7s`、`3m8s` 及最终全量回归中的耗时；ModelScope CDN 带宽有波动，C# 断点续传全程稳定落盘开发基准目录，从不落入测试 `bin`）。

开发基准目录唯一长期路径：`C:\Users\21513\workspace\my-note\models\bge-small-zh-v1.5`（整目录被 `.gitignore` 的 `/models/` 忽略）。

## 3. M1-2 首启阻塞下载引导与设置区

- 启动门禁：`MainWindow` 根节点下并列 `MainShellGrid`（主界面四区外壳，原 M0 布局不变）与 `ModelSetupHost`（`ModelDownloadView`）。生产 DI 注入 `ModelSetup` 时，启动初始即为 `IsMainInterfaceVisible=false`、`IsModelSetupVisible=true`，页面显示“正在后台检查本地模型文件完整性…”。
- `MainWindowViewModel.InitializeAsync` 顺序：先 `await _settingsStore.LoadAsync()` 读取持久化 `CustomModelDownloadBaseUrl` 等设置 -> `Settings.LoadFromStore()` -> `ModelSetup.InitializeAsync()`（后台线程做本地哈希校验）。齐全通过后才触发 `ModelReady` 切进主界面，日志写 `本地模型校验通过，进入主界面。`，不联网。缺失/损坏时日志写 `进入阻塞模型下载引导页`，自动开始补齐（生产 `autoStartDownload=true`），也可手动点按钮。
- 引导页 `ModelDownloadView`（Solarized 主题资源、全简体中文文案）展示：
  - 模型目录完整路径（只读 `ModelPathTextBox`）与手动放置说明（含远端 `onnx/model.onnx` 落盘为根下 `model.onnx` 的提示）；
  - `ProgressBar`（`ModelProgressBar`）、百分比（`ModelPercentText`）、实时速度（`ModelSpeedText`）、当前文件及文件内大小（`ModelCurrentFileText`）、总进度（`ModelOverallBytesText`）、当前状态（`ModelStatusText`）与错误文本（`ModelErrorText`）；
  - 三个按钮：`重试`（`RetryDownloadButton` / `RetryDownloadCommand`，支持断点续传）、`重新检查`（`RecheckModelButton` / `RecheckCommand`，先取消在途下载再**仅做本地完整性检查**，通过进主界面、绝不自动联网下载）、`退出`（`ExitModelButton` / `ExitCommand`）。
- `退出`：取消 `CancellationTokenSource` 并 `await` 当前下载任务收尾后再触发 `exitApplication`（生产中在 UI 线程 `desktop.Shutdown(0)`）。窗口直接 `WM_CLOSE` 时 `MainWindow.Closing` 也会调用 `ModelSetup.CancelActiveDownload()` 取消网络请求。
- 自定义下载源输入框位置：仅在统一 `SettingsWindow` 容器的检索/模型下载区内（`CustomModelUrlTextBox`，绑定同一 `SettingsViewModel.CustomModelDownloadBaseUrl` -> 持久化 `config/settings.json` 的 `CustomModelDownloadBaseUrl`）。**引导页没有任何自定义模型下载源输入框**：自动化断言 `ModelSetupView` 视觉子树中仅有一个只读路径 `TextBox`，不存在 `CustomModelUrlTextBox`。

### 3.1 场景自动化测试（`ModelDownloadUiTests.cs`，全部 `[AvaloniaFact]` 实测通过）

| 场景 | 测试方法 | 实测结果 |
|---|---|---|
| 1. 模型目录为空：启动进引导，下载完成自动进主界面 | `Scenario1_EmptyDirectory_ShowsBlockingGuide_ThenDownloadsAndAutoEntersMainInterface` | 初始 `MainShellGrid` 隐藏、引导可见；补齐 3 个合成清单文件并本地复检后自动切主界面，进度 100%，请求数精确为 3 |
| 2. 放入损坏 `model.onnx`：只补模型，其他正确文件不重下 | `Scenario2_CorruptedModelFile_OnlyDownloadsInvalidFile_OthersNotRequested` | 服务端仅收到 `["/onnx/model.onnx"]` 一次请求，其余文件请求数为 0，完成后 `model.onnx` 字节与正确内容完全一致 |
| 3. 手动放齐正确文件：启动/重新检查直接通过，网络层零调用 | `Scenario3_ManuallyPlaceAllFiles_RecheckEntersMainInterface_WithZeroNetwork` | 空目录 `autoStart=false` 进入引导后，手动写入正确文件并调用 `RecheckAsync`，直接通过进主界面，服务端请求列表为空 |
| 4. 下载中退出：取消下载，无后台继续写文件 | `Scenario4_ExitDuringDownload_CancelsTaskAndDoesNotContinueWriting` | 首块数据写出后触发 `ExitAsync`：下载任务 10 秒内完成取消并返回、退出回调被调用、正式文件未生成；随后观察 300ms 目录文件及字节数完全不变 |
| 5. 主源失败：自动进入备用源并显示状态 | `Scenario5_PrimaryFails_StatusReportsSwitchingBackup_AndBackupSucceeds` | 主源 503 后备份源成功补齐；UI 进度状态消息队列中实测包含 `自动切换下一源` |
| 设置容器持久化与引导页无自定义源输入框 | `SettingsContainer_CustomUrlSavedInUnifiedStore_GuideHasNoCustomUrlInput` | 设置容器修改自定义 URL 后原子写入 `settings.json`，新 `SettingsStore` 实例重新加载读到同一值 |

## 4. M1-3 BGE 分词、ONNX 推理与离线基准

### 4.1 实测 API 签名与显式编码约定（`Microsoft.ML.Tokenizers 3.0.0` 反射核对）

- `BertTokenizer.Create(string vocabFilePath, BertOptions? options = null)` -> `BertTokenizer`
- 编码使用 4 参数重载并显式命名 `addSpecialTokens`（绝不使用 `EncodeToIds(text, false, false)` 两布尔位置参数）：
  `EncodeToIds(string text, bool addSpecialTokens, bool considerPreTokenization = true, bool considerNormalization = true)` -> `IReadOnlyList<int>`
  实际调用形式：`_tokenizer.EncodeToIds(text, addSpecialTokens: false, considerPreTokenization: true, considerNormalization: true)`。
- 计长：`CountTokens(text)` 直接等于 `EncodeToIds(text, addSpecialTokens: false, ...).Count`，确保不含 `[CLS]/[SEP]`。
- 截断重载真实签名（参数名 `normalizedText` 而非省略的占位名）：
  `EncodeToIds(string text, int maxTokenCount, bool addSpecialTokens, out string? normalizedText, out int charsConsumed, bool considerPreTokenization = true, bool considerNormalization = true)`。
  本实现以 `maxTokenCount: ..., addSpecialTokens: false, normalizedText: out _, charsConsumed: out ...` 显式命名调用。
- 最终 ONNX 输入统一由 `BuildFinalInput` 显式构造：`[CLS]`（ID 101）+ 内容 IDs（右截断最多 `512-2=510` 个）+ `[SEP]`（ID 102），`attention_mask` 全 1、`token_type_ids` 全 0。未使用 `Decode` 回字符串充当偏移映射。

### 4.2 分词参数核对与两个关键库踩坑（报告必录）

`tokenizer_config.json` 实测内容（367 字节）：`do_lower_case=false`、`do_basic_tokenize=true`、`tokenize_chinese_chars=true`、`strip_accents=null`、`cls_token=[CLS]`、`sep_token=[SEP]`、`unk_token=[UNK]`、`pad_token=[PAD]`、`mask_token=[MASK]`、`model_max_length=512`、`tokenizer_class=BertTokenizer`。

| 参数 | ML.Tokenizers `new BertOptions()` 默认值（实测） | 本模型显式设置值 | 核对依据 |
|---|---|---|---|
| `LowerCaseBeforeTokenization` | **`True`（与模型不符，必须显式纠正）** | `false` | `do_lower_case=false` |
| `ApplyBasicTokenization` | `True` | `true` | `do_basic_tokenize=true` |
| `IndividuallyTokenizeCjk` | `True` | `true` | `tokenize_chinese_chars=true` |
| `RemoveNonSpacingMarks` | `false` | `false`（显式按 HF 规则计算并赋值） | HF `BertNormalizer` 规则：`strip_accents` 为 null 时取 `lowercase` -> `false`；C# 属性值与 `RemoveNonSpacingMarks` 显式断言一致 |
| `SplitOnSpecialTokens` / `ContinuingSubwordPrefix` / `MaxInputCharsPerWord` | `true` / `"##"` / `100` | `true` / `"##"` / `100` | `tokenizer.json` `model` 节 `max_input_chars_per_word=100` |
| 特殊 Token ID | — | `[PAD]=0`、`[UNK]=100`、`[CLS]=101`、`[SEP]=102` | 与 `vocab.txt` 行号逐一断言一致，并与 Python `tokenizer.json` 编码结果一致 |

**踩坑 1：ML.Tokenizers 内置基础分词与 HF `tokenizer.json` 不完全一致（已通过 `BertOptions` 公开扩展点解决）**

实测 `LowerCaseBeforeTokenization=false` 下，若只用默认 `BertNormalizer` 和内置 `PreTokenizer`：
- 内置预分词正则 `\w+|[\p{P}]` 把 `_`、`+`、`=` 归为 `\w`/非标点：导致 `last_hidden_state` 不被 `_` 切开（C# 30 Token vs Python 28）、`B+` 中 `+` 不独立成 Token、`=` 未单独分隔；
- 内置逻辑丢失 UTF-16 代理对 emoji（`😀🚀📚` 在 C# 被直接跳过 0 Token，而 HF 输出 `[UNK]`）；
- ML 自带 `BertNormalizer` 删除了 `\t\n\r` 之外的控制字符处理与 `FormC` NFC 归一化、`Cf` 格式控制字符清理以及 CJK 区间边界（如 `0x2B920`）与 HF Rust 实现存在差异。

解决：保持 `BertTokenizer.Create(vocabPath, options)` 与 `BertTokenizer` 官方 WordPiece 模型不变，利用 `BertOptions.Normalizer` 和 `BertOptions.PreTokenizer` 非空即覆盖默认实现的公开扩展点，注入自实现的 `HfBertNormalizer` 与 `HfBertPreTokenizer`（`src/MyNote/Services/HfBertTokenizerComponents.cs`）。两者逐条对照上游 HuggingFace `tokenizers` `v0.22.1` Rust 源码 `normalizers/bert.rs` 与 `pre_tokenizers/bert.rs` 实现：
- `is_control` 排除 `\t\n\r`（Cc/Cf/Cn/Co 类，`\t\n\r` 映射为空格），去除 `0x0000` 和 `0xFFFD`，不做末尾额外 NFC；
- CJK 区间严格用 HF 列表（含 `0x2B920..=0x2CEAF` 等 8 段）前后插空格；
- 预分词先按 Unicode 空白切分（移除分隔符），再按 `char::is_ascii_punctuation || is_punctuation`（ASCII `!-/ : @ [- \` {~` 加 Unicode Pc/Pd/Pe/Pf/Pi/Po/Ps 七类）将标点逐码点独立成片段，其他 Unicode 码点（含代理对 emoji）连续成词。

接入后 C# 与 Python `tokenizers 0.22.1` 在 **全部 46 个基准用例（含 Café/résumé 重音、组合字符 `e\u0301`、emoji、`B+`、`last_hidden_state`、`=`/`dot(a,b)` 代码符号、超长词 `MaxInputCharsPerWord=100` 触发 `[UNK]`、查询前缀开/关、右截断 >512）上的 `input_ids`、`attention_mask`、`token_type_ids` 100% 完全一致（不一致项 = 0）**。所选真实签名即为上述 4 参数 `EncodeToIds(..., addSpecialTokens: false, ...)` 重载。

**踩坑 2：`EncodeToIds(..., out charsConsumed)` 的 `charsConsumed` 是规范化字符串坐标而非原文坐标**

实测连续中英文段落在 `maxTokenCount: 50` 时返回 `charsConsumed=198`，但原文 `text[..198]` 重新编码竟有 **75 个 Token**（`charsConsumed` 统计的是 `normalizedText` 插入 CJK 两侧空格后的字符位置）。若直接按规格字面取 `原文[..charsConsumed]`，切出的片段会超出 450/50 Token 上限。
本实现 `BgeTextEncoder.TruncateToTokenCount` 先调用该重载取得参考消费位置与上限，再在原文 `[0, text.Length]` 内二分搜索最大前缀长度并逐一用 `CountTokens(text[..len]) <= maxTokens` 重编码验证，确保返回的 `charsConsumed` 是**原字符串的真实字符下标**、`text[..charsConsumed]` 严格为原文精确子串且不含半个代理对；若 `charsConsumed==0` 无法推进则明确抛 `InvalidOperationException` 防死循环。

### 4.3 ONNX 输入元数据、池化与并发安全

- 实测模型 `InputMetadata`（Python ORT 与 C# `session.InputMetadata` 均核对）：
  - `input_ids`：`tensor(int64)`（C# `ElementDataType=Int64`，`IsTensor=true`），`['batch_size','sequence_length']`（C# `Dimensions=[-1,-1]`）
  - `attention_mask`：同上（Int64 二维）
  - `token_type_ids`：存在，同上（Int64 二维）
- 实测 `OutputMetadata`：仅 `last_hidden_state`（本模型输出列表只有它），`tensor(float)` / `ElementDataType=Float`，形状 `['batch_size','sequence_length',512]`。代码要求存在且为三维 float、末维 `512`。
- 三个输入张量全部传入（若未来模型 metadata 无 `token_type_ids` 则记警告日志并仅传两个，符合规格约定）。输出按名称精确查找 `last_hidden_state`，取 `tensor[0, 0, i]`（`[CLS]` 位置 512 维），不用 `pooler_output` 或 mean pooling。对 512 维 double 累加平方求范数后归一化（L2 范数非正/NaN/Infinity 明确抛异常），每次返回独立新分配的 `float[512]`。
- 并发与后台执行：基础设施内部用 `SemaphoreSlim(1,1)` 串行化 `session.Run`（调用方无需自行加锁）；`EncodeDocumentAsync` / `EncodeQueryAsync` 通过 `Task.Run` 在后台 CPU 线程执行。`SessionOptions` 配置 CPU 顺序执行、`ORT_ENABLE_ALL` 图优化、`IntraOpNumThreads` 上限 `min(4, ProcessorCount)`，不在模型目录写优化后模型文件。

### 4.4 开发期基准生成与离线 C# 验证数据

- 脚本：`tools/generate_baseline.py`（仅开发期用一次运行生成；App 不引用 `tools/`、不启动 Python，测试也不调用 Python）。
- `tokenizer.json`：`tools/baseline_assets/tokenizer.json`（439,125 字节，SHA-256 `48cea5d44424912a6fd1ea647bf4fe50b55ab8b1e5879c3275f80e339e8fae26`），来源 `https://hf-mirror.com/Xenova/bge-small-zh-v1.5/resolve/75c43b069aac4d136ba6bc1122f995fedcfd2781/tokenizer.json`（Xenova 提交 `75c43b...`）。权重直接只读 `<仓库根>/models/bge-small-zh-v1.5/model.onnx`（脚本先核对大小 `94,851,877` 与 SHA-256 常量，不复制权重）。
- `tokenizer.json` 摘要核对（已写入基准 JSON 的 `tokenizerConfig`）：
  - `normalizer`：`BertNormalizer(clean_text=True, handle_chinese_chars=True, lowercase=False, strip_accents=None)` -> 有效 `strip_accents=False`、有效去重音 `effectiveStripAccents=false`，与 C# `RemoveNonSpacingMarks=false` 一致；`clean_text=True` 作为 `cleanText` 传入自定义 Normalizer。
  - `post_processor`：`TemplateProcessing`，单序列特殊 Token 为 `[CLS]`（101）与 `[SEP]`（102），`type_id=0`。
  - 截断：原 `truncation` 为 `None`；脚本对显式截断比较统一调用 `enable_truncation(max_length=512, direction="right", stride=0, strategy="longest_first")`，并额外用未截断的 `plain_tok` 验证 `enc.ids == [101] + content_ids[:510] + [102]`（右截断方向 `right`）完全一致。
- 用例规模与覆盖：
  - 固定 **20 条中英文基础句**（包含 `SQLite`、`WAL`、`BertTokenizer`、`HTTP/URL/JSON/ONNX/CPU/GPU` 全大写缩写、`HttpClient/BertTokenizer/ONNXRuntime` 驼峰混排、C#/Python 代码符号、`Café` 重音与组合字符 `e\u0301`、emoji 与中文全角符号、长混排段落等）。每句测查询前缀关（文档）与开（`为这个句子生成表示以用于检索相关文章：`）两种输入，共 **40 个常规用例**：加查询前缀且含 `[CLS]/[SEP]` 后长度最小 `19`、最大 `192`，**全部 <512**（脚本与 C# 测试双重断言）。
  - **3 条显式 >512 截断素材** ×（查询关/开）= **6 个截断用例**：截断前正文 Token 数分别为 `2240/2259`、`727/746`、`2574/2593`（全部 >510），右截断到最终长度 `512`。注意：初版一条连续无分隔 1086 字符素材因超过 `max_input_chars_per_word=100` 整段变 1 个 `[UNK]` 而未超 512，已通过脚本断言发现并改为确实超过 510 Token 的素材后重新生成基准。
  - 合计 **`caseCount=46`**（常规 40 + 截断 6）。基准 JSON：`tests/MyNote.Tests/Fixtures/bge_baseline.json`（`1,022,182` 字节，已提交 Git，不含任何模型权重）。
- C# 离线测试 `tests/MyNote.Tests/BgeBaselineTests.cs`（`[Trait("Category", "RequiresModel")]`，**本机实际运行、0 跳过**）：
  - 模型目录仅从只读环境变量 `MYNOTE_TEST_MODEL_DIR`（未设置时通过向上定位 `MyNote.sln` 得仓库根 `models/bge-small-zh-v1.5`）解析；只读模型与 `vocab.txt`，测试断言 `AppContext.BaseDirectory`（测试 bin）下**不存在** `model.onnx`。
  - 对全部 46 项：分别调用公开入口 `encoder.EncodeQuery(item.Text)` / `encoder.EncodeDocument(item.Text)` 与 `BuildFinalInput(item.InputText)` 双路验证，`input_ids`、`attention_mask`、`token_type_ids` 与 JSON **完全一致**；调用 `Embedder.EncodeQuery` / `EncodeDocument` 做真实 ONNX 推理，向量与参考向量余弦逐项 `>0.999`，同时断言前缀行为差异正确、连续两次 `EncodeQuery` 返回不同数组实例且向量一致。
  - 实测结果（`dotnet test` 详细日志原始输出）：
    `[M1-BASELINE] 用例数=46（常规 40 + 截断 6），最小余弦=0.9999999999992695（用例 s02_doc），Token ID 不一致或向量失败项=0`
  - **最小向量余弦值：`0.9999999999992695`**（远高于 `0.999`）；Token ID 完全一致用例数：**46 / 46**。

## 5. M1-4 规则 A 切片器

### 5.1 实现口径

- 输出模型 `src/MyNote/Models/NoteChunk.cs`（`NoteChunk` record）：包含规格要求的 `Text`、`StartOffset`、`EndOffset`、`HeadingPath`、`ContentHash`、`EmbeddingInput`，另附带 `EmbeddingPrefix`（放入 `EmbeddingInput` 换行前的精确前缀文本，便于调用方和测试直接核对前缀上限）。所有片段均满足 `document.Substring(StartOffset, EndOffset - StartOffset) == Text`。
- 解析与围栏：逐行按原始索引扫描（兼容 `\n` 与 `\r\n`），跟踪 `` ``` `` / `~~~`（3 个以上、闭合匹配同字符且长度不小于开启长度）围栏状态；仅围栏外识别 ATX 标题 `#{1,6}` 后跟空格/制表符或行尾。标题行更新 `levels[1..6]`（同级替换、深层清空）并以 ` > ` 连接非空层级形成 `HeadingPath`（**不含文件名笔记标题**），并在每个标题行处递增小节分组号（即使后续出现同名标题也不会跨小节合并）。标题行本身不进入任何正文单元；非标题连续非空行按空行边界切自然段，精确记录非空白起止字符索引（无空行相邻标题也能干净剥离）。
- 超长二次拆分（单段 >450 Token，不含特殊 Token）：先收缩首尾空白，优先选择不超过 450 Token 的最长自然边界原文范围（边界含句号 `。`、感叹/问号、分号 `；`/`;`、换行 `\n`、列表项起点等，标点计入所在片段；按候选边界从长到小找第一个 `CountTokens <=450` 者）。无可用边界时用 `EncodeToIds` 带 `maxTokenCount`/`addSpecialTokens: false`/`out charsConsumed` 重载并经原文重编码校验得到 `charsConsumed`，在原段内推进该原文坐标（`charsConsumed <=0` 明确抛异常防死循环）。非空白字符零丢失、相邻片段 0 重叠（`prev.EndOffset <= next.StartOffset`）。
- 贪心合并：同一小节内，当前组正文 `<80` Token 时尝试并入下一单元；合并后完整正文 `>350` Token 则拒绝并入并输出当前组（下一单元留给下一轮组首，不消耗），否则保留原段落间原文合并（直接用连续原文区间 `[groupStart, nextEnd)`），重复直到达到 80 或没有下一单元。合并后的组作为一个整体计算一次哈希。
- 向量输入与哈希：
  - `ContentHash` = `Text` UTF-8 字节的 SHA-256 小写 hex（不含文件名、标题前缀、查询前缀或特殊 Token）；同正文改文件名/标题哈希不变，`EmbeddingInput` 改变。
  - `EmbeddingInput`：`{笔记标题}\n{上级标题路径}\n{Text}`（无标题路径时 `{笔记标题}\n{Text}`）。`EmbeddingPrefix` 最长 `50` Token（`addSpecialTokens:false`），超长用原文 `charsConsumed` 截取并去除末尾空白、循环验证 `CountTokens(prefix) <= 50`；`HeadingPath` 元数据保留完整标题路径。
  - `BuildChunkModelInput(NoteChunk)` 返回显式 `[CLS] + ... + [SEP]` 的 `BgeModelInput`（`input_ids`/`attention_mask`/`token_type_ids`），总长 `<=512`（正文 450 + 前缀 50 + 2 特殊 Token 远低于上限，测试同时断言重新编码总长度）。

### 5.2 必测用例覆盖（`tests/MyNote.Tests/RuleAChunkerTests.cs`，全部使用真实 `vocab.txt` 的 `BgeTextEncoder`）

| 规格必测项 | 覆盖测试方法 | 关键断言 |
|---|---|---|
| 无标题、只有标题、空文档 | `NoTitle_OnlyHeading_EmptyAndWhitespace_ProduceExpectedResults` | 空/纯空白/纯标题返回 0 片段；无标题 `EmbeddingInput = 笔记标题\n正文` |
| 多级嵌套、同级替换、层级回跳 | `HeadingHierarchy_SiblingReplace_AndLevelJumpBack_Work` | 7 个路径精确等于 `""`、`第一章`、`第一章 > 基本概念`、`... > 细节`、`第一章 > 应用`、`第二章`、`第二章 > 跨级小节`；不含文件名 |
| 标题与段落无空行紧邻 | `HeadingAdjacentWithoutBlankLines_IsStrippedFromBodyAndOffsets` | `正文\n# 标题\n下一段` 拆为纯正文片段，标题不混入 `Text` 与偏移 |
| 代码围栏内 `#` 不误判 | `CodeFence_HashLinesInsideFence_DoNotChangeHeadingPath` | 四反引号与 `~~~` 围栏内 `#`/`###` 不更新路径，作为原文保留，小节内短段按规则 A 合并正确 |
| 短段合并到至少 80、并入超 350 拒绝、恰好 80 停止 | `ShortParagraphs_MergeUntil80_RejectMergeAbove350_StopExactlyAt80` | 30×3 合并为 1 片且 >=80；60+300（>350）拒绝为 2 片；40+40=80 后不再并第 3 段 |
| 相邻短小节不合并 | `AdjacentSections_EvenBothShort_NeverMerge` | 两小节各 1 片，`HeadingPath` 各自独立 |
| 超长有标点自然边界、列表项边界 | `OverlongWithPunctuationAndLists_SplitsAtNaturalBoundaries_ZeroOverlap` | 每片 <=450 Token、以 `。` 结尾、无丢失非空白字符、0 重叠、Substring 一致 |
| 无标点硬截断 `charsConsumed` 450 | `OverlongWithoutPunctuation_Uses450TokenHardCutWithCharsConsumed` | 1300 Token 精确切成 450/450/400 三片，`Concat(Text)==原文`，无重叠、偏移精确 |
| 中英文、代码、组合字符 Token 精确计数 | `MixedChineseEnglishCodeAndCombiningChars_ExactTokenCounts` | `CountTokens == EncodeContentIds.Count`、每片 <=450、原文非空白覆盖完整 |
| 450/50/512 上限与前缀重编码 | `Prefix50Body450AndTotal512_AreAllWithinLimits_AfterReencoding` | 120 Token 笔记标题 + 160 Token 标题路径下，`EmbeddingPrefix` 及从 `EmbeddingInput` 重新截出的前缀均 <=50 Token（`HeadingPath` 元数据完整保留），正文 <=450，最终 ONNX 输入 <=512 且首尾为 CLS/SEP |
| 所有片段偏移切回原文一致 | 各测试统一调用 `AssertExactOffsets` + `AssertNoOverlap` | `Substring(StartOffset, EndOffset-StartOffset)==Text`、SHA-256 与 `ContentHash` 一致、`EndOffset[i] <= StartOffset[i+1]` |
| 同正文改标题哈希不变、向量输入改变 | `HashDependsOnlyOnOriginalText_NotTitleHeadingOrPrefix` | `ContentHash` 相同且等于手算 SHA-256，`EmbeddingInput` 与 `HeadingPath` 不同；合并组整体哈希校验 |
| `CRLF` 与 `LF` 均不破坏正文和偏移 | `CrlfAndLf_PreserveExactSubstringsAndOffsets`（`\n`、`\r\n` 两参数） | 同一 Markdown 两种换行符下片段数、路径、精确子串偏移均通过 |

另在 `BgeBaselineTests.TruncateToTokenCount_ReturnsOriginalSliceWithinTokenBudget` 直接断言截断方法返回 `text[..charsConsumed]` 且重编码 `<=50` Token。

## 6. 可复用公共 API 签名清单（供 M3 直接调用）

命名空间 `MyNote.Services` / `MyNote.Models`：

- `ModelManifest.BgeSmallZhV15`（静态实例）：`IReadOnlyList<ModelFileSpec> Files`、`long TotalExpectedBytes`；`ModelFileSpec(LocalFileName, RemoteRelativePath, ExpectedSize, Sha256)`，`bool SupportsResume`。
- `ModelManifest.ModelScopeBaseUrl` / `ModelManifest.HfMirrorBaseUrl`（不可变 commit URL 常量），`static string BuildFileUrl(string sourceBaseUrl, string remoteRelativePath)`，`static IReadOnlyList<string> BuildSourceBaseUrls(string? customBaseUrl)`。
- `ModelIntegrityChecker.CheckAsync(string modelDirectory, ModelManifest? manifest = null, CancellationToken cancellationToken = default)` -> `Task<ModelIntegrityReport>`。`ModelIntegrityReport.IsComplete`、`InvalidFiles`（`IReadOnlyList<ModelFileCheckResult>`）；`ModelFileCheckResult` 含 `Spec`、`Status`（`ModelFileStatus.Passed/Missing/SizeMismatch/HashMismatch`）、`ActualSize`、`ActualSha256`、`StatusText`。
- `IModelDownloadService`：
  - `Task<ModelIntegrityReport> CheckIntegrityAsync(string modelDirectory, CancellationToken cancellationToken = default)`
  - `Task<ModelDownloadResult> DownloadMissingAsync(string modelDirectory, IProgress<ModelDownloadProgress>? progress = null, IReadOnlyList<string>? sourceBaseUrls = null, CancellationToken cancellationToken = default)`
  实现类 `ModelDownloadService(ISettingsStore? settingsStore = null, IAppLogger? logger = null, ModelManifest? manifest = null, HttpClient? httpClient = null, IReadOnlyList<string>? fixedSourceBaseUrls = null)`，`IDisposable`。
- `BgeTextEncoder(string modelDirectory)`：
  - 常量 `QueryInstructionPrefix`（`为这个句子生成表示以用于检索相关文章：`）、`MaxSequenceLength`（512）；特殊 ID `ClsTokenId=101`、`SepTokenId=102`、`UnkTokenId=100`、`PadTokenId=0`。
  - `IReadOnlyList<int> EncodeContentIds(string text)`（不含特殊 Token）、`int CountTokens(string text)`（不含特殊 Token）
  - `BgeModelInput BuildFinalInput(string text, int maxSequenceLength = 512)`、`BgeModelInput EncodeDocument(string text)`、`BgeModelInput EncodeQuery(string text)`（`BgeModelInput` 含 `long[] InputIds`、`long[] AttentionMask`、`long[] TokenTypeIds`、`int Length`）
  - `string TruncateToTokenCount(string text, int maxTokens, out int charsConsumed)`（`charsConsumed` 为原文精确字符下标）
- `BgeEmbeddingService(string modelDirectory, IAppLogger? logger = null, BgeTextEncoder? encoder = null)`，`IDisposable`：
  - `float[] EncodeDocument(string text)`、`float[] EncodeQuery(string text)`（直接返回 512 维 L2 归一化 CLS 向量）
  - `Task<float[]> EncodeDocumentAsync(string text, CancellationToken cancellationToken = default)`、`Task<float[]> EncodeQueryAsync(string text, CancellationToken cancellationToken = default)`（后台线程推理）
  - `float[] EncodeInput(BgeModelInput input)`（供切片结果 `BuildChunkModelInput` 或自定义张量直接推理）、`int HiddenSize`（512）、`bool HasTokenTypeIds`（true）
- `RuleAChunker(BgeTextEncoder encoder)`：
  - `IReadOnlyList<NoteChunk> Chunk(string noteTitle, string markdown)`（`noteTitle` 传文件名去 `.md`）
  - `IReadOnlyList<NoteChunk> ChunkFile(string filePath, string markdown)`（自动 `Path.GetFileNameWithoutExtension`）
  - `BgeModelInput BuildChunkModelInput(NoteChunk chunk)`（可直接传给 `BgeEmbeddingService.EncodeInput`）
  - 常量 `MergeMinTokens=80`、`MergeRejectTokens=350`、`MaxBodyTokens=450`、`MaxPrefixTokens=50`。
- `NoteChunk`（`MyNote.Models`）：`Text`、`StartOffset`、`EndOffset`、`HeadingPath`、`ContentHash`（UTF-8 SHA-256 小写 hex）、`EmbeddingInput`、`EmbeddingPrefix`。M3 向量复用按 `ContentHash` 匹配即可，标题/路径变更只更新 DB 元数据，符合 2.5 / 5.8 口径。

## 7. 标准命令执行与原始结果摘要

全部在仓库根目录 `C:\Users\21513\workspace\my-note`、先 `export PATH="/c/Program Files/dotnet:$PATH"` 执行：

| 命令 | 实测结果 |
|---|---|
| `dotnet --version` | `11.0.101`（退出码 0） |
| `dotnet restore MyNote.sln` | 成功（`所有项目均是最新的，无法还原` / 正常还原，退出码 0，0 警告 0 错误） |
| `dotnet build MyNote.sln -c Debug` | 成功：`MyNote -> src\MyNote\bin\Debug\net10.0\win-x64\MyNote.dll`、`MyNote.Tests -> tests\...\MyNote.Tests.dll`；**0 个警告，0 个错误** |
| `dotnet test MyNote.sln -c Debug`（最终代码树复跑） | 通过，退出码 `0`；原始汇总行：`已通过! - 失败: 0，通过: 64，已跳过: 0，总计: 64，持续时间: 1 m 57 s - MyNote.Tests.dll (net10.0)`（含 30 个 M0 回归测试 + 34 个 M1 新增测试用例，含 46 项离线模型基准与真实 ModelScope 下载测试） |
| `dotnet list src/MyNote/MyNote.csproj package --include-transitive` | 依赖版本见第 1 节；无 Avalonia `11.x`、无 OpenAI SDK、无 Python 打包依赖 |
| `dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote` | 成功：`publish/MyNote/` 含自包含运行时（`coreclr.dll`、`clrjit.dll`，.NET `10.0.16`）、`onnxruntime.dll`（1.32.0，20,602,168 字节）、`Microsoft.ML.Tokenizers.dll`；发布产物中 `model.onnx`、`tokenizer.json`、`bge_baseline.json`、`generate_baseline.py` 均为 0 个 |

## 8. 发布 exe 进程级冒烟（真实 `MyNote.exe`）

### 8.1 M1 门禁冒烟（`py tools/smoke_m1_publish.py`，退出码 0，`[PASS] M1 发布进程模型门禁冒烟全部通过`）

脚本在开发期使用 Python 标准库通过 `subprocess.Popen` 直接启动真实 `MyNote.exe`，不经过 `dotnet run`：

1. **模型齐全分支**：在 `publish/MyNote/models/bge-small-zh-v1.5/` 对开发基准目录 5 个已校验文件建立**同卷 NTFS 硬链接**（先核对 5 文件大小与 SHA-256），启动 exe：
   - 找到可见窗口标题 `"MyNote"`；日志实测记录 `本地模型校验通过，进入主界面`，且**未出现** `进入阻塞模型下载引导页` 日志。
   - 从进程 `Popen` 启动到外部轮询到“进入主界面”日志的端到端墙钟耗时实测 **2.242 秒**（窗口句柄出现后日志轮询仅 0.515 秒；首次复测为 2.242s/1.942s 同一量级），符合秒级进主界面。
   - 额外等待 2 秒进程存活且窗口仍在；`WM_CLOSE` 后 15 秒内自行退出，`exit_code=0`，日志含 `应用正常退出，退出码=0`。
   - 测完立即删除 `publish/MyNote` 下的模型硬链接目录及全部运行时目录（`notes/trash/models/data/config/logs`），实测 `publish_model_link_cleaned=true`。
2. **模型缺失分支**：在 `%TEMP%\mynote-m1-missing-smoke-*` 独立隔离目录硬链接发布二进制（不含任何模型文件，绝不动仓库根开发基准模型），子进程环境代理指向未监听端口 `http://127.0.0.1:9` 模拟网络不可达：
   - 实测 **0.463 秒**内进入阻塞模型下载引导页（日志含 `进入阻塞模型下载引导页`）；
   - 持续 3 秒后进程仍存活阻塞在引导流程，`本地模型校验通过，进入主界面` 日志始终未出现，正式 `model.onnx` 未生成，临时 `.part`/`.tmp` 文件数为 `0`；
   - `WM_CLOSE` 后取消下载并自行退出，`exit_code=0`，日志含 `应用正常退出，退出码=0`（未强杀）；临时隔离目录已整体 `shutil.rmtree` 删除。
3. **产物边界核对**：发布目录不含 `model.onnx`/`tokenizer.json`/基准 JSON/Python 脚本；`runtime_tfm=net10.0`、`.NET 10.0.16`；冒烟后开发基准目录 `models/bge-small-zh-v1.5/model.onnx` 仍完整存在（`dev_baseline_model_still_valid_after_smoke=true`），发布目录无 `models/` 残留。完整 JSON 存于 `%TEMP%/mynote-m1-publish-smoke-result.json`（结果原文 `passed: true`）。

### 8.2 M0 发布回归冒烟（`py tools/smoke_m0_publish.py`，退出码 0，`[PASS] M0 发布进程冒烟全部通过`）

- 发布文件数 `237`、总大小 `260,628,749` 字节（`248.55 MiB`）；含 `coreclr.dll`、`clrjit.dll`。
- 正常启动窗口存活、exe 同级 7 个托管目录创建齐全、日志确认独立运行 `.NET 10.0.16`；M0 脚本无模型启动实际进入阻塞引导窗口（标题同为 `MyNote`），`WM_CLOSE` 正常退出码 `0`。
- `logs` 被文件占用：原生中文弹窗 `MyNote 日志目录不可写`，点击 OK 按钮（`BM_CLICK_on_OK_button`）自行退出码 `3`。
- `config` 被文件占用：原生中文弹窗 `MyNote 数据目录不可用` 且文件日志记录失败，点击 OK 后自行退出码 `2`。
- 冒烟后发布目录临时运行目录已全部清理。

## 9. 人工手测未验证项（如实标记）

以下第③类人工视觉/物理交互项 AI 未以真实人手操作桌面完成，统一标记为**未验证（待用户手测）**（对应逻辑与 Headless 自动化证据已在上文列明）：

1. 真实桌面首启引导页的**进度条平滑移动、百分比与实时速度文字肉眼刷新效果**（Headless 与冒烟已验证进度数值更新和阶段切换；可在用户首次删除本机某小文件或独立目录运行时肉眼观察，注意不要在 `dotnet run` 下触发正式下载）。
2. 真实鼠标点击引导页 `重试`、`重新检查`、`退出` 按钮的点击手感、悬停与禁用态视觉（Headless 已执行命令与按钮存在性断言；真实进程 `退出` 等价取消路径已通过 `WM_CLOSE` 验证）。
3. 用户在真实文件管理器中手动复制 5 个模型文件进模型目录后点击 `重新检查` 进入主界面的端到端桌面操作（Headless 手动放文件 + `RecheckAsync` 零网络进主界面已通过，发布 exe 硬链接齐全直接进主界面已实测）。
4. 真实物理断网/拔网线/代理失效后点击 `重试` 从 `.part` 断点继续下载的真实桌面体验（回环 HTTP 假服务器已模拟连接中断、取消与 Range 续传并通过，真实 ModelScope 多次完整下载已通过）。
5. 干净无 VC++ 可再发行组件的 Windows 机器上直接运行自包含包的 VC 运行库分发完备性（本机即缺系统 `msvcp140.dll`，本报告通过本地预加载目录内 VC DLL 跑通推理；`publish/MyNote` 默认不额外手工混入第三方 VC DLL，随发布包长期分发 VC 依赖的统一策略归入 M6 便携包验收处理）。

## 10. 零 Python / 模型目录边界确认与交付文件清单

确认事项：

- **App 运行与 `dotnet test` 全程零 Python**：推理与分词全部在进程内由 `Microsoft.ML.OnnxRuntime` 与 `Microsoft.ML.Tokenizers` 完成；Python 仅在开发期运行 `tools/generate_baseline.py`（生成 JSON）和验收脚本 `tools/smoke_m1_publish.py` / `tools/smoke_m0_publish.py`（进程冒烟），不被 App 或测试引用或启动。
- **测试未把 `model.onnx` 复制进 `bin/`**：测试 csproj 仅把 `Fixtures/*.json` 复制到测试输出；测试显式断言 `tests/.../bin/.../model.onnx` 不存在；所有推理/切片测试通过 `MYNOTE_TEST_MODEL_DIR` 或向上定位 `MyNote.sln` 读取仓库根基准目录。最终验收实测 `find tests src -name "model.onnx"` 结果为空（0 个文件）。正式下载测试直接以仓库根开发基准目录为目标，下载后不留下任何第二份正式权重副本。
- **长期只保留一份开发基准模型**：`C:\Users\21513\workspace\my-note\models\bge-small-zh-v1.5\`（5 文件齐备且 SHA-256 通过）。发布冒烟中的模型硬链接已全部删除，`publish/MyNote` 下无 `models/` 目录。Python 3.13 与 venv、临时 API dump 工具均位于仓库外 `%LOCALAPPDATA%\MyNoteDev\`，未进入发布产物或 Git。

主要交付与新增文件（均纳入本里程碑 Git 提交，模型权重与 `publish/` 不提交）：

- 主工程修改：`src/MyNote/MyNote.csproj`（锁定 OnnxRuntime `1.32.0`、ML.Tokenizers `3.0.0`）、`src/MyNote/Program.cs`、`src/MyNote/ViewModels/MainWindowViewModel.cs`、`src/MyNote/Views/MainWindow.axaml(.cs)`、`src/MyNote/Views/SettingsWindow.axaml`。
- 新增主工程源码：`src/MyNote/Services/ModelManifest.cs`、`ModelIntegrityChecker.cs`、`ModelDownloadService.cs`、`BgeTextEncoder.cs`、`HfBertTokenizerComponents.cs`、`BgeEmbeddingService.cs`、`RuleAChunker.cs`；`src/MyNote/Models/NoteChunk.cs`；`src/MyNote/ViewModels/ModelDownloadViewModel.cs`；`src/MyNote/Views/ModelDownloadView.axaml(.cs)`。
- 测试：`tests/MyNote.Tests/MyNote.Tests.csproj`、`TestModelPaths.cs`、`FakeHttpServer.cs`、`ModelDownloadServiceTests.cs`、`ModelDownloadUiTests.cs`、`BgeBaselineTests.cs`、`RuleAChunkerTests.cs`、`Fixtures/bge_baseline.json`。
- 开发期工具：`tools/generate_baseline.py`、`tools/baseline_assets/tokenizer.json`、`tools/smoke_m1_publish.py`。
- 验收证据：`specs/verification/M1_REPORT.md`。
