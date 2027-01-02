# AGENTS.md — MyNote 项目协作指南

本文件只保留 AI Coding 新会话必需的入口、常用命令与不可违背的红线。详细参数与交互流程请按链接阅读对应章节，不要凭历史文档回退现状。

## 1. 项目定位与当前状态

- **MyNote V1**：本地优先学习笔记工具；纯文本 Markdown 是唯一正文事实来源，本地离线 BGE 向量检索（不调 LLM），外加基于本地 RAG 的 AI 问答、上下文扩写与 AI 审计。正式产品基线为 **Windows x64**（tag `v1.0.0`）。
- **macOS 本地自用分支**已获用户批准并实现：仅 `osx-arm64`（Apple Silicon），最低 macOS `15.0`，本地 ad-hoc 签名 `.app`，自用不分发，不做旧 Windows 数据导入（以后由用户自己加同步功能）。Windows 与 macOS 契约并列，Windows 约束不被覆盖。
- **技术栈**：C# / `net10.0` / `Avalonia` `12.2.2` / `Avalonia.AvaloniaEdit` `12.0.0` / `Markdig` `1.3.2` / `Avalonia.Controls.WebView` `12.1.2`（Windows WebView2 / macOS WKWebView，控件 `NativeWebView`）/ `Microsoft.ML.OnnxRuntime` `1.32.0`（FP32 `bge-small-zh-v1.5`）/ `Microsoft.Data.Sqlite` `10.0.16` / xUnit v3 + Avalonia Headless。
- **交付形态**：Windows 为免装 .NET 的 `win-x64` 自包含便携目录与 zip；macOS 为 ad-hoc 签名 `MyNote.app`（`codesign --force --sign -`，不开 Hardened Runtime、不公证、不打 DMG、不做 Developer ID）。本机直接构建的包无浏览器 quarantine 标记，本机双击可运行；不能把该 local 包发给别人并声称能过 Gatekeeper。未来对外分发需另加 Developer ID + 公证（属后续工作）。
- **Git 基线**：M0～M6 已完成，发布 tag `v1.0.0`（`32e30bb`）。当前基线 commit 为 `d1b941ae1b7cca9ed957713cf4db081f08dde3b1`（tag 之后的提交，本身无新 tag）；本次 macOS 适配代码在**未提交工作区**（基线 `d1b941a` + 工作区改动，未 commit、未打新 tag）。动手前先 `git status` 并阅读相关代码与测试，不覆盖用户未提交改动。

## 2. 文档地图与冲突优先级

| 资料 | 作用与章节索引 |
|---|---|
| [README.md](README.md) | 人类用户/开发者快速入口：预览说明、`start-app.cmd` 与 `start-app.command` 运行、构建/打包命令与常见问题 |
| [docs/ENGINEERING.md](docs/ENGINEERING.md) | **现行工程与 UI 契约**：§2 全局约束（含平台分支）、§3 UI 布局与 macOS 标题栏/原生菜单/生命周期、§4 目录结构（含 `.app` 布局与 Mac 数据根）、§5 跨模块/扩写/路径/网络契约、§6 测试发布细则与 `TestPlatform`、§7 范围外清单、§8 单栏预览完整契约（含 §8.8 macOS WK 分支） |
| [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) | **需求与技术定案**：以 2、5.8、7、9 节为准（笔记/草稿 §2.3 与 §9.2 第 4 项、切片 §5.8、检索 §9.4、LLM §2.9 与 §9.2～9.4、平台分支定案 §9.5）；外观条款以 `ENGINEERING.md` 为准 |
| [docs/ACCEPTANCE_REPORT.md](docs/ACCEPTANCE_REPORT.md) | **累计验收报告**（§1～§20 历史存档保留）：§15 历史待手测/跨机清单，§19 单栏预览验收，§20 AI 审计验收，**§21 本次 macOS 本地自用适配验收** |

- **冲突顺序**：用户当前明确指示 > 当前代码与测试 + [docs/ENGINEERING.md](docs/ENGINEERING.md) > [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) 定案章节（2、5.8、7、9）> [docs/ACCEPTANCE_REPORT.md](docs/ACCEPTANCE_REPORT.md) 与 tag `v1.0.0`。已删除历史式样书用 `git show v1.0.0:<路径>` 查阅，不要恢复到工作区。
- **不要按旧文档改回**：编辑器已启用语法着色并解禁**笔记 Tab 内单栏只读预览**（不做分栏/独立预览 Tab/打字实时刷新/AI 气泡 Markdown 渲染）；固定暖纸浅色主题与可拖宽/收起侧栏不变。
- **清单红线**：仓库保留 [src/MyNote/app.manifest](src/MyNote/app.manifest)，其中 `supportedOS` GUID 为 `{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}`。csproj 仅在 `win-x64` RID 下通过 `<ApplicationManifest>` 包含它；Mac 不使用该清单，但不得删除源文件。
- Windows 为 36px `BorderOnly` 自定义标题栏（右侧自绘最小/最大/关闭按钮）与 `data/webview2/`；macOS 为原生红绿灯 `WindowDecorations.Full`（XAML 默认仍写 `BorderOnly`，构造时改代码）与左上角精简菜单，WebKit 数据由系统管理在 `~/Library/WebKit`，不在 App 数据根也不进 `.app` 签名包。

## 3. 构建、测试、运行与发布

### Windows（原命令块保留）

`global.json` 固定 SDK `11.0.100`（`rollForward: latestPatch`）编译 `net10.0`。Git Bash 先补 PATH：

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

### macOS（本地自用 `osx-arm64`）

实测本机为 Apple Silicon、macOS `27.3.1`、SDK `11.0.101`（`global.json` `11.0.100` + `latestPatch`）。macOS 自带 `/usr/bin/python3` 为 **3.9.6**，两个 macOS Python 脚本仅用标准库且兼容 3.9；PATH 不含 `dotnet` 时脚本自动补 `/usr/local/share/dotnet/dotnet`。

```bash
dotnet build MyNote.sln -c Release

dotnet test tests/MyNote.Tests/MyNote.Tests.csproj -c Release --filter "Category!=OnlineModelDownload"
dotnet test tests/MyNote.Tests/MyNote.Tests.csproj -c Release --filter "Category!=OnlineModelDownload&Category!=RequiresModel"
dotnet test tests/MyNote.Tests/MyNote.Tests.csproj -c Release --filter "Category=OnlineModelDownload"

./start-app.command
./start-app.command --real-data

python3 tools/package_macos_local.py
python3 tools/smoke_macos_local.py --app publish/macos-arm64-local/MyNote.app
```

- **RID 与测试命令**：csproj 仅在命令行未传 RID 时按 `$(OS)` 设宿主默认（`Windows_NT -> win-x64`、`Unix -> osx-arm64`），项目级 `-r` 可覆盖。SDK 11 对解决方案级 `dotnet test MyNote.sln -r osx-arm64` 报 `NETSDK1134`，因此 Mac 测试必须指定项目路径（如上）；`dotnet build MyNote.sln -c Release` 不带 `-r` 已验证通过。在线模型下载测试单独执行（临时移走、从 ModelScope 下载并恢复仓库基准 `model.onnx`）。
- **测试纪律**：UI 测试类加 `[Collection("AvaloniaUi")]`（禁并行）。**xUnit 测试绝不调用 Python**；`tools/smoke_macos_local.py` 只是开发者外部进程冒烟脚本。网络测试走本机回环服务（`FakeHttpServer.cs` / `LoopbackChatServer.cs`），跨平台断言使用 `TestPlatform` 选择平台修饰键、硬链接与权限 helper，不放宽 Windows 断言。`Category=OnlineModelDownload` 与 `RequiresModel` Trait 纪律见 [docs/ENGINEERING.md §6](docs/ENGINEERING.md)。
- **本地运行**：Windows 用 `start-app.cmd`。Mac 日常开发用 `./start-app.command`：数据隔离在 `publish/dev-data`，Debug 编译输出在 `publish/dev-bin`，仓库根 `models/` 下 5 个模型以**单文件软链接**链入 `publish/dev-data/models/...`（已存在的非软链接文件不强删不覆盖）。加 `./start-app.command --real-data` 取消 `MYNOTE_DATA_DIR` 覆盖，改用真实默认数据根。不建议直接 `dotnet run`。
- **打包安全**：Windows `package_m6_release.py` 原地清理 `publish/MyNote/` 下 `notes/trash/data/logs/config/models`，只能在干净 publish 输出上跑（或用 `--publish-dir` / `--zip-path` 隔离）。Mac `package_macos_local.py` 只清理自己的指定 `.app` 输出（默认 `publish/macos-arm64-local/MyNote.app`）与其临时 publish 目录，绝不触碰旧 `publish/MyNote.app` 或 `publish/MyNote-osx-arm64` 里的试验数据。两类干净包均不含个人数据、`settings.json`/API Key、模型权重 `model.onnx`、`.part` 或 Python；Windows zip 根直接放 `MyNote.exe` 与 DLL。

## 4. 核心硬约束速查（改相关模块前先读链接章节）

### 结构、数据根、权限与原生加载（[ENGINEERING.md §2、§4、§5](docs/ENGINEERING.md)，[REQUIREMENTS.md §9.2](docs/REQUIREMENTS.md)）

- **生产数据根并列**：Windows 固定 **exe 同级** `notes/`、`trash/`、`models/`、`data/`、`config/`、`logs/`；macOS 默认 `~/Library/Application Support/MyNote/`（代码显式拼 `"Library"`、`"Application Support"`、`"MyNote"`，不用 `SpecialFolder.ApplicationData`），子目录结构相同。内部持久化路径一律存**相对路径**，基于 `AppPaths.Root` 解析。环境变量 `MYNOTE_DATA_DIR` 非空可覆盖根（仅开发/测试用，无 GUI 自定义入口）。macOS **绝不向 `.app` Bundle 内写数据**。
- **单实例锁与启动顺序**：锁文件位于 `data/mynote.lock`。`Program.Main` 先只建 `DataDirectory` 并调 `DataDirectoryLock.TryAcquire`（`FileStream` + `FileShare.None`，Unix 底层 `flock(LOCK_EX|LOCK_NB)`），拿锁后才进 `StartupInitializer.Initialize`（保持日志不可用退出码 **3**、根/`config` 目录 `VerifyWritable` 失败退出码 **2**、未处理异常 **1**、正常退出 **0** 的原顺序）。抢锁失败弹中文提示并返回新增退出码 **4**。锁持有到 `services` 与 logger 释放之后再释放；`Dispose` 绝不删锁文件，`kill -9` 后内核释放 flock，残留文件不代表占用。锁只在 `Program.Main` 获取，不进 `AppPaths` 或测试 DI。环境变量 `MYNOTE_SMOKE_SILENT_ERRORS=1` 抑制 OS 错误弹窗（负向冒烟专用）。
- **POSIX 权限（非 Windows）**：生产默认根 `Root` 自身与受管子目录设 `0700`；`settings.json`（含 `.bak`/`.tmp`）、草稿、日志、SQLite 主库与锁文件设 `0600`。由 `PosixFilePermissions.CreateOwnerOnlyFileStream`（内部 `FileStreamOptions.UnixCreateMode`）在临时文件创建时即给 `0600`，`File.Move` rename 后不回退 `0644`，已存在文件补设。通过 `MYNOTE_DATA_DIR` 覆盖根或测试 `new AppPaths(root)`（`IsDefaultProductionRoot=false`）**不 chmod 调用者指定的 Root 本身**，只收紧受管子目录。
- **API Key 与 TLS/代理**：API Key 按 **K1** 定案仍明文存 `config/settings.json` 的 `ApiKey` 字段（不加密、不上 Keychain），macOS 靠 `0600` 文件权限保护。非沙盒运行（无 App Sandbox，无需网络 entitlements）；TLS 用 .NET macOS SecTrust 系统信任（不跳过证书校验，自签 HTTPS 用户自信任根证书）。ATS 只加 `NSAllowsLocalNetworking=true`（不开 `NSAllowsArbitraryLoads`）。
- **网络代理契约**：`ChatClient` 的 `ProxyUrl` 留空即 `UseProxy=false` 直连（不采用 macOS 系统代理、不读环境代理）；非空才走档案代理。`ModelDownloadService` 维持默认 `HttpClient`（`UseProxy=true`：macOS 下环境代理优先、其次系统代理）。.NET 在 macOS 环境代理模式下不自动放行 loopback（需 `NO_PROXY` 含 `127.0.0.1`）；测试回环 HTTP 显式 `UseProxy=false`，绑定 IPv4 `127.0.0.1:<临时端口>/`。
- **原生库与原生清单**：`<ApplicationManifest>` 与 `NativeRuntime/win-x64/*.dll` Content 仅 `win-x64` 生效；VC++ 6 个 CRT DLL 源目录不可删。`OnnxRuntimeNativeLoader`：Windows 用原 `onnxruntime.dll` + CRT `LoadLibraryEx` 钉死随包路径；macOS 在 `AppContext.BaseDirectory`（及候选目录）找 `libonnxruntime.dylib` 用 `NativeLibrary.Load(绝对路径)` 加载并赋值 `LoadedOnnxRuntimePath`（防误载 Homebrew 旧版），失败抛中文 `DllNotFoundException`。
- **原生弹窗与外部打开**：`Win32NativeErrorDialog` 与 `INativeErrorDialog` 保留：Windows `MessageBoxW`；macOS `/usr/bin/osascript` 固定 `on run argv ... display alert (item 1 of argv) message (item 2 of argv) as critical ...` 脚本，`ArgumentList` 传参、`UseShellExecute=false`、120 秒超时 Kill、异常/非零码回退 stderr，不加 `tell application`。`IPlatformShell`/`PlatformShell`（DI 单例）：`OpenHttpUrl` 仅绝对 `http/https` 且 Host 非空（Mac `/usr/bin/open` 用 `ArgumentList`，Win `UseShellExecute=true`）；`OpenDirectory` 校验存在（Mac `/usr/bin/open`，Win `explorer.exe`）；设置页失败提示“文件管理器”，`SystemExternalLinkOpener` 委托它，未开放 `file://`。
- 设置统一走同一个 `ISettingsStore` 原子写 `config/settings.json`，不得另建配置文件；损坏 JSON 不得用默认值静默覆盖含 Key 原文件；日志、报文错误与预览 URL 日志必须脱敏（预览仅记 scheme+authority 或固定阶段名，不记含 token 的完整 `pageUri` 或图片 `src`，catch 传 `ex` 给 `FileLogger`）。
- 开发基准模型只在仓库根 `models/bge-small-zh-v1.5/` 保留一份（Git 忽略，5 个文件，`model.onnx` 94,851,877 B，SHA-256 `69a0b846f4f116b5e6aabf9546ea6754d02264f3211a13a1bd69b31b8040749a`）；测试经 `MYNOTE_TEST_MODEL_DIR` 或默认路径**只读**加载，**禁止把 `model.onnx` 复制进 `bin/`**；`NativeRuntime/win-x64/` 6 个 CRT DLL 与 `Fixtures/` 基准/校准文件不可删除或漏提交。
- XAML 编译绑定写 `x:DataType`；公共能力经接口 + `Program.cs` DI；文件扫描/SHA-256/ONNX/向量扫描/网络 I/O 放后台或异步，不阻塞 UI。

### 笔记命名、软链接、草稿与退出（[REQUIREMENTS.md §2.3、§9.2 第 4 项](docs/REQUIREMENTS.md)）

- 仅新建/编辑/删除/重命名；同月文件名**不区分大小写**唯一（跨月可同名）；新建默认当月（选中月份分组则放该月）；月份与月内修改时间均倒序。
- **安全命名与长度**：禁非法字符、控制字符与 Windows 保留设备名（`ReservedDeviceNames` 为 `CON`/`PRN`/`AUX`/`NUL`/`COM1`～`COM9`/`LPT1`～`LPT9`/`CONIN$`/`CONOUT$`，不区分大小写，同时查 stem 与首个 `.` 前段如 `CON.txt.md`）；尾空格或尾点在 `Trim` 前拒绝。`name.Length <= 200`（UTF-16 码元）且 NFC 后 UTF-8 字节 ≤240（含 `.md`，79 汉字过、80 拒）；`.md` 后缀 `OrdinalIgnoreCase` 比较；移入 `trash/` 冲突后缀后按 UTF-8 截断至 ≤255 字节。
- **NFC 与路径边界**：文件名、相对路径、`path_key`（NFC 后 `ToUpperInvariant`）与 SQLite 入库统一 `FormC` NFC。根目录边界用 `Path.GetRelativePath` 判 `..` 段（不用裸 `StartsWith`）。同月大小写冲突规则不变；区分大小写文件系统上规范化键冲突保留确定顺序第一份、跳过其余并写 Warn，不静默覆盖 `diskMap`。
- **`notes/` 禁软链接**：扫描跳过软链接月份目录和 `.md`，读/写/改名/删任一路径段有软链接或 ReparsePoint 即拒绝；预览本地图片、互链解析和回环图片接口除 `notes/` 边界外同样拒软链接段（不透出外部字节）。`.gitattributes` 固定 `tests/**/Fixtures/**` 与 `tests/**/*.md` LF、`*.cmd`/`*.bat` CRLF、`*.command`/`*.sh` 为 LF。
- 正文只手动保存（Win `Ctrl+S`、Mac `Cmd+S`，UTF-8），**绝不自动保存 `.md`**；保存后立即返回 UI、后台异步更新索引。删除确认后移 `trash/` 并关 Tab 丢草稿；带 `*` 笔记重命名拒绝执行。
- 草稿缓存必须**原子写 + 单写者串行队列 + 单调 `generation` 丢弃旧写**；只在①保存成功②“不保存关闭”脏 Tab③删除笔记三处清除，**退出全量写草稿后绝不清空**；按落盘字节 SHA-256 检测外部变动/文件缺失，照常恢复并非模态提示。CRLF/LF 与 BOM 影响字节 SHA 与片段哈希。本次**未新增运行期 `FileSystemWatcher`**，打开 Tab 保存基线冲突检测未做（留给未来同步功能设计；同步将只针对 `notes/`，不同步 `data/*.db`/`models/`/`logs/`）。关单个脏 Tab 弹三按钮；整窗退出分支见下节。

### 切片、向量与检索（[REQUIREMENTS.md §2.5～2.6、§5.8、§9.2 第 6 项、§9.4 第 4 项](docs/REQUIREMENTS.md)）

- 规则 A 参数、向量输入前缀格式与 Tokenizer/池化/查询前缀口径严格按 §5.8、§9.2 执行（`<80` 合并、上限 `350`、硬上限 `450`、前缀 `50`、重叠 `0`、总长含特殊 Token ≤`512`）；**片段哈希只对正文原文计算**，改标题/文件名正文不变则复用向量。
- 语义搜索等待 `barrier`（可取消）；过滤条件在相邻合并与单篇占位**之前**生效；单篇默认最多占 Top-K 的 2 条、窗口不足扩大递补；低分列表从 `< threshold` 独立候选池计算；共用 `ISettingsStore` Top-K 与阈值（默认 `0.52`）。点击结果走原生 `Selection` 并持续保留选中供复制（Win `Ctrl+C`、Mac `Cmd+C`）。

### 模型档案与 LLM（[REQUIREMENTS.md §2.9、§9.2 第 3 项、§9.3～9.4](docs/REQUIREMENTS.md)）

- 预制仅 DeepSeek 与 Kimi + 不限量自定义档案（一档案一模型），全局单一激活档案问答/扩写共用；URL 只去尾 `/` 补 `/chat/completions`，**不自动补 `/v1`**；快捷按钮只填含 `/v1` 的 BaseUrl，不加 `/models` 拉取按钮。
- 用 `HttpClient` + `System.Text.Json` + 手写 SSE，**不引 OpenAI SDK**；`Timeout.InfiniteTimeSpan`，空闲超时由底层 `Stream.ReadAsync` 读到任意字节（含心跳）重置。
- `ExtraJson` 顶层浅覆盖最后生效，按最终 `stream` 解析（含测试连接）；`stream_options` 仅对官方域名（`api.deepseek.com`/`api.moonshot.cn`/`api.moonshot.ai`）且最终 `stream=true` 且未在 `ExtraJson` 指定时默认补 `include_usage=true`（其余默认不发防本地端点 400）；每次 HTTP 调用的 token/缓存命中/思考 token/角色字符数/前缀哈希写入日志 `LLM Token 统计：` 行（仅日志，不上 UI）；自定义 Header 用 `TryAddWithoutValidation` 并区分内容头；`ApiKey` 非空才默认发 `Authorization: Bearer`。非 2xx 展示状态码与服务端原始 message。支持 `tool_calls` 拼装（`finish_reason="stop"` 但有非空 tool_calls 仍按工具处理）；测试连接最小请求不带 tools；问答不注入扩写工具。

### 问答与扩写 Agent（完整细则见 [ENGINEERING.md §5](docs/ENGINEERING.md) 与 [REQUIREMENTS.md §2.7～2.8.1](docs/REQUIREMENTS.md)）

> 本节契约中的手动保存与撤销/复制按键按平台并列：Windows 为 `Ctrl+S`/`Ctrl+Z`/`Ctrl+C`，macOS 对应为 `Cmd+S`/`Cmd+Z`/`Cmd+C`；工具名 `apply_edit`、`ask_user`、`submit_review` 不变。

- AI 气泡一律 `SelectableTextBlock` 纯文本原样显示；问答气泡严格只有**复制 / 重新生成**两动作，单会话 SQLite 持久化。进行中 `发送` 切 `停止生成`（流式部分文本保留并标“已停止”、标记不入 `Content`；非流式零文本取消不留空 assistant），生成期间禁止并发发送/编辑/重生成。
- **扩写是原生工具循环 Agent**：修改笔记由模型调 `apply_edit`、提问给选项调 `ask_user`；无写回四按钮、无气泡重生成；纯文本（含列 A/B/C）原样结束，**绝不自动重发纠格式**。`chat.db` 保持 schema **v4**；`tool` 消息落库但不单独成泡；`ToolCallHistorySanitizer` 在 HTTP 序列化前保证 `assistant.tool_calls` 与连续 `role:"tool"` 严格配对；未答卡重启可恢复，直接发消息先补 `skipped/user_replied_directly`。
- `apply_edit` 锁定会话源笔记相对路径，只改缓冲区标 `*` **绝不自动写 `.md`**（单 `UndoStack` 组、批量写入包 `BeginPreviewUpdateBatch`、每次调用一条汇总 tool 消息与一张回执卡；回执撤销只回滚未被用户改动的本次写入，重启后只读）。纯输入会话只发提问工具 `ask_user`。预算/步数/重试上限、30000 字符参数流熔断、编辑/重做截断且默认不回滚已写文档修改等规则见 `ENGINEERING.md` §5。
- 模式下拉只含「AI 扩写」（`auto`，默认）与「AI 审计」（`review`），左侧栏标题为「AI 辅助」。旧 `concept/example/argument/practice` 与历史别名经 `ExpansionModes.Normalize` 归一为 `auto`；`ExpansionSpec` 澄清、三执行模式路由、SimplifiedFull/Full 流程与 `ExpansionVoiceInstruction` 只作用于扩写，跨重启按 `ExecutionMode + ActiveStage` 续跑。
- **AI 审计**：使用独立精简 prompt（不注入 `ExpansionSpec`、正文口吻、扩写结构或扩写路由）与原生 `submit_review`（只在该轮提交一次工具并暂停；首轮全量 `issues`、后续只提交本轮 `negotiating` ID 的新版本，不依赖 `response_format/json_schema`；纯文本原样显示不重发）。状态快照存 `chat_sessions.review_state_json`（保持 schema v4）：稳定 root id 追加版本、保留用户回复与决策历史，`pending/negotiating -> accepted/rejected`；已决定项对模型锁定，仅用户可在详情页改判或自定义回复重开。无「上一步」「撤销决策」或 undo 工具。汇总页分「将应用/不应用」，详情页未发送草稿持久化；停止只取消 HTTP，结束审计把未决项标 `skipped` 且不自动回写。只有显式点击「应用 N 项修改」后才把最新 `accepted` 交给 `apply_edit`（N 为意见数），读最新缓冲区并复用锚点/Undo 组/回执与精确撤销，绝不自动保存 `.md`。编辑器右键「AI 扩写」「AI 审计」在选区（无选区取含未保存改动的全文）自动归档旧会话、切到 AI 辅助建对应模式新会话并立即发送；空文档或正在生成时提示且不破坏当前会话。生成中、扩写未答卡或已有历史时禁止直接切换模式，审计工具阶段除显式回写外本地拒绝 `apply_edit`。
- **参考范围**：扩写参考**仅限当前源笔记其他段落**（`IncludedRelativePaths` 前置过滤 + `GetEffectiveExpansionReferences()` 二次过滤 + 源选区排除），纯输入不检索；QA 仍全库检索。历史**不截断、不做摘要压缩**（超限明确报错），工具循环与内部阶段报文均携带完整配对历史（格式见 `ENGINEERING.md` §5）。
- **上下文拼装、前缀缓存与请求可重建**：system prompt 只放会话内恒定内容（角色、方向、口吻、结构、工具与来源规则），**禁止**写入每轮检索参考、可变 `ExpansionSpec` 快照、审计状态/协商目标、工作流阶段指令或候选正文；这些易变内容冻结到当轮 user 消息的 `ModelContextText`（`chat_messages.model_context_text`，UI 仍只显示 `Content`），无新用户气泡的协商/回写轮或内部阶段则作为**新的尾部 user 消息**追加（绝不改写最后一条历史 user 消息），审计自由追问仍带 `GetReviewTools()` 保持工具 schema 恒定（仅显式回写 `apply_edit` 阶段切换工具集并记 `change`）。所有对话/工具循环/内部阶段请求统一走 `SendRecordedChatAsync`：纯函数 `BuildRequestMessages` 构建 → 追加全量 `ChatRequestHeaderRecord`（存 `chat_sessions.request_headers_json`）→ **`await PersistSessionAsync()` 先落库** → 才调 HTTP；事后可用 `RebuildRecordedRequest` + `MessagesSha256` 对未截断覆盖的历史逐字节重放。`chat.db` 保持 `PRAGMA user_version=4`（沿用幂等补列）。

### UI、快捷键、生命周期与 Markdown 预览（[ENGINEERING.md §3、§5、§8](docs/ENGINEERING.md)）

- 固定暖纸浅色主题、简体中文硬编码；主窗口结构、图标/文字按钮与 Automation Name 规范、不销毁编辑器的侧栏收起/切换、三 Tab 统一设置窗口（名称与默认 Tab 不变、预算组位置、首启引导不放自定义下载源输入框）均以 `ENGINEERING.md` §3 为准。代码主动关闭窗口统一走 `Close()`。
- **原生标题栏**：Windows 保持 `BorderOnly` + 36px 自绘最小/最大/关闭。macOS 在构造时设 `WindowDecorations.Full` + `ExtendClientAreaToDecorationsHint=true` + `ExtendClientAreaTitleBarHeightHint=36`，品牌区左边距 76px，右侧自绘三按钮 `IsVisible=false`（保留在树中）。`WindowState.Maximized` 在 Mac 对应 zoom，绿钮可能进全屏 Space。
- **原生菜单（仅 Mac，M1 精简）**：`Program.BuildAvaloniaApp()` 仅 Mac 配 `MacOSPlatformOptions { DisableDefaultApplicationMenuItems = true }`；`App.Initialize()` 中挂载一次 `NativeMenu.SetMenu(this, BuildMacApplicationMenu(...))`（在 `AvaloniaNativeMenuExporter` 初始化前，事后不另换新 `NativeMenu` 实例）。扁平 6 项（4 项 + 2 分隔符）映射到左上角 Apple 菜单：关于 MyNote、设置…（`Gesture` `Meta+,`）、隐藏 MyNote（`Meta+H`）、退出 MyNote（`Meta+Q`）。只设 `Gesture`/`Click`、不设 `Command`，防双执行。不建带复制粘贴 Gesture 的全局 Edit 菜单，无界面内 XAML `Menu`。退出回调走 `RequestMacQuit()` -> `desktop.TryShutdown(0)` 进统一异步写草稿链，绝不直接调 `desktop.Shutdown()`。Dock 菜单与完整 File/Edit/View 菜单属未做扩展。
- **快捷键并列**：Windows 继续 `Ctrl+S`、`Ctrl+E`（仅 Ctrl 幂等切换）、`Ctrl+B`、`Ctrl+Shift+V`（唯一纯文本粘贴 KeyBinding）与原 `Ctrl+Z`/`Ctrl+Y` 提示。macOS 为 `Cmd+S`、`Cmd+E`、`Cmd+B`、`Cmd+,` 设置、`Cmd+W` 隐藏主窗驻留；纯文本粘贴为 `Cmd+Shift+V` 与 `Cmd+Option+Shift+V` 两条；AvaloniaEdit 内置 `Cmd+C/X/V/A/Z/F` 与 `Cmd+Y` 重做，Mac 另补 `Cmd+Shift+Z` 重做一步，普通 `TextBox` 自带 `Cmd+Z/Cmd+Shift+Z`。文案统一经 `ShortcutText`（Mac 显示 `Cmd+S` 等，Win 显示 `Ctrl+S` 等）；字体 Win `Consolas, Microsoft YaHei UI` 不变，Mac `Menlo, PingFang SC`。
- **Tunnel 与 IME**：`OnWindowKeyDownTunnel` 第一行 `if (e.Key == Key.ImeProcessed) return;` 且不置 `Handled`；第二段 `IsPreviewWebViewKeySource` 命中立即 `return` 不置 `Handled`（预览快捷键只走 `preview.js` 桥 + `HandlePreviewShortcutAsync` 200ms 去重）。Mac tunnel 只认 `Meta`（排除 Control/Alt/Shift），Windows 走 `Control` 分支。新建/重命名/搜索框 Enter/Escape 首行遇 `Key.ImeProcessed` 直接 return 不置 `Handled`。`preview.js` 按 `navigator.platform`/`userAgent` 判 `isMac`：Mac 要 `metaKey && !ctrlKey`、非 Mac 要 `ctrlKey && !metaKey`，均排除 Alt/Shift、忽略 `e.repeat`，只处理 `e/s/b`，不拦 C/V。
- **驻留与退出**：`App` 在 Mac 设 `ShutdownMode.OnExplicitShutdown`（Win `OnMainWindowClose`）。`MainWindow.EvaluateCloseBehavior`：Mac 上用户点原生红钮（`WindowCloseReason.WindowClosing` 且 `IsProgrammatic=false`）或走 `Cmd+W`/`Cmd+H` 隐藏路径时 `e.Cancel=true` 并 `HideMainWindowForMacLifecycle`（主窗 `Hide()`，可见设置窗直接 `Hide()` 不弹脏检查；不弹退出确认、不写退出草稿、不取消下载，内存未保存 Tab 保留）。程序代码主动 `Close()`（含 Headless 旧测试）或 `PersistAndClose` 分支走原路径（取消下载、`ShutdownChatAsync`、`PersistOnExitAsync` 全量草稿后关闭）；`forceExitAfterPersisted`/`ApplicationShutdown`/`OSShutdown` 直接放行。`SettingsWindowService.ShowOrFocus` 对 `_instance` 已 Hide 且 `IsVisible=false` 的实例直接 `Show()+Activate()` 复用，不走 `Close()` 重开。
- **统一退出链**：`Cmd+Q`、Apple 菜单退出与模型门禁的 `TryShutdown(0)` 进入 `App.RequestMacQuit()` / `OnMacShutdownRequested`：首次 `e.Cancel=true` 挂起并合并并发请求，跑 `CompleteMacQuitAsync`：①可见设置窗 `HasUnsavedProfileChanges` 为真则取消本次退出、复位标志、记 Info 并 `FocusForUnresolvedChanges()`，不叠第二个三按钮框；②否则 `await mainWindow.PersistForExitAsync()` 做退出收尾（取消下载、`ShutdownChatAsync`、`PersistOnExitAsync` 全量草稿不清缓存、不写 `.md`）；③复查设置脏状态后 `PrepareForImmediateShutdown()`、置 `_macExitPrepared=true` 并 `desktop.Shutdown(0)`（退出码 0），回到 `Program.Main` 正常释放服务、logger 与锁。Dock 重开订阅 `IActivatableLifetime` 的 `Activated`（`ActivationKind.Reopen`）调 `RestoreMainWindowAfterDockReopen` -> `RestoreHiddenWindow` 对同一主窗实例 `Show()`（最小化改 Normal）并 `Activate()`，绝不 `Close()` 后再 Show。
- **预览平台分支**：`IsPreviewMode` 仅存内存，`TextEditor` 与全局唯一共享 `MarkdownPreviewPresenter` 互斥。**禁止防抖 Timer/打字实时刷新**；保留快照比对、`BeginPreviewUpdateBatch`、`PreviewRenderGate`、Markdig 固定管道（`DisableHtml`、不开 Mathematics）、本地 highlight.js、链接/图片白名单（仅 `notes/` 内 6 种位图）、回环 token/GET/严格 CSP/无 CORS。
  - **Windows 原样**：强制 `AdapterPreference=[WebView2]`（不回退 WebView1）、原生 HWND、`UserDataFolder` 在 `data/webview2/`、`Language="zh-CN"`、依赖系统 WebView2 Runtime、`app` 清单规则如上、缺运行时中文非模态兜底。
  - **macOS 已支持**：`NativeWebView` 默认 `WkWebView` 适配器（不设 `AdapterPreference`，原生 WK 子 `NSView`），默认持久 `WKWebsiteDataStore`（不设 `NonPersistentDataStore` 或自定义 `UserDataFolder`）。`AppleWKWebViewEnvironmentRequestedEventArgs` 设 `UpgradeKnownHostsToHTTPS=false`、`LimitsNavigationsToAppBoundDomains=false` 与 `EnableDevTools=false`，`ScriptHandlerMessageName` 保持默认 `postAvWebViewMessage`。`preview.js` 的 `sendToHost` 优先 `invokeCSharpAction`（Avalonia WK document-start 注入），再回退 `chrome.webview` 与 `webkit.messageHandlers.postAvWebViewMessage`；C# `WebMessageReceived` 收 JSON 字符串，白名单不变。WK 状态机要点：用 `_navigationGeneration` 代次作废旧加载并先完成旧 TCS(false)；外部取消抛 OCE 不弹兜底、15 秒超时才作废代次置 `IsReady=false` 弹兜底，`EnsurePageLoadedAsync` 返回 false 时 ViewModel 不立即二次全量加载；WK 12.1.2 `NavigationCompleted.IsSuccess` 不可信，须跑 `window.mynotePreview` 探针通过才 `HideFallback`；`ProcessTerminated`/`AdapterDestroyed` 弹专属文案不被超时覆盖，前者复用 WebView 重导航、后者标 `_adapterBroken` 下次销毁重建新 `NativeWebView`；`InvokeScript` 异常除 token 取消外捕获 `Exception` 记日志返 null。完整细则见 [docs/ENGINEERING.md §8.8](docs/ENGINEERING.md)。

## 5. 工作纪律与验收

- **先查现状再改**：不擅自回滚用户改动、不顺手修无关缺陷或改宽断言；新逻辑同步配测试（xUnit v3 + Headless + 回环 HTTP）。测试绝不写真实 `~/Library/Application Support/MyNote`。
- **范围外项**（未经用户明确要求不做，完整清单见 [ENGINEERING.md §7](docs/ENGINEERING.md)）：Linux 平台适配；云同步/网盘/多设备同步与同步协议；GUI 自定义数据根目录（`MYNOTE_DATA_DIR` 仅限开发/测试环境变量覆盖）；macOS Keychain 存储（保持 K1 明文 `ApiKey` + 文件权限保护）；运行期外部文件 `FileSystemWatcher` 监听与实时冲突合并；macOS Developer ID 签名、公证、DMG 与 Hardened Runtime 对外分发流程；正文自动保存、分栏/独立 Tab/打字实时预览、AI 气泡 Markdown 渲染、`[[双链]]`/图片插入粘贴、Mermaid/公式/网络图片/SVG、深色主题、多语言、标签/收藏/移动/复制/回收站恢复界面、查询改写、上下文自动压缩、问答多会话、Python 运行时打进 App。
- **三层验收如实区分**：① 自动化测试（本次 Mac 全量非在线 434 通过 + 在线 1 通过已执行）；② 发布产物进程级冒烟（Windows 为历史证据；本次本地 ad-hoc `.app` 在 macOS `27.3.1` 已执行 17/17 断言、三项退出码 4/3/2 及运行前后 `codesign` 验签）；③ 真人视觉/手感/中文输入法与真实收费 API。macOS `15` 真机/VM 与另一台干净无开发环境 Mac 两项验证**按用户明确决定不测、不列入待办**（本机仅在 macOS `27.3.1` 实测，不得写成已在 macOS 15 实测通过）；Windows 回归在本机 macOS 上仍未验证。其余未执行的第③类必须写 **“未验证（待用户手测）”**。详见 `ACCEPTANCE_REPORT.md` §15 与 §21。
- **安全与清理**：日志、报告、提交与 zip/`.app` 不得泄露真实 API Key 或 `Authorization`；仓库只保留根 `models/` 一份基准权重，临时模型副本验收后清理；交付 Windows zip 或 Mac `.app` 前确认不含个人 `notes/`、`config/settings.json`、`data/`、`logs/`、`trash/`。
