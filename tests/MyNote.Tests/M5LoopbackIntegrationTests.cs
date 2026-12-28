using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class M5LoopbackIntegrationTests
{
    private static string SseData(string content) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new { delta = new { content }, finish_reason = (string?)null }
            }
        }) + "\n\n";

    private static string NonStreamJson(string content) =>
        JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { role = "assistant", content }, finish_reason = "stop" } },
            usage = new { prompt_tokens = 42 }
        });

    [AvaloniaFact]
    public async Task Loopback_QaStreaming_MessagesShapeAndFullHistory_ModelSwitchNextTurn_TemperatureParam()
    {
        await using var server = new LoopbackChatServer();
        var bodies = new List<JsonObject>();
        server.Handler = req =>
        {
            var obj = JsonNode.Parse(req.BodyText)!.AsObject();
            lock (bodies) bodies.Add(obj);
            string model = obj["model"]?.GetValue<string>() ?? "";
            return RawHttpResponse.Sse(SseData($"来自{model}的第{bodies.Count}段") + SseData("**原文**") + "data: [DONE]\n\n");
        };

        using var ctx = await M5TestContext.CreateAsync();
        using var realClient = new ChatClient();
        ModelProfile pA = await ctx.AddProfileAsync(baseUrl: server.BaseUrl + "/v1", model: "model-A", temperature: 0.25);
        await ctx.SetTopKAsync(5, true, 0.5);
        ctx.Search.DefaultItems = new List<SearchResultItem>
        {
            FakeSemanticSearchService.MakeItem("2026-12/ref1.md", "参考1", 0, 12, "第一轮检索到的笔记正文", 0.9)
        };

        QaChatViewModel vm = new(ctx.Workspace, ctx.Store, ctx.Search, realClient, ctx.ProfileManager, ctx.SettingsStore, ctx.Clipboard);
        await vm.InitializeAsync();
        vm.InputPrompt = "第一问";
        await vm.SendAsync();

        Assert.Equal("来自model-A的第1段**原文**", vm.Messages[1].Model.Content);

        ModelProfile pB = await ctx.AddProfileAsync(baseUrl: server.BaseUrl + "/v1", model: "model-B", temperature: 0.8);
        await ctx.ProfileManager.SetActiveProfileAsync(pB.Id);
        vm.InputPrompt = "第二问";
        await vm.SendAsync();

        Assert.Equal(2, bodies.Count);
        JsonObject b1 = bodies[0];
        Assert.Equal("model-A", b1["model"]!.GetValue<string>());
        Assert.True(b1["stream"]!.GetValue<bool>());
        Assert.Equal(0.25, b1["temperature"]!.GetValue<double>());
        var m1 = b1["messages"]!.AsArray();
        Assert.Equal(2, m1.Count);
        Assert.Equal("system", m1[0]!["role"]!.GetValue<string>());
        Assert.DoesNotContain("第一轮检索到的笔记正文", m1[0]!["content"]!.GetValue<string>());
        Assert.Contains("第一轮检索到的笔记正文", m1[1]!["content"]!.GetValue<string>());

        JsonObject b2 = bodies[1];
        Assert.Equal("model-B", b2["model"]!.GetValue<string>());
        Assert.Equal(0.8, b2["temperature"]!.GetValue<double>());
        var m2 = b2["messages"]!.AsArray();
        Assert.Equal(4, m2.Count); // system + u1 + a1 + u2
        Assert.StartsWith("第一问", m2[1]!["content"]!.GetValue<string>());
        Assert.Equal("来自model-A的第1段**原文**", m2[2]!["content"]!.GetValue<string>());
        Assert.StartsWith("第二问", m2[3]!["content"]!.GetValue<string>());
        Assert.Equal(m1[0]!["content"]!.GetValue<string>(), m2[0]!["content"]!.GetValue<string>());
        Assert.Equal("system", m2[0]!["role"]!.GetValue<string>());

        // 持久化重启确认真实 HTTP 消息完整恢复
        using var store2 = new ChatDatabaseStore(ctx.Paths);
        QaChatViewModel vm2 = new(ctx.Workspace, store2, ctx.Search, realClient, ctx.ProfileManager, ctx.SettingsStore, ctx.Clipboard);
        await vm2.InitializeAsync();
        Assert.Equal(4, vm2.Messages.Count);
        Assert.Equal("来自model-A的第1段**原文**", vm2.Messages[1].Model.Content);
    }

    [AvaloniaFact]
    public async Task Loopback_StreamCancelAndAppShutdown_PartialSavedAsStopped_NonStreamCancelNoEmpty()
    {
        await using var server = new LoopbackChatServer();
        var chunkWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseServer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.AsyncHandler = async req =>
        {
            var obj = JsonNode.Parse(req.BodyText)!.AsObject();
            bool isStream = obj["stream"]?.GetValue<bool>() ?? true;
            string userContent = obj["messages"]!.AsArray().Last()!["content"]!.GetValue<string>();
            if (isStream && userContent.Contains("关闭前流式"))
            {
                var r = RawHttpResponse.Sse(string.Empty);
                r.WriteBodyAsync = async (stream, ct) =>
                {
                    byte[] first = Encoding.UTF8.GetBytes(SseData("退出前已累计部分正文"));
                    await stream.WriteAsync(first, CancellationToken.None);
                    await stream.FlushAsync(CancellationToken.None);
                    chunkWritten.TrySetResult();
                    await releaseServer.Task.WaitAsync(TimeSpan.FromSeconds(8));
                };
                return r;
            }

            if (isStream)
            {
                return RawHttpResponse.Sse(SseData("部分输出") + "data: [DONE]\n\n");
            }

            // 非流式延迟响应头，便于取消测试
            await Task.Delay(TimeSpan.FromSeconds(3));
            return RawHttpResponse.Json(NonStreamJson("迟到的非流式回复"));
        };

        using var ctx = await M5TestContext.CreateAsync();
        using var realClient = new ChatClient();
        ModelProfile p = await ctx.AddProfileAsync(baseUrl: server.BaseUrl + "/v1", model: "m-stream", stream: true);

        // 1) 应用关闭中断流式 -> ShutdownAsync 取消并按已停止落库
        QaChatViewModel qa = new(ctx.Workspace, ctx.Store, ctx.Search, realClient, ctx.ProfileManager, ctx.SettingsStore, ctx.Clipboard);
        await qa.InitializeAsync();
        qa.InputPrompt = "关闭前流式测试";
        Task sending = qa.SendAsync();
        await chunkWritten.Task.WaitAsync(TimeSpan.FromSeconds(4));
        await qa.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await sending.WaitAsync(TimeSpan.FromSeconds(5));
        releaseServer.TrySetResult();

        ChatSessionData saved = await ctx.Store.LoadSessionAsync(ChatSessionIds.Qa);
        Assert.Equal(2, saved.Messages.Count);
        Assert.Equal("退出前已累计部分正文", saved.Messages[1].Content);
        Assert.True(saved.Messages[1].IsStopped);
        Assert.False(qa.IsGenerating);

        // 2) 非流式取消 -> 零文本不写空 assistant
        ModelProfile pNon = await ctx.AddProfileAsync(baseUrl: server.BaseUrl + "/v1", model: "m-non", stream: false);
        await ctx.ProfileManager.SetActiveProfileAsync(pNon.Id);
        QaChatViewModel qa2 = new(ctx.Workspace, ctx.Store, ctx.Search, realClient, ctx.ProfileManager, ctx.SettingsStore, ctx.Clipboard);
        await qa2.InitializeAsync();
        qa2.InputPrompt = "非流式取消问题";
        Task t2 = qa2.SendAsync();
        await Task.Delay(250);
        qa2.StopGenerationCommand.Execute(null);
        await t2.WaitAsync(TimeSpan.FromSeconds(4));

        ChatSessionData afterNon = await ctx.Store.LoadSessionAsync(ChatSessionIds.Qa);
        Assert.Equal(3, afterNon.Messages.Count); // 上轮的 user+assistant + 本轮 user，无空 assistant
        Assert.True(afterNon.Messages[^1].IsUser);
        Assert.Equal("非流式取消问题", afterNon.Messages[^1].Content);
        Assert.Equal("已停止生成", qa2.NoticeText);
        Assert.Empty(qa2.ErrorText);
    }

    [AvaloniaFact]
    public async Task Loopback_TimeoutAndContextExceeded_RealHttpErrorsMapped_AccurateUserMessagesAndHistoryIntact()
    {
        await using var server = new LoopbackChatServer();
        int mode = 0;
        server.AsyncHandler = async req =>
        {
            if (mode == 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(3));
                return RawHttpResponse.Json(NonStreamJson("不应到达"));
            }

            return RawHttpResponse.Json("{\"error\":{\"message\":\"maximum context window exceeded by user input\",\"type\":\"invalid_request_error\",\"code\":\"context_length_exceeded\"}}", 400);
        };

        using var ctx = await M5TestContext.CreateAsync();
        using var realClient = new ChatClient();
        await ctx.AddProfileAsync(baseUrl: server.BaseUrl + "/v1", model: "m-timeout", stream: false, idleTimeout: 1);

        QaChatViewModel vm = new(ctx.Workspace, ctx.Store, ctx.Search, realClient, ctx.ProfileManager, ctx.SettingsStore, ctx.Clipboard);
        await vm.InitializeAsync();
        vm.InputPrompt = "会超时的问题";
        await vm.SendAsync();

        Assert.Contains("请求超时无响应", vm.ErrorText);
        Assert.Single(vm.Messages);

        mode = 1;
        await ctx.SettingsStore.UpdateAsync(s =>
        {
            s.Profiles[0].IdleTimeoutSeconds = 10;
            return s;
        });
        vm.InputPrompt = "会超限的问题";
        await vm.SendAsync();

        Assert.Contains("当前会话上下文已满，请新建会话或精简提问/参考内容", vm.ErrorText);
        Assert.Equal(2, vm.Messages.Count);
        Assert.All(vm.Messages, m => Assert.True(m.IsUser));
        ChatSessionData saved = await ctx.Store.LoadSessionAsync(ChatSessionIds.Qa);
        Assert.Equal(2, saved.Messages.Count);
    }

    [AvaloniaFact]
    public async Task Loopback_ExpansionToolCallStream_WritesToBoundSourceAndSingleUndo_WithoutFourButtons()
    {
        await using var server = new LoopbackChatServer();
        int call = 0;
        server.Handler = _ =>
        {
            if (call++ == 0)
            {
                string args = "{\"summary\":\"扩写\",\"edits\":[{\"mode\":\"replace\",\"anchor\":\"核心选区知识需要扩写\",\"content\":\"## 小节\\n模型生成的 **Markdown** 原文\"}]}";
                string json = "{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"apply_edit\",\"arguments\":" + System.Text.Json.JsonSerializer.Serialize(args) + "}}";
                string sse = "data: {\"choices\":[{\"delta\":{\"tool_calls\":[" + json + "]}}]}\n\n"
                    + "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\ndata: [DONE]\n\n";
                return RawHttpResponse.Sse(sse);
            }
            return RawHttpResponse.Sse(SseData("已写入源笔记缓冲区，可按 Ctrl+Z 撤销。") + "data: [DONE]\n\n");
        };

        using var ctx = await M5TestContext.CreateAsync();
        using var realClient = new ChatClient();
        await ctx.AddProfileAsync(baseUrl: server.BaseUrl + "/v1", model: "m-exp", stream: true);

        string noteText = "开头。\n\n核心选区知识需要扩写。\n\n结尾。";
        string fullPath = await ctx.WriteNoteOnDiskAsync("写回目标", noteText);
        EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(fullPath))!;
        const string quote = "核心选区知识需要扩写";
        int start = noteText.IndexOf(quote, StringComparison.Ordinal);
        tab.SelectRangeAndFocus(start, quote.Length);
        tab.SyncSelection(start, quote.Length);

        ExpansionChatViewModel vm = new(ctx.Workspace, ctx.Store, ctx.Search, realClient, ctx.ProfileManager, ctx.SettingsStore, ctx.Clipboard, paths: ctx.Paths);
        await vm.InitializeAsync();
        vm.QuoteCurrentSelection();
        await vm.SendAsync();

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(3, vm.Messages.Count); // user + 工具 assistant(无正文不显示文本泡但仍在消息模型) + 汇报 assistant；Messages 含 assistant 模型项
        Assert.Equal("已写入源笔记缓冲区，可按 Ctrl+Z 撤销。", vm.Messages.Last().Model.Content);
        Assert.Equal(noteText.Replace(quote, "## 小节\n模型生成的 **Markdown** 原文"), tab.Document.Text);
        Assert.True(tab.IsDirty);
        Assert.True(tab.UndoOnce());
        Assert.Equal(noteText, tab.Document.Text);
        Assert.DoesNotContain(vm.Messages, m => m.Model.Role == ChatRoles.Tool);
    }
}
