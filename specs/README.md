# MyNote V1 里程碑实施式样书

## 1. 用途与使用方式

本目录把 `IMPLEMENTATION_PLAN.md` 的 M0～M6 拆成可由 AI Coding 工具逐个执行的实施式样书。当前仓库尚未开始编码；实际代码、项目文件与测试均从 M0 开始建立。

执行每个里程碑时，AI 必须依次阅读：

1. `NOTE_V1_REQUIREMENTS.md` 中与该里程碑相关的定案章节；
2. `IMPLEMENTATION_PLAN.md` 中对应里程碑；
3. 本目录对应式样书；
4. 当前代码与测试，确认前序里程碑的真实交付状态。

本组式样书用于消除实施歧义、规定交付边界和验收证据。需求事实仍以 `NOTE_V1_REQUIREMENTS.md` 正文定案为准，技术口径以该文档第 9 节为准；不得借式样书新增产品功能。

## 2. 文件索引

| 里程碑 | 式样书 | 核心交付 | 前序依赖 |
|---|---|---|---|
| M0 | `M0_PROJECT_SKELETON.md` | 可构建、可自包含发布的 Avalonia 桌面骨架，编辑器与主题冒烟 | 无 |
| M1 | `M1_EMBEDDING_AND_CHUNKING.md` | 模型下载引导、BGE 推理、离线基准、规则 A 切片器 | M0 |
| M2 | `M2_NOTES_AND_EDITOR.md` | 笔记管理、多 Tab、手动保存、草稿恢复、格式化工具栏 | M0；索引事件由 M3 消费 |
| M3 | `M3_INDEX_AND_SEARCH.md` | SQLite 增量索引、后台队列、关键词/语义搜索、检索设置 | M1、M2 |
| M4 | `M4_PROFILES_AND_LLM_CLIENT.md` | 模型档案设置、HTTP/SSE 客户端、超时/取消/连接测试 | M0；复用 M0/M1 建立的统一设置存储，与 M3 扩展设置可并行 |
| M5 | `M5_CHAT_AND_EXPANSION.md` | AI 问答、上下文扩写、多轮持久化、精准写回 | M2、M3、M4 |
| M6 | `M6_INTEGRATION_AND_RELEASE.md` | 设置整合、全量回归、Windows 便携包与干净环境验收 | M0～M5 |

依赖表示可开始集成的最小条件，不表示可以跳过前序验收。M4 的独立 HTTP/SSE 逻辑可与 M3 并行开发，但 M5 必须等两边验收完成。

## 3. 全局不可变约束

- 仅支持 Windows x64；目标框架 `net10.0`；`global.json` 固定本机 SDK `11.0.100`。
- 发布必须是 .NET 10 自包含 `win-x64` 文件夹，目标机器无需安装 .NET。
- 固定 Avalonia `12.2.2`、AvaloniaEdit `12.0.0`；其余包在建立项目时核对稳定版并锁精确版本。
- 所有程序读写数据位于 exe 所在目录下的 `notes/`、`trash/`、`models/`、`data/`、`config/`、`logs/`，不开放自定义数据根目录。
- 笔记正文事实来源是 UTF-8 `.md` 文件；SQLite 只保存索引、状态、会话等衍生或应用数据。
- 正文只手动保存；草稿缓存可以防抖自动保存，两者必须严格区分。
- 本地向量使用 FP32 `bge-small-zh-v1.5`、BertTokenizer、ONNX、CLS 池化和 L2 归一化。
- LLM 请求使用 `HttpClient` + `System.Text.Json` + 手写 SSE，不引入 OpenAI 官方 SDK。
- 编辑器和 AI 气泡均为纯文本；不引入 Markdown 渲染库或 WebView。
- 固定 Solarized Light 主题、48px 图标活动栏、简体中文硬编码界面。
- App 运行、发布和测试执行均不依赖 Python；Python 只允许用于开发期一次性生成基准 JSON。
- 开发环境网络不受限，可正常执行 NuGet restore、模型文件与开发期依赖下载；本地模型齐全且校验通过后复用已有文件，不联网检查更新。

完整不做项以 `IMPLEMENTATION_PLAN.md` 第 1 节为准。每个里程碑完成后都应检查是否误加越界入口。

## 4. 约定工程结构与跨模块公共契约

以下为跨里程碑共同引用的目标结构。可按实际职责增加内部文件，但不得改变交付边界。

```text
MyNote.sln
global.json
.gitignore
src/MyNote/
  MyNote.csproj
  App.axaml / App.axaml.cs
  Program.cs
  Infrastructure/       AppPaths、日志、原子文件、通用异步支持
  Models/               笔记、档案、聊天、检索等数据模型
  Services/             文件、索引、推理、下载、HTTP 等领域服务
  ViewModels/           编译绑定 ViewModel
  Views/                AXAML 视图
  Themes/               Solarized Light 资源
  Assets/               矢量图标
tests/MyNote.Tests/
  MyNote.Tests.csproj
  Fixtures/             离线基准、校准集与测试数据
  ...                   与 src 职责对应的测试
tools/
  generate_baseline.py       仅开发期使用，M1 建立，不被 App/测试调用
specs/verification/
  M0_REPORT.md ... M6_REPORT.md  各里程碑持久化验收证据与 API 清单
```

跨模块统一契约：

- **Git 与证据**：M0-1 若工作区尚非 Git 仓库则执行 `git init`（并配好 `.gitignore` 后再做基线提交）；每个里程碑完成验收后提交对应里程碑代码与 `specs/verification/Mx_REPORT.md`。前序验收证据以该文件、Git 记录、当前代码和测试为准，不以历史聊天回复为准。
- **生产与开发模型路径分离**：生产 AppPaths 仍严格为 exe 同级 `models/bge-small-zh-v1.5/`。仓库根 `models/bge-small-zh-v1.5/` 是唯一长期保留的开发/测试基准模型目录（根目录 `/models/` 整目录加入 `.gitignore`）；测试通过只读环境变量 `MYNOTE_TEST_MODEL_DIR` 或仓库根 `models/bge-small-zh-v1.5/` 解析，禁止把 `model.onnx` 复制进 `bin/` 或测试输出目录。正式模型下载测试以开发基准目录为目标；`dotnet run`（exe 位于 bin）或发布冒烟临时目录产生的临时模型副本在验收后清理。
- **主布局与设置入口**：主窗口固定为 `[48px 活动栏][左侧三视图面板][常驻编辑器工作区：工具栏+Tab+TextEditor]`，底部横贯状态栏。切换左侧三视图不销毁或卸载编辑器工作区。“当前激活编辑器 Tab”指工作区最近激活的笔记 Tab，焦点在侧栏/输入框时不丢失。主窗口右上角提供 `设置` 按钮与全局激活档案下拉；设置入口打开同一个设置页容器。
- **统一设置存储**：M0/M1 建立 `ISettingsStore` 与原子持久化的 `config/settings.json` 初版 schema（至少含 Top-K、相似度阈值及启用标志、自定义模型下载根地址，预留档案字段）；M3/M4 扩展并复用同一实例和文件，不得另建互不感知的设置文件。自定义模型下载源只在设置页提供输入入口，M1 阻塞下载引导页不增加该输入框。
- **消息重生成范围**：问答 AI 气泡严格保留 `复制` / `重新生成` 两按钮，重新生成删除目标回复及其后全部消息；扩写 AI 气泡严格保留三个写回/复制按钮，不新增第四个气泡按钮，扩写重发通过消息 `编辑` 或追问完成（原需求 9.2.2 中泛指的重生成表述按此边界落实）。

公共接口应采用依赖注入便于 fake/回环服务器测试。UI 线程只处理界面状态和轻量操作；文件扫描、哈希、模型校验、ONNX 推理、向量扫描和网络 I/O 不得阻塞 UI。

## 5. AI 执行协议

对每个里程碑，AI 按以下顺序工作：

1. **核对前置条件**：读取 `specs/verification/` 中前序报告、Git 记录并运行相关测试确认真实状态；如有未通过项，先说明阻塞，不假装依赖已完成。
2. **只实施当前范围**：临时占位必须标明并由后续里程碑替换，不能留下无所有者的半成品。
3. **保持定案参数**：阈值、路径、按钮、消息按钮数、保存和清理时机不得自行改写。
4. **同步实施与测试**：项目已有测试体系后，新增逻辑必须增加对应测试；不能只写无法验证的实现。
5. **执行标准命令**：至少运行式样书要求的 restore/build/test/publish 或专项测试。
6. **分层真实场景验收**：区分①自动化 Headless/单元/集成测试，②可重复执行的发布 exe 进程启动/目录/日志/退出码冒烟脚本，③鼠标划选、视觉布局等人工手测项。AI 未实际执行的第③类项目必须标“未验证（待用户手测）”，不得写成已手测通过。
7. **落盘验收记录**：写入 `specs/verification/Mx_REPORT.md`，列出完成项、运行命令与原始结果摘要、自动化证据、发布冒烟结果、手测状态、未完成/未验证项、生成文件；M0/M2/M5 相关编辑器 API 签名清单也写入报告。实施回复同步给出摘要，并按仓库流程提交里程碑基线。
8. **清理副产物**：长期保留开发基准模型一份；清理 bin/发布测试目录中的临时模型副本、临时测试笔记、临时日志和测试输出，不删除用户原有数据。

任何因环境而未能执行的验收必须明确写“未验证”及原因，不得以单元测试通过替代真实发布或 UI 验收。

## 6. 每个里程碑的统一完成定义

只有同时满足以下条件才可标记完成：

- 范围内所有子任务已实现，主流程可运行；
- 定案边界和“不做项”检查通过；
- 对应自动化测试通过，且无因本次改动造成的新失败；
- 式样书列出的专项场景已实测；
- 前序里程碑相关测试未回归；
- 文档中引用的类型、路径、命令与实际产物一致；
- `specs/verification/Mx_REPORT.md` 已完整落盘，未执行手测如实标未验证，里程碑代码与报告已形成 Git 提交；
- 无遗留阻塞缺陷；与当前里程碑无关的既有问题单独报告，不顺手扩大修改范围。

## 7. 建议派发提示

```text
请阅读 NOTE_V1_REQUIREMENTS.md、IMPLEMENTATION_PLAN.md、specs/README.md，
然后只执行 specs/MX_....md。先检查前序里程碑和真实代码状态，再按式样书实施。
不要重新询问已定案需求，不要实施后续里程碑功能，不要扩大 V1 范围。
完成后运行式样书规定的构建、测试和真实场景验收，将证据写入 specs/verification/MX_REPORT.md 并逐项报告未验证项。
```
