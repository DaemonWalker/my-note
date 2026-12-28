using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class ExpansionToolLoopTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static RawHttpResponse TextReply(string content, int? completionTokens = null)
    {
        var root = new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject
            {
                ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = content },
                ["finish_reason"] = "stop"
            })
        };
        if (completionTokens.HasValue)
        {
            root["usage"] = new JsonObject { ["prompt_tokens"] = 10, ["completion_tokens"] = completionTokens.Value };
        }
        return RawHttpResponse.Json(root.ToJsonString(JsonOpts));
    }

    private static RawHttpResponse ToolReply(params (string Id, string Name, string Arguments)[] calls)
    {
        var arr = new JsonArray();
        foreach (var c in calls)
        {
            arr.Add(new JsonObject
            {
                ["id"] = c.Id,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments }
            });
        }

        var root = new JsonObject
        {
            ["choices"] = new JsonArray(new JsonObject
            {
                ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = null, ["tool_calls"] = arr },
                ["finish_reason"] = "tool_calls"
            }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 20, ["completion_tokens"] = 30 }
        };
        return RawHttpResponse.Json(root.ToJsonString(JsonOpts));
    }

    private static string EditArgs(string summary, params object[] edits)
        => JsonSerializer.Serialize(new { summary, edits }, JsonOpts);

    private static JsonArray ReqMessages(RawHttpRequest request)
        => JsonNode.Parse(request.BodyText)!["messages"]!.AsArray();

    private static string[] ReqRoles(RawHttpRequest request)
        => ReqMessages(request).Select(m => m!["role"]!.GetValue<string>()).ToArray();

    private static string ToolContentAt(JsonArray messages, int index)
        => messages[index]!["content"]!.GetValue<string>();

    private static void AssertSessionHistoryStrictlyPaired(ChatSessionData session)
    {
        List<ChatMessage> built = ChatPromptBuilder.BuildChatMessages(session, Array.Empty<ReferenceSnapshot>(), "sys");
        List<ChatMessage> clean = ToolCallHistorySanitizer.Sanitize(built);
        Assert.Equal(built.Count, clean.Count);
        Assert.Equal(built.Select(m => m.Role), clean.Select(m => m.Role));
        for (int i = 0; i < clean.Count; i++)
        {
            if (clean[i].Role != ChatRoles.Assistant || clean[i].ToolCalls is not { Count: > 0 } calls) continue;
            for (int k = 0; k < calls.Count; k++)
            {
                ChatMessage paired = clean[i + 1 + k];
                Assert.Equal(ChatRoles.Tool, paired.Role);
                Assert.Equal(calls[k].Id, paired.ToolCallId);
            }
        }
    }

    private static async Task<(ExpansionChatViewModel Vm, EditorTabViewModel Tab, string Body)> CreateQuotedSessionAsync(
        M5TestContext ctx,
        IChatClient client,
        string fileName = "源笔记",
        string body = "引言。\n\n需要扩写的原句。\n\n结尾说明。")
    {
        string full = await ctx.WriteNoteOnDiskAsync(fileName, body);
        EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(full))!;
        string quote = "需要扩写的原句。";
        int start = body.IndexOf(quote, StringComparison.Ordinal);
        tab.SyncSelection(start, quote.Length);
        ctx.Workspace.NotifyEditorFocused(tab);

        ExpansionChatViewModel vm = ctx.NewExpansionVm(chatClient: client);
        await vm.InitializeAsync();
        vm.QuoteCurrentSelection();
        Assert.True(vm.HasDraftQuoteCard);
        return (vm, tab, body);
    }

    [AvaloniaFact]
    public async Task PlainTextOptionList_DoesOneHttp_NoFormatRetry_AndShowsRawTextBubble()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => TextReply("你可以选：\nA. 更精炼\nB. 更详细");
        using var ctx = await M5TestContext.CreateAsync();
        using var client = new ChatClient();
        await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);

        var (vm, _, _) = await CreateQuotedSessionAsync(ctx, client);
        vm.InputPrompt = "给我几个方向";
        await vm.SendAsync();

        Assert.Single(server.Requests);
        Assert.Equal("你可以选：\nA. 更精炼\nB. 更详细", vm.Messages.Last().Content);
        Assert.Equal(ChatRoles.Assistant, vm.Messages.Last().Model.Role);
        Assert.True(vm.IsGenerating == false);
        Assert.NotNull(JsonNode.Parse(server.Requests[0].BodyText)!["tools"]);
    }

    [AvaloniaFact]
    public async Task ParallelAskUser_MergedIntoOneCard_SubmitEmitsTwoOrderedToolMessages_WithMultiMinMaxAndCustom()
    {
        string q1 = JsonSerializer.Serialize(new
        {
            questions = new[]
            {
                new
                {
                    id = "tone",
                    question = "想要什么语气？",
                    selectionMode = "single",
                    options = new[]
                    {
                        new { id = "concise", label = "精炼", description = "短一点", recommended = true },
                        new { id = "warm", label = "温和", description = "", recommended = false }
                    },
                    allowCustomInput = true
                }
            }
        });
        string q2 = JsonSerializer.Serialize(new
        {
            questions = new[]
            {
                new
                {
                    id = "topics",
                    question = "重点展开哪些方面？",
                    selectionMode = "multi",
                    options = new[]
                    {
                        new { id = "x", label = "背景", recommended = false },
                        new { id = "y", label = "例子", recommended = false },
                        new { id = "z", label = "反例", recommended = false }
                    },
                    allowCustomInput = true,
                    minSelections = 2,
                    maxSelections = 2
                }
            }
        }, JsonOpts);

        await using var server = new LoopbackChatServer();
        int n = 0;
        server.Handler = _ => n++ == 0
            ? ToolReply(("call_q1", "ask_user", q1), ("call_q2", "ask_user", q2))
            : TextReply("已收到你的选择并继续。");

        using var ctx = await M5TestContext.CreateAsync();
        using var client = new ChatClient();
        await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
        var (vm, _, _) = await CreateQuotedSessionAsync(ctx, client);

        vm.InputPrompt = "先问我方向";
        await vm.SendAsync();

        Assert.False(vm.IsGenerating);
        Assert.Equal("等待你的选择", vm.NoticeText);
        Assert.Single(server.Requests);
        AskUserCardViewModel card = vm.PendingAskUserCard!;
        Assert.NotNull(card);
        Assert.Equal(2, card.Questions.Count);
        Assert.True(card.Questions[0].Options[0].IsSelected); // recommended 默认勾选
        Assert.False(card.CanSubmit); // multi minSelections=2 尚未满足

        card.Questions[1].Options[0].IsSelected = true;
        Assert.False(card.CanSubmit);
        card.Questions[1].Options[1].IsSelected = true;
        card.Questions[1].Options[2].IsSelected = true;
        Assert.False(card.CanSubmit); // maxSelections=2 超出
        card.Questions[1].Options[2].IsSelected = false;
        Assert.True(card.CanSubmit);

        card.Questions[0].CustomText = "平实一点";
        Assert.All(card.Questions[0].Options, o => Assert.False(o.IsSelected));
        Assert.True(card.CanSubmit);

        await card.SubmitCommand.ExecuteAsync(null);

        Assert.Equal(2, server.Requests.Count);
        RawHttpRequest second = server.Requests[1];
        Assert.Equal(new[] { "system", "user", "assistant", "tool", "tool" }, ReqRoles(second).Take(5).ToArray());
        Assert.Equal("user", ReqRoles(second).Last());
        JsonArray msgs = ReqMessages(second);
        Assert.Equal(2, msgs[2]!["tool_calls"]!.AsArray().Count);
        Assert.Equal("call_q1", msgs[3]!["tool_call_id"]!.GetValue<string>());
        Assert.Equal("call_q2", msgs[4]!["tool_call_id"]!.GetValue<string>());
        Assert.Contains("平实一点", ToolContentAt(msgs, 3));
        Assert.Contains("selectedIds", ToolContentAt(msgs, 4));
        Assert.Equal("已收到你的选择并继续。", vm.Messages.Last().Content);
        Assert.True(card.IsCollapsed);

        ChatSessionData saved = await ctx.Store.LoadSessionAsync(ChatSessionIds.Expansion);
        AssertSessionHistoryStrictlyPaired(saved);
        Assert.Equal(2, saved.Messages.Count(m => m.Role == ChatRoles.Tool));

        // 恢复后已答卡只读折叠并展示摘要
        using var store2 = new ChatDatabaseStore(ctx.Paths);
        ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2, client);
        await vm2.InitializeAsync();
        Assert.Null(vm2.PendingAskUserCard);
        Assert.Contains(vm2.Messages, m => m.AskUserCard is { IsCollapsed: true });
    }

    [AvaloniaFact]
    public async Task AskUser_SkipByDirectBottomMessage_SkippedToolBeforeUser_AndFollowUpRagRuns()
    {
        string ask = "{\"questions\":[{\"id\":\"q\",\"question\":\"选哪个？\",\"selectionMode\":\"single\",\"options\":[{\"id\":\"a\",\"label\":\"甲\"}]}]}";
        await using var server = new LoopbackChatServer();
        int n = 0;
        server.Handler = _ => n++ == 0 ? ToolReply(("call_skip", "ask_user", ask)) : TextReply("收到直接输入。");

        using var ctx = await M5TestContext.CreateAsync();
        using var client = new ChatClient();
        await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
        var (vm, _, _) = await CreateQuotedSessionAsync(ctx, client);

        vm.InputPrompt = "扩写";
        await vm.SendAsync();
        Assert.NotNull(vm.PendingAskUserCard);
        int searchCallsBeforeSkip = ctx.Search.CallCount;

        vm.InputPrompt = "不用问，按原方向写";
        await vm.SendAsync();

        Assert.Equal(2, server.Requests.Count);
        RawHttpRequest second = server.Requests[1];
        Assert.Equal(new[] { "system", "user", "assistant", "tool", "user" }, ReqRoles(second));
        JsonArray msgs = ReqMessages(second);
        Assert.Equal("call_skip", msgs[3]!["tool_call_id"]!.GetValue<string>());
        Assert.Contains("user_replied_directly", ToolContentAt(msgs, 3));
        Assert.StartsWith("不用问，按原方向写", msgs[4]!["content"]!.GetValue<string>());
        Assert.True(ctx.Search.CallCount > searchCallsBeforeSkip);
        Assert.Null(vm.PendingAskUserCard);
        AssertSessionHistoryStrictlyPaired(vm.CurrentSessionData);
    }

    [AvaloniaFact]
    public async Task AskUser_UnansweredCardRestoredAfterRestart_CanBeSubmitted()
    {
        string ask = "{\"questions\":[{\"id\":\"q\",\"question\":\"方向？\",\"selectionMode\":\"single\",\"options\":[{\"id\":\"a\",\"label\":\"方案A\"},{\"id\":\"b\",\"label\":\"方案B\"}]}]}";
        await using var server = new LoopbackChatServer();
        int n = 0;
        server.Handler = _ => n++ == 0 ? ToolReply(("call_restart_q", "ask_user", ask)) : TextReply("恢复作答后续轮成功。");

        using var ctx = await M5TestContext.CreateAsync();
        using var client = new ChatClient();
        await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
        var (vm1, _, _) = await CreateQuotedSessionAsync(ctx, client);
        vm1.InputPrompt = "开始";
        await vm1.SendAsync();
        Assert.NotNull(vm1.PendingAskUserCard);

        using var store2 = new ChatDatabaseStore(ctx.Paths);
        ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2, client);
        await vm2.InitializeAsync();
        AskUserCardViewModel? card = vm2.PendingAskUserCard;
        Assert.NotNull(card);
        Assert.True(card!.Questions[0].Options[0].IsSelected);
        card.Questions[0].Options[1].IsSelected = true;
        Assert.False(vm2.IsGenerating);

        await vm2.SubmitAskUserCardAsync(card);
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(new[] { "system", "user", "assistant", "tool" }, ReqRoles(server.Requests[1]).Take(4).ToArray());
        Assert.Contains("\"selectedIds\":[\"b\"]", ReqMessages(server.Requests[1]).Last(m => m!["role"]!.GetValue<string>() == "tool")!["content"]!.GetValue<string>());
        Assert.Equal("恢复作答后续轮成功。", vm2.Messages.Last().Content);
    }

    [AvaloniaFact]
    public async Task ApplyEdit_PartialFailure_OnlyOneToolMessage_PerItemResults_SingleUndo_DiskUnchanged()
    {
        string body = "开头。\n\nalpha 原文。\n\n重复目标。\n\n重复目标。\n\n段首A 中间内容 段尾Z。";
        await using var server = new LoopbackChatServer();
        int n = 0;
        string args = EditArgs("混合批次", new object[]
        {
            new { mode = "replace_span", anchor = "alpha 原文。", content = "beta 新句" },
            new { mode = "replace", anchor = "重复目标。", content = "不该写入" },
            new { mode = "replace", start_anchor = "段首A", end_anchor = "段尾Z", content = "段首A 改后 段尾Z" }
        });
        server.Handler = _ => n++ == 0
            ? ToolReply(("call_batch", "apply_edit", args))
            : TextReply("批次已结算，1 项失败。");

        using var ctx = await M5TestContext.CreateAsync();
        using var client = new ChatClient();
        await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
        var (vm, tab, originalBody) = await CreateQuotedSessionAsync(ctx, client, "部分成功", body);
        string diskBefore = await File.ReadAllTextAsync(tab.FilePath!);

        vm.InputPrompt = "执行批次";
        await vm.SendAsync();

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(new[] { "system", "user", "assistant", "tool" }, ReqRoles(server.Requests[1]));

        ChatMessageData toolMsg = vm.CurrentSessionData.Messages.Single(m => m.Role == ChatRoles.Tool);
        JsonNode resultRoot = JsonNode.Parse(toolMsg.Content)!;
        Assert.False(resultRoot["success"]!.GetValue<bool>());
        JsonArray results = resultRoot["results"]!.AsArray();
        Assert.Equal(3, results.Count);
        Assert.True(results[0]!["success"]!.GetValue<bool>());
        Assert.False(results[1]!["success"]!.GetValue<bool>());
        Assert.Equal("ANCHOR_NOT_UNIQUE", results[1]!["error_code"]!.GetValue<string>());
        Assert.Equal(2, results[1]!["match_count"]!.GetValue<int>());
        Assert.NotEmpty(results[1]!["matches_context"]!.AsArray());
        Assert.True(results[2]!["success"]!.GetValue<bool>());

        string expected = body
            .Replace("alpha 原文。", "beta 新句")
            .Replace("段首A 中间内容 段尾Z", "段首A 改后 段尾Z");
        Assert.Equal(expected, tab.Document.Text);
        Assert.True(tab.IsDirty);
        Assert.Equal(diskBefore, await File.ReadAllTextAsync(tab.FilePath!));
        AssertSessionHistoryStrictlyPaired(vm.CurrentSessionData);

        Assert.Single(vm.Messages.SelectMany(m => m.ApplyReceipts));
        Assert.True(tab.UndoOnce());
        Assert.Equal(originalBody, tab.Document.Text);
    }

    [AvaloniaFact]
    public async Task PureInput_LoopbackHttpToolsOnlyAskUser_HallucinatedEditRejected()
    {
        await using var server = new LoopbackChatServer();
        int n = 0;
        server.Handler = _ => n++ == 0
            ? ToolReply(("call_bad", "apply_edit", "{\"summary\":\"x\",\"edits\":[{\"mode\":\"insert_after\",\"anchor\":\"无关\",\"content\":\"脏\"}]}"))
            : TextReply("纯输入文字讨论完成。");

        using var ctx = await M5TestContext.CreateAsync();
        using var client = new ChatClient();
        await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
        ExpansionChatViewModel vm = ctx.NewExpansionVm(chatClient: client);
        await vm.InitializeAsync();
        vm.InputPrompt = "讨论一下这个概念";
        await vm.SendAsync();

        Assert.Equal(2, server.Requests.Count);
        JsonNode toolsNode = JsonNode.Parse(server.Requests[0].BodyText)!["tools"]!;
        Assert.Equal(new[] { "ask_user" }, toolsNode.AsArray().Select(t => t!["function"]!["name"]!.GetValue<string>()).ToArray());
        Assert.Contains("EDIT_NOT_ALLOWED", ReqMessages(server.Requests[1]).Last()!["content"]!.GetValue<string>());
        Assert.Equal("纯输入文字讨论完成。", vm.Messages.Last().Content);
    }

    [AvaloniaFact]
    public async Task BudgetGates_RetryZero_AndDefaultTwoRetries_StopWithoutExtraHttp_HistoryPaired()
    {
        using (var ctx = await M5TestContext.CreateAsync())
        {
            await ctx.SettingsStore.UpdateAsync(s => { s.ExpansionToolFailureRetryLimit = 0; return s; });
            await using var server = new LoopbackChatServer();
            server.Handler = _ => ToolReply(("c1", "apply_edit", "{\"summary\":\"s\",\"edits\":[{\"mode\":\"replace\",\"anchor\":\"不存在\",\"content\":\"x\"}]}"));
            using var client = new ChatClient();
            await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
            var (vm, _, _) = await CreateQuotedSessionAsync(ctx, client);
            vm.InputPrompt = "试";
            await vm.SendAsync();
            Assert.Single(server.Requests);
            Assert.Contains(BudgetStopMarker(), vm.NoticeText);
            AssertSessionHistoryStrictlyPaired(vm.CurrentSessionData);
        }

        using (var ctx = await M5TestContext.CreateAsync())
        {
            await using var server = new LoopbackChatServer();
            int n = 0;
            server.Handler = _ => ToolReply(("c" + n, "apply_edit", "{\"summary\":\"s\",\"edits\":[{\"mode\":\"replace\",\"anchor\":\"不存在_" + (n++) + "\",\"content\":\"x\"}]}"));
            using var client = new ChatClient();
            await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
            var (vm, _, _) = await CreateQuotedSessionAsync(ctx, client);
            vm.InputPrompt = "试";
            await vm.SendAsync();
            Assert.Equal(3, server.Requests.Count); // 首次 + 2 次重试，第 3 次失败后停止
            AssertSessionHistoryStrictlyPaired(vm.CurrentSessionData);
            Assert.Equal(3, vm.CurrentSessionData.Messages.Count(m => m.Role == ChatRoles.Tool));
        }
    }

    private static string BudgetStopMarker() => ExpansionChatViewModel.BudgetStopNotice;

    [AvaloniaFact]
    public async Task DuplicateFailedCallShortCircuit_MaxStepsAndTokenBudget_StopWithCompletePairing()
    {
        // 重复完全相同失败参数短路
        using (var ctx = await M5TestContext.CreateAsync())
        {
            await using var server = new LoopbackChatServer();
            server.Handler = _ => ToolReply(("dup", "apply_edit", "{\"summary\":\"s\",\"edits\":[{\"mode\":\"replace\",\"anchor\":\"never\",\"content\":\"x\"}]}"));
            using var client = new ChatClient();
            await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
            var (vm, _, _) = await CreateQuotedSessionAsync(ctx, client);
            vm.InputPrompt = "试";
            await vm.SendAsync();
            Assert.Contains(vm.CurrentSessionData.Messages.Where(m => m.Role == ChatRoles.Tool), m => m.Content.Contains("DUPLICATE_FAILED_CALL"));
            AssertSessionHistoryStrictlyPaired(vm.CurrentSessionData);
        }

        // MaxSteps 步数闸门：每次成功编辑唯一锚点
        using (var ctx = await M5TestContext.CreateAsync())
        {
            await ctx.SettingsStore.UpdateAsync(s => { s.ExpansionToolMaxSteps = 2; return s; });
            await using var server = new LoopbackChatServer();
            int step = 0;
            string body = "需要扩写的原句。\n\n甲锚点。\n\n乙锚点。\n\n丙锚点。";
            server.Handler = _ =>
            {
                string[] anchors = { "甲锚点。", "乙锚点。", "丙锚点。" };
                string anchor = anchors[Math.Min(step, 2)];
                step++;
                return ToolReply(("call_step_" + step, "apply_edit", EditArgs("改", new { mode = "replace", anchor, content = "已改" + step })));
            };
            using var client = new ChatClient();
            await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
            var (vm, _, _) = await CreateQuotedSessionAsync(ctx, client, "步数源文件", body);
            vm.InputPrompt = "连续改";
            await vm.SendAsync();
            Assert.Equal(2, server.Requests.Count);
            Assert.Equal(ExpansionChatViewModel.BudgetStopNotice, vm.NoticeText);
            AssertSessionHistoryStrictlyPaired(vm.CurrentSessionData);
        }

        // Token 预算闸门（usage.completion_tokens 优先）
        using (var ctx = await M5TestContext.CreateAsync())
        {
            await ctx.SettingsStore.UpdateAsync(s => { s.ExpansionTurnOutputTokenBudget = 500; return s; });
            await using var server = new LoopbackChatServer();
            server.Handler = _ =>
            {
                JsonNode root = JsonNode.Parse(ToolReply(("t_tok", "apply_edit", EditArgs("改", new { mode = "insert_after", anchor = "需要扩写的原句。", content = "X" }))).Body)!;
                root["usage"]!["completion_tokens"] = 900;
                return RawHttpResponse.Json(root.ToJsonString());
            };
            using var client = new ChatClient();
            await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
            var (vm, _, _) = await CreateQuotedSessionAsync(ctx, client);
            vm.InputPrompt = "写";
            await vm.SendAsync();
            Assert.Single(server.Requests);
            Assert.Equal(ExpansionChatViewModel.BudgetStopNotice, vm.NoticeText);
            AssertSessionHistoryStrictlyPaired(vm.CurrentSessionData);
        }
    }

    [AvaloniaFact]
    public async Task TokenBudgetFallback_EstimatesChineseCharactersWhenUsageMissing_AndStopsBeforeContinuationHttp()
    {
        await using var server = new LoopbackChatServer();
        string longContent = new string('字', 650);
        string args = EditArgs("长文本", new { mode = "insert_after", anchor = "需要扩写的原句。", content = longContent });
        server.Handler = _ =>
        {
            JsonNode root = JsonNode.Parse(ToolReply(("tok_est", "apply_edit", args)).Body)!;
            root.AsObject().Remove("usage");
            return RawHttpResponse.Json(root.ToJsonString());
        };
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.SettingsStore.UpdateAsync(s => { s.ExpansionTurnOutputTokenBudget = 500; return s; });
        using var client = new ChatClient();
        await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
        var (vm, tab, _) = await CreateQuotedSessionAsync(ctx, client);

        vm.InputPrompt = "长输出";
        await vm.SendAsync();

        Assert.Single(server.Requests);
        Assert.Contains(longContent, tab.Document.Text);
        Assert.Equal(ExpansionChatViewModel.BudgetStopNotice, vm.NoticeText);
        AssertSessionHistoryStrictlyPaired(vm.CurrentSessionData);
    }

    [AvaloniaFact]
    public async Task MalformedArguments_ReturnsInvalidArguments_AndModelCanReplyTextNextStep()
    {
        await using var server = new LoopbackChatServer();
        int n = 0;
        server.Handler = _ => n++ == 0
            ? ToolReply(("call_broken", "apply_edit", "{\"summary\":\"断片\","))
            : TextReply("收到参数错误回执，改用文字说明。");
        using var ctx = await M5TestContext.CreateAsync();
        using var client = new ChatClient();
        await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
        var (vm, tab, body) = await CreateQuotedSessionAsync(ctx, client);

        vm.InputPrompt = "改一下";
        await vm.SendAsync();

        Assert.Equal(2, server.Requests.Count);
        Assert.Contains("INVALID_ARGUMENTS", ReqMessages(server.Requests[1]).Last()!["content"]!.GetValue<string>());
        Assert.Contains("received_keys", ReqMessages(server.Requests[1]).Last()!["content"]!.GetValue<string>());
        Assert.Equal(body, tab.Document.Text);
        Assert.Equal("收到参数错误回执，改用文字说明。", vm.Messages.Last().Content);
        AssertSessionHistoryStrictlyPaired(vm.CurrentSessionData);
    }

    [AvaloniaFact]
    public async Task ReceiptUndo_PreciseAfterUserTyping_ConflictStops_AndRestartReadOnly()
    {
        await using var server = new LoopbackChatServer();
        int n = 0;
        string args = EditArgs("替换目标句", new { mode = "replace", anchor = "需要扩写的原句。", content = "AI改写后的句子。" });
        server.Handler = _ => n++ == 0
            ? ToolReply(("call_undo1", "apply_edit", args))
            : TextReply("已完成写入。");
        using var ctx = await M5TestContext.CreateAsync();
        using var client = new ChatClient();
        await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
        var (vm, tab, originalBody) = await CreateQuotedSessionAsync(ctx, client);

        vm.InputPrompt = "写入";
        await vm.SendAsync();

        ApplyReceiptViewModel receiptVm = vm.Messages.SelectMany(m => m.ApplyReceipts).Single();
        Assert.True(receiptVm.CanUndo);
        Assert.True(receiptVm.UndoCommand.CanExecute(null));

        // 用户在 AI 写入位置前后都敲字
        tab.Document.Insert(0, "用户开头补充。");
        tab.Document.Insert(tab.Document.TextLength, "\n用户末尾补充。");
        string withUserText = tab.Document.Text;

        await receiptVm.UndoCommand.ExecuteAsync(null);

        string expectedAfterUndo = withUserText.Replace("AI改写后的句子。", "需要扩写的原句。");
        Assert.Equal(expectedAfterUndo, tab.Document.Text);
        Assert.Contains("用户开头补充。", tab.Document.Text);
        Assert.Contains("用户末尾补充。", tab.Document.Text);
        Assert.False(receiptVm.CanUndo);

        // 新会话制造第二笔 AI 写入，再由用户手改该笔内容制造冲突
        await vm.NewConversationAsync();
        n = 0;
        server.Handler = _ => n++ == 0
            ? ToolReply(("call_undo2", "apply_edit", args))
            : TextReply("第二次完成。");
        int qPos = tab.Document.Text.IndexOf("需要扩写的原句。", StringComparison.Ordinal);
        tab.SyncSelection(qPos, "需要扩写的原句。".Length);
        ctx.Workspace.NotifyEditorFocused(tab);
        vm.QuoteCurrentSelection();
        Assert.True(vm.HasDraftQuoteCard);
        vm.InputPrompt = "再写一次";
        await vm.SendAsync();
        Assert.Contains("AI改写后的句子。", tab.Document.Text);

        int idx = tab.Document.Text.IndexOf("AI改写后的句子。", StringComparison.Ordinal);
        tab.Document.Replace(idx, "AI改写后的句子。".Length, "用户手改覆盖后的文字");
        ApplyReceiptViewModel conflictReceipt = vm.Messages.SelectMany(m => m.ApplyReceipts).Last(r => r.CanUndo);
        await conflictReceipt.UndoCommand.ExecuteAsync(null);
        Assert.Contains("用户手改覆盖后的文字", tab.Document.Text); // 未硬撤

        // 重启后新 VM 回执只读不可撤销
        using var store2 = new ChatDatabaseStore(ctx.Paths);
        ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2, client);
        await vm2.InitializeAsync();
        Assert.All(vm2.Messages.SelectMany(m => m.ApplyReceipts), r => Assert.False(r.CanUndo));
        Assert.DoesNotContain(vm2.Messages.SelectMany(m => m.ApplyReceipts).Where(r => r.SourceToolMessageId.Length > 0), r => r.UndoCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task RerunFirstTurn_AndEditUserMessage_DoNotRollbackDoc_ShowNotice_AndTruncatePairs()
    {
        await using var server = new LoopbackChatServer();
        int n = 0;
        string editArgs = EditArgs("首改", new { mode = "replace", anchor = "需要扩写的原句。", content = "AI第一次写入。" });
        server.Handler = _ => n++ switch
        {
            0 => ToolReply(("r0", "apply_edit", editArgs)),
            1 => TextReply("首轮文本汇报"),
            2 => TextReply("重跑后的文本"),
            _ => TextReply("兜底文本")
        };
        using var ctx = await M5TestContext.CreateAsync();
        using var client = new ChatClient();
        await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
        var (vm, tab, _) = await CreateQuotedSessionAsync(ctx, client);

        vm.InputPrompt = "首轮要求";
        await vm.SendAsync();
        Assert.Contains("AI第一次写入。", tab.Document.Text);

        await vm.ReapplyModeToFirstTurnAsync();
        Assert.Contains("重跑不会撤销此前已写入的文档修改", vm.RerunNoticeText);
        Assert.True(vm.HasRerunNotice);
        Assert.Contains("AI第一次写入。", tab.Document.Text);
        Assert.Equal(3, server.Requests.Count);
        AssertSessionHistoryStrictlyPaired(vm.CurrentSessionData);

        // 追问产生含工具调用历史后再编辑更早的用户消息 -> 成对截断
        n = 0;
        server.Handler = _ => n++ switch
        {
            0 => ToolReply(("follow_t", "apply_edit", EditArgs("追问改", new { mode = "insert_after", anchor = "结尾说明。", content = "追加句" }))),
            _ => TextReply("追问完成")
        };
        vm.InputPrompt = "追问一句";
        await vm.SendAsync();
        AssertSessionHistoryStrictlyPaired(vm.CurrentSessionData);

        ChatMessageItemViewModel userItem = vm.Messages.First(m => m.IsUser);
        n = 0;
        server.Handler = _ => TextReply("编辑重发结果");
        await vm.ConfirmEditAsync(userItem, "修改后的首轮要求");
        Assert.Contains("修改后的首轮要求", server.Requests.Last().BodyText);
        AssertSessionHistoryStrictlyPaired(vm.CurrentSessionData);
        Assert.Contains("AI第一次写入。", tab.Document.Text);
    }

    [AvaloniaFact]
    public async Task StreamOverflow_AndManualStopMidToolArguments_NeverPersistHalfToolCalls()
    {
        // 超 30000 参数熔断
        await using (var server = new LoopbackChatServer())
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < 32; i++)
            {
                string idPart = i == 0 ? "\"id\":\"big1\"," : string.Empty;
                sb.Append("data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,").Append(idPart)
                    .Append("\"function\":{\"name\":\"apply_edit\",\"arguments\":").Append(JsonSerializer.Serialize(new string('x', 1000)))
                    .Append("}}]}}]}\n\n");
            }
            sb.Append("data: [DONE]\n\n");
            server.Handler = _ => RawHttpResponse.Sse(sb.ToString());
            using var ctx = await M5TestContext.CreateAsync();
            using var client = new ChatClient();
            await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: true);
            var (vm, _, _) = await CreateQuotedSessionAsync(ctx, client);
            vm.InputPrompt = "触发溢出";
            await vm.SendAsync();
            Assert.False(vm.IsGenerating);
            Assert.Equal(ExpansionChatViewModel.ToolArgumentOverflowNotice, vm.NoticeText);
            Assert.DoesNotContain(vm.CurrentSessionData.Messages, m => m.IsAssistant);
            Assert.DoesNotContain((await ctx.Store.LoadSessionAsync(ChatSessionIds.Expansion)).Messages, m => m.IsAssistant);
        }

        // 手动停止半截 tool_calls：不入库，只留 user
        await using (var server = new LoopbackChatServer())
        {
            var partialSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string head = "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"half1\",\"function\":{\"name\":\"apply_edit\",\"arguments\":\"{\\\"summary\\\":\"}}]}}]}\n\n";
            server.Handler = _ => new RawHttpResponse
            {
                Headers = new List<KeyValuePair<string, string>> { new("Content-Type", "text/event-stream") },
                WriteBodyAsync = async (stream, ct) =>
                {
                    byte[] b = System.Text.Encoding.UTF8.GetBytes(head);
                    await stream.WriteAsync(b, ct);
                    await stream.FlushAsync(ct);
                    partialSent.TrySetResult();
                    try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                }
            };
            using var ctx = await M5TestContext.CreateAsync();
            using var client = new ChatClient();
            await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: true);
            var (vm, _, _) = await CreateQuotedSessionAsync(ctx, client);
            vm.InputPrompt = "半截取消";
            Task sendTask = vm.SendAsync();
            await partialSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(80);
            vm.StopGenerationCommand.Execute(null);
            await sendTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.False(vm.IsGenerating);
            Assert.DoesNotContain(vm.CurrentSessionData.Messages, m => m.IsAssistant || m.Role == ChatRoles.Tool);
            ChatSessionData saved = await ctx.Store.LoadSessionAsync(ChatSessionIds.Expansion);
            Assert.Single(saved.Messages);
            Assert.True(saved.Messages[0].IsUser);
        }
    }
}
