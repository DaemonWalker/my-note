# M4 验收报告：模型配置档案与 LLM HTTP/SSE 客户端

日期：2026-12-24（模型与思考参数预设核对日期按要求固定为 `2026-12-23` 快照常量）
基线：M0 `0e88793`、M1 `c92d625`、M2 `8befb8a`、M3 `a058050` 已完成，M4 开始前 `git status` 干净。

## 1. 范围与边界核对

- 本次只实现 M4-1（档案模型与复用 `ISettingsStore` 的 `config/settings.json` 持久化）、M4-2（嵌入 M0 既有统一 `SettingsWindow` 的档案分区与主窗口右上角激活档案下拉）、M4-3（`HttpClient` + `System.Text.Json` JsonNode + 手写 SSE 的 `ChatClient`、`测试连接`）。
- 未在左侧 AI 问答 / 扩写面板添加 M5 聊天业务或“停止生成”按钮（保留 M0/M3 既有占位原样）。
- 预制厂商只有 `DeepSeek`、`月之暗面（Kimi）`、`自定义`（`Custom`）；自定义厂商类型不新增第五种。没有 `/models` 拉取按钮，不自动盲测参数支持表。
- 未引入 OpenAI 官方 SDK；新增 NuGet 包为 0；App 运行、测试、发布冒烟全程零 Python。
- 自动化测试与发布冒烟全部使用进程内 C# `TcpListener` / PowerShell `System.Net.HttpListener` 回环服务，**未调用任何真实 DeepSeek/Kimi 收费 API**（真实收费 API 未调用）。

## 2. 标准命令与自动化测试结果

执行环境：Windows，SDK 解析为 `11.0.101`（`global.json` 目标 11.0.100），`export PATH="/c/Program Files/dotnet:$PATH"`。

```bash
dotnet restore MyNote.sln
# 所有项目均是最新的，无法还原。
dotnet build MyNote.sln -c Debug
# 已成功生成。 0 个警告 0 个错误
dotnet test MyNote.sln -c Debug
# 最终全量：已通过! - 失败: 0，通过: 197，已跳过: 0，总计: 197，持续时间约 41 s
```

- 前序 M0～M3 测试数：128；本次新增 M4 测试：**69**（`ChatClientLoopbackTests` 57 个，含 Theory 多分支；`ProfilePersistenceAndUiTests` 12 个，含 Headless UI 与真实回环集成）。总计 **197 通过 / 0 失败 / 0 跳过**。
- 诚实记录测试过程中的偶发时序现象：在并行 `dotnet build` 负载同时运行的全量跑批中，`NoteIndexCoordinatorTests.DeleteAndRename_DuringSlowInference_...`（报“0 个任务未完成”但等满 20s）与 `KeywordAndSearchUiTests.KeywordSearch_CaseInsensitiveEnglishAndChineseSubstring_...`（可视树按钮尚未实例化）各偶发失败过 1 次；两者单独运行均 <1s 通过，无并发构建干扰的连续两次全量运行均为 **197/197 通过**。本次未改动 M3 索引协调器与关键词搜索逻辑，作为既有测试环境抖动单独记录，不顺手扩大修改 M3 代码。

### 2.1 M4 专项测试覆盖清单（69 个）

**回环 HTTP/SSE 客户端（`ChatClientLoopbackTests.cs` + `LoopbackChatServer.cs`）**

1. URL 拼接 9 组正向边界（多斜杠 `/v1///`、已含 `/chat/completions`、带尾斜杠完整 endpoint、本地 `/v1`、无 `/v1` 的 `https://api.deepseek.com` 只得到 `.../chat/completions` 不补 `/v1`、多级子路径、前后空白）+ 4 组非法输入可读校验（空、非 URL、`ftp://`）。
2. 只发送勾选参数，且 `temperature=0.7` 为 JSON number、`max_tokens=128` 为 JSON integer、`reasoning_effort="high"` 为 JSON string、未勾选 `top_p` 不进 JSON；未勾选的非法参数值不阻塞发送也不进报文。
3. 8 组非法参数值（`temperature="abc"`、temperature 用 string 类型、`max_tokens` 为 0 / -5 / 12.5 / max_completion_tokens 为 string、`NaN`）在发送前返回 `ChatErrorKind.ConfigError`，回环服务器收到请求数严格为 0。
4. `ExtraJson` 顶层浅覆盖：覆盖 `temperature`（参数校验后仍允许 ExtraJson 最后覆盖同名值）、覆盖 `model`、整体替换 `messages` 数组（不深合并）、`stream=true → false` 走非流式解析成功；反向 `StreamEnabled=false` 被 `ExtraJson {"stream":true}` 覆盖为 `true` 走流式 SSE 解析成功且增量回调顺序正确。
5. 7 组非法 ExtraJson（JSON 数组、数字、字符串、残缺 JSON）或最终 `stream` 非 JSON bool（`"true"` 字符串、`1`、`null`）均发送前报 `ConfigError` 且不发网络请求。
6. 自定义 Header：`Authorization` 自定义值覆盖默认 Bearer（大小写不敏感），`Content-Type` 同名大小写两条连续覆盖后线上请求只出现 1 个 `Content-Type` 且值正确（经捕获 `HttpRequestMessage` 断言确实写入 `request.Content.Headers`、默认 Authorization 被覆盖在 `request.Headers`）；`X-Trace-Id` 正常发送；空 ApiKey（`""` 与 `"   "`）不发默认 `Authorization`；空 ApiKey + 自定义 `authorization` 仍发送。
7. 代理：`CreateHttpClientHandler` 的 `UseProxy=true` 与 `WebProxy` 地址验证；`ChatClient` 按规范化代理地址缓存复用 `HttpClient`（同代理 `Assert.Same`、不同代理 `Assert.NotSame`）且所有 `HttpClient.Timeout == Timeout.InfiniteTimeSpan`；真实回环 HTTP 代理集成测试：目标 URL 指向不可解析域名 `http://upstream-host-does-not-exist.invalid:9999/v1`，经配置的回环代理收到 `POST http://upstream-host-does-not-exist.invalid:9999/v1/chat/completions` 绝对 URI 请求行并成功返回正文；非法代理字符串发送前 `ConfigError`。
8. 非流式：`choices[0].message.content` 与 `usage.prompt_tokens` 解析；无 `usage` 正常返回且 `PromptTokens=null`；`choices:[]` 与畸形 JSON 均返回 `ProtocolError` 且消息含 `HTTP 200`。
9. SSE 容错：CRLF 与 LF 混用、`:` 注释行忽略、多行 `data:` 以 `\n` 拼接成合法 JSON、首块仅 `delta.role`、`delta.content:null`、带 `finish_reason:"stop"` 无 content 块、`choices:[]` 的 `usage.prompt_tokens=77` 尾块、`[DONE]` 结束；EOF 无 `[DONE]` 且无尾部空行时刷新最后事件；`\r` 与 `\n` 拆在不同 Read 包中不误拆空行。
10. UTF-8 多字节中文与 emoji（`中文汉字🙂🚀无乱码`）按 1 字节/次写入分包解码无 U+FFFD 乱码，增量回调拼接与最终 Content 完全一致。
11. 字节级空闲超时语义（档案 `IdleTimeoutSeconds=1`）：
    - **半行不换行字节持续到达**：连续 2.4s（>2 倍超时）每 120ms 顺序发送同一行 JSON 的 2 字节片段（无任何换行），再补完 JSON 与 `[DONE]`，正常完成且耗时 >1.6s，证明按底层 `ReadAsync` 字节重置而非按整行或总时长掐断。
    - **心跳字节重置**：连续约 1.8s 每 150ms 发送 `: keep-alive ping` 注释块后再发正文，正常完成不超时。
    - **慢速持续输出总时长超配置**：每 200ms 输出一块共 10 块（总约 2s），正常收全 `w0..w9`。
    - **非流式 body 字节流重置与卡死超时**：非流式 JSON 逐字节慢速到达（总时长超过 1s 超时但间隔小）正常解析成功；非流式只发前半段 JSON 后停顿则 ~1s 判超时。
    - **流式中途停顿超时与等响应头超时**：流式收到首块后停顿 ~1s 抛 `Timeout`（消息含“请求超时无响应”，`PartialContent` 含已收到片段）；服务器延迟 10s 才写响应头时 ~1s 抛 `Timeout`（实测 <3.5s），均不误报为用户取消。
12. 用户主动取消语义接口：流式收到部分文本后取消返回 `CompletionState=UserCancelled`、`IsCompleted=false`、`Content="前半段内容"`，不抛超时错误；非流式等响应头阶段取消返回 `UserCancelled` 且 `Content=""`（不抛超时）；非流式 body 读取中途（已收到半截 JSON 字节）取消同样返回 `UserCancelled` 且 `Content=""`（符合 9.2.2 非流式未产生完整文本不写半截 assistant 的规则），均在 <2s 内结束网络等待。
13. 非 2xx：400/401/500 透传状态码、`error.code`、`error.message` 与纯文本错误体；服务端错误体回显完整 `ApiKey` 和 `Authorization` 时 `ex.Message` 与 `ex.ServerMessage` 均不含完整 Key 并含 `***REDACTED***`。
14. 上下文超限识别：标准 `context_length_exceeded`、本地服务英文 `exceeds the available context size`、`exceed_context_size_error` 及中文 `输入超过上下文长度限制` 均映射为 `ChatErrorKind.ContextLengthExceeded`，`Message` 同时包含“当前会话上下文已满，请新建会话或精简提问/参考内容”和原始服务端消息。
15. `测试连接`：档案 `StreamEnabled=true` 时测试初值仍发 `stream:false`、`model=档案ModelName`、`messages=[{role:"user",content:"ping"}]` 且共用 URL 拼接（BaseUrl 不带 `/v1` 时请求 `/chat/completions`）；`ExtraJson {"stream":true}` 后测试发送 `"stream":true` 并按 SSE 流式解析成功；`ExtraJson` 覆盖 `messages` 按最终请求体发送；401 失败透传状态码与消息且 Key 脱敏；取消令牌取消返回 `WasCancelled=true`。另有中途取消用户取消单测（`TestConnection_CanBeCancelled`）。

**档案持久化、预设与 Headless UI（`ProfilePersistenceAndUiTests.cs`）**

1. 新档案默认 `IdleTimeoutSeconds=60`、`StreamEnabled=true`、默认阈值常量 `0.52`；全局与档案级 `[JsonExtensionData]` 未知字段（`UnknownRootSection`、`CustomProfileField`）与 M3 的 `TopK=11`、关闭的阈值开关、`SimilarityThreshold=0.63`、自定义模型下载根地址在新增 30 套自定义档案、重命名、编辑后完整往返保留（重命名后 `Id` 不变，各档案 ApiKey/BaseUrl/ModelName/超时/stream/代理/勾选参数/Header/ExtraJson 独立恢复；重开 `SettingsStore` 重启实例验证）。
2. 旧 M0 JSON 只有 `Provider`（`"DeepSeek"`）无 `ProviderType` 时通过 `IJsonOnDeserialized` 与显式赋值标记自动归一化为 `ProviderType="DeepSeek"`，并同步中文显示 `Provider`。
3. 激活 ID 唯一：设为激活后全局唯一；`SetActiveProfileAsync` 传不存在 ID 抛 `SettingsStoreException` 且不改当前激活；删除当前激活档案按稳定排序（`Name` Ordinal 再 `Id` Ordinal）选剩余第一个（实测 Zeta/Alpha/Beta 依次收敛到 Alpha、Beta），删光后为 `null` 且无残留悬空 ID。
4. 损坏 JSON（含 API Key 片段的残缺文件）保留原文件与 `.bak` 备份，`SettingsViewModel.SaveProfileCommand` 拒绝覆盖并在 `ProfileStatusText` 显示“保存失败”，磁盘原字节未变。
5. 预设快照常量：核对日期 `2026-12-23`、官方来源 URL（`api-docs.deepseek.com` / `platform.moonshot.cn` 的 https 链接）、两家默认 BaseUrl、模型 ID 与 `reasoning_effort` 预设值断言。
6. Headless 打开统一 `SettingsWindow`：厂商下拉三项中文/英文标签顺序正确；切换三种类型自动更新预制 BaseUrl 与推荐模型列表，非自定义隐藏 `LocalServiceShortcutPanel`、自定义显示；`ModelNameComboBox.IsEditable=true`，手输 `my-hand-typed-kimi-id-123` 与下拉选 `kimi-k3` 均同步到 `ProfileEditor.ModelName`；BaseUrl 输入实时更新只读预览，非法 URL 显示可读校验提示。
7. 四个快捷按钮通过按钮 `Command`/`CommandParameter` 实测只改 BaseUrl 与预览（Ollama `http://localhost:11434/v1`、其余三个 `http://127.0.0.1:8080/v1`），ApiKey/ModelName/代理/ExtraJson/已勾选参数值/stream 开关/自定义 Header 全部保持不变；随后改端口 `http://127.0.0.1:19090/v1` 预览立即变为 `http://127.0.0.1:19090/v1/chat/completions`。
8. 保存校验（超时非整数/为 0、ExtraJson 为数组）拒绝入库且不产生任何档案；合法保存写入 `config/settings.json` 并保留 `TopK=9`、阈值 `0.58` 和自定义模型下载根地址；未保存改名在磁盘文件与 `ISettingsStore.Current` 中均不生效；关闭设置窗口再重开仍是同一统一容器与单例 `SettingsViewModel`；搜索弹层/设置页“保存检索设置”保留档案与 `ActiveProfileId`。
9. 主窗口右上角 `ActiveProfileComboBox` 选 `p2` 后磁盘 `ActiveProfileId` 与 `SettingsViewModel.ActiveProfileId`、列表激活标记同步；设置页“设为当前激活”反向同步主窗口下拉 `SelectedItem`；删除激活档案后两边同步到剩余档案 `p2`。
10. `测试连接` 按钮绑定真实 `ChatClient` 走回环：正常成功显示“连接成功”，测试进行中 `IsTestingConnection=true` 且并发重复执行被 `AsyncRelayCommand` 与按钮禁用门禁拦截（最大并发请求数 `maxConcurrent=1`），`取消测试` 按钮命令取消后显示“取消”并恢复状态；`ExtraJson {"stream":true}` 时测试按流式成功并显示流式返回文本。
11. 参数勾选 Headless 序列化：在 `SettingsWindow` 可视树 `ParametersItemsControl` 中找到每行“启用” CheckBox 控件勾选/取消勾选并改值，保存后构建 JSON 验证仅勾选的 `temperature=0.66`（number）、`max_tokens=512`（number）和 `reasoning_effort="max"` 进入报文，未勾选的 `top_p` 不进报文，且 `stream` 默认 `true`。
12. 激活切换下一轮生效且不打断在途请求（真实回环 + `ModelProfileManager` + `ChatClient`）：档案 A（`model-A`）流式请求收到首块后切换激活档案为 B（`model-B`），A 请求完整收完 `A1..A5` 不中断；下一轮读取 `manager.GetActiveProfile()` 发起请求，服务器第二次收到 `model-B`、第一次收到 `model-A`。

## 3. M4-1 持久化与数据契约细节

- 存储文件与字段：复用 `ISettingsStore` 与同一个 `config/settings.json`，字段名保持 `TopK`、`SimilarityThresholdEnabled`、`SimilarityThreshold`（默认 `0.52`）、`CustomModelDownloadBaseUrl`、`Profiles`、`ActiveProfileId`，未另建 `profiles.json`。
- `ModelProfile` 既有字段 `Id/Name/Provider/BaseUrl/ApiKey/ModelName` 与 `[JsonExtensionData]` 全部保留；新增 `ProviderType`（`DeepSeek`/`Kimi`/`Custom`）、`IdleTimeoutSeconds`（默认 60）、`StreamEnabled`（默认 true）、`ProxyUrl`、`EnabledParameters`（`ProfileParameter{Name, Kind: number/integer/string, Enabled, Value}` 显式类型模型，HTTP 请求按类型生成 JSON number/long/string）、`CustomHeaders`（`ProfileCustomHeader{Key, Value}`）、`ExtraJson`（string，顶层浅覆盖）。M0 `Provider` 字段在读写时与 `ProviderType` 显示名双向同步，兼容旧配置与既有测试。
- 所有档案读写经 `ISettingsStore.UpdateAsync` 的 SemaphoreSlim 串行与原子临时文件提交；`AppSettings.Validate()` 额外检查空档案/空 Id/重复 Id 与悬空 `ActiveProfileId`，损坏文件维持 M0 “备份并拒绝覆盖”保护。API Key 按 P1-4 明文落盘，日志与界面错误文本做已知 Key 子串脱敏。

## 4. 预设快照（核对日期 `2026-12-23`，常量级写死，不运行时联网漂移）

代码位置：`src/MyNote/Services/ModelPresets.cs`（`CheckedDate = "2026-12-23"`）。

### 4.1 DeepSeek（BaseUrl 预设 `https://api.deepseek.com/v1`）

- 官方来源 URL（常量 `DeepSeekSourceUrls`）：
  - `https://api-docs.deepseek.com/quick_start/pricing`
  - `https://api-docs.deepseek.com/guides/thinking_mode/`
  - `https://api-docs.deepseek.com/updates/`
- 推荐模型 ID（可编辑 ComboBox 可手输其他 ID）：`deepseek-flash`（当前由 DeepSeek-V4.1-Flash-1214 提供服务）、`deepseek-v4-pro`（DeepSeek-V4-Pro-0813）。官方 Change Log 载明旧名 `deepseek-chat` / `deepseek-reasoner` 已于 2026-07-24 停用，因此不放入默认下拉推荐。
- 思考参数预设：`reasoning_effort` 字符串可选 `low` / `high` / `max`（官方文档默认 `high`），参数列表另含未默认勾选的 `temperature`（1）、`top_p`（0.95）、`max_tokens`（4096，integer）。思考模式开关官方参数为 JSON 对象 `thinking: {"type":"enabled"|"disabled"}`，设置页提示用户可放在 `ExtraJson`（如 `{"thinking":{"type":"disabled"}}`）顶层浅覆盖发送。官方文档注明思考模式下 `temperature` 不生效，`deepseek-flash` 思考模式 `top_p` 有效范围 0.95～1.0（已在 UI 提示文案说明来源与限制，参数默认不勾选）。

### 4.2 月之暗面（Kimi）（BaseUrl 预设 `https://api.moonshot.cn/v1`）

- 官方来源 URL（常量 `KimiSourceUrls`）：
  - `https://platform.moonshot.cn/docs/api/chat`
  - `https://platform.moonshot.cn/docs/api/models-overview`
  - `https://platform.moonshot.cn/docs/guide/kimi-k2-6-quickstart`（模型列表页，canonical 为 `https://platform.kimi.com/docs/models`）
- 推荐模型 ID（K3 现役系列）：`kimi-k3.1-pro`（官方 API 示例默认）、`kimi-k3.1-pro-highspeed`、`kimi-k3.2-flash`、`kimi-k3`。官方模型列表页标注 K2.6/K2.7 系列即将于 2026 年底全面下线、`moonshot-v1-*` 已下线，故不列入推荐下拉（仍可手输）。
- 思考参数预设：K3 系列顶层 `reasoning_effort` 可选 `low` / `high` / `max`（默认 `max`；其中 `kimi-k3.2-flash` 官方另支持 `medium`/`xhigh`，可用 ExtraJson 传入）；K3 系列**不支持 `thinking` 参数**（UI 提示明确说明）；K3 系列官方参数参考注明 `temperature` 固定 `1.0`、`top_p` 固定 `0.95`；输出上限推荐 `max_completion_tokens`（默认 `4096`、integer；`max_tokens` 官方已标弃用，自定义档案仍可手加）。所有参数项默认 `Enabled=false`，勾选才发送。

## 5. M4-2 界面与交互集成

- 档案设置嵌入既有 `SettingsWindow` 的“模型档案设置”Border 分区，与检索设置区、`SaveSettingsButton` 同一容器、同一 DI 单例 `SettingsViewModel` 和同一个 `ISettingsStore`；`SettingsWindowService.ShowOrFocus` 逻辑保持聚焦已有窗口。
- 主窗口右上角 `ActiveProfileComboBox` 绑定 `Settings.ProfileItems`（`x:Name="ActiveProfileComboBox"`，`AutomationId` 同名），`ItemsSource` 为真实档案列表，`PlaceholderText="无激活档案"`。Avalonia 12 `ComboBox` 无 `SelectedValuePath`（编译实测 AVLN2000），故主窗口采用 `SelectionChanged` 事件 + 代码后置按 `Settings.ActiveProfileId` 同步 `SelectedItem`（避免 TwoWay 绑定在项未加载时把 `null` 反写清空激活 ID 的经典问题）；切换写入 `ISettingsStore` 后下一轮立即生效，进行中的请求不受影响。
- URL 拼接共用纯函数 `ModelProfileUrl.BuildChatCompletionsUrl` / `TryBuildChatCompletionsUrl`（去尾 `/`，已是 `/chat/completions` 不重复拼，否则拼 `/chat/completions`，不补 `/v1` 不改写其他路径），BaseUrl 下方常驻只读 `SelectableTextBlock` 预览 + 校验状态文本。
- API 高级设置 7 项控件与自动化 ID：超时秒数 `IdleTimeoutSecondsBox`、可勾选参数列表 `ParametersItemsControl` + `AddParameterButton`（支持增删自定义参数名与类型）、`TestConnectionButton` + `CancelTestConnectionButton` + `ConnectionTestResultText`、`StreamEnabledBox`（默认开）、`ProxyUrlBox`、自定义请求头 `CustomHeadersItemsControl` + `AddHeaderButton`、`ExtraJsonTextBox`。
- 保存/校验/未保存行为约定：档案显式点“保存档案”原子写入，保存前校验名称/BaseUrl/ModelName/正整数超时/代理 URL/ExtraJson 为对象/自定义 Header 名合法/已启用参数值类型合法，失败只更新 `ProfileStatusText` 不改文件。未勾选参数值暂未完成填写不阻塞保存（未勾选不发送）。“设为当前激活”与“删除档案”直接作用于已保存档案；未保存的新档案需先保存再激活。未保存编辑关闭窗口绝不写盘；在档案列表切换选择另一档案时放弃当前未保存草稿并在 `ProfileStatusText` 明确提示“已切换所选档案；上一档案未保存的修改未写入…”；重命名不修改 `Id`。

## 6. M4-3 `ChatClient` 实现要点

- 请求 JSON：`JsonObject` 依次写 `model`、`messages`、`stream`（初值 = `StreamEnabled` 或测试覆盖初值）与已勾选参数（经 `ModelProfileParameterCodec` 生成原始 JSON number/long/string，未勾选跳过），随后 `ExtraJson` 解析必须为 `JsonObject` 并逐键 `DeepClone()` 整体替换顶层节点，最后重读 `root["stream"]` 必须 `TryGetValue<bool>` 成功，`finalStream` 同时决定发送的 `stream` 值与响应解析分支（`model`/`messages` 被 ExtraJson 覆盖时按最终节点原样发送，服务端拒绝则透传非 2xx 错误）。
- Header：默认 `Authorization: Bearer <ApiKey>`（仅 ApiKey 非空白）；自定义 Header 按 RFC token 规则校验名称后用 `TryAddWithoutValidation` 写入；`Content-*`、`Allow`、`Expires`、`Last-Modified`、`MIME-Version` 路由到 `request.Content.Headers` 并先 `Remove`（保证 Content-Type 不重复），其余先 `Remove` 默认同名再写 `request.Headers`（`TryAddWithoutValidation` 返回 false 时回退内容头），同名大小写不敏感后写覆盖先写。
- 代理与生命周期：`HttpClientHandler` 在代理非空时 `UseProxy=true` 且 `Proxy=new WebProxy(proxyUri)`（支持 http/https/socks5 地址校验），为空时 `UseProxy=false` 直连；按规范化代理 URL 字符串缓存 `HttpClient`（不同代理不串连接池），`HttpClient.Timeout = Timeout.InfiniteTimeSpan`，统一在 `ChatClient.Dispose()` 释放；支持构造函数注入 `Func<string?, HttpMessageHandler>?` 便于测试与替换。
- 空闲超时：`SendAsync(..., HttpCompletionOption.ResponseHeadersRead, token)` 等响应头阶段单独建立链接 `userToken` 的 `timeoutCts.CancelAfter(idleTimeout)`；非流式 body、流式 body、非 2xx 错误 body 全部通过 `Stream.ReadAsync` 字节泵 + 每次读取新建链接超时 CTS，仅在 `ReadAsync` 实际返回 `>0` 字节后结束本次超时作用域再进入解析/回调。超时抛 `ChatClientException(ChatErrorKind.Timeout, ...)`（消息含精确短语“请求超时无响应”及 `PartialContent`）；用户取消（含 `HttpRequestException` 内包 OCE 情况）统一捕获返回 `ChatResult(CompletionState=UserCancelled, IsCompleted=false)`，流式带已累积 `Content`，非流式 `Content=""`，网络连接随 `using response/request` 释放真正终止。
- 解码与 SSE：有状态 `Encoding.UTF8.GetDecoder()` 的 `GetChars` 跨包解码；`SseIncrementalParser` 支持 `\r\n`/`\n`/`\r`、末尾孤立 `\r` 等待下一字节防拆行、多行 `data` 用 `\n` 拼接、`:` 注释忽略、`data:` 后可选单空格、空行派发与 EOF 末尾事件刷新、`[DONE]` 立即停止读取。容错跳过仅 role、`content:null`、finish_reason 块、`choices:[]` 块并读取 `usage.prompt_tokens`（非流式同样记录）。
- 错误：非 2xx 在空闲超时保护下读完整错误体（错误体读取超时兜底仍报原 HTTP 状态码），解析 `error.message`/`error.code`（支持字符串与数字 code）/`error.type`、字符串型 `error`、顶层 `message`/`code` 或纯文本原文，消息带 HTTP 状态码与真实 message；标准 `context_length_exceeded` 与本地服务常见上下文超限中英文文本映射 `ContextLengthExceeded` 并同时给出“当前会话上下文已满，请新建会话或精简提问/参考内容”提示与原始服务端消息；错误消息和日志统一脱敏已知 `ApiKey`、自定义 `Authorization` Bearer 值及 `LogSanitizer.Redact`。
- 测试连接：`TestConnectionAsync` 直接调用同一 `SendCoreAsync`（初值 `stream=false`、最小 `ping` 消息，完整复用 JSON 组装/ExtraJson/Header/代理/URL/超时/解析路径），按 `ChatResult` 或 `ChatClientException` 转成 `ConnectionTestResult`（含 `UsedStream` 最终实际使用的流式模式）。

## 7. 发布与真实进程冒烟（零 Python、零真实收费 API）

执行命令：

```bash
export PATH="/c/Program Files/dotnet:$PATH"
dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote
# 已成功生成（MyNote -> publish/MyNote/）
```

进程冒烟方式（全部在 PowerShell 5.1 内完成，使用 .NET `System.Windows.Automation` UIA 与 `System.Net.HttpListener` 回环假 OpenAI 服务，不使用 Python）：

- 在 `%TEMP%\mynote-m4-smoke-<guid>` 隔离目录硬链接全部发布二进制与开发基准模型 5 文件（模型门禁完整性校验通过，进入主界面），预置无 BOM UTF-8 `config/settings.json`（2 个档案、`ActiveProfileId="p-smoke-1"`、`TopK=7`、自定义模型下载根地址）。
- 同一 PowerShell 进程内循环泵 `HttpListener.GetContextAsync()` 并按最终 `stream` 返回 SSE 或非流式 JSON，UIA 跨进程点击/选择控件。
- 运行中未修改 `publish/MyNote` 本身（所有运行时目录均只生成在隔离目录）。

原始 PASS 输出（最后一次完整执行，退出码 0）：

```text
PASS 主进程启动并通过模型门禁进入主界面，右上角 ActiveProfileComboBox 存在
PASS 右上角设置打开统一 SettingsWindow（同一容器含 TopK=7 与档案编辑器）
PASS 发布 exe 内点击[测试连接]经统一 ChatClient 走通回环 SSE（ExtraJson stream=true 覆盖后按流式解析成功，结果=连接成功（stream=true 流式）：pong-sse-from-listener）
PASS 发布 exe 内验证厂商类型仅显示自定义四快捷按钮、Strata 按钮填入 http://127.0.0.1:8080/v1、改端口后预览实时刷新为 http://127.0.0.1:18089/v1/chat/completions
PASS 设置窗口关闭后未保存草稿不落盘（settings.json 中无未保存名称）
PASS 主窗口右上角下拉切换激活档案写入 ActiveProfileId=p-smoke-2，TopK=7 与自定义模型下载根地址完整保留
PASS 进程优雅退出 ExitCode=0，文件日志记录应用正常退出，未写真实收费 API
CLEANED_SMOKE_DIR=True
PUBLISH_DIR_LEFTOVER_RUNTIME_DIRS=
```

## 8. 供 M5 直接使用的接口签名清单

### 8.1 DI 与读取激活档案

DI（`Program.BuildServiceProvider`）已注册以下单例，M5 直接构造注入即可：

- `ISettingsStore`（既有单例）
- `ModelProfileManager`（单例）
- `IChatClient`（单例 `ChatClient`，随 DI 容器释放 `IDisposable`）

```csharp
namespace MyNote.Services;

public sealed class ModelProfileManager
{
    public ModelProfileManager(ISettingsStore settingsStore);
    public event EventHandler? Changed;
    public IReadOnlyList<ModelProfile> GetProfiles();          // 深拷贝快照列表
    public ModelProfile? GetActiveProfile();                  // 每轮请求前调用，返回当前激活档案深拷贝；无激活为 null
    public Task SaveProfileAsync(ModelProfile profile, CancellationToken cancellationToken = default);
    public Task DeleteProfileAsync(string profileId, CancellationToken cancellationToken = default);
    public Task SetActiveProfileAsync(string? profileId, CancellationToken cancellationToken = default); // null 表示无激活
    public static IReadOnlyList<string> ValidateForSave(ModelProfile profile);
}
```

### 8.2 ChatClient 请求、回调、响应与测试连接

```csharp
namespace MyNote.Services;

public interface IChatClient
{
    // onDelta：流式增量回调，按到达顺序同步调用（若需更新 UI 请在回调内切到 Dispatcher.UIThread）。
    Task<ChatResult> SendAsync(
        ModelProfile profile,
        IReadOnlyList<ChatMessage> messages,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default); // 停止生成按钮只需 Cancel 此令牌

    Task<ConnectionTestResult> TestConnectionAsync(
        ModelProfile profile,
        CancellationToken cancellationToken = default);
}

public sealed class ChatClient : IChatClient, IDisposable
{
    public ChatClient(MyNote.Infrastructure.IAppLogger? logger = null, Func<string?, HttpMessageHandler>? handlerFactory = null);
    public Task<ChatResult> SendAsync(ModelProfile profile, IReadOnlyList<ChatMessage> messages, Action<string>? onDelta = null, CancellationToken cancellationToken = default);
    public Task<ConnectionTestResult> TestConnectionAsync(ModelProfile profile, CancellationToken cancellationToken = default);
    public void Dispose();
}
```

`namespace MyNote.Models`：

```csharp
public sealed record ChatMessage(string Role, string Content); // 例如 new("system", ...), new("user", ...), new("assistant", ...)

public enum ChatCompletionState { Completed, UserCancelled }

public sealed class ChatResult
{
    public string Content { get; init; }                 // 流式拼接全文或非流式 message.content；用户取消时为已输出的部分文本（非流式取消为 ""）
    public ChatCompletionState CompletionState { get; init; } // Completed / UserCancelled（不抛异常的停止状态）
    public bool IsCompleted { get; }                     // == (CompletionState == ChatCompletionState.Completed)
    public bool IsStream { get; }                        // 本次最终生效的 stream 值
    public int? PromptTokens { get; }                    // usage.prompt_tokens（服务端提供才有，含流式 usage 尾块）
    public string? FinishReason { get; }                 // 服务端 finish_reason（如 "stop"/"length"），未提供为 null
}

public enum ChatErrorKind
{
    ConfigError,          // 发送前配置/参数/BaseUrl/代理/Header/ExtraJson/最终stream非bool错误（不发请求，提示用户去设置页修正）
    Timeout,              // 无响应/空闲超时：Message 含“请求超时无响应”，属于错误需提示（不当作手动停止）
    HttpError,            // 非 2xx（非上下文超限）或网络连接/传输失败：Message 含 HTTP 状态码与真实服务端 message
    ContextLengthExceeded,// 标准或本地文本上下文超限：Message 已含“当前会话上下文已满，请新建会话或精简提问/参考内容”+原始服务端消息
    ProtocolError,        // 2xx 但 JSON 畸形/choices 为空/SSE data 非法：Message 含状态码或解析详情
    UserCancelled         // 预留枚举（用户取消正常通过 ChatResult.CompletionState 返回，不抛此异常）
}

public sealed class ChatClientException : Exception
{
    public ChatClientException(ChatErrorKind kind, string message, int? statusCode = null, string? serverCode = null,
        string? serverMessage = null, string? partialContent = null, Exception? innerException = null);
    public ChatErrorKind Kind { get; }
    public int? StatusCode { get; }
    public string? ServerCode { get; }
    public string? ServerMessage { get; }   // 已脱敏服务端 message
    public string? PartialContent { get; }  // 异常前已输出的部分文本（流式超时/HTTP 中断时可用）
    public bool? EffectiveStream { get; }   // 请求最终 stream 值（发送前校验失败时可能为初值）
}

public sealed class ConnectionTestResult
{
    public bool Success { get; init; }
    public bool WasCancelled { get; init; }
    public string Message { get; init; } = string.Empty; // 已脱敏可直接展示
    public bool UsedStream { get; init; }
    public int? PromptTokens { get; init; }
    public int? StatusCode { get; init; }
}
```

M5 生成循环对接要点（与 9.2.1、9.2.2、9.4.5、9.4.6 对应）：

1. 每轮发送前调用 `var profile = profileManager.GetActiveProfile();`，若为 `null` 或 `BaseUrl`/`ModelName` 为空则提示去设置，不发请求（切换激活只换下一轮 profile 快照，不影响当前在途 `SendAsync`）。
2. 持有当前轮 `CancellationTokenSource`；点“停止生成”调用 `cts.Cancel()`。`await chatClient.SendAsync(...)` 正常返回后判断 `result.CompletionState == ChatCompletionState.UserCancelled`：
   - `IsStream == true` 且 `result.Content` 非空 → 保留该部分文本为气泡正文，UI 状态另标“已停止”（`IsStopped=true`，不把标记拼入 `Content`），写入会话历史。
   - 非流式（或 `Content` 为空）→ 不写空 assistant 消息，仅保留 user 消息并非模态提示“已停止生成”，不弹错误框。
3. `catch (ChatClientException ex)`：`ex.Kind == ChatErrorKind.Timeout` 或 `HttpError` / `ProtocolError` / `ContextLengthExceeded` / `ConfigError` 按错误提示展示 `ex.Message`（均已脱敏，`ContextLengthExceeded` 已含指定提示语）。上下文超限时**不截断、不丢历史**。

### 8.3 档案与 URL/预设辅助接口

```csharp
namespace MyNote.Models;

public sealed class ModelProfile
{
    public string Id { get; set; }                    // 默认新 GUID "N"，重命名不变
    public string Name { get; set; }
    public string Provider { get; set; }              // M0 兼容显示字段（DeepSeek/月之暗面（Kimi）/自定义）
    public string ProviderType { get; set; }          // DeepSeek / Kimi / Custom
    public string BaseUrl { get; set; }
    public string ApiKey { get; set; }                // 明文
    public string ModelName { get; set; }
    public int IdleTimeoutSeconds { get; set; }       // 默认 60，正整数
    public bool StreamEnabled { get; set; }           // 默认 true
    public string ProxyUrl { get; set; }
    public List<ProfileParameter> EnabledParameters { get; set; }
    public List<ProfileCustomHeader> CustomHeaders { get; set; }
    public string ExtraJson { get; set; }
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
    public void SetProviderType(string? providerType);
    public ModelProfile DeepClone();
}

public sealed class ProfileParameter { public string Name { get; set; } public string Kind { get; set; } /* number|integer|string */ public bool Enabled { get; set; } public string Value { get; set; } public ProfileParameter Clone(); }
public sealed class ProfileCustomHeader { public string Key { get; set; } public string Value { get; set; } public ProfileCustomHeader Clone(); }

public static class ProfileProviderTypes { public const string DeepSeek = "DeepSeek"; public const string Kimi = "Kimi"; public const string Custom = "Custom"; public static string Normalize(string? providerType, string? legacyProvider = null); public static string ToDisplayName(string? providerType); }

namespace MyNote.Services;

public static class ModelProfileUrl
{
    public static string BuildChatCompletionsUrl(string? baseUrl);
    public static bool TryBuildChatCompletionsUrl(string? baseUrl, out string url, out string? error);
}
```

## 9. 未验证（待用户手测 / 环境未具备）清单

1. **真实 DeepSeek / Kimi API 联调：未验证**。本次按定案不调用真实收费 API；预设模型 ID 与思考参数来自官方文档快照，实际账户可用模型与扣费表现需用户填 Key 后自行点“测试连接”确认（可手输任意 ModelName）。
2. **真实本地服务联调（本机真实 Ollama / llama.cpp / Strata / Basalt 运行实例）：未验证（本机未确认运行这些服务）**。已通过回环 OpenAI 兼容协议与发布 exe `HttpListener` 端到端覆盖 BaseUrl、Header、stream 覆盖与 SSE 解析；Ollama 默认 `num_ctx` 静默截断与 Strata `fit_max_tokens` 服务端截短属于服务端配置行为，客户端无法替服务端改写。
3. **真实第三方 SOCKS5 代理服务器联调：未验证**（已验证 http/https/socks5 URL 格式校验、HTTP 回环代理真实转发端到端用例；未架设独立 SOCKS5 服务实测）。
4. **真实人手鼠标键盘桌面操作、肉眼视觉审查不同窗口尺寸/缩放下设置页滚动与排版、键盘 Tab 焦点顺序、ComboBox 下拉弹出层鼠标点选：未验证（待用户手测）**。已用 Avalonia Headless 自动化与发布 exe 真实桌面进程 UI Automation（InvokePattern / ValuePattern / SelectionItemPattern / ExpandCollapsePattern）完成非人工替代验证。
5. 建议人工手测步骤（运行 `publish/MyNote/MyNote.exe`）：
   - 点右上角“设置”，在档案分区新建 DeepSeek / Kimi / 自定义三类档案，检查 ModelName 下拉与手输、四个本地快捷按钮位置与预览刷新，点“保存档案”后重启应用确认恢复。
   - 在主窗口右上角下拉和设置页“设为当前激活”交替切换，确认两处高亮与当前选中项一致。
   - 填入真实 Key 点“测试连接”，观察进行中按钮禁用、点击“取消测试”能中止，以及流式/非流式切换后结果文本正确；网络异常或 Key 错误时确认显示 HTTP 状态码与原始错误且不显示完整 Key。

## 10. 文件清单

新增（生产）：
- `src/MyNote/Models/ChatModels.cs`
- `src/MyNote/Services/ChatClient.cs`
- `src/MyNote/Services/ModelPresets.cs`
- `src/MyNote/Services/ModelProfileManager.cs`
- `src/MyNote/Services/ModelProfileUrl.cs`
- `src/MyNote/ViewModels/ProfileEditorViewModel.cs`

修改（生产）：
- `src/MyNote/Models/ModelProfile.cs`（扩展完整档案字段、ProviderType 兼容与深拷贝）
- `src/MyNote/Models/AppSettings.cs`（档案 Id 唯一与激活 ID 非悬空校验）
- `src/MyNote/Program.cs`（注册 `ModelProfileManager`、`IChatClient` 单例并注入 `SettingsViewModel`）
- `src/MyNote/ViewModels/SettingsViewModel.cs`（档案列表/编辑/保存/删除/激活/与主窗口同步）
- `src/MyNote/ViewModels/MainWindowViewModel.cs`（`OpenSettings` 刷新档案列表保持容器最新）
- `src/MyNote/Views/SettingsWindow.axaml`（嵌入模型档案完整设置分区，保留检索设置与保存按钮原名）
- `src/MyNote/Views/MainWindow.axaml` / `MainWindow.axaml.cs`（右上角真实激活档案下拉与同步）

新增（测试）：
- `tests/MyNote.Tests/LoopbackChatServer.cs`
- `tests/MyNote.Tests/ChatClientLoopbackTests.cs`
- `tests/MyNote.Tests/ProfilePersistenceAndUiTests.cs`

文档：
- `specs/verification/M4_REPORT.md`（本报告）

发布产物 `publish/MyNote/` 为自包含 `win-x64` 目录（`.gitignore` 排除，不入库），无残留运行时数据目录；开发基准模型仅保留仓库根 `models/bge-small-zh-v1.5/` 一份（冒烟隔离目录使用硬链接且已删除清理）。
