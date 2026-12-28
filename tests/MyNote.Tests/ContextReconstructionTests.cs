using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Data.Sqlite;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class ContextReconstructionTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [Fact]
    public void BuildRequestMessages_DoesNotMutateHistory_SanitizesPairsAndRebuildsDeterministically()
    {
        var session = new ChatSessionData
        {
            SessionId = ChatSessionIds.Expansion,
            ExpansionMode = ExpansionModes.Auto,
            Messages = new List<ChatMessageData>
            {
                new() { Id = "u1", Role = ChatRoles.User, Content = "扩写", QuotedText = "原文A", ModelContextText = "【本轮本地参考上下文】R1", Sequence = 1 },
                new() { Id = "a1", Role = ChatRoles.Assistant, Content = "", ToolCalls = new List<ToolCallInfo> { new() { Id = "c1", Function = new ToolCallFunction { Name = "apply_edit", Arguments = "{}" } } }, Sequence = 2 },
                new() { Id = "t1", Role = ChatRoles.Tool, ToolCallId = "c1", Content = "{\"ok\":true}", Sequence = 3 },
                new() { Id = "u2", Role = ChatRoles.User, Content = "继续", ModelContextText = "【本轮本地参考上下文】R2", Sequence = 4 }
            }
        };

        List<ChatMessage> first = ChatPromptBuilder.BuildRequestMessages(session, "STATIC_SYS", trailingUserMessage: "阶段补充提示", throughSequence: 3);

        Assert.Equal(5, first.Count);
        Assert.Equal("STATIC_SYS", first[0].Content);
        Assert.Contains("R1", first[1].Content);
        Assert.DoesNotContain("继续", string.Concat(first.Select(m => m.Content)));
        Assert.Equal("user", first[^1].Role);
        Assert.Equal("阶段补充提示", first[^1].Content);
        Assert.Single(ToolCallHistorySanitizer.Sanitize(first), m => m.Role == ChatRoles.Tool);

        session.RequestHeaders.Add(new ChatRequestHeaderRecord
        {
            Index = 1,
            SystemPrompt = "STATIC_SYS",
            ThroughSequence = 3,
            TrailingUserMessage = "阶段补充提示",
            MessagesSha256 = ChatPromptBuilder.ComputeMessagesSha256(first)
        });

        ChatSessionData clone = session.Clone();
        List<ChatMessage> rebuilt = ChatPromptBuilder.RebuildRecordedRequest(clone, clone.RequestHeaders[0]);
        Assert.Equal(ChatPromptBuilder.ComputeMessagesSha256(first), ChatPromptBuilder.ComputeMessagesSha256(rebuilt));
        Assert.Equal("【本轮本地参考上下文】R1", session.Messages[0].ModelContextText);
        Assert.Equal("【本轮本地参考上下文】R2", session.Messages[3].ModelContextText);
    }

    [AvaloniaFact]
    public async Task Qa_HeaderPersistedBeforeHttpDispatch_ColdRebuildMatchesWireJson_AndTurnsAreStrictlyAppendOnly()
    {
        using var ctx = await M5TestContext.CreateAsync();
        ModelProfile profile = await ctx.AddProfileAsync(model: "qa-cache-model", stream: false);
        int turn = 0;
        ctx.Search.Responder = (call, _) =>
        {
            int current = ++turn;
            return Task.FromResult(new SemanticSearchResult(
                SemanticSearchStatus.Success,
                new List<SearchResultItem> { FakeSemanticSearchService.MakeItem("2026-12/r" + current + ".md", "r" + current, 0, 10, "第" + current + "轮独有参考片段REF_" + current, 0.9) },
                Array.Empty<SearchResultItem>(),
                true,
                call.TopK));
        };

        ctx.Chat.Handler = async (i, _, messages, _, _) =>
        {
            using var freshStore = new ChatDatabaseStore(ctx.Store.DatabasePath, NullAppLogger.Instance);
            ChatSessionData diskAtSendTime = await freshStore.LoadSessionAsync(ChatSessionIds.Qa);
            Assert.Equal(i + 1, diskAtSendTime.RequestHeaders.Count);
            Assert.Equal(ChatPromptBuilder.ComputeMessagesSha256(messages), diskAtSendTime.RequestHeaders[^1].MessagesSha256);
            return new ChatResult { Content = "回答" + (i + 1), IsStream = false, CompletionState = ChatCompletionState.Completed };
        };

        QaChatViewModel vm = ctx.NewQaVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "问题1";
        await vm.SendAsync();
        vm.InputPrompt = "问题2";
        await vm.SendAsync();
        vm.InputPrompt = "问题3";
        await vm.SendAsync();

        Assert.Equal(3, ctx.Chat.Requests.Count);
        var r0 = ctx.Chat.Requests[0].Messages;
        var r1 = ctx.Chat.Requests[1].Messages;
        var r2 = ctx.Chat.Requests[2].Messages;
        Assert.Equal(r0[0].Content, r1[0].Content);
        Assert.Equal(r0[0].Content, r2[0].Content);
        Assert.DoesNotContain("REF_", r0[0].Content);
        AssertMessageListEqual(r0, r1.Take(r0.Count).ToList());
        AssertMessageListEqual(r1, r2.Take(r1.Count).ToList());
        Assert.StartsWith("问题1", r0[1].Content);
        Assert.Contains("REF_1", r0[1].Content);
        Assert.Contains("REF_2", r1[^1].Content);
        Assert.Contains("REF_3", r2[^1].Content);

        using (var reopened = new ChatDatabaseStore(ctx.Store.DatabasePath, NullAppLogger.Instance))
        {
            ChatSessionData loaded = await reopened.LoadSessionAsync(ChatSessionIds.Qa);
            Assert.Equal(3, loaded.RequestHeaders.Count);
            Assert.Equal(new[] { "initial", "append", "append" }, loaded.RequestHeaders.Select(h => h.Reason).ToArray());
            foreach (ChatRequestHeaderRecord record in loaded.RequestHeaders)
            {
                List<ChatMessage> rebuilt = ChatPromptBuilder.RebuildRecordedRequest(loaded, record);
                Assert.Equal(record.MessagesSha256, ChatPromptBuilder.ComputeMessagesSha256(rebuilt));
                IReadOnlyList<ChatMessage> original = ctx.Chat.Requests[record.Index - 1].Messages;
                string rebuiltBody = ChatClient.BuildRequestJson(profile, rebuilt, null, out _, out _, null);
                string originalBody = ChatClient.BuildRequestJson(profile, original, null, out _, out _, null);
                Assert.Equal(originalBody, rebuiltBody);
            }
        }

        await using (var conn = new SqliteConnection("Data Source=" + ctx.Store.DatabasePath))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            Assert.Equal(4, Convert.ToInt32(await cmd.ExecuteScalarAsync()));
        }
        await ctx.Store.InitializeAsync();
    }

    [AvaloniaFact]
    public async Task ReviewRoundsAndFreeText_KeepStaticSystemAndTools_PutStateInUserTail_ColdRebuildMatches()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync(model: "review-cache-model");
        string source = "待审计句甲。待审计句乙。";
        await ctx.WriteNoteOnDiskAsync("缓存审计源", source);
        string rel = "2026-12/缓存审计源.md";

        ctx.Chat.Handler = (i, _, _, _, _) =>
        {
            if (i == 0)
            {
                return Task.FromResult(SubmitReviewReply("sr-1", ("i1", "甲问题"), ("i2", "乙问题")));
            }

            if (i == 1)
            {
                return Task.FromResult(SubmitReviewReply("sr-2", ("i1", "甲问题修订")));
            }

            return Task.FromResult(new ChatResult { Content = "这是纯文本解释。", IsStream = true });
        };

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        Assert.True(await vm.StartFromEditorAsync(ExpansionModes.Review, source, rel, 0, source.Length));
        Assert.True(await vm.SubmitReviewIssueFeedbackAsync("i1", "请缩小范围"));
        await vm.DecideReviewIssueAsync("i1", true);
        await vm.DecideReviewIssueAsync("i2", true);
        vm.ShowReviewChatCommand.Execute(null);
        vm.InputPrompt = "解释一下剩余意见";
        await vm.SendAsync();

        Assert.Equal(3, ctx.Chat.Requests.Count);
        Assert.Equal("submit_review", Assert.Single(ctx.Chat.Requests[0].Tools!).Name);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(ctx.Chat.Requests[0].Messages[0].Content, ctx.Chat.Requests[i].Messages[0].Content);
            Assert.Equal(ChatClient.SerializeToolsJson(ctx.Chat.Requests[0].Tools), ChatClient.SerializeToolsJson(ctx.Chat.Requests[i].Tools));
            Assert.DoesNotContain("客户端权威状态", ctx.Chat.Requests[i].Messages[0].Content);
            Assert.Contains("客户端权威状态", ctx.Chat.Requests[i].Messages.Last(m => m.Role == "user").Content);
        }

        using var reopened = new ChatDatabaseStore(ctx.Store.DatabasePath, NullAppLogger.Instance);
        ChatSessionData loaded = await reopened.LoadSessionAsync(ChatSessionIds.Expansion);
        Assert.Equal(3, loaded.RequestHeaders.Count);
        Assert.Equal(new[] { "initial", "append", "append" }, loaded.RequestHeaders.Select(h => h.Reason).ToArray());
        foreach (ChatRequestHeaderRecord record in loaded.RequestHeaders)
        {
            List<ChatMessage> rebuilt = ChatPromptBuilder.RebuildRecordedRequest(loaded, record);
            Assert.Equal(record.MessagesSha256, ChatPromptBuilder.ComputeMessagesSha256(rebuilt));
        }
    }

    [AvaloniaFact]
    public async Task ExpansionToolLoop_IsStrictlyAppendOnly_AndSimplifiedPhasesShareHistoryPrefix()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync(model: "exp-cache-model");
        const string body = "前置段。\n\n核心概念锚点句。\n\n后置段。";
        string full = await ctx.WriteNoteOnDiskAsync("缓存扩写源", body);
        EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(full))!;
        ctx.Workspace.SelectTab(tab);
        int start = body.IndexOf("核心概念锚点句。", StringComparison.Ordinal);
        tab.SelectRangeAndFocus(start, "核心概念锚点句。".Length);
        tab.SyncSelection(start, "核心概念锚点句。".Length);
        ctx.Workspace.NotifyEditorFocused(tab);

        string editArgs = JsonSerializer.Serialize(new
        {
            summary = "补充",
            edits = new[] { new { mode = "insert_after", anchor = "核心概念锚点句。", content = "补充机制说明。" } }
        }, JsonOpts);

        ctx.Chat.Handler = (i, _, _, _, _) =>
        {
            if (i == 0)
            {
                return Task.FromResult(new ChatResult
                {
                    ToolCalls = new List<ToolCallInfo> { new() { Id = "edit-1", Function = new ToolCallFunction { Name = "apply_edit", Arguments = editArgs } } },
                    IsStream = true
                });
            }

            return Task.FromResult(new ChatResult { Content = "已完成插入。", IsStream = true });
        };

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.QuoteCurrentSelection();
        vm.InputPrompt = "直接扩写不要问";
        await vm.SendAsync();

        Assert.Equal(2, ctx.Chat.Requests.Count);
        var step1 = ctx.Chat.Requests[0].Messages;
        var step2 = ctx.Chat.Requests[1].Messages;
        Assert.Equal(step1[0].Content, step2[0].Content);
        AssertMessageListEqual(step1, step2.Take(step1.Count).ToList());
        Assert.Equal(ChatRoles.Assistant, step2[step1.Count].Role);
        Assert.Equal(ChatRoles.Tool, step2[step1.Count + 1].Role);

        int beforePhases = ctx.Chat.CallCount;
        ctx.Chat.Handler = (_, _, messages, _, _) =>
        {
            string lastUser = messages.Last(m => m.Role == "user").Content;
            if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
            {
                return Task.FromResult(new ChatResult
                {
                    Content = """{"goal":"g","tasks":[{"id":"c1","objective":"o","expectedOutput":"e","completionCriteria":["c"]}],"outline":{"title":"t","items":[{"id":"s1","heading":"h","purpose":"p","taskIds":["c1"],"keyPoints":[],"sourceKinds":["original"]}]}}""",
                    IsStream = true
                });
            }

            if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
            {
                return Task.FromResult(new ChatResult { Content = "干净正文草稿，直接说明概念机制与适用边界。", IsStream = true });
            }

            return Task.FromResult(new ChatResult { Content = """{"passed":true,"score":95,"issues":[]}""", IsStream = true });
        };

        vm.InputPrompt = "请用简化完整流程扩写，只预览不要写回";
        await vm.SendAsync();
        Assert.Empty(vm.ErrorText);

        var phaseRequests = ctx.Chat.Requests.Skip(beforePhases).ToList();
        Assert.True(phaseRequests.Count >= 3);
        for (int i = 0; i < phaseRequests.Count; i++)
        {
            var msgs = phaseRequests[i].Messages;
            Assert.Equal(phaseRequests[0].Messages[0].Content, msgs[0].Content);
            Assert.Equal(ChatClient.SerializeToolsJson(phaseRequests[0].Tools), ChatClient.SerializeToolsJson(phaseRequests[i].Tools));
            if (i > 0)
            {
                AssertMessageListEqual(msgs.Take(msgs.Count - 1).ToList(), phaseRequests[i - 1].Messages.Take(msgs.Count - 1).ToList());
            }
        }

        using var reopened = new ChatDatabaseStore(ctx.Store.DatabasePath, NullAppLogger.Instance);
        ChatSessionData loaded = await reopened.LoadSessionAsync(ChatSessionIds.Expansion);
        var phaseHeaders = loaded.RequestHeaders.Skip(beforePhases).ToList();
        Assert.Equal(phaseRequests.Count, phaseHeaders.Count);
        Assert.Equal("change", phaseHeaders[0].Reason);
        Assert.All(phaseHeaders.Skip(1), h => Assert.Equal("append", h.Reason));
        foreach (ChatRequestHeaderRecord record in loaded.RequestHeaders)
        {
            List<ChatMessage> rebuilt = ChatPromptBuilder.RebuildRecordedRequest(loaded, record);
            Assert.Equal(record.MessagesSha256, ChatPromptBuilder.ComputeMessagesSha256(rebuilt));
        }
    }

    private static void AssertMessageListEqual(IReadOnlyList<ChatMessage> expected, IReadOnlyList<ChatMessage> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i].Role, actual[i].Role);
            Assert.Equal(expected[i].Content, actual[i].Content);
            Assert.Equal(expected[i].ToolCallId, actual[i].ToolCallId);
            string[] expectedCalls = expected[i].ToolCalls?.Select(t => t.Id + "|" + t.Function.Name + "|" + t.Function.Arguments).ToArray() ?? Array.Empty<string>();
            string[] actualCalls = actual[i].ToolCalls?.Select(t => t.Id + "|" + t.Function.Name + "|" + t.Function.Arguments).ToArray() ?? Array.Empty<string>();
            Assert.Equal(expectedCalls, actualCalls);
        }
    }

    private static ChatResult SubmitReviewReply(string callId, params (string Id, string Label)[] issues)
    {
        var payload = new
        {
            issues = issues.Select(x => new
            {
                id = x.Id,
                category = "logic",
                severity = "medium",
                certainty = "confirmed",
                quote = x.Label,
                problem = "问题描述",
                suggestion = "修改建议"
            }).ToArray()
        };
        return new ChatResult
        {
            ToolCalls = new List<ToolCallInfo>
            {
                new() { Id = callId, Function = new ToolCallFunction { Name = "submit_review", Arguments = JsonSerializer.Serialize(payload, JsonOpts) } }
            },
            IsStream = true
        };
    }
}
