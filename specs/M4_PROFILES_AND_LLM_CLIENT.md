# M4 式样书：模型配置档案与 LLM HTTP/SSE 客户端

## 1. 目标

实现不限数量的模型配置档案、全局激活档案、完整高级设置，以及支持流式/非流式、空闲超时、停止和错误透传的 OpenAI 兼容 Chat Completions 客户端。

对应计划：M4-1～M4-3。需求依据：2.9、8、9.2.1～9.2.3、9.3。

## 2. 前置条件与边界

- M0 的应用外壳、设置目录、日志、**`ISettingsStore` 初版存储**和右上角统一设置页容器可用；M4 直接复用并扩展 M0 的 `ISettingsStore`（不要求等 M3 完成，因此 M4 的 HTTP/档案逻辑可按 README 与 M3 并行）。若集成时 M3 检索 UI 已合入，验证两边读写同一实例。
- 本里程碑实现配置与客户端，不实现正式问答/扩写会话。
- 只支持 DeepSeek、Kimi 两个预制厂商及自定义；本地服务只提供四个 BaseUrl 快捷填入按钮。
- 不引入 OpenAI SDK，不添加 `/models` 拉取按钮，不自动盲测参数支持表。
- 真实收费 API 仅在用户主动测试或后续联调时调用；自动化测试使用本地 C# 回环服务器。

## 3. M4-1 档案模型与 `settings.json`

### 3.1 数据契约

每个档案至少包含：

```text
Id                    稳定唯一 ID
Name                  档案名称
ProviderType          DeepSeek / Kimi / Custom
BaseUrl
ApiKey                 本地明文
ModelName             单模型
IdleTimeoutSeconds    默认 60
StreamEnabled         默认 true
ProxyUrl
EnabledParameters     各参数是否启用及值
CustomHeaders         键值对集合
ExtraJson             自定义顶层 JSON 对象文本/对象
```

`EnabledParameters` 支持 `temperature`（JSON number）、`top_p`（number）、`max_tokens` / `max_completion_tokens`（正整数 JSON number）、按厂商核对的字符串思考参数（如 `reasoning_effort`）及自定义常见项；用显式类型/值模型序列化为对应 JSON 原始类型，不把数字序列化成字符串。未启用字段不得进入请求体。

全局设置直接扩展并复用 **M0 `ISettingsStore`** 的同一个 `config/settings.json`，字段名保持 M0 已定义的 `TopK`、`SimilarityThresholdEnabled`、`SimilarityThreshold`、`CustomModelDownloadBaseUrl`，在其上补 `Profiles` 与 `ActiveProfileId`（M0 已预留），不得另建 `profiles.json` 或重命名 M3 字段。

### 3.2 持久化与切换

- 所有读写通过注入的 M0 `ISettingsStore` 串行执行；原子写入与未知字段保留由 M0 保证。解析失败保留原文件和错误信息，不用空配置覆盖用户文件。
- 支持档案不限数量增删改；ID 不因重命名改变；自定义档案数量无上限。
- 全局只有一个激活档案，问答和扩写共用；激活切换使用**主窗口右上角激活档案下拉**（与 M0 外壳一致），设置页内“设为当前激活”同步更新同一状态。
- 切换只影响下一轮请求，不强行终止正在进行的请求；已有历史完整保留。
- 删除激活档案时确定性选择剩余第一个档案（按稳定排序）或进入无激活状态，并更新 UI；不得残留指向不存在档案的 ID。
- 档案增删改后，M0/M3 的 Top-K、阈值、自定义模型下载根地址与未知字段必须原样保留。
- API Key 按定案明文保存；日志、错误弹窗和测试快照不得泄露完整 Key。

### 3.3 验收

测试多档案创建/编辑/重命名/删除、重启恢复、激活 ID 唯一、M3 字段保留、损坏 JSON 不被静默覆盖、额外 JSON 与自定义 Header 往返一致。

## 4. M4-2 档案设置界面与厂商预设

### 4.1 基础界面

- 档案列表与编辑区支持新建、保存、删除和选择激活档案。
- 厂商类型：`DeepSeek`、`月之暗面（Kimi）`、`自定义`。
- ModelName 为可编辑 ComboBox：可选择推荐 ID，也可手动输入任意 ID。
- 预制 BaseUrl：
  - DeepSeek：`https://api.deepseek.com/v1`
  - Kimi：`https://api.moonshot.cn/v1`
- 实现时通过官网网页查询核对两家推荐模型 ID 和思考参数预设，将结果作为**带核对日期与官方来源 URL 的常量级快照**写死在代码/预设 JSON 中，并在报告中记录；允许手输新模型，不把下拉列表当服务支持判定，也不因每次运行联网结果不同而动态漂移。

### 4.2 URL 拼接与预览

实现一个纯函数供 UI 和 HTTP 客户端共用：

1. 去掉 BaseUrl 末尾多余 `/`；
2. 若末尾已经是 `/chat/completions`，原样使用；
3. 否则追加 `/chat/completions`；
4. 不自动补 `/v1`，不改写其他路径。

BaseUrl 下方常驻只读完整 URL 预览，输入每次变化立即刷新。非法/不完整输入显示可读校验状态，不发送请求。

必测：`https://api.deepseek.com/v1`、末尾多个斜杠、已含完整 endpoint、本地 `/v1`、含子路径的自定义服务；断言不会由函数主动追加 `/v1`（如输入 `https://api.deepseek.com` 结果必须是 `https://api.deepseek.com/chat/completions` 而非补 `/v1`），输入末尾 `/v1` 的本地服务只追加一次 `/chat/completions`。

### 4.3 本地服务快捷填入

仅 `ProviderType = Custom` 时，在 BaseUrl 附近显示四个小按钮：

| 按钮 | 只填入的 BaseUrl |
|---|---|
| Ollama | `http://localhost:11434/v1` |
| llama.cpp | `http://127.0.0.1:8080/v1` |
| Strata | `http://127.0.0.1:8080/v1` |
| Basalt | `http://127.0.0.1:8080/v1` |

点击只修改 BaseUrl，ApiKey、ModelName、参数等保持不变；地址仍可手改端口，URL 预览同步。非自定义厂商不显示这些按钮，不新增厂商类型。

### 4.4 API 高级设置完整控件

1. 超时秒数，默认 60，说明为无响应/空闲超时；
2. 可勾选发送的参数及值，按厂商/自定义显示；
3. `测试连接` 按钮，发最小 Chat Completions 请求并显示成功或错误；
4. `stream` 开关，默认开；
5. HTTP 代理地址；
6. 自定义请求头键值对，可增删；
7. 自定义额外 JSON 请求体，输入必须是 JSON 对象，发送时顶层浅覆盖。

主界面激活档案下拉与设置页同步，切换后下一轮立即使用新档案。

## 5. M4-3 `ChatClient`

### 5.1 请求接口与 JSON/Header 组装

客户端输入至少包括：解析后的档案、完整有序 messages（role/content）、取消令牌、流式增量回调。输出包含最终文本、是否完成、结束原因（完成/用户取消）及可用时的 `usage.prompt_tokens`。

- 请求体组装顺序固定：
  1. 用 `JsonNode` 建 `model`、`messages`、`stream`（初值 = `StreamEnabled`）与**已勾选**参数（按字段类型写 JSON number/int/string，未勾选绝不放入）；`EnabledParameters` 值本身非法（如 temperature 写字符串、max_tokens 非正整数）在发送前返回可读参数校验错误。
  2. 最后做 `ExtraJson` **顶层浅覆盖**（非对象则提示可读配置错误）；逐顶层键整体替换同名节点，不递归深合并（含 `model`/`messages`/`stream` 也按定案被覆盖）。
  3. 覆盖完成后**重新读取最终 `stream` 值**：必须是 JSON bool（缺失/非 bool 报可读配置错误），请求体和响应解析分支都使用这个最终 `stream`，杜绝“发 SSE 按非流式解析”。
- 请求头规则：
  - `ApiKey` 非空白时默认加 `Authorization: Bearer <ApiKey>`；`ApiKey` 为空/空白时**不加默认 Authorization**（本地服务允许用户自己填占位串）。
  - 自定义 Header 按名称不区分大小写检查：同名自定义 Header **替换**默认 Header（包括自定义 `Authorization` 覆盖 Bearer）；用 `TryAddWithoutValidation` 添加。属于实体/内容头的字段（如 `Content-Type`、`Content-Length`）必须写入 `request.Content.Headers`（先清掉默认 `application/json` 再覆盖 `Content-Type`），其余写 `request.Headers`，不能一律塞 `HttpRequestMessage.Headers` 导致静默丢弃。
- 代理按档案配置 `HttpClientHandler`（`UseProxy` 与代理地址校验）；客户端/handler 生命周期集中管理（如按规范化代理地址缓存或工厂注入 `HttpMessageHandler`），避免每请求泄漏 handler 也避免不同代理档案串用连接池。
- `HttpClient.Timeout = Timeout.InfiniteTimeSpan`，请求使用 `HttpCompletionOption.ResponseHeadersRead` 和自有空闲超时 CTS。

### 5.2 空闲超时（字节级重置）

- 默认 60 秒，档案正整数秒配置。
- **等响应头、读取非流式 body、流式读取期间都应用空闲超时**：为每次等待单独建立链接到用户取消令牌的超时 CTS 或使用 `CancellationTokenSource.CancelAfter(timeout)` 并在每次进度后重置；超时时必须把内部超时 token 与用户外部 `CancellationToken` 区分，用户取消返回取消状态，超时返回“请求超时无响应”错误。
- **流式响应体必须用底层 `Stream.ReadAsync(byte[]..., token)` 字节泵读取，每次 `ReadAsync` 实际返回 `>0` 字节立即重置超时计时**，再把字节送入增量 UTF-8 `Decoder` 与 SSE 增量解析器；`: keep-alive` 等心跳注释字节天然计入。禁止以“`ReadLineAsync` 返回一整行”为唯一重置点（否则服务器持续发半行字节也会误超时）。
- 增量解码使用可处理跨 Read 多字节 UTF-8 字符的有状态 `Decoder`，不能每个 Read 单独 `Encoding.UTF8.GetString` 造成汉字乱码；SSE 事件拼接兼容跨 Read 的 CRLF/LF。
- 持续正常输出即使总时长超过超时配置也不掐断；`stream=false` 时等响应头通常等价于整个生成等待上限，读非流式 body 同样按收到字节重置空闲计时。
- 取消与超时都必须真正终止网络等待（触发底层请求取消）；用户取消不触发超时错误文案。

### 5.3 SSE 与非流式解析容错

- 兼容 `\r\n`、`\n` 和流末尾无多余空行但仍构成完整事件的处理（遇 `[DONE]` 必结束）；以空行划分事件，处理 `data:` 后可选单个空格，同一事件多行 `data` 用 `\n` 拼接。
- 忽略 `:` 开头注释行但字节泵已重置超时；`data: [DONE]` 正常结束。
- 解析 `choices[*].delta.content` 非空字符串增量并顺序回调/累积；**容错处理首块只有 `delta.role`、后续块 `content` 为 null、`finish_reason` 块无 content、以及启用 usage 时 `choices: []` 的最终 usage 块**，这些都不能当协议错误抛掉。
- `usage.prompt_tokens` 有则记录（含流式尾部块），缺省不失败。
- 非流式按最终 `stream=false` 读取 `choices[0].message.content`；空 choices 或畸形 JSON 返回含状态码的可读协议错误（响应已非 2xx 走 5.4 错误体分支）。

### 5.4 错误处理与测试连接

- 非 2xx 在受空闲超时保护下完整读取错误 body，提取常见 `error.code` / `error.message`（非 JSON 也保留原文）；界面错误包含 HTTP 状态码和服务端真实 message/body。
- 识别标准 `context_length_exceeded`，并结合本地服务错误文本识别上下文超限；向 M5 暴露结构化错误类别（如 `ContextLengthExceeded`、`Timeout`、`UserCancelled`、`HttpError`、`ProtocolError`）供界面区分提示。
- 日志、错误和测试快照不得暴露完整 Authorization/ApiKey（错误体若服务端原样回显 Key 也需做已知 Key 子串脱敏）。
- `测试连接` 构造最小请求（默认 `model=档案 ModelName`、`messages=[{role:"user",content:"ping"}]`，初始 `stream=false` 便于结果直观），**仍走同一 JSON 组装/ExtraJson 浅覆盖、Header、代理、URL、超时与发送路径**；ExtraJson 若把 `stream` 覆盖为 `true`，必须按最终 `stream=true` 走流式解析判断成功/失败，其余顶层覆盖导致服务端拒绝时如实显示错误。测试按钮进行中可取消并防止重复点击并发测试。

## 6. 回环服务器自动化测试

使用测试进程内 C# HTTP Listener/Kestrel 等已可用能力搭建假 OpenAI 服务，不依赖外部 API。至少覆盖：

1. URL 拼接全部边界；
2. 只发送勾选参数，额外 JSON 顶层覆盖同名值，嵌套对象不深合并；
3. 自定义 Header 覆盖 Authorization，代理配置进入正确 handler；
4. 非流式 content 解析；
5. SSE CRLF/LF、多行 data、跨 Read 拆包、`[DONE]`、usage；
6. 慢速持续吐字总时长超过配置超时不被掐；
7. 两次数据间停止超过超时秒数被判超时；
8. 心跳持续到达会重置超时；**服务器持续发送不换行的半行 SSE 字节时也不误判超时**（证明按底层字节而非按行重置）；
9. 等响应头超时；多字节中文字符跨两次 Read 拆包后仍能正确解码无乱码；
10. 流式和非流式用户取消均迅速停止，且不会误报为超时；
11. 400/401/500 错误体、状态码、厂商错误码透传且 Key 脱敏；
12. `context_length_exceeded` 与本地服务文本型超限识别；
13. 测试连接确实走最小 Chat Completions 请求；档案 `StreamEnabled=true` 但测试初值 `false` 时，ExtraJson 覆盖 `"stream":true` 后按流式解析成功，ExtraJson 覆盖 `"messages"` 时同样按最终请求体发送；
14. 流式首块仅 `role`、中间块 `delta.content:null`、`finish_reason` 块、`choices:[]` usage 尾块不报错且文本正确；
15. 空 ApiKey 无默认 Authorization、自定义 Content-Type 进入内容头且不重复、自定义同名 Header 大小写不敏感覆盖。

短超时测试使用合理小值并容忍调度，不把 60 秒测试做成慢测试；持续输出用例需证明总时长与空闲时长语义差异。

## 7. 集成与完成证据

- 在设置 UI 新建三种类型档案，检查预设、ComboBox 手输、URL 预览和四个本地快捷按钮。
- 切换激活档案，使用 fake client/回环服务证明下一轮采用新模型与参数，当前请求不被强制中断。
- 若用户已有本地 Ollama/Strata/Basalt，可做实际流式联调；没有则由回环端到端覆盖并注明未做真实服务联调。

标准命令：

```bash
dotnet test MyNote.sln -c Debug
dotnet build MyNote.sln -c Debug
```

完成报告写入 **`specs/verification/M4_REPORT.md`** 并提交 Git：档案持久化与 M0/M3 字段共存结果、预设核对日期/官方来源 URL 快照、URL 用例、回环服务器全部测试清单、字节级半行超时/心跳/UTF-8 分包/取消证据、ExtraJson `stream` 覆盖测试连接结果、右上角档案下拉与统一设置容器集成结果，以及真实 API 未调用或经用户授权联调的明确说明。
