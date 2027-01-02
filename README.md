# MyNote

MyNote 是本地优先个人学习笔记工具：Markdown 文件存正文、本地离线 BGE 向量检索（关键词 + 语义搜索），以及基于本地 RAG 的 AI 问答、上下文扩写与多轮协商式 AI 审计。笔记编辑区支持单栏切换只读 Markdown 预览，右键可快速发起 AI 扩写或 AI 审计。

- **Windows x64（正式产品基线，tag `v1.0.0`）**：发布为 .NET 10 自包含便携目录与 zip，目标机器免装 .NET。
- **macOS（本地自用适配分支）**：仅支持 Apple Silicon（`osx-arm64`），最低 **macOS 15.0**；本机打包为 ad-hoc 本地签名 `.app`，供本机自用、不对外分发。当前基线为 commit `d1b941ae1b7cca9ed957713cf4db081f08dde3b1` + 未提交工作区 macOS 适配改动（未 commit、未打新 tag）。本次在 **macOS 27.3.1** 实机验证通过；macOS 15 真机/VM 与另一台干净 Mac 验证**按你的决定不测**。暂不做旧 Windows 数据导入（后续同步功能另行设计）。

## Markdown 预览说明（Windows WebView2 / macOS WKWebView）

- 编辑/预览在笔记 Tab 内单栏切换（非分栏），预览当前编辑器缓冲区（含未保存 `*` 修改）且严格只读；正文只通过手动保存写盘（Windows `Ctrl+S`、macOS `Cmd+S`）。
- 预览支持 GFM 表格、任务列表、删除线、脚注、离线 `highlight.js` 代码高亮（11.13.0，BSD-3-Clause）与「复制代码」、跨段落划选复制（Windows `Ctrl+C`、macOS `Cmd+C`）、`notes/` 内白名单本地图片、`.md` 互链与 `http/https` 外链；网络图片与原始 HTML 默认不加载/不执行，数学公式与 Mermaid 按普通文本/代码原样展示。AI 问答与扩写文本气泡仍用 `SelectableTextBlock` 纯文本原样显示，AI 审计意见使用原生交互卡片。
- **Windows 快捷键与宿主**：编辑器或预览焦点下 `Ctrl+E` 双向切换、`Ctrl+S` 保存、`Ctrl+B` 收起/展开侧栏；`Ctrl+Shift+V` 在编辑器内绑定为纯文本粘贴（预览不占用）。底层为 `Avalonia.Controls.WebView 12.1.2`（`NativeWebView` + WebView2）与 `Markdig 1.3.2`，依赖系统已安装的 **Microsoft Edge WebView2 Runtime**（本应用不捆绑/不自动安装）。用户数据目录在 `data/webview2/`；缺运行时或初始化失败时预览区给出中文非模态提示与「返回编辑」按钮，正文编辑与 `Ctrl+S` 保存、检索等主功能不受影响。
- **macOS 快捷键与宿主**：`Cmd+E` 切换预览、`Cmd+S` 保存、`Cmd+B` 切换侧栏、`Cmd+,` 打开设置、`Cmd+W` 隐藏主窗口驻留 Dock；纯文本粘贴为 `Cmd+Shift+V` 或 `Cmd+Option+Shift+V`，重做额外支持 `Cmd+Shift+Z`。底层使用 `NativeWebView` 默认的 **WKWebView** 适配器（原生 `NSView` 子视图，不设置 `AdapterPreference`），使用默认持久 `WKWebsiteDataStore`（WebKit 网站缓存由系统放在 `~/Library/WebKit` 下，位于数据根和 `.app` 签名包之外，可清理，不是笔记事实源）。
- 两个平台的静态预览资源都内嵌于 `MyNote.dll`，由仅监听 IPv4 `127.0.0.1`、带随机 token 与严格 CSP 的回环服务提供；macOS 的 ATS 只开启本地网络例外 `NSAllowsLocalNetworking`（允许预览页加载回环图片），不开启全局任意 HTTP 加载。详细契约见 [docs/ENGINEERING.md 第 8 节](docs/ENGINEERING.md)。

## 快速运行

### Windows x64

- **Debug 调试运行**：双击根目录 `start-app.cmd`。脚本会编译 Debug 版（`src/MyNote/MyNote.csproj`），把输出目录的 `models` 做成指向仓库根 `models/` 的目录联接（共用同一份模型，不额外占磁盘）并启动 `src/MyNote/bin/Debug/net10.0/win-x64/` 下的 `MyNote.exe`（笔记、配置等数据也写入该输出目录）。若要启动 Release 发布版，执行 `dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote` 后直接运行 `publish/MyNote/MyNote.exe`。
- **便携分发包**：`publish/MyNote-win-x64.zip` 是干净分发包（不含模型与个人数据）。解压到普通可写目录运行 `MyNote.exe`，首次启动按引导下载模型（或手动放入已校验模型后点“重新检查”）。
- 程序的所有数据都放在 **exe 同级目录**：`notes/`（UTF-8 笔记）、`trash/`（已删笔记）、`models/bge-small-zh-v1.5/`、`data/`（索引与会话库、草稿缓存、预览的 `webview2/` 用户数据缓存）、`config/settings.json`（设置与明文 API Key）、`logs/`。请勿放到 `C:\Program Files` 等无写权限目录。 Windows 原生预览所需的源清单为仓库内 `src/MyNote/app.manifest`（`supportedOS` GUID `{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}`），csproj 仅在 `win-x64` RID 下包含它；Mac 不使用该清单，但源文件**不可删除**。

### macOS 本地自用（仅 Apple Silicon）

#### 日常正式使用（本地 ad-hoc 签名包）

在仓库根目录用 Python 打包并安装到本地固定目录：

```bash
python3 tools/package_macos_local.py
# 生成结果位于 publish/macos-arm64-local/MyNote.app
```

产物位于 `publish/macos-arm64-local/MyNote.app`，同目录外部另有摘要文件 `publish/macos-arm64-local/MyNote.app.summary.json`（不属于签名包）。把 `MyNote.app` 拖到 `/Applications`（或其他本地固定可执行目录）后双击运行：

- 数据默认全部写入 **`~/Library/Application Support/MyNote/`**（`notes/`、`trash/`、`models/bge-small-zh-v1.5/`、`data/`、`config/settings.json`、`logs/`），**`.app` 内部不写任何运行数据，ad-hoc 签名密封不会被日常运行破坏**。
- 干净包**不附带模型权重**。首次运行若默认数据根没有模型，会进入内置模型下载引导页，从 ModelScope 等既定源下载并校验 SHA-256。也可以在首次启动前把仓库根已有的 5 个基准模型用硬链接放进默认模型目录（在仓库根执行；仅同卷可用，跨卷把 `ln` 换成 `cp`）：

```bash
dest="$HOME/Library/Application Support/MyNote/models/bge-small-zh-v1.5"
mkdir -p "$dest"
for f in model.onnx vocab.txt config.json tokenizer_config.json special_tokens_map.json; do
  if [ ! -e "$dest/$f" ]; then
    ln "models/bge-small-zh-v1.5/$f" "$dest/$f"
  fi
done
```

`model.onnx` 约 94.85 MB，硬链接不额外占这份磁盘空间；然后启动 App 或点引导页「重新检查」。

#### 日常开发调试（隔离数据）

```bash
./start-app.command              # 默认隔离数据目录
./start-app.command --real-data  # 使用真实默认数据根
```

默认模式下数据写在 `publish/dev-data`，Debug 编译输出在 `publish/dev-bin`，仓库根 `models/` 下 5 个模型以**单文件软链接**链入 `publish/dev-data/models/...`（已存在的非软链接文件不强删不覆盖）。它完全不触碰 `~/Library/Application Support/MyNote`，也不触发默认根模型下载。加上 `./start-app.command --real-data` 会取消 `MYNOTE_DATA_DIR` 环境变量覆盖，直接读写真实默认目录 `~/Library/Application Support/MyNote`；此时仓库根 `models/` 与默认根的模型目录相互独立，需要可按上面命令放硬链接或走内置下载。

### macOS 生命周期速览

- 点窗口左上原生**红钮**（关闭）、按 `Cmd+W` 或用菜单「隐藏 MyNote」（`Cmd+H`）：只隐藏窗口并驻留 Dock，保留内存里的未保存 Tab 和草稿，不退出进程、不取消后台下载。点 **Dock 图标**重新打开主窗口（系统 `Reopen` 事件恢复原窗口实例）。
- 按 **`Cmd+Q`** 或点 Apple 菜单「退出 MyNote」：走统一异步退出收尾（写全量草稿缓存、取消下载、关闭会话与日志，退出码 0）。若设置窗口有未保存修改，会取消本次退出、把设置窗置前提示你处理，不叠弹第二个三按钮对话框。程序本身不因退出 `.md` 草稿弹确认框。

## 构建、测试与打包

### Windows（`win-x64`）

环境：Windows x64，`global.json` 指定 .NET SDK `11.0.100`（`rollForward: latestPatch`）编译 `net10.0`。若 Git Bash 找不到 `dotnet`，先执行 `export PATH="/c/Program Files/dotnet:$PATH"`。

```bash
dotnet restore MyNote.sln
dotnet build MyNote.sln -c Release
dotnet test MyNote.sln -c Release

# 离线环境排除真实联网下载模型的测试
dotnet test MyNote.sln -c Release --filter "Category!=OnlineModelDownload"

# 自包含发布与干净分发 zip
dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote
py tools/package_m6_release.py

# 发布包全流程冒烟（可选，在 %TEMP% 隔离执行）
py tools/smoke_m6_publish.py
```

注意：

- 开发/测试基准模型放在仓库根 `models/bge-small-zh-v1.5/`（已被 Git 忽略）；测试通过 `MYNOTE_TEST_MODEL_DIR` 或该默认目录只读加载，不复制权重到 `bin/`。
- `package_m6_release.py` 会原地清理 `publish/MyNote/` 内的 `notes/`、`trash/`、`data/`、`logs/`、`config/`、`models/` 后再打包，只能在干净 publish 输出上运行，或用 `--publish-dir` / `--zip-path` 指定隔离目录。
- `dotnet test` 默认包含一项联网下载模型用例（`Category=OnlineModelDownload`，会临时移走并恢复基准模型 `model.onnx`）；LLM 相关测试全部使用本机回环服务，不需要真实 API Key。

### macOS 本地自用包（`osx-arm64`）

环境：Apple Silicon Mac、最低目标 macOS `15.0`（本机实测系统为 macOS `27.3.1`）、dotnet SDK `11.0.101`（`global.json` 写 `11.0.100` + `rollForward: latestPatch`），框架 `net10.0`。自带 `/usr/bin/python3` 为 Python `3.9.6`；打包与冒烟脚本仅用标准库，PATH 找不到 `dotnet` 时会自动查找 `/usr/local/share/dotnet/dotnet`。

`MyNote.csproj` 只在命令行未指定 RID 时按操作系统设默认（macOS 为 `osx-arm64`）。SDK 11 下不要对解决方案执行 `dotnet test MyNote.sln -r osx-arm64`（会报 `NETSDK1134`）；`dotnet build MyNote.sln -c Release` 不带 `-r` 已验证通过，测试统一指定测试项目路径。

```bash
# 构建（Release，不带 -r）
dotnet build MyNote.sln -c Release

# 全量非在线测试（含 RequiresModel 的 BGE 基准、向量与检索校准）
dotnet test tests/MyNote.Tests/MyNote.Tests.csproj -c Release --filter "Category!=OnlineModelDownload"

# 无模型快测（跳过 RequiresModel 与 OnlineModelDownload）
dotnet test tests/MyNote.Tests/MyNote.Tests.csproj -c Release --filter "Category!=OnlineModelDownload&Category!=RequiresModel"

# 真实在线模型下载测试（单独执行，访问 ModelScope 并恢复基准目录）
dotnet test tests/MyNote.Tests/MyNote.Tests.csproj -c Release --filter "Category=OnlineModelDownload"

# 生成自包含 ad-hoc 签名本地 MyNote.app
python3 tools/package_macos_local.py

# 进程级冒烟（不传 --app 时脚本会自动在临时目录打包干净包再测）
python3 tools/smoke_macos_local.py --app publish/macos-arm64-local/MyNote.app
```

- 打包脚本在全新临时目录执行 `dotnet publish src/MyNote/MyNote.csproj -c Release -r osx-arm64 --self-contained true -p:UseAppHost=true -o <临时目录>`，把产物平铺进 `.app/Contents/MacOS/`。入口 `Contents/MacOS/MyNote` 是原生 arm64 Mach-O apphost（不是 shell 包装脚本）。universal 动态库签名前用 `lipo -thin arm64` 瘦身并断言只剩 `arm64`；用 `sips` + `iconutil` 由 `AppIcon.png` 生成 `AppIcon.icns`。内部 Mach-O 逐个 `codesign --force --sign -` 签唯一 identifier 后再签主程序和整个 `.app`（不用 `--deep` 签名、不加 `--timestamp` 或 Hardened Runtime），最后做 `codesign --verify --deep --strict` 验签。支持 `--output`、`--configuration`、`--version`、`--bundle-id`、`--keep-publish` 参数。
- 冒烟脚本使用外部 Python 进程拉起本机回环 SSE/非流式 LLM 桩，模型 5 文件硬链接进临时隔离的 `MYNOTE_DATA_DIR`，清除 `DOTNET_ROOT` 并去掉 PATH 里的 dotnet 后直接执行 `.app/Contents/MacOS/MyNote`，覆盖数据根隔离、随包运行时与 ONNX、0600/0700 权限、LLM 请求与 Key 脱敏、笔记新建/搜索/删除、真实 WK 预览与图片加载/JS 桥/复制，以及退出码 4（锁冲突）/3（日志目录不可用）/2（配置根不可用）负向测试。参数支持 `--app`、`--timeout`（默认 180）、`--negative-timeout`（默认 20）、`--negative-only`、`--model-dir`、`--keep-work`；不带 `--keep-work` 会自动清理临时目录。xUnit 测试本身绝不调用这两个 Python 脚本。
- 自检签名与架构可用：

```bash
codesign --verify --deep --strict --verbose=2 publish/macos-arm64-local/MyNote.app
codesign -dv --verbose=4 publish/macos-arm64-local/MyNote.app 2>&1 | grep -E 'Signature|Identifier'
lipo -archs publish/macos-arm64-local/MyNote.app/Contents/MacOS/MyNote
```

## 常见问题（macOS 本地自用）

1. **最低系统版本为什么是 macOS 15，能在 Intel Mac 或 macOS 14/13 跑吗？**
   只支持 `osx-arm64`（Apple Silicon），不支持 Intel。`.app` 的 `LSMinimumSystemVersion` 是 `15.0`：随包 `Microsoft.ML.OnnxRuntime 1.32.0` 的 `libonnxruntime.dylib` 最低构建版本为 `14.0`、`libAvaloniaNative.dylib` 为 `12.0`，但 .NET 10 官方支持矩阵当前列 macOS 15 / 26 / 27，macOS 14 已不在矩阵内，12/13 还涉及重编或降级 ONNX 的额外兼容工作，故明确以 15 为下限。**本次在 macOS 27.3.1 实测通过；macOS 15 与另一台干净 Mac 验证按你的决定不测，不列为待办。**
2. **别人双击这个 `.app` 或从网上下载后为什么提示无法验证开发者？**
   本地 `.app` 是 ad-hoc 本机自用签名，不是 Developer ID 签名，也未做 Apple 公证或 Hardened Runtime。本机直接构建产物没有浏览器 quarantine 属性，所以本机可双击；如果跨机器传输、用网盘下载或经浏览器保存了压缩包，可能带上 `com.apple.quarantine`，可在 Finder 中右键该 App 选择「打开」并按系统提示确认。该包不能承诺在外部电脑上直接过 Gatekeeper；对外分发需另做 Developer ID + 公证。
3. **把 App 拷到 `/Applications` 后数据写在哪？会不会破坏签名？**
   数据固定在 `~/Library/Application Support/MyNote/`（0600 文件权限、0700 目录权限，覆盖根的环境变量不会改调用者根目录权限）。`.app` Bundle 内不写 `notes/`、`data/`、`config/`、`logs/` 或模型，因此运行前后执行 `codesign --verify --deep --strict` 都能通过。若启动报退出码 4，表示已有 MyNote 实例持有同一数据目录的 `data/mynote.lock`（残留锁文件本身不代表占用）；退出码 3 表示 `logs` 被文件占用或不可写，退出码 2 表示根/`config` 目录不可用。
4. **API Key 存在哪里？支持 Keychain 吗？**
   仍按定案 K1 明文存在 `~/Library/Application Support/MyNote/config/settings.json` 的 `ApiKey` 字段（macOS 下文件权限收紧为 `0600`），不上 Keychain，也不做额外的 API Key 加密。不要把含个人数据的整个目录打包发给别人。
5. **HTTPS、代理和本地回环有什么要注意的？**
   App 非沙盒运行，TLS 使用 macOS 系统钥匙串信任（SecTrust），不跳过证书校验；自签 HTTPS 需要先把根证书加入系统钥匙串并信任。LLM 档案的 `ProxyUrl` 留空即直连（`UseProxy=false`，不走 macOS 系统代理或环境代理）；填了 `ProxyUrl` 才走指定代理。模型下载服务保持默认 `HttpClient`（`UseProxy=true`，环境代理优先、其次系统代理）。如果系统代理软件（如 Clash/Surge）开启 PAC/绕过规则，`WKWebView` 访问 `127.0.0.1` 回环的真实表现尚未手测验证，出现异常时可先用直连环境对照排查。
6. **同步和外部文件自动刷新支持吗？**
   本期不做云同步/同步协议、不做旧 Windows 数据导入，也未新增运行期 `FileSystemWatcher` 实时监听。外部程序改动 `.md` 后，现有提示口径仍是启动恢复脏草稿时的落盘字节 SHA-256 比对。未来同步也只设计 `notes/` 内容同步，不同步 `data/*.db`、`models/` 或 `logs/`。

## 文档索引

| 文档 | 内容与适用读者 |
|---|---|
| [AGENTS.md](AGENTS.md) | 给 AI Coding 工具的协作入口：硬约束摘要、平台分支红线、命令与链接 |
| [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) | 产品需求与技术方案定案（笔记/草稿、切片规则 A、检索、模型档案、问答、扩写与 AI 审计，以及 §9.5 平台分支定案） |
| [docs/ENGINEERING.md](docs/ENGINEERING.md) | 现行工程结构、跨模块契约、最新 UI 与平台分支规范、Markdown 单栏预览完整契约（第 8 节，含 §8.8 macOS WK 契约）、范围外清单与测试/发布验收规范 |
| [docs/ACCEPTANCE_REPORT.md](docs/ACCEPTANCE_REPORT.md) | 跨版本累计验收报告（§1～§20 历史证据保留；§21 为本次 macOS 15 arm64 本地自用适配在 macOS 27.3.1 上的实测结果与未验证清单） |

历史里程碑式样书与 M0～M5 过程验收报告已归档清理，需要时从 Git tag `v1.0.0` 查阅。
