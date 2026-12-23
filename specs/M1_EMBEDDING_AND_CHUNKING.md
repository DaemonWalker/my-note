# M1 式样书：Embedding、模型下载与规则 A 切片

## 1. 目标

交付完全离线的 BGE 中文向量能力、可校验和续传的模型下载引导，以及严格符合 5.8 的切片器。用固定基准证明 Token IDs 完全一致、向量余弦相似度大于 0.999。

对应计划：M1-1～M1-4。需求依据：2.1、2.5、5.8、6/P2-1、8、9.1、9.2.6。

## 2. 前置条件与边界

- M0 的应用路径、日志、外壳、发布和测试已通过。
- 本里程碑只把下载引导接入应用启动；主界面仍可使用占位编辑页。
- 不实现 SQLite 索引、搜索 UI、问答或扩写。
- 不为“方便测试”加入 INT8、云端 Embedding、在线更新模型或 Python 运行时。
- 生产模型目录为 exe 下 `models/bge-small-zh-v1.5/`；开发与测试唯一长期基准模型目录固定为仓库根 `models/bge-small-zh-v1.5/`（M0 `.gitignore` 已按 `/models/` 整目录忽略）。
- 下载服务通过参数/DI 接收目标模型目录：生产启动传 `AppPaths.EmbeddingModelDirectory`，正式模型下载测试与基准生成统一传开发基准目录。禁止通过 `dotnet run`（exe 位于 bin）触发正式模型下载，也禁止把模型复制到测试输出目录长期保留。发布冒烟如临时放入模型，冒烟完成后清理该临时副本，长期只保留开发基准目录那一份。

## 3. M1-1 模型清单与下载服务

### 3.1 固定清单

模型目录：`models/bge-small-zh-v1.5/`。至少管理：

| 本地文件 | 远端相对路径 | 校验 |
|---|---|---|
| `model.onnx` | `onnx/model.onnx` | 94,851,877 字节；SHA-256 `69a0b846f4f116b5e6aabf9546ea6754d02264f3211a13a1bd69b31b8040749a` |
| `vocab.txt` | `vocab.txt` | 109,540 字节；SHA-256 `45bbac6b341c319adc98a532532882e91a9cefc0329aa57bac9ae761c27b291c` |
| `tokenizer_config.json` | 同名 | M1 下载小文件实测后写死大小与 SHA-256 |
| `special_tokens_map.json` | 同名 | 同上 |
| `config.json` | 同名 | 同上 |

小文件哈希必须记录实际来源和实测值，不能用网络请求每次动态获取“期望值”。写死 3 个小 JSON 常量前，必须实际核对 ModelScope 与 hf-mirror 两个源对应文件**逐字节完全一致**（大小与 SHA-256 均相同）；若发现分支内容不一致，需将下载 URL 固定到上游不可变 commit revision 后重新取双源一致值。运行 App 的清单与启动检查文件集一致。

默认源顺序：

1. `https://modelscope.cn/models/Xenova/bge-small-zh-v1.5/resolve/master/`（若固定到不可变 revision，主备 URL 同步更新为对应 revision 路径）
2. `https://hf-mirror.com/Xenova/bge-small-zh-v1.5/resolve/main/`
3. 用户自定义源读取统一 `ISettingsStore.CustomModelDownloadBaseUrl`（在 M0 已定义）：它是**下载根地址**，必须按表中“远端相对路径”拼接（例如 `<root>/onnx/model.onnx`、`<root>/vocab.txt`），去末尾 `/` 后拼接；自定义源同样严格按内置大小/SHA-256 校验。

### 3.2 完整性检查

- 对每个文件先检查存在性、精确长度，再流式计算 SHA-256；不一次性把 95 MB 文件读入内存。
- 检查在后台执行并支持取消；结果返回逐文件状态：通过、缺失、大小不符、哈希不符。
- 已齐全且全部通过时只返回成功，不发任何网络请求。
- 只补下载未通过项；通过文件不重下、不联网检查更新。

### 3.3 下载状态与原子性

- 下载到同目录临时文件，成功后替换目标；正式文件不得在下载中途被视为可用。
- 仅 `model.onnx` 使用 `.part` 断点状态；小文件失败直接整文件重下。
- 大文件续传发送 `Range: bytes=<已有字节数>-`：
  - 返回 206 且范围起点正确，追加写入；
  - 返回 200，说明忽略 Range，必须从头覆盖临时文件；
  - `.part` 已超过期望大小或服务端范围无效，丢弃临时文件后整下；
  - 完成后必须再次校验总长度和 SHA-256，续传成功状态不能替代校验。
- 默认源失败自动尝试下一源，并保留错误上下文；用户点击重试可重新执行缺失项流程。
- 实时报告当前文件、已完成字节、总字节、总进度、百分比和速度；速度用实际时间窗口计算。
- 网络、磁盘和校验异常转为可读中文状态，同时把技术细节写日志。
- 下载服务与 UI 解耦，可取消，退出时清理请求而不留下被误认作正式文件的半成品。

### 3.4 验收

- 开发环境网络不受限，正式模型通过默认源顺序下载并落盘复用；下载完成后以本地校验和复用规则保证齐全时不重下。
- 用 fake HTTP 服务器测试：200 整下、206 追加、Range 被忽略、损坏内容、长度不符、主源失败切备用、取消和重试。
- 正确文件齐全时以“零请求”fake 源证明不联网。
- 实际下载后的五个文件全部通过本地大小/SHA-256 检查。

## 4. M1-2 首启阻塞下载引导

### 4.1 启动流程

```text
启动 → 创建目录/日志 → 后台检查本地模型
  ├─ 全部通过 → 主界面
  └─ 缺失/损坏 → 阻塞下载引导页
                    ├─ 自动/用户开始补齐缺失文件
                    ├─ 重试 / 重新检查 / 退出
                    └─ 全部校验通过 → 自动进入主界面
```

- 检查期间显示明确状态，不能先进入主界面再因模型缺失让功能崩溃。
- 引导页显示模型目录完整路径、手动放置说明、进度条、百分比、速度、当前文件和错误。
- `重新检查` 只执行本地完整性检查；通过直接进入主界面，不联网。
- `退出` 正常终止应用并取消下载。
- 下载成功和最后一次校验完成后才自动切换；坏文件不会被标记完成。
- 引导页使用 M0 固定主题，所有文案简体中文。**引导页不提供自定义模型下载源输入框**（用户已确认默认 ModelScope → hf-mirror 双源满足首启需求）；自定义下载根地址统一在 M0 建好的设置页中配置并持久化到 `ISettingsStore`。

### 4.2 场景验收

1. 模型目录为空：启动进入引导，下载完成后进入主界面。
2. 放入损坏 `model.onnx`：只补模型，其他正确小文件不重下。
3. 手动放齐正确文件：启动或点重新检查直接通过，网络层零调用。
4. 下载中退出：应用退出，无后台进程继续写文件。
5. 主源失败：自动进入备用源并显示状态；避免为测此场景重复下载真实大文件，用 fake 服务验证。

## 5. M1-3 BGE 分词、ONNX 与离线基准

### 5.1 分词与编码

使用：

```csharp
BertTokenizer.Create(
    vocabPath,
    new BertOptions { LowerCaseBeforeTokenization = false });
```

- 初始化读取 `tokenizer_config.json` 核对并显式配置/断言：`do_lower_case=false` 对应 `LowerCaseBeforeTokenization=false`；`ApplyBasicTokenization=true`、CJK 单字处理、`RemoveNonSpacingMarks`（对应 HF `strip_accents`）和 `[CLS]/[SEP]/[UNK]/[PAD]` 名与 ID 一致。若 `BertOptions` 初始化默认值与 HF 不符，必须显式赋值纠正并在报告中记录。
- **编码 API 调用约定（防止重载误用）**：
  - 禁止用 `EncodeToIds(text, false, false)` 表达“不加特殊 Token”——该签名第二、三参数是 `considerPreTokenization`、`considerNormalization`。统一使用带 `addSpecialTokens` 命名参数的重载，或先 `Encode` 得到 `TokenizerResult` 后明确处理特殊 Token（并在报告中记录所选真实签名）。
  - 计长接口（供 80/350/450/50 使用）一律以 `addSpecialTokens: false` 计正文/前缀 Token 数；最终 ONNX 编码由 token IDs 显式拼 `[CLS]` + 内容 IDs + `[SEP]`，同时生成全 1 `attention_mask` 与全 0 `token_type_ids`（若模型 metadata 无 `token_type_ids` 按实际输入处理并记录），保证总长 ≤512。
  - 字符截断映射优先用 `EncodeToIds(text, maxTokenCount, addSpecialTokens: false, out _, out charsConsumed)` 按 `text[..charsConsumed]` 切原字符串；若用 `TokenizerResult`，使用 `OffsetsMappedToOriginalString` 映射原文。禁止 `Decode` 回字符串再重新分词充当原文偏移。
- 初始化读取 `InferenceSession.InputMetadata`，核对 `input_ids`、`attention_mask`、`token_type_ids` 的名称、形状和类型。
- 同一编码组件供切片计长和正式推理使用；提供 `EncodeDocument(string)` 与 `EncodeQuery(string)` 两个明确入口，仅查询入口在句首加 `为这个句子生成表示以用于检索相关文章：`，文档侧不加查询前缀。

### 5.2 推理与向量

- 输入三个 ONNX 张量，输出读取 `last_hidden_state`。
- 取第 0 个位置 `[CLS]` 的 512 维向量；禁止改用 `pooler_output` 或 mean pooling。
- 对 512 维 float32 向量做 L2 归一化；零范数等异常情况明确失败。
- 提供文档编码与查询编码两个明确入口，避免调用方忘记前缀。
- 会话配置以后台 CPU 推理不阻塞 UI 为目标；如底层会话非线程安全，在基础设施内串行化，不能依赖 UI 调用方自行加锁。
- 返回独立向量数据，避免后续内部缓冲复用修改已返回结果。

### 5.3 开发期基准生成

建立 `tools/generate_baseline.py`，只用于开发期：

- 隔离环境只安装 `onnxruntime` 和 HuggingFace `tokenizers`，不安装 torch/transformers。
- `tokenizer.json` 放 `tools/baseline_assets/`（本地已有可用副本直接复用）；ONNX 权重只读开发基准目录 `<仓库根>/models/bge-small-zh-v1.5/model.onnx`，不复制权重。
- 固定约 20 条中英文句子，必须包含 `SQLite`、`WAL`、`BertTokenizer`、大写/驼峰缩写、中文混排、代码符号和长句。**常规用例必须保证加查询前缀且含 `[CLS]/[SEP]` 后总长 <512**；另设 2～3 条显式 >512 截断用例，Python `tokenizer` 与 C# 编码都显式使用同一最大长度（512）和截断方向，比较截断后的 `input_ids`。
- 脚本记录 `tokenizer.json` 的 normalizer/post_processor/truncation 摘要，并核对 `strip_accents` 等与 C# `BertOptions` 一致；每句覆盖查询前缀开/关两种输入，记录文本、是否查询、含特殊 Token 的最终 `input_ids`、mask/type IDs、512 维参考向量、模型 SHA-256。
- Python 同样取 CLS + L2 归一化；输出 `tests/MyNote.Tests/Fixtures/bge_baseline.json`。
- 发布项目不得引用 tools、Python 环境或基准生成脚本。

### 5.4 C# 基准测试

- 测试模型目录统一从只读环境变量 `MYNOTE_TEST_MODEL_DIR` 解析，未设置时取仓库根 `models/bge-small-zh-v1.5/`（通过测试程序集向上定位 `MyNote.sln` 所在目录确定仓库根）；只读模型、vocab 和 JSON，**绝不从测试输出 bin 目录取模型、不复制模型进 bin、不联网、不启动 Python**。M1 正式模型下载测试直接把下载目标设为该开发基准目录。
- 对全部基准项断言 C# `input_ids` 与 JSON 完全一致。
- 对 C# 输出向量与参考向量计算余弦，逐项 `> 0.999`，并输出最小值和失败句。
- 同时覆盖 query 前缀有无两组；另断言查询与文档路径的前缀行为不同且正确。
- 验收运行必须实际执行模型测试；若模型缺失，不得把“跳过”写成通过。普通无模型环境可将此测试明确分类，但 M1 完成证据必须包含本机实测结果。

## 6. M1-4 规则 A 切片器

### 6.1 输出契约

每个最终片段至少包含：

```text
Text              完整片段正文原文
StartOffset       相对原 .md 字符串的起始字符偏移（含）
EndOffset         结束字符偏移（不含）
HeadingPath       所属标题路径元数据
ContentHash       仅 Text 原文 UTF-8 字节的 SHA-256
EmbeddingInput    笔记标题 + 截断后的标题路径 + Text 的向量输入
```

所有偏移必须满足 `document.Substring(StartOffset, EndOffset - StartOffset) == Text`。不得把标题前缀写入正文或偏移。

### 6.2 解析与分组算法

1. 保留原始换行并跟踪代码围栏状态：围栏外符合 ATX Markdown 形式的标题行（`#{1,6}` 后空格/行尾）逐行识别，只更新标题层级、不成为正文片段；即使标题与相邻段落之间没有空行（如 `正文\n# 标题\n下一段`），也必须先剥离标题行再将其余连续非空行按空行边界切自然段，不能把标题混进 `Text`。正文单元记录精确原始字符范围。
2. 标题路径按层级维护并以 ` > ` 连接；较低层级时移除旧深层路径，同级替换，层级回跳正确；代码围栏内形似标题的文本不更新路径。
3. 标题行本身、纯空白内容不产生向量片段；标题下没有正文时允许无片段。
4. 只在完全相同标题小节范围内按原顺序处理正文，绝不跨标题路径合并。
5. 对超过 450 Token（不含特殊 Token）的单段先按自然边界（句号、分号、换行、列表项等）二次拆分，选择不超过 450 Token 的最长连续原文范围；无可用边界时用 `EncodeToIds(..., maxTokenCount: 450, addSpecialTokens: false, out _, out charsConsumed)` 得到字符消费位置，切片范围在原段内推进 `charsConsumed`（若 `charsConsumed == 0` 则明确报错防死循环）。所有拆分子片都通过收缩首尾空白保持 `Substring(StartOffset, EndOffset-StartOffset) == Text`，自然边界标点计入所在片段、不丢弃非空白原文字符。
6. 同一小节短段采用贪心合并：当前组正文不足 80 Token 时尝试并入下一单元；若合并后的完整正文超过 350 Token，则拒绝合并并输出当前组；否则保留原段落间文本合并，重复直到达到 80 或没有下一单元。
7. 任何最终正文均不得超过 450 Token；相邻片段不添加重叠 Token，不回拷相邻正文。
8. 合并组以最终完整正文为一个切片/哈希单元，不按组内段落分别计算哈希。

自然边界和 Token 回映射是工程实现细节，但必须确定、可重复并有测试，不能随机或用字符数代替 Token 数。

### 6.3 向量输入构造

精确顺序：

```text
{笔记标题}\n{上级标题路径}\n{片段正文}
```

- 笔记标题为文件名去掉 `.md`；`HeadingPath` 固定为用 ` > ` 连接所属各级 Markdown 标题文本（含 H1 等文档内标题，**不含**文件名笔记标题，例如 `第一章 > 基本概念`）。无上级标题路径时省略该行，格式为 `{笔记标题}\n{片段正文}`，避免多余空行。
- 标题前缀为去掉末尾正文后的完整前缀文本（笔记标题与标题路径）；最多 **50 Token（不含特殊 Token，`addSpecialTokens: false`）**。超长时用带 `out charsConsumed` 的编码重载截取前缀原字符串的前 `charsConsumed` 个字符，使最终 `EmbeddingInput` 字符串重新编码后前缀仍 ≤50 Token（单测显式断言）。
- 正文最多 **450 Token（不含特殊 Token）**；最终 `EmbeddingInput` 编码加 `[CLS]/[SEP]` 后总长度必须 ≤512，并提供返回最终 token IDs 供 ONNX 输入的接口。
- 哈希只针对 `Text` 原文 UTF-8 字节做 SHA-256，不能包含文件名、标题路径、查询前缀或特殊 Token。
- 相同正文在不同标题/文件中的哈希相同；`EmbeddingInput` 可不同，向量复用所需元数据更新由 M3 完成。

### 6.4 必测用例

- 无标题、只有标题、空文档；
- 多级嵌套、同级替换、标题层级回跳；
- 代码围栏内 `#` 不误判；
- 连续短段合并到至少 80；一次并入会超过 350 时拒绝；
- 两个相邻小节即使都很短也不合并；
- 超长有标点按自然边界拆，无标点按 Token 硬截断；
- 中英文混排、代码、组合字符的 Token 精确计数；
- 每个片段 450/50/512 上限与 0 重叠；
- 所有片段偏移切回原文完全一致；
- 同正文改标题后哈希不变、向量输入改变；
- Windows `CRLF` 与 `LF` 文档均不破坏正文和偏移。

## 7. 标准验证命令与完成证据

```bash
dotnet build MyNote.sln -c Debug
dotnet test MyNote.sln -c Debug
dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote
```

另外实际启动发布 exe，验证模型齐全时秒进主界面、缺失时阻塞引导：用脚本在发布 exe 同级临时放入已校验模型验证齐全分支（若复制模型，测完立即删除该临时副本；也可使用同卷硬链接并在测完删除链接），缺失分支使用独立临时隔离目录验证，绝不动仓库根唯一开发基准模型。

M1 完成证据必须写入 **`specs/verification/M1_REPORT.md`** 并提交 Git 里程碑：

- 五个文件的实测大小/哈希清单、ModelScope 与 hf-mirror 小文件字节一致性核对记录，以及唯一开发基准模型目录的绝对路径；
- 下载 fake 服务测试与实际下载结果（证明正式权重下载落在开发基准目录而非 bin）；
- 基准句数量、Token ID 一致性、最小向量余弦值及 `strip_accents`/截断参数核对结果；
- 切片用例覆盖（含无空行相邻标题、450 硬截断 `charsConsumed`、前缀 50 截断后 `EmbeddingInput` 重编码上限）和全部 Token/偏移断言结果；
- 明确确认 App/测试运行未调用 Python、测试未复制模型进 bin、长期只保留一份开发基准模型。
