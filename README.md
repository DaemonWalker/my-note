# MyNote

Windows x64 本地优先个人学习笔记工具：Markdown 文件存正文、本地离线 BGE 向量检索（关键词 + 语义搜索），以及基于本地 RAG 的 AI 问答与上下文扩写。发布为 .NET 10 自包含便携目录，目标机器免装 .NET。

## 快速运行

- **Debug 调试运行**：双击根目录 `start-app.cmd`。脚本会编译 Debug 版（`src/MyNote/MyNote.csproj`），把输出目录的 `models` 做成指向仓库根 `models/` 的目录联接（共用同一份模型，不额外占磁盘）并启动 `src/MyNote/bin/Debug/net10.0/win-x64/` 下的 `MyNote.exe`（笔记、配置等数据也写入该输出目录）。若要启动 Release 发布版，执行 `dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote` 后直接运行 `publish/MyNote/MyNote.exe`。
- **便携分发包**：`publish/MyNote-win-x64.zip` 是干净分发包（不含模型与个人数据）。解压到普通可写目录运行 `MyNote.exe`，首次启动按引导下载模型（或手动放入已校验模型后点“重新检查”）。
- 程序的所有数据都放在 **exe 同级目录**：`notes/`（UTF-8 笔记）、`trash/`（已删笔记）、`models/bge-small-zh-v1.5/`、`data/`（索引与会话库、草稿缓存）、`config/settings.json`（设置与明文 API Key）、`logs/`。请勿放到 `Program Files` 等无写权限目录。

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
| [docs/ENGINEERING.md](docs/ENGINEERING.md) | 现行工程结构、跨模块契约、最新 UI 规范、V1 不做清单与测试/发布验收规范 |
| [docs/V1_ACCEPTANCE_REPORT.md](docs/V1_ACCEPTANCE_REPORT.md) | V1（tag `v1.0.0`）总验收报告：自动化与冒烟结果、打包核对、未验证/待人工手测清单 |

历史里程碑式样书与 M0～M5 过程验收报告已归档清理，需要时从 Git tag `v1.0.0` 查阅。
