using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyNote.Infrastructure;
using MyNote.Models;

namespace MyNote.Services;

public interface IChatClient
{
    Task<ChatResult> SendAsync(
        ModelProfile profile,
        IReadOnlyList<ChatMessage> messages,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<ChatToolDefinition>? tools = null);

    Task<ConnectionTestResult> TestConnectionAsync(
        ModelProfile profile,
        CancellationToken cancellationToken = default);
}

public sealed class ChatClient : IChatClient, IDisposable
{
    private readonly IAppLogger? _logger;
    private readonly Func<string?, HttpMessageHandler>? _handlerFactory;
    private readonly Dictionary<string, HttpClient> _clientsByProxy = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _clientsSync = new();
    private bool _disposed;

    public ChatClient(IAppLogger? logger = null, Func<string?, HttpMessageHandler>? handlerFactory = null)
    {
        _logger = logger;
        _handlerFactory = handlerFactory;
    }

    public Task<ChatResult> SendAsync(
        ModelProfile profile,
        IReadOnlyList<ChatMessage> messages,
        Action<string>? onDelta = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<ChatToolDefinition>? tools = null)
        => SendCoreAsync(profile, messages, onDelta, initialStreamOverride: null, cancellationToken, tools);

    public async Task<ConnectionTestResult> TestConnectionAsync(ModelProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        try
        {
            ChatResult result = await SendCoreAsync(
                profile,
                new[] { new ChatMessage("user", "ping") },
                onDelta: null,
                initialStreamOverride: false,
                cancellationToken,
                tools: null).ConfigureAwait(false);

            if (result.CompletionState == ChatCompletionState.UserCancelled)
            {
                return new ConnectionTestResult
                {
                    Success = false,
                    WasCancelled = true,
                    Message = "测试连接已取消。",
                    UsedStream = result.IsStream
                };
            }

            string preview = Sanitize(result.Content, profile);
            if (preview.Length > 200)
            {
                preview = preview[..200] + "…";
            }

            return new ConnectionTestResult
            {
                Success = true,
                UsedStream = result.IsStream,
                PromptTokens = result.PromptTokens,
                StatusCode = 200,
                Message = $"连接成功（{(result.IsStream ? "stream=true 流式" : "stream=false 非流式")}）：{(preview.Length > 0 ? preview : "（服务端返回空正文）")}"
            };
        }
        catch (ChatClientException ex)
        {
            _logger?.Log(AppLogLevel.Warn, $"测试连接失败：{ex.Message}");
            return new ConnectionTestResult
            {
                Success = false,
                UsedStream = ex.EffectiveStream ?? false,
                StatusCode = ex.StatusCode,
                Message = ex.Message
            };
        }
    }

    internal HttpClient GetOrCreateHttpClient(string? proxyUrl)
    {
        string key = (proxyUrl ?? string.Empty).Trim().TrimEnd('/');
        lock (_clientsSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_clientsByProxy.TryGetValue(key, out HttpClient? existing))
            {
                return existing;
            }

            string? normalizedProxy = key.Length == 0 ? null : key;
            HttpMessageHandler handler = _handlerFactory != null
                ? _handlerFactory(normalizedProxy)
                : CreateHttpClientHandler(normalizedProxy);

            var client = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _clientsByProxy[key] = client;
            return client;
        }
    }

    internal static HttpClientHandler CreateHttpClientHandler(string? proxyUrl)
    {
        if (!ModelProfileParameterCodec.TryValidateProxyUrl(proxyUrl, out string? error, out Uri? proxyUri))
        {
            throw new ChatClientException(ChatErrorKind.ConfigError, error!);
        }

        return new HttpClientHandler
        {
            UseProxy = proxyUri != null,
            Proxy = proxyUri != null ? new WebProxy(proxyUri) : null
        };
    }

    internal static string SerializeToolsJson(IReadOnlyList<ChatToolDefinition>? tools)
    {
        if (tools == null || tools.Count == 0)
        {
            return "[]";
        }

        var array = new JsonArray();
        foreach (ChatToolDefinition tool in tools)
        {
            array.Add(tool.ToToolNode());
        }

        return array.ToJsonString(SettingsJson.Options);
    }

    internal static string BuildRequestJson(
        ModelProfile profile,
        IReadOnlyList<ChatMessage> messages,
        bool? initialStreamOverride,
        out string url,
        out bool finalStream,
        IReadOnlyList<ChatToolDefinition>? tools = null)
    {
        if (!ModelProfileUrl.TryBuildChatCompletionsUrl(profile.BaseUrl, out url, out string? urlError))
        {
            throw new ChatClientException(ChatErrorKind.ConfigError, urlError!);
        }

        if (profile.IdleTimeoutSeconds < 1)
        {
            throw new ChatClientException(ChatErrorKind.ConfigError, "超时时间（无响应/空闲超时秒数）必须是 >=1 的正整数。");
        }

        if (!ModelProfileParameterCodec.TryValidateProxyUrl(profile.ProxyUrl, out string? proxyError, out _))
        {
            throw new ChatClientException(ChatErrorKind.ConfigError, proxyError!);
        }

        if (messages == null)
        {
            throw new ChatClientException(ChatErrorKind.ConfigError, "messages 不能为 null。");
        }

        var root = new JsonObject
        {
            ["model"] = profile.ModelName ?? string.Empty
        };

        var messageArray = new JsonArray();
        foreach (ChatMessage message in ToolCallHistorySanitizer.Sanitize(messages))
        {
            var messageObject = new JsonObject
            {
                ["role"] = message.Role ?? string.Empty
            };
            if (message.Role == ChatRoles.Assistant
                && message.ToolCalls is { Count: > 0 }
                && string.IsNullOrEmpty(message.Content))
            {
                messageObject["content"] = null;
            }
            else
            {
                messageObject["content"] = message.Content ?? string.Empty;
            }

            if (message.ToolCalls is { Count: > 0 })
            {
                var callsArray = new JsonArray();
                foreach (ToolCallInfo call in message.ToolCalls)
                {
                    callsArray.Add(new JsonObject
                    {
                        ["id"] = call.Id ?? string.Empty,
                        ["type"] = string.IsNullOrWhiteSpace(call.Type) ? "function" : call.Type,
                        ["function"] = new JsonObject
                        {
                            ["name"] = call.Function?.Name ?? string.Empty,
                            ["arguments"] = call.Function?.Arguments ?? string.Empty
                        }
                    });
                }
                messageObject["tool_calls"] = callsArray;
            }

            if (!string.IsNullOrEmpty(message.ToolCallId))
            {
                messageObject["tool_call_id"] = message.ToolCallId;
            }

            messageArray.Add(messageObject);
        }

        root["messages"] = messageArray;
        root["stream"] = initialStreamOverride ?? profile.StreamEnabled;

        if (tools is { Count: > 0 })
        {
            var toolsArray = new JsonArray();
            foreach (ChatToolDefinition tool in tools)
            {
                toolsArray.Add(tool.ToToolNode());
            }
            root["tools"] = toolsArray;
        }

        foreach (ProfileParameter parameter in profile.EnabledParameters ?? new List<ProfileParameter>())
        {
            if (parameter == null || !parameter.Enabled)
            {
                continue;
            }

            if (!ModelProfileParameterCodec.TryBuildJsonNode(parameter, out JsonNode? node, out string? paramError))
            {
                throw new ChatClientException(ChatErrorKind.ConfigError, paramError!);
            }

            string name = parameter.Name.Trim();
            root.Remove(name);
            root[name] = node;
        }

        if (!string.IsNullOrWhiteSpace(profile.ExtraJson))
        {
            JsonNode? extraNode;
            try
            {
                extraNode = JsonNode.Parse(profile.ExtraJson);
            }
            catch (JsonException ex)
            {
                throw new ChatClientException(ChatErrorKind.ConfigError, "自定义额外 JSON（ExtraJson）不是合法 JSON：" + ex.Message, innerException: ex);
            }

            if (extraNode is not JsonObject extraObject)
            {
                throw new ChatClientException(ChatErrorKind.ConfigError, "自定义额外 JSON（ExtraJson）必须是 JSON 对象（顶层 { ... }），不能是数组、数字或字符串。");
            }

            foreach (KeyValuePair<string, JsonNode?> pair in extraObject)
            {
                root[pair.Key] = pair.Value?.DeepClone();
            }
        }

        if (root["stream"] is not JsonValue streamValue || !streamValue.TryGetValue(out finalStream))
        {
            throw new ChatClientException(ChatErrorKind.ConfigError, "ExtraJson 覆盖后的最终 stream 字段必须是 JSON 布尔值（true 或 false）。");
        }

        if (finalStream && !root.ContainsKey("stream_options") && IsOfficialCloudHost(url))
        {
            root["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        return root.ToJsonString(SettingsJson.Options);
    }

    private async Task<ChatResult> SendCoreAsync(
        ModelProfile profile,
        IReadOnlyList<ChatMessage> messages,
        Action<string>? onDelta,
        bool? initialStreamOverride,
        CancellationToken userToken,
        IReadOnlyList<ChatToolDefinition>? tools)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ObjectDisposedException.ThrowIf(_disposed, this);

        string url = string.Empty;
        bool finalStream = initialStreamOverride ?? profile.StreamEnabled;
        var contentBuilder = new StringBuilder();
        int? promptTokens = null;
        int? completionTokens = null;

        try
        {
            if (userToken.IsCancellationRequested)
            {
                return BuildCancelledResult(finalStream, contentBuilder.ToString(), promptTokens);
            }

            string jsonBody = BuildRequestJson(profile, messages, initialStreamOverride, out url, out finalStream, tools);
            TokenLogContext logContext = BuildTokenLogContext(profile, messages, tools);
            TimeSpan idleTimeout = TimeSpan.FromSeconds(profile.IdleTimeoutSeconds);
            HttpClient httpClient = GetOrCreateHttpClient(string.IsNullOrWhiteSpace(profile.ProxyUrl) ? null : profile.ProxyUrl.Trim());
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(userToken);

            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            };
            ApplyHeaders(request, profile);

            _logger?.Log(AppLogLevel.Info, $"LLM 请求开始：{url}（stream={finalStream}，空闲超时 {profile.IdleTimeoutSeconds}s，tools={(tools?.Count ?? 0)}）");

            HttpResponseMessage response;
            using (var headerTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(userToken))
            {
                headerTimeoutCts.CancelAfter(idleTimeout);
                try
                {
                    response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeoutCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsCancellationLike(ex))
                {
                    if (userToken.IsCancellationRequested)
                    {
                        return BuildCancelledResult(finalStream, contentBuilder.ToString(), promptTokens);
                    }

                    throw new ChatClientException(ChatErrorKind.Timeout, BuildTimeoutMessage(profile.IdleTimeoutSeconds, "等待响应头"), innerException: ex);
                }
                catch (HttpRequestException ex)
                {
                    throw new ChatClientException(ChatErrorKind.HttpError, "网络连接失败：" + Sanitize(ex.Message, profile), innerException: ex);
                }
            }

            using (response)
            {
                int statusCode = (int)response.StatusCode;
                if (statusCode < 200 || statusCode >= 300)
                {
                    await ThrowForNonSuccessAsync(response, profile, idleTimeout, userToken, contentBuilder, promptTokens).ConfigureAwait(false);
                }

                await using Stream bodyStream = await response.Content.ReadAsStreamAsync(requestCts.Token).ConfigureAwait(false);
                if (!finalStream)
                {
                    return await ReadNonStreamingAsync(bodyStream, statusCode, profile, idleTimeout, contentBuilder, promptTokens, completionTokens, userToken, logContext, url).ConfigureAwait(false);
                }

                return await ReadStreamingAsync(
                    bodyStream,
                    profile,
                    idleTimeout,
                    onDelta,
                    contentBuilder,
                    userToken,
                    () =>
                    {
                        try { requestCts.Cancel(); } catch (ObjectDisposedException) { }
                    },
                    logContext,
                    requestUrl: url).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (userToken.IsCancellationRequested && IsCancellationLike(ex))
        {
            return BuildCancelledResult(finalStream, contentBuilder.ToString(), promptTokens);
        }
        catch (ChatClientException ex)
        {
            ex.EffectiveStream ??= finalStream;
            ex.PartialContent ??= contentBuilder.ToString();
            throw;
        }
        catch (HttpRequestException ex) when (!userToken.IsCancellationRequested)
        {
            throw new ChatClientException(ChatErrorKind.HttpError, "网络传输中断：" + Sanitize(ex.Message, profile), partialContent: contentBuilder.ToString(), innerException: ex);
        }
    }

    private async Task<ChatResult> ReadNonStreamingAsync(
        Stream bodyStream,
        int statusCode,
        ModelProfile profile,
        TimeSpan idleTimeout,
        StringBuilder contentBuilder,
        int? promptTokens,
        int? completionTokens,
        CancellationToken userToken,
        TokenLogContext logContext,
        string requestUrl)
    {
        byte[] bodyBytes = await ReadAllBytesWithIdleTimeoutAsync(bodyStream, idleTimeout, userToken).ConfigureAwait(false);
        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(bodyBytes);
        }
        catch (JsonException ex)
        {
            throw new ChatClientException(
                ChatErrorKind.ProtocolError,
                $"HTTP {statusCode} 非流式响应不是合法 JSON：{ex.Message}",
                statusCode: statusCode,
                innerException: ex);
        }

        if (rootNode is not JsonObject root
            || root["choices"] is not JsonArray choices
            || choices.Count == 0
            || choices[0] is not JsonObject firstChoice
            || firstChoice["message"] is not JsonObject message)
        {
            throw new ChatClientException(
                ChatErrorKind.ProtocolError,
                $"HTTP {statusCode} 非流式响应缺少有效的 choices[0].message（例如 choices 为空或 JSON 结构畸形）。",
                statusCode: statusCode);
        }

        string text = ExtractContentString(message["content"]) ?? string.Empty;
        JsonNode? usage = root["usage"];
        int? tokens = ExtractUsageTokens(usage, "prompt_tokens") ?? promptTokens;
        int? outTokens = ExtractUsageTokens(usage, "completion_tokens") ?? completionTokens;
        int? cacheHitTokens = ExtractCacheHitTokens(usage);
        int? cacheMissTokens = ExtractUsageTokens(usage, "prompt_cache_miss_tokens");
        int? reasoningTokens = ExtractNestedUsageTokens(usage, "completion_tokens_details", "reasoning_tokens");
        string? finishReason = ReadStringOrNull(firstChoice["finish_reason"]);
        List<ToolCallInfo> toolCalls = ReadToolCallsFromArray(message["tool_calls"]);
        if (toolCalls.Any(t => t.Function.Arguments.Length > MaxToolArgumentsChars))
        {
            throw new ChatClientException(ChatErrorKind.ProtocolError, "本次工具参数输出异常已中止", statusCode: statusCode)
            {
                IsToolArgumentOverflow = true,
                EffectiveStream = false
            };
        }

        LogTokenStats(logContext, false, requestUrl, "completed", finishReason, text.Length,
            toolCalls.Sum(t => t.Function.Arguments.Length), tokens, outTokens, cacheHitTokens, cacheMissTokens, reasoningTokens);

        return new ChatResult
        {
            Content = text,
            CompletionState = ChatCompletionState.Completed,
            IsStream = false,
            PromptTokens = tokens,
            CompletionTokens = outTokens,
            CacheHitTokens = cacheHitTokens,
            CacheMissTokens = cacheMissTokens,
            ReasoningTokens = reasoningTokens,
            FinishReason = finishReason,
            ToolCalls = toolCalls
        };
    }

    internal const int MaxToolArgumentsChars = 30000;

    private async Task<ChatResult> ReadStreamingAsync(
        Stream bodyStream,
        ModelProfile profile,
        TimeSpan idleTimeout,
        Action<string>? onDelta,
        StringBuilder contentBuilder,
        CancellationToken userToken,
        Action cancelStreamForOverflow,
        TokenLogContext logContext,
        string requestUrl)
    {
        var parser = new SseIncrementalParser();
        Decoder decoder = Encoding.UTF8.GetDecoder();
        byte[] buffer = new byte[16384];
        char[] charBuffer = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length) + 1];
        var toolBuffers = new SortedDictionary<int, ToolCallAccumulator>();
        int? promptTokens = null;
        int? completionTokens = null;
        int? cacheHitTokens = null;
        int? cacheMissTokens = null;
        int? reasoningTokens = null;
        string? finishReason = null;
        bool done = false;
        bool overflowCancelled = false;

        try
        {
            while (!done)
            {
                int read = await ReadChunkWithIdleTimeoutAsync(bodyStream, buffer, idleTimeout, userToken).ConfigureAwait(false);
                bool isFinal = read == 0;
                int charCount;
                if (read > 0)
                {
                    charCount = decoder.GetChars(buffer, 0, read, charBuffer, 0, flush: false);
                }
                else
                {
                    charCount = decoder.GetChars(Array.Empty<byte>(), 0, 0, charBuffer, 0, flush: true);
                }

                List<string> events = parser.Append(new string(charBuffer, 0, charCount), isFinal);
                foreach (string data in events)
                {
                    if (data.Trim() == "[DONE]")
                    {
                        done = true;
                        break;
                    }

                    JsonNode? node;
                    try
                    {
                        node = JsonNode.Parse(data);
                    }
                    catch (JsonException ex)
                    {
                        throw new ChatClientException(ChatErrorKind.ProtocolError, $"SSE data 不是合法 JSON：{ex.Message}", partialContent: contentBuilder.ToString(), innerException: ex);
                    }

                    if (node is not JsonObject chunk)
                    {
                        throw new ChatClientException(ChatErrorKind.ProtocolError, "SSE data 的 JSON 根节点不是对象。", partialContent: contentBuilder.ToString());
                    }

                    promptTokens = ExtractUsageTokens(chunk["usage"], "prompt_tokens") ?? promptTokens;
                    completionTokens = ExtractUsageTokens(chunk["usage"], "completion_tokens") ?? completionTokens;
                    cacheHitTokens = ExtractCacheHitTokens(chunk["usage"]) ?? cacheHitTokens;
                    cacheMissTokens = ExtractUsageTokens(chunk["usage"], "prompt_cache_miss_tokens") ?? cacheMissTokens;
                    reasoningTokens = ExtractNestedUsageTokens(chunk["usage"], "completion_tokens_details", "reasoning_tokens") ?? reasoningTokens;
                    if (chunk["choices"] is JsonArray choices)
                    {
                        foreach (JsonNode? choiceNode in choices)
                        {
                            if (choiceNode is not JsonObject choice)
                            {
                                continue;
                            }

                            string? fr = ReadStringOrNull(choice["finish_reason"]);
                            if (!string.IsNullOrEmpty(fr))
                            {
                                finishReason = fr;
                            }

                            if (choice["delta"] is JsonObject delta)
                            {
                                string? piece = ExtractContentString(delta["content"]);
                                if (!string.IsNullOrEmpty(piece))
                                {
                                    contentBuilder.Append(piece);
                                    onDelta?.Invoke(piece);
                                }

                                if (delta["tool_calls"] is JsonArray deltaCalls)
                                {
                                    foreach (JsonNode? callNode in deltaCalls)
                                    {
                                        if (callNode is not JsonObject callObject)
                                        {
                                            continue;
                                        }

                                        int toolIndex = ReadToolCallIndex(callObject["index"]);
                                        if (!toolBuffers.TryGetValue(toolIndex, out ToolCallAccumulator? acc))
                                        {
                                            acc = new ToolCallAccumulator();
                                            toolBuffers[toolIndex] = acc;
                                        }

                                        acc.Append(callObject);
                                        if (acc.Arguments.Length > MaxToolArgumentsChars || acc.HasSevereRepetition())
                                        {
                                            overflowCancelled = true;
                                            cancelStreamForOverflow();
                                            throw new ChatClientException(ChatErrorKind.ProtocolError, "本次工具参数输出异常已中止")
                                            {
                                                IsToolArgumentOverflow = true,
                                                EffectiveStream = true
                                            };
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                if (isFinal)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (overflowCancelled)
        {
            LogTokenStats(logContext, true, requestUrl, "aborted", finishReason, contentBuilder.Length,
                toolBuffers.Values.Sum(b => b.Arguments.Length), promptTokens, completionTokens, cacheHitTokens, cacheMissTokens, reasoningTokens);
            throw new ChatClientException(ChatErrorKind.ProtocolError, "本次工具参数输出异常已中止")
            {
                IsToolArgumentOverflow = true,
                EffectiveStream = true
            };
        }
        catch (Exception ex)
        {
            LogTokenStats(logContext, true, requestUrl, ex is OperationCanceledException ? "cancelled" : "error", finishReason, contentBuilder.Length,
                toolBuffers.Values.Sum(b => b.Arguments.Length), promptTokens, completionTokens, cacheHitTokens, cacheMissTokens, reasoningTokens);
            throw;
        }

        var toolCalls = new List<ToolCallInfo>();
        foreach (KeyValuePair<int, ToolCallAccumulator> pair in toolBuffers)
        {
            toolCalls.Add(pair.Value.Build());
        }

        LogTokenStats(logContext, true, requestUrl, "completed", finishReason, contentBuilder.Length,
            toolCalls.Sum(t => t.Function.Arguments.Length), promptTokens, completionTokens, cacheHitTokens, cacheMissTokens, reasoningTokens);

        return new ChatResult
        {
            Content = contentBuilder.ToString(),
            CompletionState = ChatCompletionState.Completed,
            IsStream = true,
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            CacheHitTokens = cacheHitTokens,
            CacheMissTokens = cacheMissTokens,
            ReasoningTokens = reasoningTokens,
            FinishReason = finishReason,
            ToolCalls = toolCalls
        };
    }

    private static int ReadToolCallIndex(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<int>(out int index)) return Math.Max(0, index);
            if (value.TryGetValue<long>(out long longIndex)) return (int)Math.Clamp(longIndex, 0, int.MaxValue);
        }
        return 0;
    }

    private static List<ToolCallInfo> ReadToolCallsFromArray(JsonNode? node)
    {
        var result = new List<ToolCallInfo>();
        if (node is not JsonArray array) return result;
        foreach (JsonNode? item in array)
        {
            if (item is not JsonObject obj) continue;
            string arguments = ExtractContentString(obj["function"]?["arguments"])
                ?? obj["function"]?["arguments"]?.ToJsonString()
                ?? string.Empty;
            result.Add(new ToolCallInfo
            {
                Id = ReadStringOrNull(obj["id"]) ?? string.Empty,
                Type = ReadStringOrNull(obj["type"]) ?? "function",
                Function = new ToolCallFunction
                {
                    Name = ReadStringOrNull(obj["function"]?["name"]) ?? string.Empty,
                    Arguments = arguments
                }
            });
        }
        return result;
    }

    private sealed class ToolCallAccumulator
    {
        private readonly StringBuilder _id = new();
        private readonly StringBuilder _type = new();
        private readonly StringBuilder _name = new();
        private readonly StringBuilder _arguments = new();

        public StringBuilder Arguments => _arguments;

        public void Append(JsonObject obj)
        {
            AppendIfPresent(_id, obj["id"]);
            AppendIfPresent(_type, obj["type"]);
            if (obj["function"] is JsonObject fn)
            {
                AppendIfPresent(_name, fn["name"]);
                AppendIfPresent(_arguments, fn["arguments"]);
            }
        }

        public ToolCallInfo Build() => new()
        {
            Id = _id.ToString(),
            Type = _type.Length > 0 ? _type.ToString() : "function",
            Function = new ToolCallFunction
            {
                Name = _name.ToString(),
                Arguments = _arguments.ToString()
            }
        };

        public bool HasSevereRepetition()
        {
            string text = _arguments.ToString();
            if (text.Length < 128) return false;
            for (int unitLength = 8; unitLength <= 128; unitLength += 4)
            {
                if (text.Length < unitLength * 16) continue;
                int start = text.Length - unitLength;
                var distinct = new HashSet<char>();
                for (int k = start; k < start + unitLength; k++) distinct.Add(text[k]);
                if (distinct.Count < 3) continue;

                bool repeated = true;
                for (int r = 1; r < 16; r++)
                {
                    if (string.CompareOrdinal(text, start, text, start - r * unitLength, unitLength) != 0)
                    {
                        repeated = false;
                        break;
                    }
                }

                if (repeated) return true;
            }

            return false;
        }

        private static void AppendIfPresent(StringBuilder builder, JsonNode? node)
        {
            string? value = ExtractContentString(node);
            if (!string.IsNullOrEmpty(value))
            {
                builder.Append(value);
            }
        }
    }

    private async Task ThrowForNonSuccessAsync(
        HttpResponseMessage response,
        ModelProfile profile,
        TimeSpan idleTimeout,
        CancellationToken userToken,
        StringBuilder contentBuilder,
        int? promptTokens)
    {
        int statusCode = (int)response.StatusCode;
        byte[] bodyBytes;
        try
        {
            await using Stream errorStream = await response.Content.ReadAsStreamAsync(userToken).ConfigureAwait(false);
            bodyBytes = await ReadAllBytesWithIdleTimeoutAsync(errorStream, idleTimeout, userToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (userToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(userToken);
        }
        catch (ChatClientException ex) when (ex.Kind == ChatErrorKind.Timeout)
        {
            bodyBytes = Array.Empty<byte>();
        }

        string rawBody = Encoding.UTF8.GetString(bodyBytes);
        string? serverCode = null;
        string? serverMessage = null;
        string? errorType = null;

        try
        {
            if (JsonNode.Parse(rawBody) is JsonObject root)
            {
                if (root["error"] is JsonObject errorObj)
                {
                    serverMessage = ReadStringOrNull(errorObj["message"]);
                    serverCode = ReadLooseString(errorObj["code"]);
                    errorType = ReadStringOrNull(errorObj["type"]);
                }
                else if (ReadStringOrNull(root["error"]) is string errorText)
                {
                    serverMessage = errorText;
                }

                serverMessage ??= ReadStringOrNull(root["message"]);
                serverCode ??= ReadLooseString(root["code"]);
            }
        }
        catch (JsonException)
        {
        }

        string effectiveMessage = !string.IsNullOrWhiteSpace(serverMessage) ? serverMessage : rawBody;
        string redactedMessage = Sanitize(effectiveMessage, profile);
        string redactedCode = Sanitize(serverCode, profile);
        if (string.IsNullOrWhiteSpace(redactedMessage))
        {
            redactedMessage = response.ReasonPhrase ?? "无错误详情";
        }

        if (IsContextLengthExceeded(serverCode, errorType, serverMessage, rawBody))
        {
            string full = $"HTTP {statusCode}：当前会话上下文已满，请新建会话或精简提问/参考内容。服务端原始消息：{redactedMessage}"
                + (string.IsNullOrWhiteSpace(redactedCode) ? string.Empty : $"（错误码：{redactedCode}）");
            _logger?.Log(AppLogLevel.Warn, full);
            throw new ChatClientException(ChatErrorKind.ContextLengthExceeded, full, statusCode, redactedCode, redactedMessage, contentBuilder.ToString());
        }

        string httpErrorMessage = $"HTTP {statusCode} 请求失败"
            + (string.IsNullOrWhiteSpace(redactedCode) ? string.Empty : $"（错误码：{redactedCode}）")
            + $"：{redactedMessage}";
        _logger?.Log(AppLogLevel.Warn, httpErrorMessage);
        throw new ChatClientException(ChatErrorKind.HttpError, httpErrorMessage, statusCode, redactedCode, redactedMessage, contentBuilder.ToString());
    }

    private static async Task<byte[]> ReadAllBytesWithIdleTimeoutAsync(Stream stream, TimeSpan idleTimeout, CancellationToken userToken)
    {
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (true)
        {
            int read = await ReadChunkWithIdleTimeoutAsync(stream, buffer, idleTimeout, userToken).ConfigureAwait(false);
            if (read == 0)
            {
                return ms.ToArray();
            }

            ms.Write(buffer, 0, read);
        }
    }

    private static async Task<int> ReadChunkWithIdleTimeoutAsync(Stream stream, byte[] buffer, TimeSpan idleTimeout, CancellationToken userToken)
    {
        userToken.ThrowIfCancellationRequested();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(userToken);
        timeoutCts.CancelAfter(idleTimeout);
        try
        {
            return await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (userToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(userToken);
        }
        catch (Exception ex) when (IsCancellationLike(ex) && timeoutCts.IsCancellationRequested)
        {
            throw new ChatClientException(ChatErrorKind.Timeout, BuildTimeoutMessage((int)Math.Round(idleTimeout.TotalSeconds)), innerException: ex);
        }
    }

    private static void ApplyHeaders(HttpRequestMessage request, ModelProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.ApiKey))
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + profile.ApiKey.Trim());
        }

        foreach (ProfileCustomHeader header in profile.CustomHeaders ?? new List<ProfileCustomHeader>())
        {
            if (!ModelProfileParameterCodec.IsValidHeaderName(header.Key))
            {
                throw new ChatClientException(ChatErrorKind.ConfigError, $"自定义请求头名称“{header.Key}”不合法或为空。");
            }

            string key = header.Key.Trim();
            string value = header.Value ?? string.Empty;
            if (IsContentHeader(key))
            {
                request.Content!.Headers.Remove(key);
                request.Content.Headers.TryAddWithoutValidation(key, value);
            }
            else
            {
                request.Headers.Remove(key);
                request.Content!.Headers.Remove(key);
                if (!request.Headers.TryAddWithoutValidation(key, value))
                {
                    request.Content.Headers.TryAddWithoutValidation(key, value);
                }
            }
        }
    }

    private static bool IsContentHeader(string key)
        => key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Allow", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Expires", StringComparison.OrdinalIgnoreCase)
            || key.Equals("Last-Modified", StringComparison.OrdinalIgnoreCase)
            || key.Equals("MIME-Version", StringComparison.OrdinalIgnoreCase);

    private static bool IsContextLengthExceeded(string? code, string? type, string? message, string rawBody)
    {
        string combined = string.Join("\n", code, type, message, rawBody).ToLowerInvariant();
        string[] needles =
        {
            "context_length_exceeded",
            "exceed_context_size_error",
            "context length",
            "context_length",
            "context window",
            "maximum context",
            "max context",
            "context size",
            "context limit",
            "too many tokens",
            "prompt is too long",
            "input is too long",
            "exceeds the context",
            "exceed the context",
            "available context",
            "上下文长度",
            "上下文超限",
            "上下文已满",
            "超过上下文",
            "超出上下文",
            "最大上下文"
        };
        return needles.Any(n => combined.Contains(n, StringComparison.Ordinal));
    }

    private static string Sanitize(string? text, ModelProfile profile)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string redacted = LogSanitizer.Redact(text);
        string apiKey = (profile.ApiKey ?? string.Empty).Trim();
        if (apiKey.Length >= 3)
        {
            redacted = redacted.Replace(apiKey, "***REDACTED***", StringComparison.Ordinal);
        }

        foreach (ProfileCustomHeader header in profile.CustomHeaders ?? new List<ProfileCustomHeader>())
        {
            if (header.Key.Trim().Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(header.Value))
            {
                string customValue = header.Value.Trim();
                redacted = redacted.Replace(customValue, "***REDACTED***", StringComparison.Ordinal);
                if (customValue.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) && customValue.Length > 7)
                {
                    redacted = redacted.Replace(customValue[7..], "***REDACTED***", StringComparison.Ordinal);
                }
            }
        }

        return redacted;
    }

    private static bool IsCancellationLike(Exception ex)
        => ex is OperationCanceledException || (ex is HttpRequestException { InnerException: OperationCanceledException });

    private static string BuildTimeoutMessage(int seconds, string? phase = null)
        => $"请求超时无响应：{(string.IsNullOrEmpty(phase) ? "连续" : phase + "连续")} {seconds} 秒未收到任何字节或响应数据（无响应/空闲超时，非手动停止）。";

    private static ChatResult BuildCancelledResult(bool isStream, string content, int? promptTokens)
        => new()
        {
            Content = isStream ? content : string.Empty,
            CompletionState = ChatCompletionState.UserCancelled,
            IsStream = isStream,
            PromptTokens = promptTokens
        };

    private static string? ExtractContentString(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out string? s))
        {
            return s;
        }

        return null;
    }

    private static int? ExtractPromptTokens(JsonNode? usageNode)
        => ExtractUsageTokens(usageNode, "prompt_tokens");

    private sealed record TokenLogContext(
        string Model,
        int MessageCount,
        int SystemChars,
        int UserChars,
        int AssistantChars,
        int ToolChars,
        int ToolsChars,
        string SysToolsHash);

    private static bool IsOfficialCloudHost(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            && (uri.Host.Equals("api.deepseek.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("api.moonshot.cn", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("api.moonshot.ai", StringComparison.OrdinalIgnoreCase));

    private static TokenLogContext BuildTokenLogContext(
        ModelProfile profile,
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ChatToolDefinition>? tools)
    {
        int systemChars = 0, userChars = 0, assistantChars = 0, toolChars = 0;
        var sysBuilder = new StringBuilder();
        IReadOnlyList<ChatMessage> sanitized = ToolCallHistorySanitizer.Sanitize(messages);
        foreach (ChatMessage m in sanitized)
        {
            int len = m.Content?.Length ?? 0;
            if (m.Role == "system")
            {
                systemChars += len;
                sysBuilder.Append(m.Content).Append('\n');
            }
            else if (m.Role == ChatRoles.User) userChars += len;
            else if (m.Role == ChatRoles.Assistant) assistantChars += len;
            else if (m.Role == ChatRoles.Tool) toolChars += len;
        }

        int toolsChars = 0;
        if (tools is { Count: > 0 })
        {
            foreach (ChatToolDefinition tool in tools)
            {
                string json = tool.ToToolNode().ToJsonString();
                toolsChars += json.Length;
                sysBuilder.Append(json).Append('\n');
            }
        }

        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sysBuilder.ToString())))[..12].ToLowerInvariant();
        return new TokenLogContext(profile.ModelName ?? string.Empty, sanitized.Count, systemChars, userChars, assistantChars, toolChars, toolsChars, hash);
    }

    private static int? ExtractCacheHitTokens(JsonNode? usageNode)
        => ExtractUsageTokens(usageNode, "prompt_cache_hit_tokens")
            ?? ExtractNestedUsageTokens(usageNode, "prompt_tokens_details", "cached_tokens");

    private static int? ExtractNestedUsageTokens(JsonNode? usageNode, string parentName, string propertyName)
        => usageNode is JsonObject usage ? ExtractUsageTokens(usage[parentName], propertyName) : null;

    private void LogTokenStats(
        TokenLogContext ctx,
        bool isStream,
        string requestUrl,
        string state,
        string? finishReason,
        int contentChars,
        int toolArgsChars,
        int? promptTokens,
        int? completionTokens,
        int? cacheHitTokens,
        int? cacheMissTokens,
        int? reasoningTokens)
    {
        if (_logger == null)
        {
            return;
        }

        string? hitRate = null;
        if (cacheHitTokens is int hit)
        {
            long? denom = cacheMissTokens is int miss && (long)hit + miss > 0
                ? hit + miss
                : promptTokens is > 0 ? promptTokens : null;
            if (denom is long d)
            {
                hitRate = ((double)hit / d * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";
            }
        }

        string? outInRatio = promptTokens is > 0 && completionTokens is int outTokens
            ? ((double)outTokens / promptTokens.Value).ToString("0.###", CultureInfo.InvariantCulture)
            : null;

        string model = LogSanitizer.Redact(ctx.Model);
        string urlHost = Uri.TryCreate(requestUrl, UriKind.Absolute, out Uri? uri) ? uri.Host : "unknown";
        _logger.Log(AppLogLevel.Info,
            $"LLM Token 统计：model={model} host={urlHost} stream={isStream.ToString().ToLowerInvariant()} state={state}"
            + $" finish_reason={finishReason ?? "n/a"}"
            + $" prompt_tokens={FormatInt(promptTokens)} completion_tokens={FormatInt(completionTokens)} reasoning_tokens={FormatInt(reasoningTokens)}"
            + $" content_chars={contentChars} tool_args_chars={toolArgsChars}"
            + $" cache_hit_tokens={FormatInt(cacheHitTokens)} cache_miss_tokens={FormatInt(cacheMissTokens)} cache_hit_rate={hitRate ?? "n/a"}"
            + $" out_in_ratio={outInRatio ?? "n/a"}"
            + $" msg_count={ctx.MessageCount} sys_chars={ctx.SystemChars} user_chars={ctx.UserChars} assistant_chars={ctx.AssistantChars} tool_chars={ctx.ToolChars}"
            + $" tools_chars={ctx.ToolsChars} sys_tools_hash={ctx.SysToolsHash}");
    }

    private static string FormatInt(int? value)
        => value?.ToString(CultureInfo.InvariantCulture) ?? "n/a";

    private static int? ExtractUsageTokens(JsonNode? usageNode, string propertyName)
    {
        if (usageNode is JsonObject usage && usage[propertyName] is JsonValue value)
        {
            if (value.TryGetValue<int>(out int intTokens))
            {
                return intTokens;
            }

            if (value.TryGetValue<long>(out long longTokens))
            {
                return (int)Math.Clamp(longTokens, 0, int.MaxValue);
            }
        }

        return null;
    }

    private static string? ReadStringOrNull(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out string? s) ? s : null;

    private static string? ReadLooseString(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<string>(out string? s))
        {
            return s;
        }

        if (value.TryGetValue<long>(out long l))
        {
            return l.ToString(CultureInfo.InvariantCulture);
        }

        return null;
    }

    public void Dispose()
    {
        lock (_clientsSync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (HttpClient client in _clientsByProxy.Values)
            {
                client.Dispose();
            }

            _clientsByProxy.Clear();
        }
    }
}

internal sealed class SseIncrementalParser
{
    private readonly StringBuilder _buffer = new();
    private readonly List<string> _dataLines = new();

    public List<string> Append(string text, bool isFinal)
    {
        if (text.Length > 0)
        {
            _buffer.Append(text);
        }

        var events = new List<string>();
        int pos = 0;
        int consumed = 0;

        while (pos < _buffer.Length)
        {
            int breakIndex = -1;
            int breakLength = 0;
            for (int i = pos; i < _buffer.Length; i++)
            {
                char ch = _buffer[i];
                if (ch == '\n')
                {
                    breakIndex = i;
                    breakLength = 1;
                    break;
                }

                if (ch == '\r')
                {
                    if (i + 1 >= _buffer.Length && !isFinal)
                    {
                        breakIndex = -2;
                    }
                    else
                    {
                        breakIndex = i;
                        breakLength = (i + 1 < _buffer.Length && _buffer[i + 1] == '\n') ? 2 : 1;
                    }

                    break;
                }
            }

            if (breakIndex < 0)
            {
                break;
            }

            string line = _buffer.ToString(pos, breakIndex - pos);
            ProcessLine(line, events);
            pos = breakIndex + breakLength;
            consumed = pos;
        }

        if (consumed > 0)
        {
            _buffer.Remove(0, consumed);
        }

        if (isFinal)
        {
            if (_buffer.Length > 0)
            {
                ProcessLine(_buffer.ToString(), events);
                _buffer.Clear();
            }

            DispatchEvent(events);
        }

        return events;
    }

    private void ProcessLine(string line, List<string> events)
    {
        if (line.Length == 0)
        {
            DispatchEvent(events);
            return;
        }

        if (line[0] == ':')
        {
            return;
        }

        int colon = line.IndexOf(':');
        string field = colon >= 0 ? line[..colon] : line;
        string value = colon >= 0 ? line[(colon + 1)..] : string.Empty;
        if (value.StartsWith(' '))
        {
            value = value[1..];
        }

        if (field == "data")
        {
            _dataLines.Add(value);
        }
    }

    private void DispatchEvent(List<string> events)
    {
        if (_dataLines.Count == 0)
        {
            return;
        }

        events.Add(string.Join("\n", _dataLines));
        _dataLines.Clear();
    }
}
