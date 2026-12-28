using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class ChatClientLoopbackTests
{
    private static ModelProfile BaseProfile(LoopbackChatServer server) => new()
    {
        Id = "test-profile",
        Name = "回环测试档案",
        ProviderType = ProfileProviderTypes.Custom,
        BaseUrl = server.BaseUrl + "/v1",
        ApiKey = string.Empty,
        ModelName = "loop-model",
        IdleTimeoutSeconds = 2,
        StreamEnabled = false
    };

    private static string SseChunk(string? content, string? role = null, string? finishReason = null)
    {
        var delta = new JsonObject();
        if (role != null) delta["role"] = role;
        if (content != null) delta["content"] = content;
        else if (role == null) delta["content"] = null;
        var root = new JsonObject
        {
            ["id"] = "chatcmpl-loop",
            ["object"] = "chat.completion.chunk",
            ["model"] = "loop-model",
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["delta"] = delta,
                ["finish_reason"] = finishReason
            })
        };
        return root.ToJsonString();
    }

    [Theory]
    [InlineData("https://api.deepseek.com/v1", "https://api.deepseek.com/v1/chat/completions")]
    [InlineData("https://api.deepseek.com/v1///", "https://api.deepseek.com/v1/chat/completions")]
    [InlineData("https://api.deepseek.com/v1/chat/completions", "https://api.deepseek.com/v1/chat/completions")]
    [InlineData("https://api.deepseek.com/v1/chat/completions/", "https://api.deepseek.com/v1/chat/completions")]
    [InlineData("http://localhost:11434/v1", "http://localhost:11434/v1/chat/completions")]
    [InlineData("http://127.0.0.1:8080/v1///", "http://127.0.0.1:8080/v1/chat/completions")]
    [InlineData("https://api.deepseek.com", "https://api.deepseek.com/chat/completions")]
    [InlineData("https://proxy.example.com/custom/sub/path", "https://proxy.example.com/custom/sub/path/chat/completions")]
    [InlineData("  http://127.0.0.1:9000/openai/  ", "http://127.0.0.1:9000/openai/chat/completions")]
    public void UrlBuilder_Boundaries_NoAutoV1_NoDuplicateEndpoint(string input, string expected)
    {
        Assert.Equal(expected, ModelProfileUrl.BuildChatCompletionsUrl(input));
        Assert.True(ModelProfileUrl.TryBuildChatCompletionsUrl(input, out string built, out string? error));
        Assert.Equal(expected, built);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a url")]
    [InlineData("ftp://example.com/v1")]
    public void UrlBuilder_InvalidInputs_ReportReadableValidation(string input)
    {
        Assert.False(ModelProfileUrl.TryBuildChatCompletionsUrl(input, out _, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public async Task EnabledParameters_OnlyCheckedSent_WithNativeJsonTypes()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Json("{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}]}");
        ModelProfile profile = BaseProfile(server);
        profile.EnabledParameters = new List<ProfileParameter>
        {
            new() { Name = "temperature", Kind = ProfileParameterKinds.Number, Enabled = true, Value = "0.7" },
            new() { Name = "top_p", Kind = ProfileParameterKinds.Number, Enabled = false, Value = "0.9" },
            new() { Name = "max_tokens", Kind = ProfileParameterKinds.Integer, Enabled = true, Value = "128" },
            new() { Name = "reasoning_effort", Kind = ProfileParameterKinds.String, Enabled = true, Value = "high" },
            new() { Name = "top_k", Kind = ProfileParameterKinds.Integer, Enabled = true, Value = "40" },
            new() { Name = "stream_enabled_custom", Kind = ProfileParameterKinds.String, Enabled = false, Value = "x" }
        };

        ChatResult result = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("system", "sys"), new ChatMessage("user", "你好") });

        Assert.True(result.IsCompleted);
        Assert.Equal("ok", result.Content);
        RawHttpRequest sent = Assert.Single(server.Requests);
        Assert.Equal("/v1/chat/completions", sent.RawTarget);
        JsonObject body = JsonNode.Parse(sent.BodyText)!.AsObject();
        Assert.Equal("loop-model", body["model"]!.GetValue<string>());
        Assert.False(body["stream"]!.GetValue<bool>());
        Assert.Equal(JsonValueKind.Number, body["temperature"]!.GetValueKind());
        Assert.Equal(0.7, body["temperature"]!.GetValue<double>(), 6);
        Assert.False(body.ContainsKey("top_p"));
        Assert.Equal(JsonValueKind.Number, body["max_tokens"]!.GetValueKind());
        Assert.Equal(128, body["max_tokens"]!.GetValue<long>());
        Assert.Equal("high", body["reasoning_effort"]!.GetValue<string>());
        Assert.Equal(40, body["top_k"]!.GetValue<long>());
        Assert.False(body.ContainsKey("stream_enabled_custom"));
        Assert.Equal(2, body["messages"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("temperature", "number", "abc")]
    [InlineData("temperature", "string", "0.7")]
    [InlineData("top_p", "string", "0.9")]
    [InlineData("max_tokens", "integer", "0")]
    [InlineData("max_tokens", "integer", "-5")]
    [InlineData("max_tokens", "number", "12.5")]
    [InlineData("max_completion_tokens", "string", "1024")]
    [InlineData("temperature", "number", "NaN")]
    public async Task InvalidEnabledParameters_RejectedBeforeSend(string name, string kind, string value)
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Json("{\"choices\":[{\"message\":{\"content\":\"never\"}}]}");
        ModelProfile profile = BaseProfile(server);
        profile.EnabledParameters = new List<ProfileParameter>
        {
            new() { Name = name, Kind = kind, Enabled = true, Value = value }
        };

        var ex = await Assert.ThrowsAsync<ChatClientException>(() =>
            new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "hi") }));
        Assert.Equal(ChatErrorKind.ConfigError, ex.Kind);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task InvalidParameters_WhenDisabled_DoNotBlockOrEnterBody()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Json("{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");
        ModelProfile profile = BaseProfile(server);
        profile.EnabledParameters.Add(new ProfileParameter { Name = "temperature", Kind = ProfileParameterKinds.String, Enabled = false, Value = "不合法但未勾选" });

        ChatResult r = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "hi") });
        Assert.True(r.IsCompleted);
        Assert.DoesNotContain("temperature", server.Requests[0].BodyText);
    }

    [Fact]
    public async Task ExtraJson_ShallowOverride_OverridesParametersModelMessages_AndStreamFalse()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Json("{\"choices\":[{\"message\":{\"content\":\"非流式覆盖成功\"}}],\"usage\":{\"prompt_tokens\":11}}");
        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = true;
        profile.ModelName = "original-model";
        profile.EnabledParameters.Add(new ProfileParameter { Name = "temperature", Kind = ProfileParameterKinds.Number, Enabled = true, Value = "0.7" });
        profile.ExtraJson = """
            {
              "stream": false,
              "temperature": "0.7-string-from-extra",
              "model": "extra-model",
              "messages": [{"role": "user", "content": "ExtraJson 覆盖后的消息"}]
            }
            """;

        var deltas = new List<string>();
        ChatResult result = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "原始消息") }, deltas.Add);

        Assert.True(result.IsCompleted);
        Assert.False(result.IsStream);
        Assert.Equal("非流式覆盖成功", result.Content);
        Assert.Equal(11, result.PromptTokens);
        Assert.Empty(deltas);

        JsonObject body = JsonNode.Parse(server.Requests[0].BodyText)!.AsObject();
        Assert.False(body["stream"]!.GetValue<bool>());
        Assert.Equal("0.7-string-from-extra", body["temperature"]!.GetValue<string>());
        Assert.Equal("extra-model", body["model"]!.GetValue<string>());
        Assert.Single(body["messages"]!.AsArray());
        Assert.Equal("ExtraJson 覆盖后的消息", body["messages"]![0]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task ExtraJson_ShallowOverride_ExtraNestedObjectReplacesWholeTopLevelNode()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Json("{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");
        ModelProfile profile = BaseProfile(server);
        profile.ExtraJson = "{\"stream_options\":{\"include_usage\":true},\"nested\":{\"only\":1}}";

        await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "hi") });
        JsonObject body = JsonNode.Parse(server.Requests[0].BodyText)!.AsObject();
        Assert.True(body["stream_options"]!["include_usage"]!.GetValue<bool>());
        Assert.Equal(1, body["nested"]!["only"]!.GetValue<int>());
        Assert.Single(body["nested"]!.AsObject());
    }

    [Fact]
    public async Task ExtraJson_StreamTrue_OverridesStreamFalse_ParsesAsSse()
    {
        await using var server = new LoopbackChatServer();
        server.AsyncHandler = async _ =>
        {
            await Task.CompletedTask;
            return RawHttpResponse.Sse(
                "data: " + SseChunk("甲") + "\n\n" +
                "data: " + SseChunk("乙") + "\n\n" +
                "data: [DONE]\n\n");
        };
        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = false;
        profile.ExtraJson = "{\"stream\": true}";

        var deltas = new List<string>();
        ChatResult result = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "hi") }, deltas.Add);

        Assert.True(result.IsCompleted);
        Assert.True(result.IsStream);
        Assert.Equal("甲乙", result.Content);
        Assert.Equal(new[] { "甲", "乙" }, deltas);
        Assert.True(JsonNode.Parse(server.Requests[0].BodyText)!["stream"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("[1, 2]")]
    [InlineData("123")]
    [InlineData("\"text\"")]
    [InlineData("{ broken json")]
    [InlineData("{\"stream\": \"true\"}")]
    [InlineData("{\"stream\": 1}")]
    [InlineData("{\"stream\": null}")]
    public async Task InvalidExtraJsonOrNonBoolStream_RejectedBeforeSend(string extraJson)
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Json("{}");
        ModelProfile profile = BaseProfile(server);
        profile.ExtraJson = extraJson;

        var ex = await Assert.ThrowsAsync<ChatClientException>(() =>
            new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "hi") }));
        Assert.Equal(ChatErrorKind.ConfigError, ex.Kind);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task CustomHeaders_OverrideAuthorization_RouteContentHeaders_NoDuplicate_AndEmptyApiKey()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Json("{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");

        HttpRequestMessage? captured = null;
        var capturingHandler = new CallbackHttpMessageHandler(async (req, ct) =>
        {
            captured = req;
            var inner = new HttpClientHandler { UseProxy = false };
            var client = new HttpClient(inner);
            // 仅转发底层网络，保留捕获的 request 用于断言内容头与请求头
            var innerReq = new HttpRequestMessage(req.Method, req.RequestUri)
            {
                Content = req.Content
            };
            foreach (var kv in req.Headers) innerReq.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            return await client.SendAsync(innerReq, HttpCompletionOption.ResponseHeadersRead, ct);
        });

        var client = new ChatClient(handlerFactory: _ => capturingHandler);
        ModelProfile profile = BaseProfile(server);
        profile.ApiKey = "sk-default-full-secret-key-123456";
        profile.CustomHeaders = new List<ProfileCustomHeader>
        {
            new() { Key = "Authorization", Value = "Bearer custom-token-override" },
            new() { Key = "X-Trace-Id", Value = "trace-001" },
            new() { Key = "Content-Type", Value = "text/plain; charset=utf-8" },
            new() { Key = "content-type", Value = "application/vnd.mynote+json" }
        };

        ChatResult r = await client.SendAsync(profile, new[] { new ChatMessage("user", "hi") });
        Assert.Equal("ok", r.Content);

        RawHttpRequest wire = server.Requests[0];
        Assert.Equal("Bearer custom-token-override", wire.GetHeader("Authorization"));
        Assert.DoesNotContain("sk-default-full-secret-key-123456", wire.GetHeader("Authorization"));
        Assert.Equal("trace-001", wire.GetHeader("X-Trace-Id"));
        IReadOnlyList<string> contentTypes = wire.GetHeaderValues("Content-Type");
        Assert.Single(contentTypes);
        Assert.Equal("application/vnd.mynote+json", contentTypes[0]);

        Assert.NotNull(captured);
        Assert.True(captured!.Content!.Headers.TryGetValues("Content-Type", out var contentTypeValues));
        Assert.Single(contentTypeValues!);
        Assert.True(captured.Headers.TryGetValues("Authorization", out var authValues));
        Assert.Equal("Bearer custom-token-override", Assert.Single(authValues!));

        // 空 ApiKey 不发默认 Authorization
        profile.CustomHeaders.Clear();
        profile.ApiKey = "";
        await client.SendAsync(profile, new[] { new ChatMessage("user", "hi") });
        Assert.Null(server.Requests[1].GetHeader("Authorization"));

        profile.ApiKey = "   ";
        await client.SendAsync(profile, new[] { new ChatMessage("user", "hi") });
        Assert.Null(server.Requests[2].GetHeader("Authorization"));

        // 空 ApiKey 但用户自定义 Authorization 仍照常发送
        profile.ApiKey = "  ";
        profile.CustomHeaders.Add(new ProfileCustomHeader { Key = "authorization", Value = "LocalToken abc" });
        await client.SendAsync(profile, new[] { new ChatMessage("user", "hi") });
        Assert.Equal("LocalToken abc", server.Requests[3].GetHeader("Authorization"));
    }

    private sealed class CallbackHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public CallbackHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _handler(request, cancellationToken);
    }

    [Fact]
    public async Task HttpProxy_ConfiguredIntoHandler_CachedPerProxy_AndRealLoopbackProxyUsed()
    {
        HttpClientHandler directHandler = ChatClient.CreateHttpClientHandler(null);
        Assert.False(directHandler.UseProxy);
        directHandler.Dispose();

        HttpClientHandler proxyHandler = ChatClient.CreateHttpClientHandler("http://127.0.0.1:7890");
        Assert.True(proxyHandler.UseProxy);
        Assert.Equal(7890, Assert.IsType<WebProxy>(proxyHandler.Proxy).Address!.Port);
        proxyHandler.Dispose();

        // 代理实际生效端到端验证：目标域名不可解析，请求由回环代理接收并以绝对 URI 形式到达
        await using var proxyServer = new LoopbackChatServer();
        proxyServer.Handler = _ => RawHttpResponse.Json("{\"choices\":[{\"message\":{\"content\":\"proxied-ok\"}}]}");
        string proxyUrl = proxyServer.BaseUrl;

        var factoryProxies = new List<string?>();
        using var client = new ChatClient(handlerFactory: proxy =>
        {
            factoryProxies.Add(proxy);
            return ChatClient.CreateHttpClientHandler(proxy);
        });

        HttpClient c1 = client.GetOrCreateHttpClient(proxyUrl);
        HttpClient c1Again = client.GetOrCreateHttpClient(proxyUrl + "/");
        HttpClient c2 = client.GetOrCreateHttpClient("http://127.0.0.1:7999");
        Assert.Same(c1, c1Again);
        Assert.NotSame(c1, c2);
        Assert.Equal(Timeout.InfiniteTimeSpan, c1.Timeout);
        Assert.Equal(Timeout.InfiniteTimeSpan, c2.Timeout);
        Assert.Equal(2, factoryProxies.Count);

        ModelProfile profile = BaseProfile(proxyServer);
        profile.BaseUrl = "http://upstream-host-does-not-exist.invalid:9999/v1";
        profile.ProxyUrl = proxyUrl;
        ChatResult result = await client.SendAsync(profile, new[] { new ChatMessage("user", "via-proxy") });

        Assert.True(result.IsCompleted);
        Assert.Equal("proxied-ok", result.Content);
        RawHttpRequest proxied = Assert.Single(proxyServer.Requests);
        Assert.StartsWith("http://upstream-host-does-not-exist.invalid:9999/v1/chat/completions", proxied.RawTarget);

        // 非法代理地址在发送前报错
        ModelProfile badProxy = BaseProfile(proxyServer);
        badProxy.ProxyUrl = "not-a-valid-proxy-url";
        var ex = await Assert.ThrowsAsync<ChatClientException>(() => client.SendAsync(badProxy, new[] { new ChatMessage("user", "x") }));
        Assert.Equal(ChatErrorKind.ConfigError, ex.Kind);
        Assert.Single(proxyServer.Requests);
    }

    [Fact]
    public async Task NonStreaming_ParsesContentUsage_AndMissingUsageOk_AndProtocolErrors()
    {
        await using var server = new LoopbackChatServer();
        var responses = new Queue<string>(new[]
        {
            "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"你好，非流式\"}}],\"usage\":{\"prompt_tokens\":42}}",
            "{\"choices\":[{\"message\":{\"content\":\"no-usage\"}}]}",
            "{\"choices\":[]}",
            "{ not valid json "
        });
        server.Handler = _ => RawHttpResponse.Json(responses.Dequeue());
        ModelProfile profile = BaseProfile(server);
        var client = new ChatClient();

        ChatResult r1 = await client.SendAsync(profile, new[] { new ChatMessage("user", "a") });
        Assert.Equal("你好，非流式", r1.Content);
        Assert.Equal(42, r1.PromptTokens);
        Assert.False(r1.IsStream);

        ChatResult r2 = await client.SendAsync(profile, new[] { new ChatMessage("user", "b") });
        Assert.Equal("no-usage", r2.Content);
        Assert.Null(r2.PromptTokens);

        var emptyEx = await Assert.ThrowsAsync<ChatClientException>(() => client.SendAsync(profile, new[] { new ChatMessage("user", "c") }));
        Assert.Equal(ChatErrorKind.ProtocolError, emptyEx.Kind);
        Assert.Contains("HTTP 200", emptyEx.Message);

        var badEx = await Assert.ThrowsAsync<ChatClientException>(() => client.SendAsync(profile, new[] { new ChatMessage("user", "d") }));
        Assert.Equal(ChatErrorKind.ProtocolError, badEx.Kind);
        Assert.Contains("HTTP 200", badEx.Message);
    }

    [Fact]
    public async Task Sse_CrlfLf_MultiLineData_DoneAndEof_NoTrailingNewline_AllParsed()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Sse(
            ": keep-alive comment\r\n\r\n" +
            "data: " + SseChunk(null, role: "assistant") + "\r\n\r\n" +
            "data: " + SseChunk("第一") + "\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":" + "\n" +
            "data: \"第二块多行拼接\"}}]}\n\n" +
            "data: " + SseChunk(null) + "\n\n" +
            "data: " + SseChunk(null, finishReason: "stop") + "\n\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":77}}\r\n\r\n" +
            "data: [DONE]\r\n\r\n");

        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = true;
        var deltas = new List<string>();
        ChatResult result = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "sse") }, deltas.Add);

        Assert.True(result.IsCompleted);
        Assert.Equal("第一第二块多行拼接", result.Content);
        Assert.Equal(new[] { "第一", "第二块多行拼接" }, deltas);
        Assert.Equal(77, result.PromptTokens);
        Assert.Equal("stop", result.FinishReason);
    }

    [Fact]
    public async Task Sse_EofWithoutDoneAndWithoutTrailingBlankLine_FlushesFinalEvent_AndCrlfSplitAcrossReads()
    {
        await using var server = new LoopbackChatServer();
        string json = SseChunk("末尾事件");
        byte[] full = Encoding.UTF8.GetBytes("data: " + json + "\r\n\r\n" + "data: " + SseChunk("最后无换行"));
        server.Handler = _ =>
        {
            var r = RawHttpResponse.Sse(string.Empty);
            r.WriteBodyAsync = async (stream, ct) =>
            {
                // 逐字节发送，刻意让 \r 和 \n 分属不同 ReadAsync
                foreach (byte b in full)
                {
                    await stream.WriteAsync(new[] { b }, ct);
                    await Task.Delay(3, ct);
                }
            };
            return r;
        };

        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = true;
        ChatResult result = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "split") });
        Assert.Equal("末尾事件最后无换行", result.Content);
    }

    [Fact]
    public async Task Sse_MultiByteUtf8_SplitOneBytePerWrite_DecodesCleanly()
    {
        await using var server = new LoopbackChatServer();
        string expected = "中文汉字🙂🚀无乱码";
        byte[] bytes = Encoding.UTF8.GetBytes("data: " + SseChunk(expected) + "\n\ndata: [DONE]\n\n");
        server.Handler = _ =>
        {
            var r = RawHttpResponse.Sse(string.Empty);
            r.WriteBodyAsync = async (stream, ct) =>
            {
                foreach (byte b in bytes)
                {
                    await stream.WriteAsync(new[] { b }, ct);
                    await Task.Delay(4, ct);
                }
            };
            return r;
        };

        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = true;
        var deltas = new List<string>();
        ChatResult result = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "utf8") }, deltas.Add);
        Assert.Equal(expected, result.Content);
        Assert.DoesNotContain('\uFFFD', result.Content);
        Assert.Equal(expected, string.Concat(deltas));
    }

    [Fact]
    public async Task ByteLevelTimeout_HalfLineBytesContinuouslyArriving_DoNotTimeout()
    {
        await using var server = new LoopbackChatServer();
        byte[] prefixBytes = Encoding.UTF8.GetBytes("data: " + SseChunk("半行持续字节重置成功"));
        byte[] tailBytes = Encoding.UTF8.GetBytes("\n\ndata: [DONE]\n\n");
        server.Handler = _ =>
        {
            var r = RawHttpResponse.Sse(string.Empty);
            r.WriteBodyAsync = async (stream, ct) =>
            {
                // 持续 2.4 秒只发送不换行的半行字节片段（顺序截取，无换行符），间隔 120ms < 1s 超时
                int sent = 0;
                for (int i = 0; i < 20; i++)
                {
                    int take = Math.Min(2, prefixBytes.Length - sent);
                    await stream.WriteAsync(prefixBytes.AsMemory(sent, take), ct);
                    sent += take;
                    await Task.Delay(120, ct);
                }

                Assert.True(sent < prefixBytes.Length);
                await stream.WriteAsync(prefixBytes.AsMemory(sent), ct);
                await stream.WriteAsync(tailBytes, ct);
            };
            return r;
        };

        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = true;
        profile.IdleTimeoutSeconds = 1;
        var sw = Stopwatch.StartNew();
        ChatResult result = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "half-line") });
        sw.Stop();

        Assert.True(result.IsCompleted);
        Assert.Equal("半行持续字节重置成功", result.Content);
        Assert.True(sw.Elapsed.TotalSeconds > 1.6, $"测试应超过配置空闲超时以证明重置语义，实际 {sw.Elapsed.TotalSeconds:0.00}s");
    }

    [Fact]
    public async Task HeartbeatCommentBytes_ResetIdleTimeout()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ =>
        {
            var r = RawHttpResponse.Sse(string.Empty);
            r.WriteBodyAsync = async (stream, ct) =>
            {
                for (int i = 0; i < 12; i++)
                {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(": keep-alive ping\n\n"), ct);
                    await Task.Delay(150, ct);
                }

                await stream.WriteAsync(Encoding.UTF8.GetBytes("data: " + SseChunk("心跳之后正文") + "\n\ndata: [DONE]\n\n"), ct);
            };
            return r;
        };

        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = true;
        profile.IdleTimeoutSeconds = 1;
        ChatResult result = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "hb") });
        Assert.True(result.IsCompleted);
        Assert.Equal("心跳之后正文", result.Content);
    }

    [Fact]
    public async Task SlowSteadyOutput_TotalDurationExceedsTimeout_CompletesNormally()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ =>
        {
            var r = RawHttpResponse.Sse(string.Empty);
            r.WriteBodyAsync = async (stream, ct) =>
            {
                for (int i = 0; i < 10; i++)
                {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes("data: " + SseChunk($"w{i}") + "\n\n"), ct);
                    await Task.Delay(200, ct);
                }

                await stream.WriteAsync(Encoding.UTF8.GetBytes("data: [DONE]\n\n"), ct);
            };
            return r;
        };

        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = true;
        profile.IdleTimeoutSeconds = 1;
        var sw = Stopwatch.StartNew();
        ChatResult result = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "slow") });
        sw.Stop();

        Assert.Equal("w0w1w2w3w4w5w6w7w8w9", result.Content);
        Assert.True(sw.Elapsed.TotalSeconds > 1.5);
    }

    [Fact]
    public async Task NonStreamingBody_TrickleBytesResetIdleTimeout_AndStallTimesOut()
    {
        await using var server = new LoopbackChatServer();
        byte[] jsonBytes = Encoding.UTF8.GetBytes("{\"choices\":[{\"message\":{\"content\":\"非流式慢速字节到达也能成功返回\"}}]}");
        server.Handler = req => new RawHttpResponse
        {
            StatusCode = 200,
            Headers = new List<KeyValuePair<string, string>> { new("Content-Type", "application/json") },
            WriteBodyAsync = async (stream, ct) =>
            {
                if (req.BodyText.Contains("trickle"))
                {
                    foreach (byte b in jsonBytes)
                    {
                        await stream.WriteAsync(new[] { b }, ct);
                        await Task.Delay(20, ct);
                    }
                }
                else
                {
                    await stream.WriteAsync(jsonBytes.AsMemory(0, 20), ct);
                    await Task.Delay(10000, ct);
                }
            }
        };

        var client = new ChatClient();
        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = false;
        profile.IdleTimeoutSeconds = 1;

        ChatResult ok = await client.SendAsync(profile, new[] { new ChatMessage("user", "trickle") });
        Assert.Equal("非流式慢速字节到达也能成功返回", ok.Content);

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<ChatClientException>(() =>
            client.SendAsync(profile, new[] { new ChatMessage("user", "stall") }));
        sw.Stop();
        Assert.Equal(ChatErrorKind.Timeout, ex.Kind);
        Assert.Contains("请求超时无响应", ex.Message);
        Assert.True(sw.Elapsed.TotalSeconds < 4, $"非流式超时应及时触发，实际 {sw.Elapsed.TotalSeconds:0.00}s");
    }

    [Fact]
    public async Task MidStreamStall_And_HeaderWaitTimeout_ReportTimeout_NotUserCancelled()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = req =>
        {
            var r = RawHttpResponse.Sse(string.Empty);
            if (req.BodyText.Contains("headerslow"))
            {
                return new RawHttpResponse
                {
                    StatusCode = 200,
                    WriteBodyAsync = async (stream, ct) =>
                    {
                        await Task.Delay(10000, ct);
                    }
                };
            }

            r.WriteBodyAsync = async (stream, ct) =>
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes("data: " + SseChunk("已输出片段") + "\n\n"), ct);
                await Task.Delay(10000, ct);
            };
            return r;
        };

        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = true;
        profile.IdleTimeoutSeconds = 1;
        var client = new ChatClient();

        var midEx = await Assert.ThrowsAsync<ChatClientException>(() =>
            client.SendAsync(profile, new[] { new ChatMessage("user", "midstall") }));
        Assert.Equal(ChatErrorKind.Timeout, midEx.Kind);
        Assert.Contains("请求超时无响应", midEx.Message);
        Assert.Contains("已输出片段", midEx.PartialContent);

        // 等响应头超时：handler 在写响应头前阻塞
        await using var headerServer = new LoopbackChatServer();
        headerServer.AsyncHandler = async _ =>
        {
            await Task.Delay(10000, headerServer.ServerToken).ConfigureAwait(false);
            return RawHttpResponse.Json("{}");
        };
        ModelProfile headerProfile = BaseProfile(headerServer);
        headerProfile.IdleTimeoutSeconds = 1;
        var sw = Stopwatch.StartNew();
        var headerEx = await Assert.ThrowsAsync<ChatClientException>(() =>
            new ChatClient().SendAsync(headerProfile, new[] { new ChatMessage("user", "headerslow") }));
        sw.Stop();
        Assert.Equal(ChatErrorKind.Timeout, headerEx.Kind);
        Assert.Contains("请求超时无响应", headerEx.Message);
        Assert.True(sw.Elapsed.TotalSeconds < 3.5);
    }

    [Fact]
    public async Task UserCancel_StreamingKeepsPartialText_AndDoesNotReportTimeout()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ =>
        {
            var r = RawHttpResponse.Sse(string.Empty);
            r.WriteBodyAsync = async (stream, ct) =>
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes("data: " + SseChunk("前半段内容") + "\n\n"), ct);
                for (int i = 0; i < 30; i++)
                {
                    await Task.Delay(100, ct);
                    await stream.WriteAsync(Encoding.UTF8.GetBytes("data: " + SseChunk("后续" + i) + "\n\n"), ct);
                }
            };
            return r;
        };

        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = true;
        profile.IdleTimeoutSeconds = 1;
        using var cts = new CancellationTokenSource();
        var deltas = new List<string>();
        var sw = Stopwatch.StartNew();
        ChatResult result = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "cancel") }, piece =>
        {
            deltas.Add(piece);
            if (piece == "前半段内容")
            {
                cts.CancelAfter(80);
            }
        }, cts.Token);
        sw.Stop();

        Assert.Equal(ChatCompletionState.UserCancelled, result.CompletionState);
        Assert.False(result.IsCompleted);
        Assert.Equal("前半段内容", result.Content);
        Assert.True(sw.Elapsed.TotalSeconds < 3);
    }

    [Fact]
    public async Task UserCancel_NonStreaming_ReturnsCancelledWithEmptyContent_NotTimeout()
    {
        await using var server = new LoopbackChatServer();
        server.AsyncHandler = async _ =>
        {
            await Task.Delay(8000, server.ServerToken);
            return RawHttpResponse.Json("{\"choices\":[{\"message\":{\"content\":\"不应收到\"}}]}");
        };

        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = false;
        profile.IdleTimeoutSeconds = 1;
        using var cts = new CancellationTokenSource(200);
        var sw = Stopwatch.StartNew();
        ChatResult result = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "cancel-nonstream") }, null, cts.Token);
        sw.Stop();

        Assert.Equal(ChatCompletionState.UserCancelled, result.CompletionState);
        Assert.False(result.IsCompleted);
        Assert.Equal(string.Empty, result.Content);
        Assert.True(sw.Elapsed.TotalSeconds < 2);
    }

    [Theory]
    [InlineData(400, "{\"error\":{\"code\":\"invalid_request_error\",\"message\":\"参数不合法 detail-400\"}}", "invalid_request_error", "detail-400")]
    [InlineData(401, "{\"error\":{\"message\":\"Authentication Fails: bad key\"}}", null, "Authentication Fails")]
    [InlineData(500, "上游服务内部错误纯文本", null, "上游服务内部错误纯文本")]
    public async Task Non2xx_ExposesStatusCodeServerCodeAndMessage(int status, string body, string? expectedCode, string expectedText)
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Json(body, status);
        ModelProfile profile = BaseProfile(server);
        profile.ApiKey = "sk-secret-abcdef1234567890";

        var ex = await Assert.ThrowsAsync<ChatClientException>(() =>
            new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "err") }));

        Assert.Equal(ChatErrorKind.HttpError, ex.Kind);
        Assert.Equal(status, ex.StatusCode);
        Assert.Contains(status.ToString(), ex.Message);
        Assert.Contains(expectedText, ex.Message);
        if (expectedCode != null)
        {
            Assert.Equal(expectedCode, ex.ServerCode);
        }
    }

    [Fact]
    public async Task Non2xx_EchoedApiKeyAndAuthorization_AreRedacted()
    {
        await using var server = new LoopbackChatServer();
        const string fullKey = "sk-live-998877665544332211";
        server.Handler = req => RawHttpResponse.Json(
            "{\"error\":{\"code\":\"invalid_api_key\",\"message\":\"invalid credential " + fullKey + " auth " + req.GetHeader("Authorization") + "\"}}", 401);
        ModelProfile profile = BaseProfile(server);
        profile.ApiKey = fullKey;

        var ex = await Assert.ThrowsAsync<ChatClientException>(() =>
            new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "err") }));

        Assert.Equal(ChatErrorKind.HttpError, ex.Kind);
        Assert.DoesNotContain(fullKey, ex.Message);
        Assert.DoesNotContain(fullKey, ex.ServerMessage ?? string.Empty);
        Assert.Contains("***REDACTED***", ex.Message);
    }

    [Theory]
    [InlineData("{\"error\":{\"code\":\"context_length_exceeded\",\"message\":\"This model's maximum context length is 65536 tokens, you requested 90000\"}}", "This model's maximum context length is 65536 tokens")]
    [InlineData("{\"error\":{\"message\":\"The request exceeds the available context size, try increasing -c\"}}", "exceeds the available context size")]
    [InlineData("{\"error\":{\"code\":\"exceed_context_size_error\",\"message\":\"input is too long for the model\"}}", "input is too long")]
    [InlineData("{\"error\":\"输入超过上下文长度限制\"}", "超过上下文长度限制")]
    public async Task ContextLengthExceeded_StandardAndLocalTexts_MappedWithHintAndRawMessage(string body, string rawPart)
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Json(body, 400);
        ModelProfile profile = BaseProfile(server);

        var ex = await Assert.ThrowsAsync<ChatClientException>(() =>
            new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "long") }));

        Assert.Equal(ChatErrorKind.ContextLengthExceeded, ex.Kind);
        Assert.Equal(400, ex.StatusCode);
        Assert.Contains("当前会话上下文已满，请新建会话或精简提问/参考内容", ex.Message);
        Assert.Contains(rawPart, ex.Message);
    }

    [Fact]
    public async Task TestConnection_UsesPingInitialStreamFalse_SamePathAndHonorsExtraJsonStreamAndMessages()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = req =>
        {
            JsonObject body = JsonNode.Parse(req.BodyText)!.AsObject();
            bool stream = body["stream"]!.GetValue<bool>();
            if (stream)
            {
                return RawHttpResponse.Sse("data: " + SseChunk("pong-stream") + "\n\ndata: [DONE]\n\n");
            }

            return RawHttpResponse.Json("{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"pong-nonstream\"}}]}");
        };

        var client = new ChatClient();
        ModelProfile profile = BaseProfile(server);
        profile.BaseUrl = server.BaseUrl; // 不自带 /v1，URL 拼接不自动补 /v1
        profile.ModelName = "test-model-x";
        profile.StreamEnabled = true; // 档案流式开启，但测试初值 false

        ConnectionTestResult r1 = await client.TestConnectionAsync(profile);
        Assert.True(r1.Success);
        Assert.False(r1.UsedStream);
        Assert.Contains("pong-nonstream", r1.Message);
        Assert.Equal("/chat/completions", server.Requests[0].RawTarget);
        JsonObject b1 = JsonNode.Parse(server.Requests[0].BodyText)!.AsObject();
        Assert.False(b1["stream"]!.GetValue<bool>());
        Assert.Equal("test-model-x", b1["model"]!.GetValue<string>());
        JsonArray m1 = b1["messages"]!.AsArray();
        Assert.Single(m1);
        Assert.Equal("user", m1[0]!["role"]!.GetValue<string>());
        Assert.Equal("ping", m1[0]!["content"]!.GetValue<string>());

        // ExtraJson 把 stream 覆盖为 true：测试连接按最终 stream=true 解析 SSE
        profile.ExtraJson = "{\"stream\":true}";
        ConnectionTestResult r2 = await client.TestConnectionAsync(profile);
        Assert.True(r2.Success);
        Assert.True(r2.UsedStream);
        Assert.Contains("pong-stream", r2.Message);
        Assert.True(JsonNode.Parse(server.Requests[1].BodyText)!["stream"]!.GetValue<bool>());

        // ExtraJson 覆盖 messages 后同样按最终请求体发送
        profile.ExtraJson = "{\"messages\":[{\"role\":\"user\",\"content\":\"自定义 ping 消息\"}]}";
        profile.ExtraJson = "{\"stream\":true,\"messages\":[{\"role\":\"user\",\"content\":\"自定义 ping 消息\"}]}";
        ConnectionTestResult r3 = await client.TestConnectionAsync(profile);
        Assert.True(r3.Success);
        JsonObject b3 = JsonNode.Parse(server.Requests[2].BodyText)!.AsObject();
        Assert.Equal("自定义 ping 消息", b3["messages"]![0]!["content"]!.GetValue<string>());

        // 失败场景透传状态码与 message 且不泄露 Key
        profile.ApiKey = "sk-conn-test-secret-abcdefgh";
        profile.ExtraJson = string.Empty;
        server.Handler = _ => RawHttpResponse.Json("{\"error\":{\"message\":\"Unauthorized key sk-conn-test-secret-abcdefgh\"}}", 401);
        ConnectionTestResult fail = await client.TestConnectionAsync(profile);
        Assert.False(fail.Success);
        Assert.Contains("401", fail.Message);
        Assert.Contains("Unauthorized key", fail.Message);
        Assert.DoesNotContain("sk-conn-test-secret-abcdefgh", fail.Message);
    }

    [Fact]
    public async Task TestConnection_CanBeCancelled()
    {
        await using var server = new LoopbackChatServer();
        server.AsyncHandler = async _ =>
        {
            await Task.Delay(6000, server.ServerToken);
            return RawHttpResponse.Json("{\"choices\":[{\"message\":{\"content\":\"late\"}}]}");
        };
        ModelProfile profile = BaseProfile(server);
        using var cts = new CancellationTokenSource(200);
        var sw = Stopwatch.StartNew();
        ConnectionTestResult result = await new ChatClient().TestConnectionAsync(profile, cts.Token);
        sw.Stop();
        Assert.False(result.Success);
        Assert.True(result.WasCancelled);
        Assert.True(sw.Elapsed.TotalSeconds < 3);
    }

    [Fact]
    public async Task UserCancel_NonStreamingBodyReadMidway_ReturnsCancelledEmptyContent()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => new RawHttpResponse
        {
            StatusCode = 200,
            Headers = new List<KeyValuePair<string, string>> { new("Content-Type", "application/json") },
            WriteBodyAsync = async (stream, ct) =>
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"choices\":[{\"message\":{\"content\":\"partial-"), ct);
                await Task.Delay(8000, ct);
            }
        };

        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = false;
        using var cts = new CancellationTokenSource(250);
        var sw = Stopwatch.StartNew();
        ChatResult result = await new ChatClient().SendAsync(profile, new[] { new ChatMessage("user", "cancel-mid-body") }, null, cts.Token);
        sw.Stop();

        Assert.Equal(ChatCompletionState.UserCancelled, result.CompletionState);
        Assert.False(result.IsCompleted);
        Assert.Equal(string.Empty, result.Content);
        Assert.True(sw.Elapsed.TotalSeconds < 2);
    }

    [Fact]
    public async Task TokenStats_NonStreaming_DeepSeekAndNestedFields_ParsedAndLogged()
    {
        await using var server = new LoopbackChatServer();
        var bodies = new Queue<string>(new[]
        {
            "{\"choices\":[{\"message\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":2000,\"completion_tokens\":100,\"prompt_cache_hit_tokens\":1600,\"prompt_cache_miss_tokens\":400,\"completion_tokens_details\":{\"reasoning_tokens\":40}}}",
            "{\"choices\":[{\"message\":{\"content\":\"ok2\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1000,\"completion_tokens\":2000,\"prompt_tokens_details\":{\"cached_tokens\":750},\"completion_tokens_details\":{\"reasoning_tokens\":1800}}}"
        });
        server.Handler = _ => RawHttpResponse.Json(bodies.Dequeue());
        var logger = new CollectingLogger();
        using var client = new ChatClient(logger);
        ModelProfile profile = BaseProfile(server);
        var messages = new[] { new ChatMessage("system", "12345"), new ChatMessage("user", "123") };

        ChatResult r1 = await client.SendAsync(profile, messages);
        Assert.Equal(1600, r1.CacheHitTokens);
        Assert.Equal(400, r1.CacheMissTokens);
        Assert.Equal(40, r1.ReasoningTokens);

        ChatResult r2 = await client.SendAsync(profile, messages);
        Assert.Equal(750, r2.CacheHitTokens);
        Assert.Null(r2.CacheMissTokens);
        Assert.Equal(1800, r2.ReasoningTokens);

        Assert.Equal(2, logger.Messages.Count(m => m.Contains("LLM Token 统计：")));
        string line1 = logger.Messages.First(m => m.Contains("LLM Token 统计："));
        Assert.Contains("prompt_tokens=2000", line1);
        Assert.Contains("completion_tokens=100", line1);
        Assert.Contains("reasoning_tokens=40", line1);
        Assert.Contains("cache_hit_tokens=1600", line1);
        Assert.Contains("cache_miss_tokens=400", line1);
        Assert.Contains("cache_hit_rate=80.0%", line1);
        Assert.Contains("out_in_ratio=0.05", line1);
        Assert.Contains("sys_chars=5", line1);
        Assert.Contains("user_chars=3", line1);
        Assert.Matches("sys_tools_hash=[0-9a-f]{12}", line1);

        string line2 = logger.Messages.Last(m => m.Contains("LLM Token 统计："));
        Assert.Contains("cache_hit_tokens=750", line2);
        Assert.Contains("cache_hit_rate=75.0%", line2);
        Assert.Contains("out_in_ratio=2", line2);
        Assert.Contains("reasoning_tokens=1800", line2);
    }

    [Fact]
    public async Task TokenStats_Streaming_UsageChunkFields_ParsedAndLogged_AndCancelLogged()
    {
        await using var server = new LoopbackChatServer();
        int call = 0;
        server.Handler = _ =>
        {
            call++;
            if (call == 1)
            {
                return RawHttpResponse.Sse(
                    "data: " + SseChunk("你好") + "\n\n" +
                    "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":1200,\"completion_tokens\":30,\"prompt_cache_hit_tokens\":900,\"prompt_cache_miss_tokens\":300}}\n\n" +
                    "data: [DONE]\n\n");
            }

            return new RawHttpResponse
            {
                Headers = new List<KeyValuePair<string, string>> { new("Content-Type", "text/event-stream") },
                WriteBodyAsync = async (stream, ct) =>
                {
                    await stream.WriteAsync(Encoding.UTF8.GetBytes("data: " + SseChunk("部分") + "\n\n"), ct);
                    await Task.Delay(8000, ct);
                }
            };
        };

        var logger = new CollectingLogger();
        using var client = new ChatClient(logger);
        ModelProfile profile = BaseProfile(server);
        profile.StreamEnabled = true;

        ChatResult r = await client.SendAsync(profile, new[] { new ChatMessage("user", "hi") });
        Assert.Equal("你好", r.Content);
        Assert.Equal(900, r.CacheHitTokens);
        Assert.Equal(300, r.CacheMissTokens);
        string completedLine = Assert.Single(logger.Messages, m => m.Contains("LLM Token 统计："));
        Assert.Contains("stream=true state=completed", completedLine);
        Assert.Contains("cache_hit_rate=75.0%", completedLine);

        using var cts = new CancellationTokenSource(300);
        ChatResult cancelled = await client.SendAsync(profile, new[] { new ChatMessage("user", "hi2") }, null, cts.Token);
        Assert.Equal(ChatCompletionState.UserCancelled, cancelled.CompletionState);
        Assert.Contains(logger.Messages, m => m.Contains("LLM Token 统计：") && m.Contains("state=cancelled") && m.Contains("content_chars=2"));
    }

    [Fact]
    public void StreamOptions_OnlyOfficialCloudStreamingByDefault_ExtraJsonOverrides()
    {
        ModelProfile official = new() { BaseUrl = "https://api.deepseek.com/v1", ModelName = "m", StreamEnabled = true };
        var msgs = new[] { new ChatMessage("user", "hi") };
        string json = ChatClient.BuildRequestJson(official, msgs, null, out _, out _, null);
        Assert.True(JsonNode.Parse(json)!["stream_options"]!["include_usage"]!.GetValue<bool>());

        official.BaseUrl = "https://api.moonshot.cn/v1";
        json = ChatClient.BuildRequestJson(official, msgs, null, out _, out _, null);
        Assert.True(JsonNode.Parse(json)!["stream_options"]!["include_usage"]!.GetValue<bool>());

        official.ExtraJson = "{\"stream_options\":{\"include_usage\":false}}";
        json = ChatClient.BuildRequestJson(official, msgs, null, out _, out _, null);
        Assert.False(JsonNode.Parse(json)!["stream_options"]!["include_usage"]!.GetValue<bool>());

        official.ExtraJson = "{\"stream\":false}";
        json = ChatClient.BuildRequestJson(official, msgs, null, out _, out bool finalStream, null);
        Assert.False(finalStream);
        Assert.False(JsonNode.Parse(json)!.AsObject().ContainsKey("stream_options"));

        var custom = new ModelProfile { BaseUrl = "https://api.deepseek.com.proxy.local/v1", ModelName = "m", StreamEnabled = true };
        json = ChatClient.BuildRequestJson(custom, msgs, null, out _, out _, null);
        Assert.False(JsonNode.Parse(json)!.AsObject().ContainsKey("stream_options"));

        var localhost = new ModelProfile { BaseUrl = "http://127.0.0.1:11434/v1", ProviderType = ProfileProviderTypes.DeepSeek, ModelName = "m", StreamEnabled = true };
        json = ChatClient.BuildRequestJson(localhost, msgs, null, out _, out _, null);
        Assert.False(JsonNode.Parse(json)!.AsObject().ContainsKey("stream_options"));
    }

    private sealed class CollectingLogger : IAppLogger
    {
        public string? LogDirectory => null;
        public List<string> Messages { get; } = new();

        public void Log(AppLogLevel level, string message, Exception? exception = null)
        {
            lock (Messages)
            {
                Messages.Add(message);
            }
        }
    }
}
