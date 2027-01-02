# MyNote 验收报告（累计）

> 本文是 MyNote 跨版本累计维护的验收报告，严格区分①自动化测试、②发布 exe / zip 解压实测进程冒烟、③人工手测与环境限制未验证项。后续 Post-V1 特性的验收证据以新章节追加（已有第 19 节单栏 Markdown 预览），待手测项持续更新到第 15 节。
> 历史基线说明：**第 1～18 节为 MyNote V1（tag `v1.0.0`，M6，验收日期 2026-12-24）的原始验收记录**（当时机器仅 1 台 Windows x64），按原 M6 模板保留存档；其中关于“不做预览/无 WebView 包/旧扩写按钮”等表述只反映该历史基线，现行契约以 [ENGINEERING.md](ENGINEERING.md) 为准。第 15 节已追加 Post-V1 待手测项，第 19 节为 Post-V1 验收补充。
> 归档说明：原 `specs/` 下的 M0～M6 式样书、M0～M5 过程报告及 `IMPLEMENTATION_PLAN.md` 已从当前工作区精简移除，完整原文与验收时版本可从 Git tag `v1.0.0` 取回；本文正文中提及的这些历史文件名均指该存档版本。原 `docs/V1_ACCEPTANCE_REPORT.md` 已更名为本文件（`docs/ACCEPTANCE_REPORT.md`）。
> 现行文档：[需求与技术定案](REQUIREMENTS.md) · [工程与界面契约](ENGINEERING.md) · [AGENTS.md](../AGENTS.md)

## 1. 版本 / Git 提交哈希 / Tag

- 版本：MyNote V1（M6 最终里程碑）。
- 前序基线提交：`5726170`（M5 队列丢失唤醒竞态修复，M6 起点，`git status` 干净）。
- M6 实现与测试代码提交：`9dbc21b556f8430af6598af4abe2775389299c73`（`feat(M6): complete unified settings, harden first-run/lazy-DI and ACL log startup, and add clean zip packaging`）。
- 本报告落盘提交：包含本文件的 `docs(M6)` 提交（`git log -1` 可查，紧随上述实现提交之后）。
- Tag：`v1.0.0`（指向包含本报告的 M6 最终里程碑提交）。
- 仓库无远程 remote，仅本地提交与本地 Tag。

## 2. 构建命令与结果

环境准备：`export PATH="/c/Program Files/dotnet:$PATH"`（`global.json` 固定 SDK `11.0.100`、rollForward `latestPatch`，本机实际 SDK `11.0.101`；目标框架 `net10.0`）。

| 命令 | 结果 |
|---|---|
| `dotnet restore MyNote.sln` | 成功，所有项目为最新/已还原 |
| `dotnet build MyNote.sln -c Release` | **0 警告、0 错误**（最终代码实测 `已成功生成`） |
| `dotnet test MyNote.sln -c Release` | **247 个测试全部通过，失败 0，跳过 0**（最后一次全量 1m31s；此后仅向 `M6SettingsTests` 追加一条既有断言属性测试内的按钮断言并通过） |
| `dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote` | 成功，自包含 `win-x64` 文件夹 248 个文件项 + 打包脚本生成的 `便携说明.txt`；发布前已清理旧 `publish/MyNote` |
| `py tools/package_m6_release.py` | 成功，生成 `publish/MyNote-win-x64.zip` 并通过全部 zip 内容断言 |

运行时与原生依赖核对（均在 `publish/MyNote/` 根与 zip 根）：
- 自包含 .NET 运行时：`coreclr.dll`、`clrjit.dll`、`hostfxr.dll`、`System.Private.CoreLib.dll`（产品版本 `10.0.16`），`MyNote.runtimeconfig.json` 的 `includedFrameworks` = `Microsoft.NETCore.App 10.0.16`，`MyNote.deps.json` `runtimeTarget` = `.NETCoreApp,Version=v10.0/win-x64`。
- 原生/第三方依赖：`e_sqlite3.dll`、`onnxruntime.dll`（`1.32.0`）、`onnxruntime_providers_shared.dll`、`Avalonia.dll`、`AvaloniaEdit.dll`、`libSkiaSharp.dll`、`libHarfBuzzSharp.dll` 均在根目录。
- VC++ 运行库（VC CRT）分发核实：`src/MyNote/MyNote.csproj` 中 `<Content Include="NativeRuntime\win-x64\*.dll" Link="%(FileName)%(Extension)" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />` 已自动把 `src/MyNote/NativeRuntime/win-x64/` 下 **6 个微软 VC CRT DLL** 拷入发布根目录并进入 zip 根。版本均为 **`14.51.36247.0`**，PowerShell `Get-AuthenticodeSignature` 实测 6 个全部 `Status = Valid`（签名者为 `CN=Microsoft Windows...` 或 `CN=Microsoft Windows Software Compatibility Publisher...`）：
  - `concrt140.dll`（374,200 B）、`msvcp140.dll`（643,512 B）、`msvcp140_1.dll`（35,768 B）、`msvcp140_2.dll`（274,872 B）、`vcruntime140.dll`（178,616 B）、`vcruntime140_1.dll`（50,112 B）。
  - 本机 `C:\Windows\System32` 原本缺 `msvcp140.dll`（M1 报告已记录），随包这 6 个 DLL 使发布版在无系统 VC++ 再发行组件的机器上也具备本地加载条件；本机 System32 缺 `msvcp140.dll` 情况下真实 BGE 推理与索引已通过。

## 3. 测试总数、通过数、模型最小余弦、Token ID 是否完全一致

### 3.1 全量测试（含真实在线下载测试，不删除在线测试）

- `dotnet test MyNote.sln -c Release`：**总数 247，通过 247，失败 0，跳过 0**。
- 新增 M6 测试用例 **8 个**（`M6SettingsTests` 7 个 + `AppPathsAndLoggingTests` ACL 测试 1 个）：统一设置窗口模型路径/根地址示例/校准文案/引导页仅 1 个文本框且无自定义源输入框、真实大小+SHA-256 `重新检查` 通过/损坏分类/不删正确文件/基准目录不被破坏、不可读目录中文错误、根地址校验（拒绝 `.onnx` 文件 URL 与 `ftp://`）与原子保存保留 Profile/Key/未知字段、损坏 JSON 与非法值下全部界面保存入口被阻断且不覆盖含 Key 原文件字节、无模型时生产 DI 解析 `MainWindow`/`ISemanticSearchService` 不加载 ONNX、打开目录只传既定模型目录、真实 ACL Deny Write 启动原生中文弹窗与退出码 3/2。
- 基准模型实测：`BgeBaselineTests.Baseline_AllCases_TokenIdsIdentical_AndCosineAbove999` 单独重跑并通过 `.trx` `StdOut` 提取原始输出：
  - `[M1-BASELINE] 用例数=46（常规 40 + 截断 6），最小余弦=0.9999999999992695（用例 s02_doc），Token ID 不一致或向量失败项=0`
  - **模型最小余弦 = `0.9999999999992695`**（> `0.999`）；**Token ID 完全一致（46/46）**。
- 模型路径与零 Python：
  - `find tests src -name "model.onnx"` = **0**（测试 `bin/` 下无任何 `model.onnx` 副本）；测试通过 `MYNOTE_TEST_MODEL_DIR` 或仓库根 `models/bge-small-zh-v1.5/` 只读加载。
  - `src/` 中 Python 引用为 **0**；测试中 `python` 字样仅为 2 条基准断言失败提示字符串（`BgeBaselineTests.cs` 描述性字符串），不启动任何 Python 进程；测试进程零 Python 调用。

### 3.2 离线测试子集（基准实际执行、不联网、不调 Python）

为精确隔离唯一真实外网测试，给 `ModelDownloadServiceTests.RealModelDownload_FromModelScopeCommit_ToDevBaseline_ThenReusesWithoutNetwork` 增加 `[Trait("Category", "OnlineModelDownload")]`（保留原 `RequiresModel` Trait 与测试本体，**未删除、未放宽断言**，全量测试中真实执行并在 2s 内通过 ModelScope 真实下载与二次零网络复用校验）。同时给 `BgeBaselineTests`、`RuleAChunkerTests` 补齐类级 `[Trait("Category", "RequiresModel")]` 标记。

离线运行环境：`HTTP_PROXY/HTTPS_PROXY/http_proxy/https_proxy` 全部指向 `http://127.0.0.1:9`（已用 `netstat -an` 确认本机端口 9 无监听，所有外网 HTTP/HTTPS 代理连接必然失败），`NO_PROXY/no_proxy=127.0.0.1,localhost`（仅放行回环假 HTTP 服务器通信）。最终代码实测：

| 离线子集过滤条件 | 结果 | 耗时 |
|---|---|---|
| `Category!=OnlineModelDownload`（全部非在线测试，含真实 BGE 基准/校准/语义/切片/HTTP 回环/问答扩写） | **246 通过 / 246 总数，0 失败，0 跳过** | 1m29s |
| `Category!=OnlineModelDownload & (FullyQualifiedName~BgeBaselineTests \| FullyQualifiedName~RuleAChunkerTests \| FullyQualifiedName~RealBgeIndexAndSearchIntegrationTests \| FullyQualifiedName~M5RealBgeIntegrationTests \| FullyQualifiedName~RetrievalCalibrationTests \| FullyQualifiedName~SemanticSearchCoreTests \| FullyQualifiedName~ChatClientLoopbackTests \| FullyQualifiedName~QaChatViewModelTests \| FullyQualifiedName~ExpansionChatViewModelTests \| FullyQualifiedName~M5LoopbackIntegrationTests \| FullyQualifiedName~M5PromptAndStoreTests \| FullyQualifiedName~M5AdditionalContractTests)`（聚焦离线语义/基准/客户端/问答扩写回归） | **125 通过 / 125 总数，0 失败，0 跳过** | 24s～47s（两次运行均 125/125） |

注：第一轮代理黑洞未设 `NO_PROXY` 时有 11 个回环 HTTP 测试因回环流量被送到黑洞代理而连接失败；加 `NO_PROXY=127.0.0.1,localhost` 只放行回环后 246/246 全绿，证明这些测试只与 `127.0.0.1` 回环通信、不访问外网。

## 4. 自动化测试 vs 发布 exe 冒烟 vs 人工手测分层结果

### 4.1 第①层：自动化 Headless / 单元 / 集成测试

见第 3 节：全量 247/247，离线广义 246/246，离线聚焦 125/125。M6 新增测试全部由 `dotnet test` 执行。

### 4.2 第②层：发布 exe 与干净 zip 可重复进程级冒烟（开发期脚本位于 `tools/`，App/测试不调用）

说明：这些脚本为开发期验收辅助脚本（M0～M5 沿用脚本本身是 `.py` 驱动 UIA 进程），不被 App 或测试工程调用。运行时必须**严格串行**执行——M0/M1/M3 冒烟脚本会直接操作 `publish/MyNote`（M0 在其中运行建运行时目录、M1/M3 会临时清理 `models/` 等目录），AI 首轮曾并行两组冒烟导致 `publish/MyNote` 相互踩踏出现临时异常弹窗；改为严格串行后全部稳定通过。

**前序 M0～M5 发布冒烟在最终 M6 代码上回归（全部串行执行，核对真实退出码 `exit_code=0`）**：

| 脚本命令 | 退出码 | 结果摘要 |
|---|---|---|
| `py tools/smoke_m0_publish.py` | **0** | `[PASS] M0 发布进程冒烟全部通过`（正常启动/关闭、.NET 10 运行时、六类目录创建、日志目录被文件占用原生弹窗退出码 3、配置目录被文件占用原生弹窗退出码 2） |
| `py tools/smoke_m1_publish.py` | **0** | `[PASS] M1 发布进程模型门禁冒烟全部通过`（模型齐全秒进主界面、硬链接用完即删、模型缺失隔离目录黑洞代理下阻塞引导页无 `model.onnx` 生成、取消退出码 0） |
| `py tools/smoke_m2_publish.py` | **0** | `[PASS] M2 发布进程级端到端冒烟全部通过`（含 Win32 SendInput 编辑/Ctrl+S、删除确认弹窗、正常退出草稿不丢、强杀/重启恢复、退出码 0） |
| `py tools/smoke_m3_publish.py` | **0** | `[PASS] M3 发布进程级索引与双搜索冒烟全部通过`（含启动对账进度 `正在建立索引 8 / 51…` 等 9 个进度样本、SQLite 入库 2048B 向量、增量保存、关键词/语义 UI、共享检索设置弹层、改名/删除 trash 排除、重启不重算） |
| `py tools/smoke_m5_publish.py` | **0** | `[PASS] M5 发布进程级端到端冒烟全部通过`（回环 LLM 问答 RAG/两按钮/停止/重生成/激活档案切换/扩写三按钮写回/Undo/新对话确认/重启恢复） |

**M6 干净 zip 与便携全流程冒烟：`py tools/smoke_m6_publish.py`（在最终 zip 上执行，`exit=0`，输出 `[PASS] M6 发布 zip 与便携全流程进程级验收全部通过`）**：

脚本直接解压 `publish/MyNote-win-x64.zip` 到全新隔离目录 `pkg_a`，子进程环境：`PATH` 剔除所有含 `dotnet` 的目录、`DOTNET_ROOT` 与 `DOTNET_ROOT_X64` 指向空目录、`HTTP_PROXY/HTTPS_PROXY` 指向黑洞 `127.0.0.1:9`、`NO_PROXY=127.0.0.1,localhost`。所有临时目录与模型硬链接/迁移复制在脚本 `finally` 中清理（实测 `temp_roots_cleaned=True`，`publish_runtime_dirs_present_after=[]`，开发基准模型 5 文件哈希校验保持完整）。

A. **干净 zip 解压结构 / 自包含启动 / 首启引导页**
- 解压后根目录直接有 `MyNote.exe`；首次启动前 `notes/`、`trash/`、`data/`、`logs/`、`config/` 均不存在；解压目录无 `model.onnx`、无 `.py`/`__pycache__`。
- 无模型启动窗口标题为 `MyNote`（无 `MyNote 运行异常`），进程存活 3s+，进入阻塞模型下载引导页日志齐全；引导页上 `RecheckModelButton`（`重新检查`）可见、主界面 `NewNoteButton` 不可见（阻塞）。
- **引导页 UIA Edit 控件总数 = 1**（仅 `ModelPathTextBox` 只读模型路径框），`CustomModelUrlTextBox` 不存在/不可见；模型路径框完整路径精确等于 `pkg_a\models\bge-small-zh-v1.5`。
- 手动放置（把已校验开发基准 5 文件硬链接进 `models/bge-small-zh-v1.5/`）后点击引导页 `重新检查`：**同一进程直接进入主界面**（`NewNoteButton` 可见、日志出现 `本地模型校验通过，进入主界面`、`IndexStatusTextBlock` = `索引已就绪`）。
- 自包含证据：进程内 `coreclr.dll` 实际加载路径的父目录 == zip 解压目录 `pkg_a`（通过 PowerShell `Get-Process.Modules` 读取）；日志记录 `框架=.NET 10.0.16，CLR版本=10.0.16，运行时标识=win-x64`，而本机系统共享运行时只有 `11.0.1`（无 .NET 10 共享运行时）、PATH 无 `dotnet`、`DOTNET_ROOT` 指向空目录。

B. **断网（外网黑洞）本地笔记/索引/双搜索/同源设置/设置页重新检查**
- UI 新建 `M6SQLite崩溃恢复笔记` → 键盘输入中文正文 → `Ctrl+S`：UTF-8 `.md` 内容与输入完全一致，`data/index.db` 的 `files` 表对应相对路径行 `indexed_text` 包含新正文，状态恢复 `索引已就绪`。
- 关键词搜索 `崩溃后按帧校验和` → 点击 `KeywordResultOpenButton` → `Ctrl+C` 剪贴板精确为 **`崩溃后按帧校验和`**（原生 Selection 命中正文）。
- 搜索栏 `检索设置` 弹层把 Top-K 改为 `4`、关闭阈值 → `应用检索设置`：同一个 `config/settings.json` 落盘 `TopK=4, SimilarityThresholdEnabled=false`。
- 切换语义模式查询 `数据库断电后预写日志恢复事务` → `SemanticResultOpenButton` 主结果非空 → 点击第 1 条 → `Ctrl+C` 剪贴板为原文精确片段（非空且是 `.md` 子串）。
- 主窗口右上角 `设置` 打开统一设置窗口 `设置`：`SettingsModelPathTextBox` 显示完整路径 `pkg_a\models\bge-small-zh-v1.5`；点击 `SettingsRecheckModelButton` 后 `SettingsModelCheckStatusText` 变为 `本地模型检查通过：5 个文件大小与 SHA-256 全部匹配，位于 ...，未访问网络。`（该窗口其余 Top-K/阈值/自定义根地址/档案分区同屏共存于一个 ScrollViewer 容器）。

C. **回环问答/扩写、强杀草稿恢复、便携迁移、断网 LLM 错误（均在干净 zip 解压出的发布 exe 上）**
- 回环 LLM（Python 进程内标准库 `ThreadingHTTPServer` 监听 `127.0.0.1`）：
  - 问答第 1 轮带 RAG 参考（`QaReferenceOpenButton` ≥ 1，`chat.db` 中 `references_json[0].NoteRelativePath` 为相对路径）、第 2 轮、第 3 轮后点击第 2 条 AI 的 `重新生成` → 气泡严格两按钮且截断后续，DB 中只剩 4 行 `[user, assistant, user, assistant]`。
  - 扩写选中首行 → `引用当前选区` 固定引用卡 → 发送首轮 → 严格三按钮（`插入到光标后` / `替换选中内容` / `复制 Markdown`），`chat.db` `source_note_relative_path` 为相对路径；点 `插入到光标后` 后缓冲区出现模型原文（`**M6扩写模型替换正文**...` 原样无包装），一次 `Ctrl+Z` 完整撤销恢复缓冲区。
- 强杀与草稿恢复抽查：
  - 新建 `M6草稿强杀笔记` 输入 `未保存草稿正文强杀恢复验证M6` 不保存，等防抖写入 `data/draft-cache.json`（`IsDirty=true`），`Process.Kill` 强杀（退出码非 0）；强杀后外部程序改写该 `.md`。
  - 重启同一目录：草稿自动恢复且编辑器内容含未保存正文，`DraftRestoreNoticeBanner` 可见、提示文案为 `磁盘文件在外部有变动，当前恢复的是你未保存的草稿内容（2026-12/M6草稿强杀笔记.md）`（界面内非模态，无弹窗阻塞）；`Ctrl+S` 后磁盘 `.md` 被写为草稿正文且 `draft-cache.json` 对应脏草稿记录清除；`WM_CLOSE` 正常退出码 0 不弹确认框。
- **便携迁移（改变绝对路径 + 旧目录改名不存在）**：
  - 把整个 `pkg_a`（notes、模型、settings.json 含明文测试 Key `sk-m6-plaintext-key-portable`、`data/index.db`、`data/chat.db`、`draft-cache.json`）复制到不同深度的另一路径 `...\level1\level2\深层便携迁移目录`（`pkg_b`，含中文与更深路径），随后把原 `pkg_a` 重命名为 `pkg_a_old_renamed`，使**旧绝对路径在磁盘上完全不存在**。
  - 从 `pkg_b` 直接启动（同一隔离 env：无 `dotnet` PATH、`DOTNET_ROOT` 空目录、外网黑洞）：模型本地校验直接进主界面，`coreclr.dll` 从 `pkg_b` 加载，无需重新下载模型。
  - 配置迁移：`pkg_b` 的 `settings.json` 明文 `ApiKey` 完整保留，`TopK=4`、阈值关闭保留；`draft-cache.json` 中不含旧绝对路径字符串；`chat.db` 来源与扩写源路径均为相对路径。
  - 问答重启恢复出历史气泡，点击 `QaReferenceOpenButton` 第 1 条成功打开来源笔记（旧目录 `pkg_a` 未被创建）。
  - 扩写重启恢复出含 `M6扩写模型替换正文` 的气泡，`替换选中内容` 按钮 `IsEnabled=true`（原快照校验通过）；点击替换后缓冲区含替换正文，`Ctrl+S` 保存只写入 `pkg_b\notes\...`（磁盘文件含扩写正文），而 `pkg_a_old_renamed` 中对应笔记 SHA-256 保持不变，旧路径 `pkg_a` 全程未被创建（证明所有路径解析到 `pkg_b` 而非旧目录）。
  - LLM 断网错误：切换到指向未监听端口 `127.0.0.1:9` 的档案后发送问答，界面 `QaChatErrorText` 显示可读错误 **`网络连接失败：由于目标计算机积极拒绝，无法连接。 (127.0.0.1:9)`**，不含任何 API Key；随后本地笔记仍可正常打开读取；`logs` 中不含两个测试 Key（`sk-m6-plaintext-key-portable` / `sk-m6-offline-dummy-key-7788`）明文；正常退出码 0。

D. **纯 NTFS ACL Deny Write 只读/不可写目录实测（不再只是同名文件占用）**
- 先取当前用户 SID（`S-1-5-21-...-1001`），对隔离临时目录用 `icacls` 设置拒绝写入 ACE，并在运行后**用 Python 真实写文件验证确实抛出 `PermissionError`**（证明 ACL 拒绝真实生效，非摆设），再检查弹窗与退出码：
  1. `logs/` 目录 `icacls logs /deny *<SID>:(OI)(CI)(W)`：Python 写 `logs` 被真实拒绝；启动 `MyNote.exe` 早期弹出 Win32 原生对话框（类名 `#32770`）标题 **`MyNote 日志目录不可写`**，正文 `程序无法写入日志目录：...\n原因：日志目录“...”无法写入日志文件（可能被目录权限拒绝）。\n\n为保证运行与异常记录可用，程序将退出。请检查该目录权限或将 MyNote 移动到可写位置后重试。`；点击确定后**退出码 = 3**，无闪退/未处理异常。
  2. `notes/`、`config/`、`data/` 目录同样 Deny Write（`logs` 保持可写）：Python 写 `notes` 被真实拒绝；弹出原生中文对话框 **`MyNote 数据目录不可用`**，正文提示移动到有写入权限的位置；点击确定后**退出码 = 2**。
- ACL 清理：脚本 `finally` 中对每个 ACL 目录执行 `icacls /remove:d`、`icacls /reset /T /C /Q` 并重新授予当前用户完全控制后再删除临时目录；工作区与 `publish/` 权限从未改动。

### 4.3 第③层：人工手测分层结论

以下人工视觉/物理手感/外部真实环境项 AI **未以人手操作**，统一列入第 10 节“未验证（待用户手测）”清单；已执行的 UIA 跨进程点击、`SendInput` 硬件输入与剪贴板断言属于第②层进程自动化证据，不冒充人工手测。

## 5. M0～M5 报告与 Git 基线核对

| 里程碑 | 原验收报告（现归档于 tag `v1.0.0`） | Git 提交基线 | 核对结论 |
|---|---|---|---|
| M0 | 原 `M0_REPORT.md` | `0e88793` | 三栏外壳、六类路径、统一 `ISettingsStore` 原子写、损坏保护、Solarized Light 与原生弹窗均在当前代码与全量测试/冒烟中复核通过 |
| M1 | 原 `M1_REPORT.md` | `c92d625` | 模型清单/双源+自定义源/引导页无自定义源输入框/重新检查/FP32 ONNX/Rule A 切片均在库；M6 发现并修复了后续 DI 破坏无模型首启的回归（见第 11 节） |
| M2 | 原 `M2_REPORT.md` | `8befb8a` | 笔记管理、多 Tab 手动保存 `*`、草稿 generation 防复活、外部变动提示、11 项工具栏测试全绿；M2 冒烟通过 |
| M3 | 原 `M3_REPORT.md` | `a058050` | SQLite 增量索引、barrier 等待、合并/递补/低分独立候选、检索校准 0.52、检索设置同源测试全绿；M3 冒烟通过 |
| M4 | 原 `M4_REPORT.md` | `27e9a43` | 档案持久化（复用 `ISettingsStore`）、DeepSeek/Kimi/自定义、四快捷按钮只改 BaseUrl、7 项高级设置、字节空闲超时回环测试全绿 |
| M5 | 原 `M5_REPORT.md` | `5df1809` + `5726170`（竞态修复） | 问答/扩写会话持久化、RAG、重生成/编辑/停止、三按钮精准写回与纯文本气泡测试全绿；M5 冒烟通过 |

VC++ 运行库前序遗留项：M1 报告归入 M6 的“VC 运行库长期随包分发”已落实——`src/MyNote/NativeRuntime/win-x64/` 6 个 VC CRT 14.51 DLL 经 csproj 自动分发到发布根与 zip 根，微软签名有效（见第 2 节）。

## 6. 干净环境 OS / 是否未安装 .NET

- 本机 OS：日志与系统接口报告 `Microsoft Windows 10.0.26300`（x64，`win-x64`）。
- 本机已装 .NET 事实：`C:\Program Files\dotnet\dotnet.exe --list-runtimes` 只有 **`Microsoft.NETCore.App 11.0.1` / `Microsoft.AspNetCore.App 11.0.1` / `Microsoft.WindowsDesktop.App 11.0.1`**，**系统没有安装任何 .NET 10 共享运行时**；SDK 为 `11.0.101`。
- 因此本机隔离解压目录运行 `MyNote.exe` 时，应用**不可能**依赖系统 .NET 10 共享框架（系统根本没有）；同时我们再叠加 `PATH` 去掉 dotnet、`DOTNET_ROOT` 指向空目录，并用进程模块句柄证实 `coreclr.dll` 来自解压目录且日志显示 `.NET 10.0.16` —— 在本机层面已充分证明自包含运行不依赖系统 .NET。
- **另一台真正未安装 .NET 的干净物理机或虚拟机实测：未验证**。原因：本机只有 1 台 Windows 机器，没有第二台无 .NET 物理机，也未配置可用的干净 VM 环境（按 M6 式样书 5.3 如实标明，该项不由本机隔离目录替代）。

## 7. zip 名称与大小 / zip 内入口结构

- 路径：`publish/MyNote-win-x64.zip`
- 大小：**`92,003,638` 字节（87.74 MiB）**（解压后发布内容总大小约 `265,215,005` 字节 ≈ 253.0 MiB）。
- zip SHA-256：`f548cada766cfa7406a2bdd69cfd9861471cc02a00907a29c654feaba3aab755`（报告落盘前用 PowerShell `Get-FileHash` 对当前 `publish/MyNote-win-x64.zip` 复核一致；该 zip 即由 `9dbc21b` 内同一生产源码 `dotnet publish` 后打包并实测通过的最终交付包）。
- zip 条目数：**249 个文件**（含根目录 `便携说明.txt`）。
- 入口结构：**zip 根目录直接是 `MyNote.exe` 与全部运行时 `*.dll`、原生依赖和资源**，不存在外层 `MyNote/` 目录前缀（脚本断言所有条目都不以 `MyNote/` 开头），解压后可直接双击根目录 `MyNote.exe`（已由 M6 冒烟脚本实测解压后 `pkg_a\MyNote.exe` 启动）。
- `runtimes/` 原生库已由 SDK 展平到发布根；唯一子目录为 `zh-Hans`（卫星语言程序集资源目录）。

### 干净 zip 内容核对清单（脚本断言 + 独立解压实测双重核对）

- 包含：`MyNote.exe`、自包含 .NET 10.0.16 运行时（`coreclr.dll`/`clrjit.dll`/`hostfxr.dll`/`System.Private.CoreLib.dll` 等）、`e_sqlite3.dll`、`onnxruntime.dll` 与 `onnxruntime_providers_shared.dll`、6 个 VC CRT 14.51 DLL（微软签名有效）、`AvaloniaEdit.dll`、Skia/HarfBuzz 原生库、`MyNote.deps.json`/`MyNote.runtimeconfig.json`、`便携说明.txt`。
- 不包含（全部断言为 0）：
  - 个人 `notes/`、`trash/`、`data/`、`logs/`、`config/settings.json`（无任何 `settings.json`）、任何 `.db`/草稿/会话历史、API Key；
  - Python 运行时、任何 `.py` 脚本、`__pycache__`；无 `src/`、`tests/`、`tools/`、`.venv*` 目录；无 `.part` / `.tmp` 文件；
  - **`model.onnx` 或其他模型权重**（干净 zip 不附带模型，按 M6 式样书 5.1 与第 6 节决定走首启 M1 下载引导或用户手动放置后点“重新检查”；本机验收用硬链接把已校验基准模型放入测试解压目录属于测试准备，不入 zip）。

### 两类包严格区分

| 类型 | 内容 | 预期行为 | 本次交付状态 |
|---|---|---|---|
| 干净分发 zip（`publish/MyNote-win-x64.zip`） | 应用与自包含运行时、VC CRT、必要 `便携说明.txt`；**不含模型权重与个人数据/Key** | 解压到可写目录直接运行；缺模型走 M1 阻塞下载引导或手动放置+重新检查 | 已交付并实测 |
| 用户迁移包 | 用户自己的**整个便携目录**（含 `notes/`、`models/`、`config/settings.json` 明文 Key、`data/` SQLite 索引/草稿/会话、`trash/` 等） | 复制到另一 Windows 路径/机器后直接运行 `MyNote.exe`，恢复笔记、设置、索引、会话、草稿；内部路径均相对路径解析到新目录 | 已在隔离环境用 `pkg_a → pkg_b` 整体目录复制实测（非打成干净 zip） |

## 8. 首次启动与模型引导（确认引导页无自定义源输入框）

- 干净 zip 无模型首启：进入 M1 阻塞模型下载引导页，UIA 验证窗口内 Edit 控件**只有 1 个**（模型路径只读框），自定义模型下载源输入框 `CustomModelUrlTextBox` 不存在；`MainWindow` 主界面按钮不可见。
- 自定义模型下载源输入框只在统一设置页提供（`CustomModelUrlTextBox`，AutomationId 同名），占位提示为根地址示例 `https://modelscope.cn/models/Xenova/bge-small-zh-v1.5/resolve/master/`，说明文案明确 `<根地址>/onnx/model.onnx`、`<根地址>/vocab.txt` 相对路径拼接规则、勿填单个 `.onnx` 文件链接、引导页不含此输入框；保存时拒绝非 http/https 根地址与 `.onnx` 结尾文件链接。
- 手动放置模型 + 引导页 `重新检查`：同一进程本地校验 5 文件大小/SHA-256 通过后进入主界面；M1 自动化 `ModelIntegrityChecker` 测试与 `ModelDownloadUiTests` 同时覆盖零网络校验、续传/双源哈希一致、`.part` 断点。
- 统一设置页 `重新检查`：只调用 `ModelIntegrityChecker` 本地校验大小与 SHA-256（不联网更新、不删其他正确文件）；失败列出逐文件名与原因（缺失/大小不符/SHA-256 哈希不符）并提示按首次启动引导补齐或手动放置后再检查。真实基准硬链接+篡改 `vocab.txt` 的自动化测试与发布 exe UIA 点击均通过。
- “打开目录”按钮仅打开既定 `ModelDirectory`（`models/bge-small-zh-v1.5/`）。

## 9. 断网编辑与搜索

见第 4.2 节 B 项：在外网 HTTP/HTTPS 代理指向未监听端口 `127.0.0.1:9`（断外网）环境下，发布版完成了 UI 新建笔记、键盘输入、Ctrl+S 写 UTF-8 `.md`、后台索引入库、关键词搜索命中并点击 Selection 精确复制（剪贴板 `崩溃后按帧校验和`）、语义搜索主结果命中并点击 Selection 精确复制，以及弹层检索设置与统一 `settings.json` 同步。本地流程零外网依赖；断网时 LLM 给出可读中文网络错误（第 4.2 节 C），不影响本地笔记打开与编辑。

## 10. 便携目录迁移（改变绝对路径后来源点击与扩写替换验证）

见第 4.2 节 C 项 B3：
- 源路径 `...\mynote-m6-clean-...\clean_pkg_a` 整体复制到不同深度含中文的新路径 `...\mynote-m6-reloc-deep-...\level1\level2\深层便携迁移目录`，且原目录立即改名为 `clean_pkg_a_old_renamed`（**旧绝对路径字符串在文件系统上不存在**，运行时也不会创建出来）。
- 迁移后明文 `ApiKey`、`TopK=4`、阈值开关状态完整恢复；问答历史会话恢复且点击来源按钮正常打开新目录笔记；带选区引用的扩写历史恢复后，`替换选中内容` 按原快照校验可用，点击替换并 `Ctrl+S` 后只修改新目录 `.md`，旧目录对应文件 SHA-256 完全不变，旧路径从未被重新创建；草稿 JSON 与聊天 DB 内持久化路径均为 `YYYY-MM/xxx.md` 相对路径。

## 11. 草稿 generation 并发与强杀恢复抽查

- 自动化：全量测试中 `DraftStoreTests` 与 `WorkspaceFeatureTests`（含 `WorkspaceInFlightDebounce_CannotResurrectDraftAfterRealSaveTabCleanup`、`Debounce_WritesDraftOnly_CrashRestoresAllAndActive_AndNormalExitWritesWithoutClearing`、`PortablePaths_PersistedRelativePathsSurviveMovingWholeRoot` 等）全部通过，覆盖单写者串行队列与单调 `generation` 防旧防抖写复活。
- 发布版抽查（M6 冒烟 B2）：`Process.Kill` 强杀后重启恢复脏草稿正文与 `*` 状态；强杀后外部修改原 `.md` 触发非模态提示条（文案逐字核对）；`Ctrl+S` 写盘成功且对应脏草稿清除；正常退出 `WM_CLOSE` 退出码 0 且不弹确认窗。M2 冒烟（含草稿保留、退出写草稿、强杀恢复）同步通过。

## 12. M6-1 同源、持久化与损坏 Key 保护核对

- 统一容器：M0 右上角 `设置` 打开同一个 `SettingsWindow`/`SettingsViewModel`（`MainWindowShellTests` 验证单实例复用；M6 无第二套设置窗口）。M3 检索区、模型与下载源区、M4 模型档案与 7 项 API 高级设置全部在同一容器内；未新增自定义数据根目录、主题切换、语言切换、正文自动保存等越界设置。
- 同源：搜索栏“检索设置”弹层直接绑定 `SearchPanel.Settings`（与全局设置页同一个 `SettingsViewModel` 实例）并调 `SaveRetrievalSettingsCommand`；问答与扩写通过同一个 `ISettingsStore` 读取 TopK/阈值。任一处保存后共享属性立即更新、下一轮检索/LLM 生效、重启保持（Headless 测试 `RetrievalSettingsPopup_AndGlobalSettingsWindow_SyncImmediately...` + 发布版实测 TopK=4 跨重启与迁移保持）。
- 原子与字段保留：所有保存均走同一个 `SettingsStore.UpdateAsync` 深拷贝回调后原子写临时文件再 `File.Move(overwrite: true)`，档案/激活档案/自定义根地址/TopK/阈值互不清空，保留 `Profiles` 中完整 API Key 与 `[JsonExtensionData]` 未知字段（`AtomicWrite_RoundTrip_PreservesUnknownFields`、`SaveSettings_RootUrlValidation_AndAtomicSave_PreservesProfilesAndUnknownFields`）。
- 损坏保护不被绕过：`SettingsStore` 加载损坏/越界 JSON 时另存 `.bak` 并保留原字节、置 `IsCorrupted=true`，后续 `UpdateAsync` 一律抛 `SettingsStoreException`。M6 自动化覆盖损坏场景下界面 `保存设置`、`应用检索设置`、`保存档案`、`设为当前激活/切换激活` **全部四个界面入口均被阻断**，返回含“API Key”保护说明的中文失败提示，原文件字节逐一相等（内嵌测试 Key 原样保留），`CorruptionNotice` 不被清除；`SettingsStore` 本身已强制抛错，界面另有 `IsCorrupted` 前置拦截双保险。无写权限保存失败也走同一 catch 中文提示且不破坏原文件。

## 13. 产品与“不做项”边界回归核对矩阵（M6-2；现行不做清单见 [ENGINEERING.md](ENGINEERING.md) 第 7 节）

以下为代码/包清单检索 + 自动化测试 + 发布 exe 冒烟的逐项核对结果（非人工肉眼项已注明）。**注意：本表是 tag `v1.0.0`（2026-12-24）时点的历史快照**；后续 Post-V1 已解禁笔记单栏 Markdown 预览（引入 Markdig 与 `Avalonia.Controls.WebView`）并将扩写改为原生工具循环 Agent，现行边界以 [ENGINEERING.md](ENGINEERING.md) 与本文第 19 节为准：

| 边界 / 领域 | 核对结论与证据 |
|---|---|
| 目录 | `AppPaths` 固定 exe 下 `notes/`、`trash/`、`models/bge-small-zh-v1.5/`、`data/`、`config/`、`logs/`，无自定义根目录设置；UTF-8 无 BOM 写盘；纯 ACL Deny Write 只读目录原生中文提示已实测 |
| 笔记 | 同月不区分大小写重名拦截、跨月同名、选中月新建、月份/修改时间排序：`NoteFileServiceTests` / `WorkspaceFeatureTests` 全绿 |
| 删除/重命名 | 删除确认、trash 时间戳防覆盖、打开 Tab 关闭丢稿分支、脏 Tab 重命名拦截：`WorkspaceFeatureTests` 与 M2/M3 冒烟通过 |
| 编辑保存 | 多 Tab、`Ctrl+S`、`*`、正文无自动保存（`NoteFileService` 写盘仅由显式 Save 调用；自动落盘只写 `data/draft-cache.json`）、保存后后台索引：全量测试与 A2 实测通过 |
| 草稿 | 防抖、原子写、串行 generation 防旧写复活、强杀恢复、退出不弹窗写草稿、三种清理时机、外部变动提示、原文件缺失恢复、相对路径持久化：测试全绿 + M6 发布版 B2 抽查 |
| 工具栏 | 11 项（标题下拉 H1/H2/H3 + 10 个独立按钮）、无选区/有选区、有序列表每行 `1. `、一次 Undo：`MarkdownFormattingServiceTests` 全绿 |
| 模型 | 完整本地零联网、缺失阻塞引导页无自定义源输入框（M6 引导页 Edit 数=1 实测）、续传/双源哈希、自定义根地址 `<root>/onnx/model.onnx` 拼接、手动放置+重新检查、FP32：测试与 A1 实测通过 |
| 推理切片 | 80/350/450/50（不含特殊 Token）/512（含特殊 Token）、0 重叠、`charsConsumed`、标题路径 ` > `、正文哈希、Token ID、CLS+L2、查询前缀：`RuleAChunkerTests` 与 46 项基准全绿 |
| 索引 | 启动对账（M3 冒烟观测到 `正在建立索引 ... / 51…` 并跳过未变化文件）、变化片段推理、标题/重命名零推理、快存最终版本、trash 排除、增量组装快照：`NoteIndexCoordinatorTests` 等全绿 |
| 搜索 | 双模式状态独立、barrier 序列屏障等待可取消、合并/单篇 2、窗口扩大补足、合并前排除递补、低分独立候选、仅文件名命中不选正文、统一回退 Selection：`SemanticSearchCoreTests` / `KeywordAndSearchUiTests` 全绿 + 发布版实测 |
| 档案 | 预制厂商仅 `DeepSeek`、`月之暗面（Kimi）`（`SettingsWindow.axaml` ComboBox 3 项含 `自定义`，`ProfileProviderTypes.All` 仅 DeepSeek/Kimi/Custom）；自定义数量不限；URL 不自动补 v1；4 个本地快捷按钮；7 项高级设置；右上角下拉切换：代码与 `ProfilePersistenceAndUiTests` 全绿 |
| 自定义 4 快捷按钮只改 BaseUrl | `ProfileEditorViewModel.ApplyLocalBaseUrl` 方法体仅一行 `BaseUrl = baseUrl;`，按钮参数分别为 `http://localhost:11434/v1`、`http://127.0.0.1:8080/v1`（llama.cpp/Strata/Basalt）；无 `/models` 拉取按钮（设置页与代码全文检索无） |
| HTTP | 勾选参数、ExtraJson 顶层浅覆盖、自定义内容头/Authorization、SSE 容错、字节级空闲超时与半行到达、心跳、停止、测试连接按最终 stream 解析、错误体脱敏：`ChatClientLoopbackTests` 在代理黑洞下全部通过 |
| 问答 | RAG、`system`+完整线性历史、来源点击、单会话恢复、清空、编辑重发、重新生成截断后续、**AI 气泡严格两按钮（`复制` / `重新生成`，`QaAssistantBubble` 模板只有这两个 Button，无写回按钮）**、流式/非流式停止：模板核对 + `QaChatViewModelTests` + M5/M6 冒烟通过 |
| 扩写 | 引用卡固定/清除/仅空白会话可用、四种首轮分支、顶部 `新对话` 确认清空、首轮只改 Prompt/纯输入改全文、参考开关语义、合并前自身排除、追加/20 上限、重启恢复、**AI 气泡严格三按钮（`插入到光标后` / `替换选中内容` / `复制 Markdown`，无第 4 按钮）**、纯输入禁用替换：模板核对 + `ExpansionChatViewModelTests` + M5/M6 冒烟通过 |
| 扩写无自动包装 | 三按钮直接写回 `Content` 原文（M6 回环返回含 `**` 的 Markdown，原样写入无“AI 扩写”标记或分隔线；M5 测试断言精确原文） |
| 上下文 | 最近 2 完整轮检索（`RecentTurnsForRetrieval = 2`）、完整历史不截断、参考快照不重复注入后续 system、超限明确报错（`ContextFullMessage`）；代码无自动截断/摘要压缩/90% 压缩/LLM 查询改写（`ChatPromptBuilder` 全文检索无这些逻辑，测试 `MultiTurn_RagUsesLastTwoCompleteTurns_HistoricalRefsNotRepeatedInSystem` 通过） |
| 会话边界 | 问答无多会话列表/切换/重命名、无 `<1/2>` 分支按钮（UI 仅顶部 `清空/新对话`）；检索 `project.assets.json` 与 csproj 核对**无 OpenAI SDK、无 Markdown 渲染库、无 WebView 包**；代码全文无 `WebView`/`Markdig`/`SyntaxHighlighting` 使用 |
| 外观 | 固定 Solarized Light（`App.axaml` `RequestedThemeVariant="Light"`，`Themes/SolarizedLight.axaml` 色值与 M0 一致，无深色/主题切换开关）；48px 矢量活动栏三项（`ActivityNotesButton`/`ActivityChatButton`/`ActivityExpansionButton`）；三栏常驻编辑器布局（`MainWindowShellTests` 1280×780 与 1024×640 断言通过）；右上角设置入口；AI 气泡 `SelectableTextBlock` 纯文本；界面文案简体中文（检索代码中的“预览”仅为规格要求的 BaseUrl URL 预览、 “标签页”为编辑器 Tab 名） |
| 零 Python / 无 OpenAI SDK | csproj 包引用仅 Avalonia/AvaloniaEdit/CommunityToolkit.Mvvm/Microsoft.Data.Sqlite/DI/OnnxRuntime/ML.Tokenizers；App 运行与 `dotnet test` 零 Python；zip 无 `.py`、无 Python 运行时、无 `model.onnx` |

IME Enter 与窄面板小遗留核对（未扩大范围修改）：
- `MainWindow.axaml.cs` 的 `OnNotesSearchBoxKeyDown` 处理 `Key.Enter` 触发搜索；中文输入法候选窗口内回车是否被 Avalonia/IME 预先消费为 `Handled`，依赖真实输入法与桌面组合状态，不宜在无真机手测情况下盲改键盘路由 —— 保持现状并列为人工手测项（见第 15 节）。
- 窄面板/窗口缩放：`MainWindowShellTests` 已验证默认与缩小尺寸下三栏不重叠，设置页整体包裹在 `ScrollViewer` 中（最小 780×600）；但不同 DPI（125%/150%）真实桌面下弹层换行与视觉拥挤度仍列人工手测。

## 14. M6 整合回归发现并修复的问题（本次改动说明）

M6 全流程真实冒烟与压力复跑发现并及时修复了 4 个真实/稳定性问题（均已纳入全量与发布冒烟验证）：

1. **无模型首启在显示引导页之前崩溃（严重阻断回归，M1 门禁被 M3/M5 DI 破坏）**
   - 现象：干净 zip 解压无模型启动直接弹 `MyNote 运行异常`（`FileNotFoundException: 未找到 ONNX 模型文件`），`smoke_m0`/`smoke_m1` 场景 2 在 M6 起点同样复现失败。
   - 根因：`MainWindowViewModel` 在 DI 构造时立即解析 `QaChatViewModel`/`ExpansionChatViewModel`，后者构造函数解析 `ISemanticSearchService` → `IIndexCoordinator`（`NoteIndexCoordinator`）→ `ITextEmbedder`/`BgeEmbeddingService`（构造时即打开 `model.onnx`）与 `BgeTextEncoder`，导致模型尚未就绪就先实例化 ONNX 推理与分词器。
   - 修复：`src/MyNote/Program.cs` 将 `ISemanticSearchService` 注册为私有嵌套类 `LazySemanticSearchService`（内部 `Lazy<ISemanticSearchService>` 线程安全惰性构造真正的 `SemanticSearchService`），首次真正发起语义搜索时才构建索引/推理链。新增 `[AvaloniaFact]` 回归测试 `ProductionDi_MissingModelFiles_ResolvesMainWindowAndSemanticServiceWithoutLoadingOnnx` 保证模型目录为空时生产 DI 能直接构建 `MainWindow` 且不创建模型文件。修复后 M1 缺失门禁冒烟与 M6 干净 zip A1 实测均通过。

2. **`logs` 目录纯 ACL 拒绝写入时未弹日志不可写原生提示**
   - 根因：`FileLogger` 构造与 `WriteEntry` 为运行期容错吞掉所有异常，ACL 拒绝写文件时 `_writer` 静默为 null；`StartupInitializer` 只看构造函数是否抛异常，导致 `logs` 不可写仍继续启动。原 M0 测试只覆盖了 `logs` 被同名文件占用与 `loggerFactory` 抛异常，未覆盖 ACL 拒绝。
   - 修复：`FileLogger` 增加内部 `IsHealthy`（锁内检查未释放且 `_writer != null`）；`StartupInitializer.Initialize` 在写启动日志后检查 `IsHealthy`，为 false 则抛 `IOException` 进入既有中文原生弹窗分支（退出码 3，在任何窗口/后台任务启动前）。
   - 证据：新增托管 ACL Deny Write 单元测试（同时覆盖日志退出码 3 与数据目录退出码 2）与 M6 冒烟 `icacls` 真实拒绝写入实测（见 4.2 D）。

3. **在线模型下载测试与并行基准测试争用共享基准目录 `model.onnx`**
   - 现象：`RealModelDownload...` 为测试真实下载把开发基准目录 `model.onnx` 暂时移到备份再下载，与并行的 `BgeBaselineTests` 等类 `ModelIntegrityChecker` 检查重叠时导致 6 个测试报“基准模型不完整”。
   - 修复：新增 `[CollectionDefinition("OnlineModelDownloadExclusive", DisableParallelization = true)]` 并将 `ModelDownloadServiceTests` 放入该集合（xUnit 语义保证该集合不与任何其他测试集合并行）；在线下载测试 `finally` 增加“若正式 `model.onnx` 不存在且备份还在则先恢复备份再删备份”的保护，保护唯一基准模型。测试断言本身未改动、未删除。

4. **测试基础设施偶发竞态与 M3 冒烟进度采样窗口过短**
   - `KeywordAndSearchUiTests` 在搜索后未等虚拟化容器实例化就直接 `.First(KeywordResultOpenButton)`，偶发找不到按钮；改为先用既有 `PumpUntilAsync` 等按钮出现（断言不变）。
   - 全量测试多轮复跑出现 2 次 Avalonia.Headless 测试框架清理阶段跨线程异常（`Test Case Cleanup Failure ... DefaultRenderLoop.Add ... VerifyAccess`，非业务断言失败）。将 18 个含 `[AvaloniaFact]` 的测试类统一归入新增 `[CollectionDefinition("AvaloniaUi", DisableParallelization = true)]` 集合（`tests/MyNote.Tests/AvaloniaUiCollection.cs`），使全部 UI 测试在同一集合内串行且不与其他测试集合并行（UI 测试串行总耗时仅约 66s，全量总耗时约 1m31s）。修改后连续两轮全量 246/246（后增至 247/247）与一轮离线 245/245（后 246/246）零清理异常。
   - `smoke_m3_publish.py` 在快机器上启动对账在 UIA `watch-status` 开始轮询前已结束，偶发采不到 `正在建立索引`；追加 40 篇与检索词完全无关的园艺背景笔记延长真实 BGE 推理窗口（**未放宽任何正则或断言**），修复后稳定采样到 `正在建立索引 8 / 51…` 等多条真实进度并最终 `索引已就绪`。

## 15. 人工手测未验证项与原因 / 环境限制未验证项

以下项目**未验证**，原因如实列出（前序报告已列且本次仍未做人手/跨机验证的项目一并汇总保留）：

1. **另一台真正未安装 .NET（及无 VC++ 可再发行组件）的干净 Windows 物理机 / 干净 VM 解压便携 zip 运行：未验证（环境不具备）**。本机只有 1 台 Windows 机器，无另一台干净物理机或干净 VM。本机已完成“系统无 .NET 10 共享运行时 + PATH 剔除 dotnet + `DOTNET_ROOT` 空目录 + `coreclr.dll` 来自解压目录”的自包含证明与 6 个微软签名 VC CRT DLL 随包核对，但不能替代第二台物理/虚拟干净机器实测。
2. **真实 DeepSeek / Kimi API 联调：未验证（未提供真实 Key，按定案不调用真实收费 API）**。本次所有 LLM 端到端均使用 `127.0.0.1` 回环 HTTP/SSE 假服务与断网连接拒绝场景；预设模型 ID 与思考参数沿用 M4 `2026-12-23` 官方文档快照，实际账户可用模型与扣费需用户填 Key 后点“测试连接”自验。
3. **真实本机 Ollama / llama.cpp / Strata / Basalt 服务联调：未验证（本机未架设这些推理服务）**。四快捷按钮仅按定案填 BaseUrl，协议层已由回环 OpenAI 兼容服务覆盖；服务端 `num_ctx`/`fit_max_tokens` 截断属服务端配置。
4. **真实第三方 SOCKS5 代理服务器联调：未验证（未架设独立 SOCKS5 服务）**；已验证 URL 校验与 HTTP 回环代理真实转发。
5. **物理鼠标/键盘桌面手测与肉眼视觉审查：未验证（待用户手测）**。包括：
   - 48px 活动栏点击手感、悬停提示、真实视觉高亮与指示条（UIA Invoke 已验证）；
   - 编辑器与 `SelectableTextBlock` 鼠标部分划选、滚动手感、`#DDD6C1` 选区底色肉眼效果（Headless 鼠标拖拽与 Selection/剪贴板已验证）；
   - `标题 ▾` Flyout 弹出菜单视觉、11 项格式化按钮视觉整齐度、三按钮脏 Tab 关闭弹窗/重命名弹窗/删除确认弹窗真实窗口居中与换行视觉；
   - 真实键盘 `Ctrl+S`/`Ctrl+Z`/`Ctrl+C` 敲击手感与 Tab 焦点顺序、屏幕阅读器朗读顺序（`SendInput` 与 UIA 属性已验证）；
   - 跨进程 Windows 系统剪贴板在真实人手 Ctrl+C/Ctrl+V 下的互通（进程内剪贴板读写与跨进程 `Get-Clipboard` 已验证）。
6. **中文输入法（IME）候选窗口内按 Enter 是否误触发关键词/语义搜索：未验证（待用户手测）**。需真实中文输入法组合态在桌面搜索框中敲回车确认；当前代码在 `Key.Enter` 时直接触发搜索。
7. **不同 DPI（125%/150%）与窗口缩放下搜索卡片摘要、低分区、设置页长文案/档案参数行、聊天气泡按钮换行与遮挡视觉审查：未验证（待用户手测）**。默认尺寸与 1024×640 Headless 布局断言、设置页 `ScrollViewer` 已验证。
8. **物理断电/蓝屏瞬间原子替换持久性：未验证（硬件条件限制）**。已用提交前故障注入与 `Process.Kill` 强杀覆盖进程崩溃场景。
9. **数万片段超大个人库每次 `Ctrl+S` 增量内存快照重建的内存峰值手感：未验证（待用户大库实测）**。当前按定案不全表重读 SQLite 向量 BLOB。
10. **用户自己在 Windows 资源管理器中跨盘手动剪切/打包整个用户目录到另一台电脑双击运行（人工 Explorer 操作）：未验证（待用户手测）**。已用发布进程级 `shutil.copytree` 跨深度路径复制 + 旧目录改名不存在的严格进程测试覆盖同等路径语义。
11. **Post-V1 Markdown 单栏预览真人/跨机手测项：未验证（待用户手测）**（自动化与 Win11 真机脚本化证据见第 19 节，不能替代以下手测）：
    - 暖纸预览配色的长期肉眼阅读美感、125% DPI 下阅读拥挤度与多显示器跨屏拖动/DPI 动态切换手感（150% DPI 自动化截图已核对整体布局正常）。
    - 连续快速操作（滚轮/拖窗口边缘/拖分隔条/同时弹菜单）下是否偶发闪烁、黑边或残影；鼠标跨段落连续划选、预览内 `Ctrl+C` 与「复制代码」悬停手感（脚本化点击复制与 1.5s 文案恢复已通过进程测试）。
    - 预览切回编辑器后中文输入法（IME）组合输入手感，以及真实键鼠习惯下 `Ctrl+Shift+V` 纯文本粘贴确认（Headless 已验证 KeyBinding 与纯文本写入）。
    - 在未安装 WebView2 Runtime 的真实干净物理机/虚拟机/Win10 老镜像上的缺运行时兜底表现（Headless 已通过注入不可用探针验证兜底面板，本机无法安全卸载 WebView2 Runtime 做真机测试），以及跨干净物理机复制便携目录后的整体运行表现。
    - macOS 真机 `WKWebView` 表现：留待后续 macOS 移植阶段验证（当前不面向 Linux 做 WebView 适配承诺）。

12. **AI 审计真人/真实模型手测：未验证（待用户手测）**。包括编辑器右键菜单实际弹出与选区/全文触发、审计卡片/汇总/详情页视觉与滚动、连续多轮中文自定义回复与 IME 输入、跨重启手动恢复后继续协商、停止与部分回执撤销手感，以及真实 DeepSeek/Kimi 对 `submit_review` 指令、锁定问题 ID 和仅回写已同意意见的遵循质量。第①层自动化与第②层发布回归不能替代上述手测。

> 2027-01-02 macOS 本地自用适配补充：上文第 11 条提及的 macOS `WKWebView` 移植已在当前未提交工作区实现，并在本机 macOS `27.3.1`（Apple Silicon）完成第①②层验证；macOS `15.x` 环境、真人手测与其余跨环境未验证项统一列入下文 **第 21 节（尤其第 21.4 节）**。

## 16. 真实 DeepSeek/Kimi 联调状态

**未验证**（见第 15 节第 2 条）。发布包内不含任何真实 API Key，干净 zip 内无任何 `settings.json`。

## 17. 发布包内容检查与清理确认

- 干净 zip 仅 249 个文件：根目录直接是 `MyNote.exe` 与所有依赖/自包含运行时/原生 DLL，`便携说明.txt` 在根目录，无外层 `MyNote/` 包裹目录。
- zip 与 `publish/MyNote/` 均无 `notes/`、`trash/`、`data/`、`logs/`、`config/settings.json`、`model.onnx`、`.py`、`__pycache__`、`.part` 或测试笔记。
- 开发基准模型：全机仓库内仅保留 `models/bge-small-zh-v1.5/` 一份长期基准目录（5 个文件，大小与 SHA-256 通过 `ModelIntegrityChecker` 复核）；`src/` 和 `tests/` 的 `bin` 下 `model.onnx` 数量为 0；发布冒烟临时放入的模型硬链接与迁移复制全部在 `%TEMP%` 清理完毕，仓库工作区无残留临时笔记、配置、日志、崩溃转储或重复发布目录（`publish/` 下仅有 `MyNote/` 发布目录与交付的 `MyNote-win-x64.zip`）。
- 未安装 .NET 到系统，未修改系统环境变量；ACL 测试仅作用于 `%TEMP%` 隔离子目录且测试后已移除拒绝规则并删除。

## 18. 遗留问题与 M6 整体完成声明

- 产品代码已知阻塞缺陷：**0**（M6 发现的两个首启/日志真实缺陷已修复并通过全量与发布回归）。
- 环境限制未验证项：存在——最重要的是**另一台无 .NET 干净物理机/VM 实测未验证**、**真实 DeepSeek/Kimi 与本地 LLM 服务联调未验证**、以及第 15 节列出的**人工手测项未验证（待用户手测）**。
- 按 M6 式样书 5.3 与第 7 节规定（“只有标准测试、发布 exe、zip 解压启动和可执行的干净环境场景均完成后，M6 才能标为完成……环境限制造成的未验证项必须原样列出，由用户决定是否接受该交付状态”），本次已完成全部可自动执行的标准测试、干净 zip 打包与解压实测、离线检索、便携迁移、ACL 只读目录和强杀恢复验证；上述环境限制与人工手测未验证项原样保留，交由用户决定是否接受并做最终手测/跨机验收。


---

## 19. Post-V1 单栏 Markdown 预览验收补充（2026-12-27）

> 本节记录 Post-V1 单栏 Markdown 预览特性的三层验收证据与未验证边界，长期契约已并入 [ENGINEERING.md 第 8 节](ENGINEERING.md)（原 `MARKDOWN_PREVIEW_SPEC.md` 已合并删除）。实现提交为 `71e1c49`（`feat: add markdown preview and expansion workflow`），后续扩写 Agent 调整见 `2da0a18` 及之后工作区状态。第③层真人手测未验证项统一列入本文 **第 15 节第 11 条**。

### 19.1 已纳入的 4 项追加确认决策

1. 文本不变但本地图片文件更新时，再次进入/激活预览显示新图；不重跑 Markdig、不替换正文 DOM，仅刷新图片缓存版本参数 `iv`。
2. `.md` 互链同时支持相对路径和以 `/` 开头的 `notes/` 根目录路径（`//` 网络/UNC 形式拒绝；图片不开放 `/` 根路径）。
3. 当前笔记内的 `#标题`（含脚注 `#fn:`/`#fnref:`）链接不跳转、不切编辑态、不碰视图，只给状态栏提示「暂不支持笔记内标题定位」。
4. 启用 Markdig `UseFootnotes()`，脚注正式纳入语法支持矩阵与自动化测试。

### 19.2 第①层：自动化测试（已执行通过）

- 2026-12-27 执行：`dotnet restore MyNote.sln`（成功）→ `dotnet build MyNote.sln -c Release`（**0 警告 0 错误**）→ `dotnet test MyNote.sln -c Release`（全量未跳过 `OnlineModelDownload` 或 `RequiresModel`）。
- 结果：**总计 345，通过 345，失败 0，跳过 0**（约 2 分 47 秒），其中新增预览测试 **31 个**全部通过（`MarkdownPreviewLogicTests.cs`、`MarkdownPreviewLoopbackServerTests.cs`、`MarkdownPreviewWorkspaceTests.cs`、`MarkdownPreviewUiTests.cs`），未出现 `readerChecks` 偶发失败。测试零 Python，网络测试均走 `127.0.0.1`。
- 覆盖要点：Markdig 语法/HTML 转义/图片占位与语言 class 白名单、互链路径边界与 `ensureEditMode`、Fake Presenter 快照去重与共享视图切换矩阵、`apply_edit` 批量/回执单次重渲染、回环 HTTP token/方法/编码穿越/白名单图片安全、1280×780 与 1024×640 工具栏布局、无模型 DI 隔离、WebView 重定向 KeyEvent 单通道、缺运行时探针兜底、慢渲染乱序与上屏失败缓存重试。

### 19.3 第②层：发布包、zip 进程冒烟与真实 WebView2 E2E（已执行通过）

- **隔离发布与打包**：因当时仓库 `publish/MyNote` 存有 2026-12-24 遗留运行时数据，使用临时隔离目录执行 `dotnet publish ... -o <临时>/publish` 与 `py tools/package_m6_release.py --publish-dir <临时>/publish --zip-path <临时>/MyNote-win-x64.zip`，未清理/覆盖默认 `publish` 产物。输出 `[PASS]`：zip 251 个文件、约 88.57 MB、SHA-256 `a9ec38396c7a625f79e9e1525e00bbcc075527c6428a9de95118dad88baa8f08`（隔离临时验收产物，非仓库基线产物）；根目录直接含 `MyNote.exe`、`Markdig.dll`、`Avalonia.Controls.WebView.dll`、`便携说明.txt` 与 6 个 VC++ CRT DLL，无 `model.onnx`、个人数据、`data/webview2`、`config/settings.json`、`.py` 或外层目录；`deps.json` 无 `AvaloniaUI.Licensing` / 付费 `Avalonia.Controls.Markdown`，无松散 `av-webview.mjs`。
- **zip 深路径无模型进程冒烟**：解压到 `%TEMP%\...\a\b\c\d\app`，剔除 `DOTNET_ROOT`、PATH 仅保留 `System32` 后启动：8 秒后进程存活、主窗口句柄有效并正常显示无模型引导；`CloseMainWindow()` 后 12 秒内正常退出无残留。运行时自动创建同级 6 个数据目录；日志确认模型就绪前未启动预览回环服务、未进预览前未创建 `data/webview2`（懒初始化通过）。
- **zip 内真实 `MyNote.exe` WebView2 预览进程冒烟（UIA + 物理鼠标）**：隔离深路径解压 + NTFS 目录联接挂接只读模型进入主界面，UIA 打开含表格笔记并物理点击 `PreviewModeToggleButton`：WebView 内标题文本可由 UIA 读取（`uiaRenderedHeading=True`）、按钮名变为「返回编辑」；`UserDataFolder` 位于该实例 `data/webview2`，回环端口运行期可连；正常关闭后回环端口立即断开、残留 `MyNote.exe` 与按 `UserDataFolder` 过滤的 `msedgewebview2.exe` 均为 0。目录联接用非递归删除安全移除，仓库根模型完好。
- **真实 Win11 窗口 + 产品 `MainWindow` WebView2 E2E（非 Headless，17 项检查全 PASS）**：在临时真实窗口宿主运行产品 `MainWindow` + 真实 Presenter/回环服务/Markdig，150% DPI 截图人工查看整体暖纸布局与右上角「返回编辑」按钮正常（仅核对布局，审美未验收）：
  - CSP 下 highlight.js 生成高亮 span、本地 PNG `naturalWidth` 正确、表格/脚注/转义 `<script>`/原样 `$E=mc^2$` 符合预期；
  - 图片文件更新但文本不变：重进预览后 `<img>` DOM 引用 `===` 不变、`GeneratedHtmlVersion` 不变（不重跑 Markdig），仅 `iv` 更新并加载新尺寸图片；
  - 外链外开且页面 URL 不变、当前笔记 `#` 只提示不跳转、复制代码写入系统剪贴板且按钮 1.5s 恢复文案、`.md` 互链打开目标编辑 Tab 且预览页 URL 不变、切回同一预览 Tab 原 DOM 保留；
  - `keybd_event` 物理键在 WebView 内 `Ctrl+E` 双向切换、`Ctrl+S` 保存未落盘改动且不增 `GeneratedHtmlVersion`、`Ctrl+B` 收起侧栏并保持预览、`Ctrl+C` 跨段落原生复制成功；连续 50 次预览 Tab 切换后仍就绪；关闭后回环服务停止且 WebView2 子进程残留为 0。
- **宿主与原型核实结论**：桌面端桥函数为文档创建时注入的全局 `invokeCSharpAction`（`preview.js` 只在交互或 `NavigationCompleted` 后调用）；`NativeWebView` 原生 HWND 宿主（`ExperimentalOffscreen=false`）键盘、剪贴板、`IsVisible=false` 隐藏、弹层遮挡、50 次切换均通过，故不采用离屏 Experimental CompositionCapture 方案；CSP（响应头与 `<meta>` 双下发）下本地 highlight.js、外置 `preview.js` 与回环图片均正常加载，无内联脚本、`unsafe-eval` 需求。

### 19.4 第③层：真人手测状态

未执行项已全部列入本文 **第 15 节第 11 条**，状态均为「未验证（待用户手测）」（macOS `WKWebView` 留待后续移植阶段），不以 Headless、UIA 或一次性自动化窗口检查冒充人工验收通过。


---

## 20. AI 辅助与多轮 AI 审计验收补充（2026-12-28）

### 20.1 纳入范围

- 左侧扩写视图更名「AI 辅助」，模式仅含「AI 扩写」（`auto`）与「AI 审计」（`review`），旧扩写方向兼容归一为扩写。编辑器右键新增「AI 扩写」「AI 审计」，按选区或含未保存改动的全文自动归档旧会话并在新会话立即发送。
- AI 审计使用独立 prompt 与原生 `submit_review` 工具，审计逻辑、事实和结构问题；按稳定 root ID 支持 `pending/negotiating → accepted/rejected`、多轮自定义回复、每轮结果、可编辑汇总页和详情页改判/重开。无「上一步」「撤销决策」或决策 undo 工具。
- 审计状态与按问题隔离的详情草稿写入 `chat_sessions.review_state_json`，`chat.db` 保持 schema v4。停止生成、结束审计、跨重启和历史恢复均有覆盖。
- 仅用户显式点击「应用 N 项修改」后才以最新 `accepted` 版本调用 `apply_edit`，只改最新编辑器缓冲区，不自动保存 `.md`；非回写审计阶段和跨模式漂移均本地拒绝 `apply_edit`。

### 20.2 第①层：自动化测试（已执行通过）

- 2026-12-28 执行 `dotnet build MyNote.sln -c Release`：**0 警告、0 错误**。
- 执行 `dotnet test MyNote.sln -c Release --no-build --filter "Category!=OnlineModelDownload"`：**388 通过、0 失败、0 跳过**（约 1 分 56 秒）。
- 新增 `AiReviewTests.cs` 共 **24 条**测试，覆盖双模式与右键触发、工具 schema 与 prompt 隔离、纯文本回退、多轮部分决策和反馈、模型不得重开锁定项、详情改判/重开与草稿隔离、原生卡片/汇总/详情/右键菜单、停止与结束、仅 accepted 回写与不自动落盘、跨重启和历史恢复、双击原子门、跨模式写回防线、回写中途停止的部分回执。
- 独立子 Agent 进行了两轮只读代码审查，发现的首轮纯文本后无法重进工具审计、跨模式绕过回写、双击竞态、详情草稿串扰、跨轮 `ToolCallId` 关联、历史会话草稿/会话替换竞态等问题均已修复，并由上述回归测试覆盖。
- 测试使用 `FakeChatClient`、Avalonia Headless 与本机回环 HTTP；未调用真实收费 API，也未调用 Python 运行产品测试。

### 20.3 第②层：发布包与进程级冒烟（已执行通过）

- 执行自包含 `win-x64` publish 与 `py tools/package_m6_release.py`：干净 zip 为 **251 个文件、93,107,612 字节（约 88.79 MB）**，SHA-256 `59530edcd7429acf3384579dadd55dccdea818efe9ece7fa6fd4499d6718a36a`；根目录直接含 `MyNote.exe` 与全部必需依赖，无 `model.onnx`、个人 `notes/data/config/logs`、API Key 配置、Python 或 `.py`。
- 因系统 `%TEMP%` 位于 C 盘而仓库位于 D 盘，冒烟时把 `TEMP/TMP` 指向同卷的 `publish/smoke-temp` 隔离目录；同时修正 `tools/smoke_m6_publish.py` 既有 UI/环境假设：真实路径归一、复检按钮启用等待、以常驻 `ActivityNotesButton` 判断主界面、先打开新建输入区、切换本地模型设置 Tab、编辑器 `Ctrl+A` 选区，以及回环脚本按「通用技术笔记扩写」识别当前扩写提示词。断言未删减。
- 上述冒烟**第 1 次完整运行通过**（退出码 0）：A1 自包含缺模型启动与手动放置复检、A2 断网保存/索引/关键词/语义搜索/设置复检、B1 回环问答多轮/重生成与扩写 `apply_edit`/一步撤销、B2 强杀草稿恢复与外部变动提示、B3 便携迁移/来源跳转/新目录写回/断网错误与日志脱敏、C NTFS ACL 拒绝写入受控弹窗与退出码全部 `[PASS]`。临时模型硬链接、迁移副本与 ACL 均由脚本清理，同卷临时目录中的结果 JSON 已清理。
- 该进程冒烟覆盖发布包完整既有回归；AI 审计专属交互由第①层的原生 Headless UI、ViewModel 与回环请求测试验证，未把既有冒烟冒充 AI 审计真实模型联调。

### 20.4 第③层：未验证（待用户手测）

真人视觉与操作手感、中文输入法、编辑器右键真实弹出、长报告滚动、跨机器恢复、真实 DeepSeek/Kimi 的审计工具与定向回写质量均**未验证（待用户手测）**，明细见第 15 节第 12 条及第 2 条。

---

## 21. macOS 15 arm64 本地自用适配验收（2027-01-02，工作区验证）

> **标题口径说明**：本节标题中的 “macOS 15” 指本次定案并实现的**最低支持目标系统版本**（`LSMinimumSystemVersion = 15.0`）。所有已执行的构建、自动化测试和 `.app` 进程/WK 冒烟实际都在 **macOS `27.3.1`**（Apple Silicon）上完成；**macOS `15.x` 真机/VM 尚未验证**。本节不改写上文 §1～§20 的历史 Windows 与 Post-V1 验收记录。

### 21.1 范围、基线与环境

- **适配范围（用户当前明确批准）**：仅支持 macOS Apple Silicon（RID `osx-arm64`），最低 macOS `15.0`，产物为本地 ad-hoc 签名 `.app`（自用不分发）。Windows `win-x64` 便携 exe/zip、WebView2、`Ctrl` 快捷键、exe 同级数据目录与 `app.manifest` 契约（csproj 仅 `win-x64` 嵌入，GUID `{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}` 源文件保留不可删）全部保留。本期不做旧 Windows 数据导入，后续同步功能由用户自行添加。macOS 侧范围外仍包括：Developer ID 签名、Apple 公证、DMG、Hardened Runtime 与对外分发、Keychain（API Key 仍按 K1 明文存于 `settings.json` 的 `ApiKey` 字段）、运行期外部文件 `FileSystemWatcher` 监听与同步协议。
- **最低 macOS `15.0` 的依据**：打包 `Info.plist` 写入 `LSMinimumSystemVersion = "15.0"`。`Microsoft.ML.OnnxRuntime 1.32.0` 自带 `libonnxruntime.dylib` 的构建最低系统 `minos=14.0`，`libAvaloniaNative.dylib`（arm64）`minos=12.0`；选择 `15.0` 是因为 .NET 10 官方支持矩阵当前列出 macOS `15` / `26` / `27`（macOS `14` 已不在矩阵内），而 `12`/`13` 需要重编或降级 ONNX 等额外兼容工作，故明确不支持 `14` 及以下版本。
- **签名与 Gatekeeper 定位**：macOS 本地包仅使用 `codesign --force --sign -`（ad-hoc），不开 Hardened Runtime、不做 Apple 公证、不打 DMG、不做 Developer ID。本地直接构建产物没有浏览器 quarantine 属性，本机可直接双击运行；**不能**把该 local 包发给别人并声称可通过 Gatekeeper。对外分发需另行加 Developer ID + 公证流程（后续工作）。
- **Git 基线与提交状态**：
  - 基线 commit：`d1b941ae1b7cca9ed957713cf4db081f08dde3b1`（短哈希 `d1b941a`）。该提交位于既有发布 tag `v1.0.0`（基线 `32e30bb`）之后，**`d1b941a` 本身没有 tag**。
  - 本次 macOS 适配代码位于**未提交工作区**：`基线 d1b941a + 工作区 macOS 适配改动`。**没有 `git commit`，也没有打新 tag**；本节不记录任何伪造的新提交哈希。
- **实测环境**：

| 项目 | 实测值 |
|---|---|
| 操作系统与硬件 | macOS `27.3.1`（Build `26C91`），Apple Silicon `arm64` |
| App 运行时日志记录 | 运行时标识 `osx-arm64`、系统 `macOS 27.3.1`（自包含 CoreCLR 随 `.app` 包提供） |
| .NET SDK 与框架 | SDK `11.0.101`（`global.json` 指定 `11.0.100` + `rollForward: latestPatch`），目标框架 `net10.0` |
| Python 环境 | macOS 自带 `/usr/bin/python3`（Python `3.9.6`）；两个新脚本只用标准库且兼容 3.9 |
| dotnet 路径与脚本查找 | `/usr/local/share/dotnet/dotnet`；PATH 不含 `dotnet` 时两个 Python 脚本自行补齐 |
| 开发基准模型 | 仓库根 `models/bge-small-zh-v1.5/` 下 5 个文件（Git 忽略）。`model.onnx` 大小 `94,851,877` B，SHA-256 `69a0b846f4f116b5e6aabf9546ea6754d02264f3211a13a1bd69b31b8040749a` 等全部与代码 `ModelManifest` 一致 |

### 21.2 构建与第①层自动化测试（已执行）

- **Release 构建（已执行）**：`dotnet build MyNote.sln -c Release`（不带 `-r`）结果为 **0 警告、0 错误**。
- **测试命令选择说明**：`MyNote.csproj` 只在命令行未传 RID 时按 `$(OS)` 给默认值（`Windows_NT -> win-x64`、`Unix -> osx-arm64`），项目级 `-r` 可覆盖。SDK 11 对解决方案级 `dotnet test MyNote.sln -r osx-arm64` 报 `NETSDK1134`，因此本次所有测试均指定项目文件 `tests/MyNote.Tests/MyNote.Tests.csproj`。xUnit 测试本身全程零 Python，未调用任何 `tools/*.py` 脚本。

| 测试层级/命令 | 实测结果 | 覆盖与说明 |
|---|---|---|
| 全量非在线：`dotnet test tests/MyNote.Tests/MyNote.Tests.csproj -c Release --filter "Category!=OnlineModelDownload"` | **434 通过 / 0 失败 / 0 跳过**（约 1 分 23 秒） | 包含 `RequiresModel` 的 BGE 基准（token 完全一致、余弦 `>0.999`）、向量与检索校准断言（现有固定校准基线全部通过，不编造新余弦小数），并包含新增的权限、`NotePathPolicy`/文件策略、预览加载状态机、窗口生命周期与原生菜单、冒烟基础设施测试。 |
| 真实在线模型下载（单独执行）：`dotnet test tests/MyNote.Tests/MyNote.Tests.csproj -c Release --filter "Category=OnlineModelDownload"` | **1 通过 / 0 失败**（约 32 秒） | 访问真实 ModelScope 下载 `model.onnx`、校验 SHA-256、验证二次零网络复用，并在结束后恢复开发基准目录。该用例与全量非在线合起来覆盖项目全部 **435** 个测试用例，均已实际执行并通过。 |
| 无模型快测子集（C1 隔离验证）：`dotnet test tests/MyNote.Tests/MyNote.Tests.csproj -c Release --filter "Category!=OnlineModelDownload&Category!=RequiresModel"` | **411 通过 / 0 失败 / 0 跳过**（最终复跑） | 跳过 `RequiresModel` 与 `OnlineModelDownload` 的子集。中间单次运行曾出现 **1 个侧栏分隔条命中测试偶发失败**，单独重跑该用例 **1/1 通过**，随后全集重跑 **411/411** 通过；此处如实记录为偶发观察项，不隐瞒中间失败，也未放宽断言。 |

- **测试跨平台纪律与真实数据根保护**：跨平台共享测试通过 `TestPlatform` 选择平台修饰键（Windows `Control` / macOS `Meta`）、硬链接方式（Windows `kernel32` `CreateHardLink` / macOS `libSystem.B.dylib` `link(2)`）和写权限拒绝方式（POSIX 目录权限变更 + `geteuid()` 非 root 守卫 `CanSimulateSaveFailure`），未为 Mac 放宽 Windows 断言。网络测试均走本机 IPv4 `127.0.0.1` 回环服务且回环客户端 `UseProxy=false`（防宿主代理污染）。已核实整个测试与冒烟过程**未创建** `~/Library/Application Support/MyNote` 目录（所有测试和 App 冒烟数据均落在隔离的临时根下）。

### 21.3 第②层：本地 ad-hoc `.app` 与进程/WK 冒烟（已执行通过）

#### 21.3.1 本地打包结果

执行打包命令 `python3 tools/package_macos_local.py`，生成 `publish/macos-arm64-local/MyNote.app`，并在同目录**外部**写入 `MyNote.app.summary.json`（摘要文件不进入签名包）。`.app` 内无数据目录，入口为原生 Mach-O apphost，具体核对如下：

| 核对项 | 实测值/结果 |
|---|---|
| 包大小与文件数 | `size_bytes = 163,263,580`，`file_count = 240` |
| 目录树哈希 | `tree_sha256 = 89a0f43ad00f465d50bab8c2a997f949eb840a69d3c59aecb481e635f008380a` |
| 版本与 Bundle ID | `version = 1.0.0`（`CFBundleShortVersionString`/`CFBundleVersion` 均为 `1.0.0`），`CFBundleIdentifier = com.mynote.desktop` |
| 最低系统版本 | `LSMinimumSystemVersion = 15.0` |
| ATS 本地网络例外 | `NSAppTransportSecurity.NSAllowsLocalNetworking = true`（未设置 `NSAllowsArbitraryLoads`） |
| 可执行入口 | `Contents/MacOS/MyNote` 为 arm64 Mach-O 原生 apphost（不是 shell 包装脚本），`CFBundleExecutable = MyNote`，publish 产物平铺在 `Contents/MacOS/` |
| 原生与图标处理 | universal 动态库（Skia/HarfBuzz/AvaloniaNative 等）签名前经 `lipo -thin arm64` 瘦身并逐个断言仅 `arm64`；用 `sips` + `iconutil` 由 512×512 `AppIcon.png` 生成 `AppIcon.icns`（1024 槽为放大生成，功能合规） |
| 代码签名方式 | 内层 18 个 dylib + `createdump` 先用 `codesign --force --sign - -i <唯一 identifier>` 逐个签名，再签主 apphost，最后签外层 `.app`；不使用 `--deep` 签名、不加 `--timestamp`、不开 Hardened Runtime。`Signature = adhoc` |

- **验签通过**：打包脚本最终执行 `codesign --verify --deep --strict` 通过，确认为 ad-hoc 签名。
- **清洁内容断言通过**：包内没有 `notes/`、`trash/`、`data/`、`logs/`、`config/`、`models/` 目录，没有 `model.onnx`、`.part`、`settings.json`，也没有 `onnxruntime.dll`、`msvcp*.dll`、`vcruntime*.dll`、`concrt140.dll` 或 `MyNote.exe`。包内含正常的跨平台托管程序集 `Microsoft.ML.OnnxRuntime.dll`、`Avalonia.Win32.dll` 等，不违反清洁规则。脚本未触碰旧 `publish/MyNote.app` 或 `publish/MyNote-osx-arm64` 中的试验数据。

#### 21.3.2 进程级与真实 WKWebView 冒烟

实际执行的冒烟命令：

```bash
python3 tools/smoke_macos_local.py --app publish/macos-arm64-local/MyNote.app --timeout 240 --keep-work
```

核验完结果后，已手动清理 `--keep-work` 保留的临时工作目录（脚本平时不传 `--keep-work` 时会自动清理）。本次运行方式与覆盖内容：

- **隔离运行方式**：脚本把原始 `.app` 复制为临时运行副本 `run.app` 进行测试，原干净 `.app` 和运行副本在运行前后均执行签名校验。基准模型 5 个文件用硬链接放入隔离临时 `MYNOTE_DATA_DIR`（`.../models/bge-small-zh-v1.5/`）。子进程启动时清掉 `DOTNET_ROOT`、从 `PATH` 中去掉 dotnet 目录，并把 `HTTP_PROXY`、`HTTPS_PROXY`、`ALL_PROXY` 指向黑洞代理 `http://127.0.0.1:9`，直接执行 `.../Contents/MacOS/MyNote`。
- **`SmokeRunner` 门禁**：仅在环境变量 `MYNOTE_SMOKE_SCENARIO` 非空时运行（普通用户双击 App 时完全不运行、无感知）。运行前强制校验 `MYNOTE_DATA_DIR` 与 `AppPaths.Root` 一致，且 5 个模型文件已存在，防止误写真实默认数据根或误触发联网下载；完成后原子写出 JSON 报告并退出。
- **LLM 回环桩**：外部脚本在本机 IPv4 `127.0.0.1` 起回环 SSE / 非流式桩，只接受 `/chat/completions` 聊天请求，并记录非聊天路径请求数。API Key 由测试在**运行时随机生成**一个假值，仅用于验证 `Authorization: Bearer` 头发送与脱敏（该值不写入任何文档或仓库）。

**主场景 `all` 结果**：退出码 **0**，以下 **17/17** 项断言全部为 `true`：

1. `isolation.data-root-override`
2. `runtime.self-contained-coreclr`
3. `runtime.bundled-onnx-loaded`
4. `app.model-files-present-and-gate`
5. `permissions.managed-directories-0700`
6. `llm.custom-profile-saved`
7. `llm.loopback-sse-conversation`
8. `llm.logs-redact-api-key`
9. `notes.create-open-dirty-save`
10. `notes.keyword-search-finds-a`
11. `notes.delete-c-to-trash`
12. `notes.bge-semantic-search-a`
13. `preview.enter-wk-preview`
14. `preview.shell-bridge-and-dom`
15. `preview.loopback-image-loaded`
16. `preview.bridge-meta-e-roundtrip`
17. `preview.native-selection-copy-and-restore`

**过程与专项指标核对**：

- 汇总布尔字段 `previewImageLoaded`、`previewBridgeRoundTrip`、`llmCompleted` 均为 `true`。
- LLM 桩精确收到 **1 次** `/chat/completions` POST，`Authorization: Bearer <运行时假Key>` 头部匹配校验通过；非聊天路径（`/models` 等）请求数为 **0**。
- 自包含运行证明：`LoadedOnnxRuntimePath` 与运行中加载的 `libonnxruntime.dylib`（realpath）以及 CoreCLR 运行时目录均位于运行副本 `run.app/Contents/MacOS` 内，无系统 dotnet 或全局 Python 参与 App 运行与推理（`runtime.self-contained-coreclr` 与 `runtime.bundled-onnx-loaded` 均通过）。
- 真实 WK 能力验证：在真实 WKWebView 中，预览页通过 `http://127.0.0.1` 带随机 token 的回环服务加载本地 1×1 PNG 图片，`naturalWidth > 0`（证明打包 `Info.plist` 的 ATS 本地网络例外与 WK 图片加载链路可用）；页面骨架与 DOM 更新、JS 桥通信正常。
- 预览快捷键桥验证：在 JS 桥测试中模拟 `Control+E` 在 Mac 上**不触发**切换；模拟 `Meta+E` 经 `invokeCSharpAction` 到达 C# `WebMessageReceived` 并分发到 ViewModel，成功关闭预览回到编辑态（对应断言 `preview.bridge-meta-e-roundtrip`）。
- 原生复制验证：原生选择复制接口返回 `true` 且恢复调用前剪贴板内容（`preview.native-selection-copy-and-restore`）。
- POSIX 权限实测：`settings.json` 实测权限为 `0600`，受管数据子目录权限为 `0700`。
- 脱敏与日志洁净度：运行时生成的假 Key 在 JSON 报告、stdout、stderr 以及全部 `.log` 日志文件中完整值出现次数均为 **0**；App 运行日志中 `[Warn]`、`[Error]`、`[Fatal]` 记录数为 **0 条**；正常退出后无残留 App 进程或异常监听服务残留。

**签名密封前后核验**：原始干净 `.app` 与实际运行过的副本 `run.app` 在运行前、运行后执行 `codesign --verify --deep --strict --verbose=2` **四次均通过**，证明数据与缓存移至 Bundle 外部后，运行不会破坏 `.app` 的签名密封。

#### 21.3.3 三项负向退出测试（已执行通过）

三项负向测试均设置 `MYNOTE_SMOKE_SILENT_ERRORS=1`，因此不弹出 `osascript` 原生错误框（弹窗外观列入 §21.4 手测项）：

| 负向场景 | 构造方式 | 预期/实测退出码 | 实测表现 |
|---|---|---|---|
| 数据目录锁冲突 | 外部 Python 通过 `fcntl.flock` 持有隔离根 `data/mynote.lock`，App 内部以 .NET `FileStream` `FileShare.None` 争用同一锁文件 | **4** | 退出码 **4**（约 1 秒内退出，在 15 秒上限之内）；锁文件保留未被删除；验证跨语言 flock 争用语义一致 |
| 日志目录不可用 | 在隔离数据根下用普通文件占用 `logs` 路径名 | **3** | 退出码 **3**，保持原有日志失败退出码不变，未进入主窗口 |
| 配置目录不可写/被占用 | 在隔离数据根下用普通文件占用 `config` 路径名 | **2** | 退出码 **2**，保持原有 `VerifyWritable`/根检查退出码不变，未进入主窗口 |

### 21.4 未验证手测项与用户明确不测范围

以下两项环境测试**按用户明确决定（2027-01-02）不做、不列入验收待办，也不作为交付阻塞项**：

- **macOS 15.0 / macOS 15.x 真机或 Apple Silicon VM 启动与冒烟**：未在 macOS 15 环境执行（本机实测系统为 macOS `27.3.1`）。最低 `15.0` 的依据是随包原生库部署版本下限与 .NET 10 官方支持矩阵；本文件不把 macOS 27 的实测结果表述为已在 macOS 15 实测通过。
- **另一台无开发环境的干净物理 Mac 测试**：未在另一台干净 Mac 上执行。本机进程冒烟已在子进程中清除 `PATH` 内 dotnet 和 `DOTNET_ROOT`，证明自包含运行时不依赖系统安装的 .NET，但未跨机验证。

以下项目仍为**未验证（待用户按需手测）**，不得以第①层或第②层自动化/进程冒烟结果替代：

1. **真人视觉与桌面交互手感**：**未验证（待用户手测）**。包括：
   - 原生左侧交通灯位置、悬停与点击（黄钮最小化、绿钮 zoom 缩放或进入全屏 Space、红钮隐藏关闭），标题栏拖拽与双击缩放，以及品牌区左侧 76px 边距的视觉效果；本机把 `MyNote.app` 放到 `/Applications` 后首次在默认位置创建数据目录与权限也可顺手确认。
   - 左上角 Apple 菜单在真实 AppKit 菜单栏中的位置、快捷键符号显示与点击响应（关于 MyNote、设置… `Cmd+,`、隐藏 `Cmd+H`、退出 `Cmd+Q`）。菜单对象构建与 `Click` 回调已有单元测试、App 启动挂载已跑过，但真人点击尚未测试。
   - 点击红钮隐藏后点击 **Dock 图标**恢复窗口的真实 AppKit `Reopen` 事件链（单元测试已测恢复函数，真实 Dock 点击回调未手测）。
   - 设置窗口存在未保存档案修改时按 `Cmd+Q`，在真实运行主循环中聚焦设置窗并取消退出的端到端流程（状态机已单测，未真人按键测试）。
   - `Cmd+W`、`Cmd+H` 的实际手感与快捷键冲突体验。
2. **中文输入法（拼音/双拼等）组合输入**：**未验证（待用户手测）**。正文编辑器、新建/重命名/搜索框、AI 聊天输入与设置输入框在候选窗有 marked text 时按 Enter/Esc/Space 是否不误触发保存、新建或重命名；`Key.ImeProcessed` 早退是否不影响输入法正常收字；中英文混排与苹方/Menlo 字体渲染、光标位置与 Retina 多显示器缩放表现。
3. **WKWebView 预览人工交互细节**：**未验证（待用户手测）**。包括真实鼠标划选后按 `Cmd+C` 的剪贴板文本与跨段换行、滚动手感、`.md` 互链/页内链接点击、外部 `http/https` 链接用默认浏览器打开、代码块「复制代码」按钮、右键菜单与弹层不被 WK 原生视图遮挡、侧栏拖宽与缩放窗口无残影；手动结束 WebContent 进程后的真实重进恢复；`TryGetCommandManager` 复制在真实点击下的剪贴板精确度。
4. **睡眠/唤醒、合盖/开盖与系统代理软件场景**：**未验证（待用户手测）**。Mac 睡眠或合盖重开后预览与索引状态；开启 Clash、Surge 等系统代理软件（含 PAC 与绕过规则改动）时 WKWebView 是否绕过 `127.0.0.1` 系统代理（本次只测了进程环境变量黑洞代理，macOS 图形系统代理走 WK 独立网络栈未实测）；断网恢复后的预览回环服务与模型下载恢复。
5. **首次模型引导页真人点击与原生弹窗外观**：**未验证（待用户手测）**。
   - 本次冒烟预置了 5 个硬链接模型跳过门禁，首次模型引导页的「立即下载/重试/重新检查」按钮点击、进度条与速度展示尚未真人操作（底层 `ModelDownloadService` 真实 ModelScope 下载已在第①层在线测试验证通过）。
   - 双实例锁冲突、`logs`/`config` 不可写时真实 `osascript` 中文弹窗的外观与按钮点击（进程冒烟在 `MYNOTE_SMOKE_SILENT_ERRORS=1` 下抑制了弹窗，退出码 4/3/2 均已验证）。
6. **真实收费 DeepSeek / Kimi API 联调**：**未验证（未使用真实 API Key 联调）**。本次 LLM 只使用本机 `127.0.0.1` 回环 SSE 桩，Key 脱敏已验证，但不能替代真实收费 API 网络与账户联调。
7. **Windows 回归验证**：**未验证（本机为 macOS，待 Windows 环境验证）**。Windows 分支代码与原测试断言保留，但当前机器为 macOS，无法执行 `win-x64` 测试、Windows exe/zip 打包冒烟或 Windows 原生窗口/WebView2 真机测试。

### 21.5 打包清洁与安全确认

- **包内清洁与签名密封**：`publish/macos-arm64-local/MyNote.app` 及其 `.summary.json` 核对通过——`.app` 内无个人笔记 `notes/`、`trash/`、`data/`、`logs/`、`config/settings.json`、模型权重 `model.onnx`、`.part` 文件、VC++ CRT DLL 或 `MyNote.exe`；`codesign` 验签在构建后以及冒烟运行前后全部通过，运行数据全部外置到隔离临时根，证明未来放到 `/Applications` 日常使用不会写坏包内签名。
- **密钥与报告安全**：冒烟使用的 API Key 是运行时随机生成的假值，且在报告、stdout、stderr 和全部日志中完整出现次数为 0；本节与各文档只记录测试脱敏事实，**未记录任何真实或测试用的假 Key/Token 具体值**。`FileLogger` 脱敏与预览日志只记 `scheme://authority`（不带首段 32 位 token）的规则经测试和代码审查确认。
- **仓库基线与开发环境未被污染**：仓库根 `models/bge-small-zh-v1.5/` 仍保留唯一一份 5 文件基准模型，在线下载测试后已恢复原文件（大小与 SHA-256 与 `ModelManifest` 一致）；验证后已清理 `--keep-work` 临时目录；测试与冒烟没有创建真实默认目录 `~/Library/Application Support/MyNote`。新增 `.gitattributes` 固定 Fixture/Markdown 换行 LF、`*.cmd`/`*.bat` CRLF、`*.command`/`*.sh` LF，避免跨平台 Git 检出换行漂移改变基准字节或片段哈希。未改动任何源代码文件以通过验收（本节只记录已发生的工作区事实）。
- **验收结论**：本次 macOS 本地自用适配的**第①层（自动化测试）与第②层（本地 ad-hoc `.app` 进程级与真实 WK 冒烟）已在 macOS 27.3.1 本机验证通过**。macOS 15 真机/VM 与另一台干净无开发环境 Mac 两项按你的决定**不做、不列入待办**。剩余未验证项仅为按需进行的真人交互/输入法手测、真实收费 API 联调与 Windows 环境回归；代码状态保持基线 `d1b941a` 之上的未提交工作区改动，未打新 tag。
