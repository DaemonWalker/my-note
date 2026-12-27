# MyNote

Windows x64 本地优先个人学习笔记工具：Markdown 文件存正文、本地离线 BGE 向量检索（关键词 + 语义搜索），以及基于本地 RAG 的 AI 问答与上下文扩写。笔记编辑区支持单栏切换只读 Markdown 预览（工具栏「预览 / 返回编辑」或 `Ctrl+E`）。发布为 .NET 10 自包含便携目录，目标机器免装 .NET。

## Markdown 预览与 WebView2 说明

- 编辑/预览在笔记 Tab 内单栏切换（非分栏），预览当前编辑器缓冲区（含未保存 `*` 修改）且严格只读；正文仍只通过 `Ctrl+S` 手动保存。
- 预览支持 GFM 表格、任务列表、删除线、脚注、离线 `highlight.js` 代码高亮（11.13.0，BSD-3-Clause）与「复制代码」、跨段落划选 `Ctrl+C` 复制、`notes/` 内白名单本地图片、`.md` 互链与 `http/https` 外链；网络图片与原始 HTML 默认不加载/不执行，数学公式与 Mermaid 按普通文本/代码原样展示。AI 问答与扩写气泡仍用 `SelectableTextBlock` 纯文本原样显示。
- 快捷键：编辑器或预览焦点下 `Ctrl+E` 双向切换、`Ctrl+S` 保存、`Ctrl+B` 收起/展开侧栏；`Ctrl+Shift+V` 在编辑器内绑定为纯文本粘贴（预览不占用）。
- 预览底层使用 `Avalonia.Controls.WebView 12.1.2`（`NativeWebView` + WebView2）与 `Markdig 1.3.2`，依赖系统已安装 **Microsoft Edge WebView2 Runtime**（本应用不捆绑/自动安装 WebView2 Runtime）。若缺运行时或初始化失败，预览区给出中文非模态提示与「返回编辑」按钮，纯文本编辑、`Ctrl+S` 保存、检索等主功能不受影响。
- WebView2 用户数据目录固定在 `data/webview2/`；静态预览资源内嵌于 `MyNote.dll`，通过仅监听 `127.0.0.1`、带随机 token 与严格 CSP 的回环服务提供，不访问外网。详细契约见 [docs/MARKDOWN_PREVIEW_SPEC.md](docs/MARKDOWN_PREVIEW_SPEC.md)。

## 快速运行

- **Debug 调试运行**：双击根目录 `start-app.cmd`。脚本会编译 Debug 版（`src/MyNote/MyNote.csproj`），把输出目录的 `models` 做成指向仓库根 `models/` 的目录联接（共用同一份模型，不额外占磁盘）并启动 `src/MyNote/bin/Debug/net10.0/win-x64/` 下的 `MyNote.exe`（笔记、配置等数据也写入该输出目录）。若要启动 Release 发布版，执行 `dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote` 后直接运行 `publish/MyNote/MyNote.exe`。
- **便携分发包**：`publish/MyNote-win-x64.zip` 是干净分发包（不含模型与个人数据）。解压到普通可写目录运行 `MyNote.exe`，首次启动按引导下载模型（或手动放入已校验模型后点“重新检查”）。
- 程序的所有数据都放在 **exe 同级目录**：`notes/`（UTF-8 笔记）、`trash/`（已删笔记）、`models/bge-small-zh-v1.5/`、`data/`（索引与会话库、草稿缓存、预览的 `webview2/` 用户数据缓存）、`config/settings.json`（设置与明文 API Key）、`logs/`。请勿放到 `Program Files` 等无写权限目录。

## 构建、测试与打包

环境：Windows x64，`global.json` 固定 .NET SDK `11.0.100`（`rollForward: latestPatch`）编译 `net10.0`。若 Git Bash 找不到 `dotnet`，先执行 `export PATH="/c/Program Files/dotnet:$PATH"`。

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
- `package_m6_release.py` 会清理 `publish/MyNote/` 内的运行时数据子目录后再打包，请勿在用户数据目录上运行。
- `dotnet test` 默认包含一项联网下载模型用例（会临时移走并恢复基准模型 `model.onnx`）；LLM 相关测试全部使用本机回环服务，不需要真实 API Key。

## 文档索引

| 文档 | 内容与适用读者 |
|---|---|
| [AGENTS.md](AGENTS.md) | 给 AI Coding 工具的协作入口：硬约束摘要、易错边界、命令与链接 |
| [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) | 产品需求与技术方案定案（笔记/草稿、切片规则 A、检索、模型档案、问答与扩写） |
| [docs/ENGINEERING.md](docs/ENGINEERING.md) | 现行工程结构、跨模块契约、最新 UI 规范、范围外清单与测试/发布验收规范 |
| [docs/MARKDOWN_PREVIEW_SPEC.md](docs/MARKDOWN_PREVIEW_SPEC.md) | Post-V1 笔记单栏 Markdown 预览定稿规格、原型核实结论、安全契约与验收边界 |
| [docs/V1_ACCEPTANCE_REPORT.md](docs/V1_ACCEPTANCE_REPORT.md) | V1（tag `v1.0.0`）总验收报告：自动化与冒烟结果、打包核对、未验证/待人工手测清单 |

历史里程碑式样书与 M0～M5 过程验收报告已归档清理，需要时从 Git tag `v1.0.0` 查阅。
