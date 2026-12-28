using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class AiReviewTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [Fact]
    public void ReviewToolSchemaAndPrompt_AreIsolatedFromExpansionWorkflow()
    {
        IReadOnlyList<ChatToolDefinition> reviewTools = ExpansionToolSchemas.GetReviewTools();
        Assert.Single(reviewTools);
        Assert.Equal("submit_review", reviewTools[0].Name);

        JsonNode schema = JsonNode.Parse(reviewTools[0].ParametersSchemaJson)!;
        Assert.Contains(schema["required"]!.AsArray().Select(n => n!.GetValue<string>()), k => k == "issues");
        JsonNode issueNode = schema["properties"]!["issues"]!["items"]!;
        string[] required = issueNode["required"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "id", "category", "severity", "certainty", "quote", "problem", "suggestion" }, required);
        Assert.DoesNotContain("section", required);
        Assert.Equal(new[] { "logic", "fact", "structure" }, issueNode["properties"]!["category"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(new[] { "confirmed", "needs_verification" }, issueNode["properties"]!["certainty"]!["enum"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Single(ExpansionToolSchemas.GetReviewApplyTools());
        Assert.Equal("apply_edit", ExpansionToolSchemas.GetReviewApplyTools()[0].Name);

        string review = ChatPromptBuilder.BuildSystemPrompt(true, Array.Empty<ReferenceSnapshot>(), ExpansionModes.Review, true, new ExpansionSpec { Purpose = "秘密扩写目的" });
        Assert.Contains("logic", review);
        Assert.Contains("fact", review);
        Assert.Contains("structure", review);
        Assert.Contains("标题与正文", review);
        Assert.Contains("章节顺序", review);
        Assert.Contains("不凑问题", review);
        Assert.Contains("允许 issues 为空", review);
        Assert.Contains("submit_review", review);
        Assert.Contains("不联网", review);
        Assert.Contains("默认不重写全文", review);
        Assert.Contains("指令", review);
        Assert.DoesNotContain("ExpansionSpec", review);
        Assert.DoesNotContain("笔记正文口吻契约", review);
        Assert.DoesNotContain("Markdown 正文组织要求", review);
        Assert.DoesNotContain("秘密扩写目的", review);

        Assert.True(ExpansionChatViewModel.TryParseReviewDecision("同意", out bool accept1) && accept1);
        Assert.True(ExpansionChatViewModel.TryParseReviewDecision("按这个改", out bool accept2) && accept2);
        Assert.True(ExpansionChatViewModel.TryParseReviewDecision("不同意这个方案", out bool accept3) && !accept3);
        Assert.False(ExpansionChatViewModel.TryParseReviewDecision("我同意一半，但另一半还要讨论", out _));
        Assert.False(ExpansionChatViewModel.TryParseReviewDecision("按这个改完再顺便补一节", out _));
    }

    [AvaloniaFact]
    public async Task RightClick_SelectionAndUnsavedFullText_ArchiveOldAndStartMatchingSessionImmediately()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            string source = "第一段被选中原文。\n\n第二段未选中原文。";
            string fullPath = await ctx.WriteNoteOnDiskAsync("右键审计源", source);
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(fullPath))!;
            ctx.Workspace.SelectTab(tab);

            ExpansionChatViewModel chat = ctx.NewExpansionVm();
            await chat.InitializeAsync();
            chat.InputPrompt = "旧扩写会话";
            await chat.SendAsync();
            Assert.Single(chat.Messages, m => m.IsAssistant);

            var mainVm = new MainWindowViewModel(
                ctx.Workspace,
                new SettingsViewModel(ctx.SettingsStore),
                ctx.SettingsStore,
                new SettingsWindowService(() => new SettingsWindow()),
                ctx.Clipboard,
                expansionChat: chat);

            const string selected = "第一段被选中原文。";
            tab.SyncSelection(0, selected.Length);
            bool started = await mainVm.StartEditorAiAssistAsync(ExpansionModes.Review, tab);
            Assert.True(started);
            Assert.Equal(2, mainVm.SelectedActivityIndex);
            Assert.True(mainVm.IsLeftPanelExpanded);
            Assert.Equal(ExpansionModes.Review, chat.CurrentModeKey);
            Assert.True(chat.IsReviewMode);
            Assert.Equal(selected, chat.ReviewState.Issues.Count == 0 ? chat.CurrentSessionData.SourceTextSnapshot : "");
            Assert.Equal(selected, chat.CurrentSessionData.SourceTextSnapshot);
            Assert.Contains(selected, ctx.Chat.Requests[^1].Messages.Last(m => m.Role == "user").Content);
            Assert.DoesNotContain("第二段未选中原文", ctx.Chat.Requests[^1].Messages.Last(m => m.Role == "user").Content);
            await chat.RefreshHistoryAsync();
            Assert.Single(chat.HistoryItems);

            tab.SyncSelection(0, 0);
            const string unsavedPrefix = "【未保存的新增内容】\n";
            tab.Document.Insert(0, unsavedPrefix);
            int callsBeforeExpand = ctx.Chat.CallCount;
            bool expandStarted = await mainVm.StartEditorAiAssistAsync("auto", tab);
            Assert.True(expandStarted);
            Assert.Equal(ExpansionModes.Auto, chat.CurrentModeKey);
            Assert.False(chat.IsReviewMode);
            Assert.Equal(unsavedPrefix + selected + "\n\n第二段未选中原文。", chat.CurrentSessionData.SourceTextSnapshot);
            Assert.True(ctx.Chat.CallCount > callsBeforeExpand);
            Assert.Contains(unsavedPrefix, ctx.Chat.Requests[^1].Messages.Last(m => m.Role == "user").Content);
            Assert.Equal(source, await File.ReadAllTextAsync(fullPath));

            string emptyPath = await ctx.WriteNoteOnDiskAsync("空笔记", string.Empty);
            EditorTabViewModel emptyTab = (await ctx.Workspace.OpenNoteAsync(emptyPath))!;
            int callsBeforeEmpty = ctx.Chat.CallCount;
            bool emptyStarted = await mainVm.StartEditorAiAssistAsync(ExpansionModes.Review, emptyTab);
            Assert.False(emptyStarted);
            Assert.Contains("为空", chat.NoticeText);
            Assert.Equal(callsBeforeEmpty, ctx.Chat.CallCount);
            Assert.Equal(ExpansionModes.Auto, chat.CurrentModeKey);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task PureTextFallback_ShowsOnceWithoutRetryOrReviewIssues_BypassesExpansionSpec()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Review);
            ctx.Chat.Handler = (_, _, _, _, _) => Task.FromResult(new ChatResult
            {
                Content = "这是纯文本判断：\nA. 第一段没问题\nB. 第二段可再核对",
                IsStream = true
            });

            vm.InputPrompt = "帮我看看逻辑，也可以直接给选项";
            await vm.SendAsync();

            Assert.Equal(1, ctx.Chat.CallCount);
            Assert.Equal(2, vm.Messages.Count);
            Assert.Equal("这是纯文本判断：\nA. 第一段没问题\nB. 第二段可再核对", vm.Messages[1].Content);
            Assert.Empty(vm.ReviewState.Issues);
            Assert.Equal(0, vm.ReviewState.CurrentRound);
            Assert.Null(vm.CurrentSessionData.ExpansionSpec);
            Assert.NotNull(ctx.Chat.Requests[0].Tools);
            Assert.Single(ctx.Chat.Requests[0].Tools!);
            Assert.Equal("submit_review", ctx.Chat.Requests[0].Tools![0].Name);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task FirstRound_PartialDecisionTwoFeedback_RoundTwo_AllDecided_LockedIdsNotReopened()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Review);

            ctx.Chat.Handler = (i, _, messages, _, _) => Task.FromResult(i switch
            {
                0 => ReviewResult("sr1", ReviewIssue("root-a", "logic", "confirmed", "甲句", "前提跳跃", "补桥接"),
                    ReviewIssue("root-b", "fact", "needs_verification", "乙句", "数字可能过时", "核实年份"),
                    ReviewIssue("root-c", "structure", "medium", "标题", "标题不匹配", "调整标题")),
                1 => ReviewResult("sr2",
                    ReviewIssue("root-b", "fact", "confirmed", "乙句新版引用", "缩小后的数字问题", "按用户给的年份改"),
                    ReviewIssue("root-c", "structure", "low", "标题新版", "标题仍需收敛", "改短标题"),
                    ReviewIssue("root-a", "logic", "low", "模型试图重开", "模型想改已同意项", "不应采纳")),
                _ => new ChatResult { Content = "收到", IsStream = true }
            });

            await StartSourceReviewAsync(ctx, vm, "甲句前提跳跃，乙句数字可能过时。\n标题与正文不匹配。");

            Assert.Equal(ExpansionModes.Review, vm.CurrentModeKey);
            Assert.Equal(1, vm.ReviewState.CurrentRound);
            Assert.Equal(3, vm.ReviewState.Issues.Count);
            Assert.All(vm.ReviewState.Issues, i => Assert.Equal(ReviewIssueStatuses.Pending, i.Status));
            Assert.Equal(ReviewViewKinds.Chat, vm.CurrentReviewView);
            Assert.NotNull(vm.Messages.Last(m => m.IsAssistant).ReviewRoundCard);
            Assert.Equal(3, vm.Messages.Last(m => m.IsAssistant).ReviewRoundCard!.Issues.Count);

            await vm.DecideReviewIssueAsync("root-a", true);
            Assert.Equal(ReviewIssueStatuses.Accepted, vm.ReviewState.Issues.Single(i => i.Id == "root-a").Status);
            Assert.Equal(1, ctx.Chat.CallCount);
            Assert.Equal(ReviewViewKinds.Chat, vm.CurrentReviewView);

            bool batchOk = await vm.SubmitReviewFeedbackBatchAsync(new Dictionary<string, string>
            {
                ["root-b"] = "第二个反馈：我确认年份是 2026",
                ["root-c"] = "第一条补充：标题可以更短"
            });
            Assert.True(batchOk);

            Assert.Equal(2, ctx.Chat.CallCount);
            Assert.Equal(2, vm.ReviewState.CurrentRound);
            Assert.Equal(new[] { "root-a", "root-b", "root-c" }, vm.ReviewState.Issues.Select(i => i.Id).ToArray());
            ReviewIssueRecord a = vm.ReviewState.Issues.Single(i => i.Id == "root-a");
            ReviewIssueRecord b = vm.ReviewState.Issues.Single(i => i.Id == "root-b");
            ReviewIssueRecord c = vm.ReviewState.Issues.Single(i => i.Id == "root-c");
            Assert.Single(a.Versions);
            Assert.Equal(ReviewIssueStatuses.Accepted, a.Status);
            Assert.Equal(2, b.Versions.Count);
            Assert.Equal(2, c.Versions.Count);
            Assert.Equal("乙句新版引用", b.CurrentVersion.Quote);
            Assert.Contains("2026", b.CurrentVersion.UserFeedback);
            Assert.Equal(ReviewIssueStatuses.Negotiating, b.Status);
            Assert.Equal(ReviewIssueStatuses.Negotiating, c.Status);
            Assert.False(vm.CanApplyReview);
            ReviewTestExtensions.StrictlyPairedToolHistory(vm.CurrentSessionData);

            string promptText = string.Join("\n", ctx.Chat.Requests[1].Messages.Select(m => m.Content));
            Assert.Contains("root-b", promptText);
            Assert.Contains("root-c", promptText);
            Assert.DoesNotContain("秘密", promptText);
            Assert.DoesNotContain("笔记正文口吻契约", ctx.Chat.Requests[1].Messages[0].Content);
            Assert.Equal(ctx.Chat.Requests[0].Messages[0].Content, ctx.Chat.Requests[1].Messages[0].Content);
            Assert.DoesNotContain("客户端权威状态", ctx.Chat.Requests[1].Messages[0].Content);
            Assert.Contains("客户端权威状态", ctx.Chat.Requests[1].Messages.Last(m => m.Role == "user").Content);
            Assert.True(ctx.Chat.Requests[1].Tools!.All(t => t.Name == "submit_review"));

            await vm.DecideReviewIssueAsync("root-b", true);
            Assert.False(vm.CanApplyReview);
            await vm.DecideReviewIssueAsync("root-c", false);

            Assert.Equal(ReviewViewKinds.Summary, vm.CurrentReviewView);
            Assert.True(vm.CanApplyReview);
            Assert.False(vm.HasUnresolvedReviewIssues);
            Assert.Equal(2, vm.AcceptedReviewCount);
            Assert.Equal(1, vm.RejectedReviewCount);
            Assert.Equal("应用 2 项修改", vm.ApplyReviewButtonText);
            Assert.Equal(2, vm.ReviewAcceptedItems.Count);
            Assert.Single(vm.ReviewRejectedItems);

            vm.OpenReviewIssueDetail("root-b");
            Assert.True(vm.IsReviewDetailView);
            Assert.Equal("乙句新版引用", vm.DetailQuoteText);
            Assert.Equal(2, vm.ReviewDetailHistory.Count(h => h.Contains("AI 意见", StringComparison.Ordinal)));
            Assert.Contains(vm.ReviewDetailHistory, h => h.Contains("我确认年份", StringComparison.Ordinal));
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task DetailDecisionAndReopen_PreserveDraft_BlockWriteBackAndRestoreAcrossRestart()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Review);
            ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(i switch
            {
                0 => ReviewResult("r1", ReviewIssue("x1", "logic", "confirmed", "原句一", "问题一", "方案一"),
                    ReviewIssue("x2", "structure", "low", "原句二", "问题二", "方案二")),
                _ => ReviewResult("r" + Guid.NewGuid().ToString("N")[..4], ReviewIssue("x1", "logic", "confirmed", "原句一新版", "重开后新版问题", "重开后新方案"),
                    ReviewIssue("x2", "structure", "low", "模型试图动x2", "模型试图改x2", "不应改x2"))
            });

            await StartSourceReviewAsync(ctx, vm, "原句一有问题，原句二归属混乱。");
            await vm.DecideReviewIssueAsync("x1", true);
            await vm.DecideReviewIssueAsync("x2", true);
            Assert.True(vm.CanApplyReview);

            vm.OpenReviewIssueDetail("x1");
            vm.ReviewDetailDraft = "还没发出的详情草稿";
            vm.BackToReviewSummary();
            Assert.Equal("还没发出的详情草稿", vm.ReviewState.Issues.Single(i => i.Id == "x1").DetailDraft);
            Assert.Equal("还没发出的详情草稿", vm.ReviewDetailDraft);
            Assert.Equal(ReviewViewKinds.Summary, vm.CurrentReviewView);
            vm.OpenReviewIssueDetail("x1");
            Assert.Equal("还没发出的详情草稿", vm.ReviewDetailDraft);

            int beforeLocalDecision = ctx.Chat.CallCount;
            await vm.DetailRejectReviewIssueCommand.ExecuteAsync(null);
            Assert.Equal(ReviewIssueStatuses.Rejected, vm.ReviewState.Issues[0].Status);
            Assert.Equal(beforeLocalDecision, ctx.Chat.CallCount);
            await vm.DetailAcceptReviewIssueCommand.ExecuteAsync(null);
            Assert.Equal(ReviewIssueStatuses.Accepted, vm.ReviewState.Issues[0].Status);
            Assert.Equal(beforeLocalDecision, ctx.Chat.CallCount);

            vm.OpenReviewIssueDetail("x1");
            vm.ReviewDetailDraft = "我希望再谨慎一点处理";
            await vm.SubmitReviewDetailDraftAsync();
            Assert.Equal(ReviewIssueStatuses.Negotiating, vm.ReviewState.Issues[0].Status);
            Assert.Equal(ReviewIssueStatuses.Accepted, vm.ReviewState.Issues[1].Status);
            Assert.Single(vm.ReviewState.Issues[1].Versions);
            Assert.False(vm.CanApplyReview);
            Assert.True(vm.HasUnresolvedReviewIssues);

            vm.StageReviewIssueFeedback("x1", "这条暂存反馈也要跨重启保留");
            Assert.Equal(1, vm.StagedReviewFeedbackCount);

            vm.ReviewDetailDraft = "未发送草稿随重启恢复";
            await vm.ShutdownAsync();

            using var store2 = new ChatDatabaseStore(ctx.Paths);
            ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2);
            await vm2.InitializeAsync();
            Assert.True(vm2.IsReviewMode);
            Assert.Equal(ReviewViewKinds.Detail, vm2.CurrentReviewView);
            Assert.Equal("x1", vm2.ReviewState.SelectedIssueId);
            Assert.Equal("未发送草稿随重启恢复", vm2.ReviewDetailDraft);
            Assert.Equal("未发送草稿随重启恢复", vm2.ReviewState.Issues.Single(i => i.Id == "x1").DetailDraft);
            Assert.Equal("这条暂存反馈也要跨重启保留", vm2.ReviewState.Issues[0].PendingFeedback);
            Assert.Equal(ReviewIssueStatuses.Negotiating, vm2.ReviewState.Issues[0].Status);
            Assert.Equal(2, vm2.ReviewState.Issues[0].Versions.Count);
            Assert.NotNull(vm2.Messages.First(m => m.ReviewRoundCard != null).ReviewRoundCard);
            Assert.False(vm2.CanApplyReview);
            ReviewTestExtensions.StrictlyPairedToolHistory(vm2.CurrentSessionData);

            await vm2.DecideReviewIssueAsync("x1", true);
            Assert.True(vm2.CanApplyReview);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task StopGenerationThenEndReview_PreservesRecordsSkipsUnresolvedAndNeverAutoWrites()
    {
        await using LoopbackChatServer server = new();
        int requestIndex = 0;
        server.AsyncHandler = async _ =>
        {
            int idx = Interlocked.Increment(ref requestIndex);
            if (idx == 1)
            {
                await Task.Delay(1500);
                return TextHttpResult("迟到回复不应覆盖已停止会话");
            }

            return ReviewHttpResult("loop-r1", ReviewIssue("s1", "logic", "confirmed", "保留原句", "矛盾", "改法"),
                ReviewIssue("s2", "fact", "needs_verification", "待查句", "待核实", "核实后再改"));
        };

        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync(baseUrl: server.BaseUrl + "/v1", stream: false, idleTimeout: 10);
            using var client = new ChatClient();
            ExpansionChatViewModel vm = new(ctx.Workspace, ctx.Store, ctx.Search, client, ctx.ProfileManager, ctx.SettingsStore, ctx.Clipboard, null, ctx.Paths, ctx.Dialogs);
            await vm.InitializeAsync();
            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Review);
            vm.InputPrompt = "初次审计，稍后测试停止";

            string body = "保留原句，但内容前后不一致。\n\n待查句需要核实。";
            string fullPath = await ctx.WriteNoteOnDiskAsync("停止与结束", body);
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(fullPath))!;
            ctx.Workspace.SelectTab(tab);

            Task firstSend = vm.SendAsync();
            for (int i = 0; i < 100 && server.Requests.Count == 0; i++) await Task.Delay(10);
            Assert.True(server.Requests.Count > 0, "回环服务未收到请求：" + vm.ErrorText + " / " + vm.NoticeText);
            await Task.Delay(50);
            Assert.True(vm.IsGenerating);
            vm.StopGenerationCommand.Execute(null);
            await firstSend.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(vm.IsGenerating);
            Assert.False(vm.ReviewState.IsEnded);
            Assert.Equal(0, vm.ReviewState.CurrentRound);

            vm.InputPrompt = "重新审计这段";
            await vm.SendAsync();
            Assert.Equal(2, vm.ReviewState.Issues.Count);
            Assert.Equal(1, vm.ReviewState.CurrentRound);
            await vm.DecideReviewIssueAsync("s1", true);

            await vm.EndReviewAsync();
            Assert.True(vm.ReviewState.IsEnded);
            Assert.Equal(ReviewIssueStatuses.Accepted, vm.ReviewState.Issues[0].Status);
            Assert.Equal(ReviewIssueStatuses.Skipped, vm.ReviewState.Issues[1].Status);
            Assert.Equal(ReviewViewKinds.Summary, vm.CurrentReviewView);
            Assert.Equal(body, tab.Document.Text);
            Assert.Equal(body, await File.ReadAllTextAsync(fullPath));
            Assert.False(vm.CanEndReview);
            ReviewTestExtensions.StrictlyPairedToolHistory(vm.CurrentSessionData);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ApplyAccepted_OnlyAfterExplicitClick_UsesLatestBufferAndApplyEditWithoutSavingMarkdown()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            string source = "原句A。\n\n原句B。\n\n待核实句C。\n\n被拒绝句E。";
            string fullPath = await ctx.WriteNoteOnDiskAsync("只回写同意", source);
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(fullPath))!;
            ctx.Workspace.SelectTab(tab);


            ctx.Chat.Handler = (i, _, messages, _, _) =>
            {
                if (i == 0)
                {
                    return Task.FromResult(ReviewResult("local-r1",
                        ReviewIssue("i1", "logic", "confirmed", "原句A", "A 不准确", "替换A", "high"),
                        ReviewIssue("i3", "fact", "needs_verification", "待核实句C", "事实待核实", "无安全改法，需查资料"),
                        ReviewIssue("i5", "structure", "low", "被拒绝句E", "E 重复", "删掉E")));
                }

                if (i == 1)
                {
                    string applyUser = messages.Last(m => m.Role == "user").Content;
                    string acceptedBlock = applyUser.Split("【已同意意见（仅这些可考虑应用）】", 2)[1].Split("【最新编辑器缓冲区全文】", 2)[0];
                    Assert.Contains("\"i1\"", acceptedBlock);
                    Assert.Contains("\"i3\"", acceptedBlock);
                    Assert.DoesNotContain("\"i5\"", acceptedBlock);
                    Assert.Contains("用户刚插入的未保存段落", applyUser);
                    Assert.DoesNotContain("【最新编辑器缓冲区全文】", messages[0].Content);
                    Assert.Single(ctx.Chat.Requests[i].Tools!);
                    Assert.Equal("apply_edit", ctx.Chat.Requests[i].Tools![0].Name);
                    return Task.FromResult(ApplyEditReply("local-edit"));
                }

                return Task.FromResult(new ChatResult { Content = "已完成局部修改。", IsStream = true });
            };

            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            Assert.True(await vm.StartFromEditorAsync(ExpansionModes.Review, source, "2026-12/只回写同意.md", 0, source.Length));
            Assert.Equal(1, ctx.Chat.CallCount);
            await vm.DecideReviewIssueAsync("i1", true);
            await vm.DecideReviewIssueAsync("i3", true);
            Assert.False(vm.CanApplyReview);
            await vm.DecideReviewIssueAsync("i5", false);

            Assert.Equal(2, vm.AcceptedReviewCount);
            Assert.Equal("应用 2 项修改", vm.ApplyReviewButtonText);
            Assert.True(vm.CanApplyReview);

            tab.Document.Insert(0, "用户刚插入的未保存段落\n");
            string beforeApply = tab.Document.Text;
            string diskBeforeApply = await File.ReadAllTextAsync(fullPath);
            await vm.ApplyAcceptedReviewAsync();

            Assert.Contains("新句A（已改）。", tab.Document.Text);
            Assert.Contains("原句B。", tab.Document.Text);
            Assert.Contains("待核实句C。", tab.Document.Text);
            Assert.Contains("被拒绝句E。", tab.Document.Text);
            Assert.Contains("用户刚插入的未保存段落", tab.Document.Text);
            Assert.True(tab.IsDirty);
            Assert.Equal(diskBeforeApply, await File.ReadAllTextAsync(fullPath));
            Assert.True(tab.Document.Text != beforeApply);
            Assert.Contains(vm.Messages, m => m.ApplyReceipts.Count > 0);
            ReviewTestExtensions.StrictlyPairedToolHistory(vm.CurrentSessionData);

            Assert.True(vm.HasReviewApplySummary);
            Assert.NotEmpty(vm.ReviewApplyReceipts);

            Assert.True(tab.UndoOnce());
            Assert.Equal(beforeApply, tab.Document.Text);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task NativeUi_ShowsCardsSummaryDetailAndContextMenu_WithoutRejectedButtonsOrUndoDecisions()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            string body = "存在矛盾的句子在这里。\n\n另一段正文。";
            ctx.Chat.Handler = (_, _, _, _, _) => Task.FromResult(ReviewResult("ui-r1",
                ReviewIssue("ui-1", "logic", "confirmed", "存在矛盾的句子在这里。", "内部表述冲突", "统一表述"),
                ReviewIssue("ui-2", "structure", "low", "另一段正文。", "归属错位", "调整归属")));
            string fullPath = await ctx.WriteNoteOnDiskAsync("原生审计UI", body);
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(fullPath))!;
            ctx.Workspace.SelectTab(tab);

            ExpansionChatViewModel chat = ctx.NewExpansionVm();
            var mainVm = new MainWindowViewModel(
                ctx.Workspace,
                new SettingsViewModel(ctx.SettingsStore),
                ctx.SettingsStore,
                new SettingsWindowService(() => new SettingsWindow()),
                ctx.Clipboard,
                expansionChat: chat);
            var window = new MainWindow { DataContext = mainVm, Width = 1280, Height = 780 };
            window.Show();
            try
            {
                await TestVisualTreeExtensions.PumpUiAsync();
                await mainVm.EnsureChatPanelsInitializedAsync();
                await TestVisualTreeExtensions.PumpUiAsync();

                TextEditor editor = window.GetVisualDescendants().OfType<TextEditor>().First(e => e.DataContext == tab);
                Assert.NotNull(editor.ContextMenu);
                MenuItem[] menuItems = editor.ContextMenu!.Items.OfType<MenuItem>().ToArray();
                Assert.Contains(menuItems, m => Equals(m.Header, "AI 扩写") && Equals(AutomationProperties.GetAutomationId(m), "EditorAiExpandMenuItem"));
                Assert.Contains(menuItems, m => Equals(m.Header, "AI 审计") && Equals(AutomationProperties.GetAutomationId(m), "EditorAiReviewMenuItem"));

                editor.Select(0, "存在矛盾的句子在这里。".Length);
                MenuItem reviewMenu = menuItems.Single(m => Equals(m.Header, "AI 审计"));
                reviewMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

                for (int i = 0; i < 200 && (chat.ReviewState.CurrentRound == 0 || chat.IsGenerating || !chat.Messages.Any(m => m.ReviewRoundCard != null)); i++)
                    await TestVisualTreeExtensions.PumpUiAsync(20);
                Assert.True(chat.ReviewState.CurrentRound == 1, "右键 AI 审计应立即发送首轮");
                await TestVisualTreeExtensions.PumpUiAsync(30);

                ComboBox combo = window.FindByName<ComboBox>("ExpansionModeComboBox");
                Assert.Equal(new[] { "AI 扩写", "AI 审计" }, combo.Items.Cast<object>().Select(i => i.ToString()!).ToArray());
                Assert.Contains(window.GetVisualDescendants().OfType<Border>(), b =>
                    Equals(AutomationProperties.GetAutomationId(b), "ReviewRoundCard") && b.IsEffectivelyVisible);

                await chat.DecideReviewIssueAsync("ui-1", true);
                await chat.DecideReviewIssueAsync("ui-2", false);
                await TestVisualTreeExtensions.PumpUiAsync();
                Assert.True(window.FindByName<ScrollViewer>("ReviewSummaryScrollViewer").IsEffectivelyVisible);
                Assert.False(window.FindByName<ScrollViewer>("ExpansionMessagesScrollViewer").IsEffectivelyVisible);
                Assert.False(window.FindByName<Button>("ExpansionSendButton").IsEffectivelyVisible);
                Assert.False(combo.IsEnabled);
                Assert.NotNull(window.FindByName<Button>("ReviewIssueOpenDetailButton"));

                string[] forbiddenTexts = { "上一步", "撤销决策" };
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => forbiddenTexts.Contains(t.Text));
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => forbiddenTexts.Any(f => b.Content?.ToString()?.Contains(f, StringComparison.Ordinal) == true));

                chat.OpenReviewIssueDetail("ui-1");
                await TestVisualTreeExtensions.PumpUiAsync();
                Assert.True(window.FindByName<ScrollViewer>("ReviewDetailScrollViewer").IsEffectivelyVisible);
                Assert.False(window.FindByName<Button>("ExpansionSendButton").IsEffectivelyVisible);
                chat.ReviewDetailDraft = "返回后仍保留的草稿";
                chat.BackToReviewSummaryCommand.Execute(null);
                await TestVisualTreeExtensions.PumpUiAsync();
                Assert.True(window.FindByName<ScrollViewer>("ReviewSummaryScrollViewer").IsEffectivelyVisible);
                Assert.Equal("返回后仍保留的草稿", chat.ReviewDetailDraft);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task EditorAssistWhileGenerating_DoesNotArchiveOrSwitchMode_OrCreateConflict()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            string fullPath = await ctx.WriteNoteOnDiskAsync("生成冲突源", "正在生成时的原文内容");
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(fullPath))!;
            ctx.Workspace.SelectTab(tab);

            ExpansionChatViewModel chat = ctx.NewExpansionVm();
            await chat.InitializeAsync();
            var mainVm = new MainWindowViewModel(
                ctx.Workspace,
                new SettingsViewModel(ctx.SettingsStore),
                ctx.SettingsStore,
                new SettingsWindowService(() => new SettingsWindow()),
                ctx.Clipboard,
                expansionChat: chat);

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctx.Chat.Handler = async (_, _, _, _, token) =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return new ChatResult { Content = "不应到达" };
            };
            chat.InputPrompt = "先发起普通扩写";
            Task running = chat.SendAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(chat.IsGenerating);
            int messagesBefore = chat.Messages.Count;
            int modeBefore = chat.SelectedModeIndex;

            bool started = await mainVm.StartEditorAiAssistAsync(ExpansionModes.Review, tab);
            Assert.False(started);
            Assert.Contains("停止生成", chat.NoticeText);
            Assert.Equal(ExpansionModes.Auto, chat.CurrentModeKey);
            Assert.Equal(modeBefore, chat.SelectedModeIndex);
            Assert.Equal(messagesBefore, chat.Messages.Count);
            Assert.Empty(chat.HistoryItems);

            chat.StopGenerationCommand.Execute(null);
            await running.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(chat.IsGenerating);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task EmptySubmitReview_AllowsEmptyResultAndEntersSummary()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ctx.Chat.Handler = (_, _, _, _, _) => Task.FromResult(ReviewResult("empty-r1"));
            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Review);
            vm.InputPrompt = "这段没有问题，可以不报";
            await vm.SendAsync();

            Assert.Equal(1, ctx.Chat.CallCount);
            Assert.Equal(1, vm.ReviewState.CurrentRound);
            Assert.Empty(vm.ReviewState.Issues);
            Assert.Equal(ReviewViewKinds.Summary, vm.CurrentReviewView);
            Assert.False(vm.CanApplyReview);
            Assert.True(vm.ReviewSummaryIsEmpty);
            ReviewTestExtensions.StrictlyPairedToolHistory(vm.CurrentSessionData);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ReviewPureTextFallbackThenNewAuditRequest_ReentersFirstRound_EstablishedTextFollowUpStaysText()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Review);
            ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(i switch
            {
                0 => new ChatResult { Content = "纯文本初步看法（非正式审计轮）", IsStream = true },
                1 => ReviewResult("after-text-r1", ReviewIssue("p1", "logic", "confirmed", "原句", "逻辑跳跃", "补推理")),
                2 => new ChatResult { Content = "关于已决定项的纯文本解释", IsStream = true },
                _ => ReviewResult("legacy-r1", ReviewIssue("h1", "fact", "needs_verification", "旧材料", "待核实", "查资料"))
            });

            vm.InputPrompt = "先随便聊聊这段";
            await vm.SendAsync();
            Assert.Equal(0, vm.ReviewState.CurrentRound);
            Assert.Contains(vm.Messages, m => m.IsAssistant && m.Content == "纯文本初步看法（非正式审计轮）");

            vm.InputPrompt = "现在请正式审计这段内容";
            await vm.SendAsync();
            Assert.Equal(1, vm.ReviewState.CurrentRound);
            Assert.Single(vm.ReviewState.Issues);
            Assert.Equal("submit_review", Assert.Single(ctx.Chat.Requests[1].Tools!).Name);

            await vm.DecideReviewIssueAsync("p1", true);
            vm.ShowReviewChatCommand.Execute(null);
            int beforeTextFollow = ctx.Chat.CallCount;
            vm.InputPrompt = "再解释一下你的理由";
            await vm.SendAsync();
            Assert.Equal(beforeTextFollow + 1, ctx.Chat.CallCount);
            Assert.Equal("关于已决定项的纯文本解释", vm.Messages.Last().Content);
            Assert.Equal(1, vm.ReviewState.CurrentRound);
            Assert.Equal(ctx.Chat.Requests[1].Tools!.Select(t => t.Name), ctx.Chat.Requests[^1].Tools!.Select(t => t.Name));
            Assert.Contains("本轮是对已有审计结果的一般纯文本追问", ctx.Chat.Requests[^1].Messages.Last(m => m.Role == "user").Content);

            await vm.NewConversationAsync();
            vm.InputPrompt = "先扩写这段材料";
            await vm.SendAsync();
            Assert.Equal(ExpansionModes.Auto, vm.CurrentModeKey);
            vm.CurrentSessionData.ExpansionMode = ExpansionModes.Review;
            vm.InputPrompt = "对已有历史材料正式审计";
            await vm.SendAsync();
            Assert.Equal(ExpansionModes.Review, vm.CurrentModeKey);
            Assert.Equal(1, vm.ReviewState.CurrentRound);
            Assert.Equal("h1", vm.ReviewState.Issues[0].Id);
            Assert.Contains("submit_review", ctx.Chat.Requests[^1].Tools!.Select(t => t.Name));
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ModeSwitchBlockedDuringGenerationAndAskUser_CardEntryAndCrossModeApplyAreDefended()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            string noteText = "原始锚点句子。";
            string fullPath = await ctx.WriteNoteOnDiskAsync("跨模式防线", noteText);
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(fullPath))!;
            ctx.Workspace.SelectTab(tab);
            tab.SyncSelection(0, noteText.Length);

            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            vm.QuoteCurrentSelection();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctx.Chat.Handler = async (_, _, _, _, token) =>
            {
                await gate.Task.WaitAsync(token);
                return new ChatResult { Content = "慢回复", IsStream = true };
            };
            vm.InputPrompt = "扩写这句";
            Task generatingSend = vm.SendAsync();
            while (!vm.IsGenerating) await Task.Delay(10);

            vm.SelectedModeIndex = 1;
            Assert.Equal(ExpansionModes.Auto, vm.CurrentModeKey);
            Assert.Equal(0, vm.SelectedModeIndex);
            Assert.False(vm.CanSwitchMode);
            Assert.Contains("停止生成", vm.NoticeText);
            gate.SetResult();
            await generatingSend;

            vm.SelectedModeIndex = 1;
            Assert.Equal(ExpansionModes.Auto, vm.CurrentModeKey);
            Assert.Contains("新对话", vm.NoticeText);

            await vm.NewConversationAsync();
            vm.QuoteCurrentSelection();
            ctx.Chat.Handler = (_, _, _, _, _) => Task.FromResult(new ChatResult
            {
                IsStream = true,
                ToolCalls = new List<ToolCallInfo>
                {
                    new()
                    {
                        Id = "ask-mode-test",
                        Function = new ToolCallFunction
                        {
                            Name = "ask_user",
                            Arguments = "{\"questions\":[{\"id\":\"q1\",\"question\":\"选方向\",\"selectionMode\":\"single\",\"options\":[{\"id\":\"a\",\"label\":\"A\"}],\"allowCustomInput\":true}]}"
                        }
                    }
                }
            });
            await vm.SendAsync();
            Assert.NotNull(vm.PendingAskUserCard);
            int callsBeforeCardAttempt = ctx.Chat.CallCount;
            vm.SelectedModeIndex = 1;
            Assert.Equal(ExpansionModes.Auto, vm.CurrentModeKey);

            vm.CurrentSessionData.ExpansionMode = ExpansionModes.Review;
            await vm.SubmitAskUserCardAsync(vm.PendingAskUserCard!);
            Assert.Equal(callsBeforeCardAttempt, ctx.Chat.CallCount);
            Assert.True(vm.PendingAskUserCard!.IsInteractive);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ApplyEditBranchRefusesWritesWhenLoopModeDriftsToReview_AndInReviewTextFollowUp()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            const string body = "不可被跨模式工具修改的原句。";
            string fullPath = await ctx.WriteNoteOnDiskAsync("写回防线", body);
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(fullPath))!;
            ctx.Workspace.SelectTab(tab);
            tab.SyncSelection(0, body.Length);

            ExpansionChatViewModel driftVm = ctx.NewExpansionVm();
            await driftVm.InitializeAsync();
            driftVm.QuoteCurrentSelection();
            string editArgs = JsonSerializer.Serialize(new { summary = "试图改写", edits = new[] { new { mode = "replace", anchor = body, content = "不应写入" } } }, JsonOpts);
            ctx.Chat.Handler = (_, _, _, _, _) =>
            {
                driftVm.CurrentSessionData.ExpansionMode = ExpansionModes.Review;
                return Task.FromResult(new ChatResult
                {
                    IsStream = true,
                    ToolCalls = new List<ToolCallInfo> { new() { Id = "drift-edit", Function = new ToolCallFunction { Name = "apply_edit", Arguments = editArgs } } }
                });
            };
            await driftVm.SendAsync();
            Assert.Equal(1, ctx.Chat.CallCount);
            Assert.Equal(body, tab.Document.Text);
            Assert.Contains(driftVm.CurrentSessionData.Messages, m => m.IsTool && m.Content.Contains("APPLY_EDIT_NOT_ALLOWED_IN_STAGE", StringComparison.Ordinal));
            ReviewTestExtensions.StrictlyPairedToolHistory(driftVm.CurrentSessionData);

            await driftVm.NewConversationAsync();
            ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(i == 0
                ? ReviewResult("guard-r1", ReviewIssue("g1", "logic", "confirmed", body, "小问题", "小改法"))
                : new ChatResult
                {
                    IsStream = true,
                    ToolCalls = new List<ToolCallInfo> { new() { Id = "free-edit", Function = new ToolCallFunction { Name = "apply_edit", Arguments = editArgs } } }
                });
            await driftVm.StartFromEditorAsync(ExpansionModes.Review, body, "2026-12/写回防线.md", 0, body.Length);
            await driftVm.DecideReviewIssueAsync("g1", true);
            driftVm.ShowReviewChatCommand.Execute(null);

            int freeTextHttpCount = 0;
            ctx.Chat.Handler = (_, _, _, _, _) =>
            {
                freeTextHttpCount++;
                if (freeTextHttpCount == 1)
                {
                    return Task.FromResult(new ChatResult
                    {
                        IsStream = true,
                        ToolCalls = new List<ToolCallInfo> { new() { Id = "free-edit-2", Function = new ToolCallFunction { Name = "apply_edit", Arguments = editArgs } } }
                    });
                }
                return Task.FromResult(new ChatResult { Content = "纯文本解释完成", IsStream = true });
            };
            driftVm.InputPrompt = "再解释一下这条意见";
            await driftVm.SendAsync();
            Assert.Equal(2, freeTextHttpCount);
            Assert.Equal(body, tab.Document.Text);
            Assert.DoesNotContain(driftVm.Messages, m => m.ApplyReceipts.Count > 0);
            ReviewTestExtensions.StrictlyPairedToolHistory(driftVm.CurrentSessionData);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task AtomicTurnGate_BlocksDoubleSendAndDoubleFeedback_WithoutClearingDraftOrDuplicatingHistory()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var feedbackRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctx.Chat.Handler = async (i, _, _, _, token) =>
            {
                if (i == 0)
                {
                    firstEntered.TrySetResult();
                    await firstRelease.Task.WaitAsync(token);
                    return ReviewResult("gate-r1", ReviewIssue("f1", "logic", "confirmed", "原句", "初版问题", "初版建议"));
                }
                await feedbackRelease.Task.WaitAsync(token);
                return ReviewResult("gate-r2", ReviewIssue("f1", "logic", "confirmed", "原句新版", "新版问题", "新版建议"));
            };

            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Review);
            vm.InputPrompt = "第一次审计发送内容";
            Task send1 = vm.SendAsync();
            Assert.True(vm.IsGenerating);
            vm.InputPrompt = "生成期间用户新写的草稿";
            Task send2 = vm.SendAsync();

            await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("生成期间用户新写的草稿", vm.InputPrompt);
            Assert.Equal(1, ctx.Chat.CallCount);
            Assert.Single(vm.CurrentSessionData.Messages, m => m.IsUser);
            firstRelease.SetResult();
            await Task.WhenAll(send1, send2);
            Assert.Equal(1, vm.ReviewState.CurrentRound);
            Assert.Equal("生成期间用户新写的草稿", vm.InputPrompt);

            Task<bool> feedback1 = vm.SubmitReviewIssueFeedbackAsync("f1", "第一条有效反馈");
            Task<bool> feedback2 = vm.SubmitReviewIssueFeedbackAsync("f1", "第二条并发重复反馈");
            Assert.False(await feedback2.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.Equal(1, vm.ReviewState.Issues[0].History.Count(h => h.Kind == "user_feedback"));
            Assert.Equal("第一条有效反馈", vm.ReviewState.Issues[0].History.Last(h => h.Kind == "user_feedback").Content);

            vm.OpenReviewIssueDetail("f1");
            vm.ReviewDetailDraft = "门占用时详情草稿不可被误清";
            await vm.SubmitReviewDetailDraftAsync();
            Assert.Equal("门占用时详情草稿不可被误清", vm.ReviewDetailDraft);

            feedbackRelease.SetResult();
            Assert.True(await feedback1.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(1, vm.ReviewState.Issues[0].History.Count(h => h.Kind == "user_feedback"));
            Assert.Equal(2, vm.ReviewState.Issues[0].Versions.Count);
            Assert.Equal("门占用时详情草稿不可被误清", vm.ReviewDetailDraft);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ApplyAccepted_DoubleClickStartsOneTurn_IsApplyingFlagHeldUntilCompletion()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            string source = "待替换锚点。";
            string fullPath = await ctx.WriteNoteOnDiskAsync("双击回写", source);
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(fullPath))!;
            ctx.Workspace.SelectTab(tab);

            var applyRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var applyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctx.Chat.Handler = async (i, _, _, _, token) =>
            {
                if (i == 0) return ReviewResult("ap-gate-r1", ReviewIssue("a1", "logic", "confirmed", source, "要改", "替换"));
                if (i == 1)
                {
                    applyEntered.TrySetResult();
                    await applyRelease.Task.WaitAsync(token);
                    return ApplyEditReply("ap-gate-edit", source, "已替换一次。");
                }
                return new ChatResult { Content = "回写汇报完成", IsStream = true };
            };

            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            Assert.True(await vm.StartFromEditorAsync(ExpansionModes.Review, source, "2026-12/双击回写.md", 0, source.Length));
            await vm.DecideReviewIssueAsync("a1", true);
            Assert.True(vm.CanApplyReview);

            Task firstApply = vm.ApplyAcceptedReviewAsync();
            Task secondApply = vm.ApplyAcceptedReviewAsync();
            await applyEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(vm.IsApplyingReview);
            Assert.True(vm.IsGenerating);
            Assert.False(vm.CanApplyReview);
            await vm.ApplyAcceptedReviewAsync();
            Assert.True(vm.IsApplyingReview);
            Assert.Equal(1, ctx.Chat.Requests.Count(r => r.Tools?.Any(t => t.Name == "apply_edit") == true));

            applyRelease.SetResult();
            await Task.WhenAll(firstApply, secondApply).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(vm.IsApplyingReview);
            Assert.False(vm.IsGenerating);
            Assert.Equal(1, vm.ReviewState.ApplyCount);
            Assert.Equal("已替换一次。", tab.Document.Text);
            Assert.Equal(source, await File.ReadAllTextAsync(fullPath));
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task DetailDraftsArePerIssue_WithLegacyMigration_AndUnresolvedBackReturnsChat()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ctx.Chat.Handler = (_, _, _, _, _) => Task.FromResult(ReviewResult("draft-r1",
                ReviewIssue("draft-a", "logic", "confirmed", "A 原文", "A 问题", "A 方案"),
                ReviewIssue("draft-b", "structure", "low", "B 原文", "B 问题", "B 方案")));
            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            await StartSourceReviewAsync(ctx, vm, "A 原文与 B 原文");

            vm.OpenReviewIssueDetail("draft-a");
            vm.ReviewDetailDraft = "A 的专属未发草稿";
            vm.OpenReviewIssueDetail("draft-b");
            Assert.Equal(string.Empty, vm.ReviewDetailDraft);
            vm.ReviewDetailDraft = "B 的专属未发草稿";
            vm.OpenReviewIssueDetail("draft-a");
            Assert.Equal("A 的专属未发草稿", vm.ReviewDetailDraft);
            vm.BackToReviewSummary();
            Assert.Equal("A 的专属未发草稿", vm.ReviewState.Issues.Single(i => i.Id == "draft-a").DetailDraft);
            Assert.Equal("B 的专属未发草稿", vm.ReviewState.Issues.Single(i => i.Id == "draft-b").DetailDraft);

            await vm.ShutdownAsync();
            using var store2 = new ChatDatabaseStore(ctx.Paths);
            ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2);
            await vm2.InitializeAsync();
            Assert.Equal("A 的专属未发草稿", vm2.ReviewDetailDraft);
            vm2.OpenReviewIssueDetail("draft-b");
            Assert.Equal("B 的专属未发草稿", vm2.ReviewDetailDraft);
            vm2.OpenReviewIssueDetail("draft-a");
            Assert.Equal("A 的专属未发草稿", vm2.ReviewDetailDraft);

            vm2.BackToReviewSummary();
            Assert.Equal(ReviewViewKinds.Chat, vm2.CurrentReviewView);
            Assert.True(vm2.HasUnresolvedReviewIssues);
            Assert.Equal("A 的专属未发草稿", vm2.ReviewState.Issues.Single(i => i.Id == "draft-a").DetailDraft);

            var legacy = new AiReviewState
            {
                DetailDraft = "旧版本全局草稿",
                SelectedIssueId = "draft-b",
                Issues = new List<ReviewIssueRecord>
                {
                    new() { Id = "draft-a" },
                    new() { Id = "draft-b" }
                }
            };
            legacy.Normalize();
            Assert.Equal("旧版本全局草稿", legacy.Issues[1].DetailDraft);
            Assert.Equal(string.Empty, legacy.Issues[0].DetailDraft);
            Assert.Equal(string.Empty, legacy.DetailDraft);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task RoundCardsBindByAssistantMessageId_WhenToolCallIdsRepeatAcrossRounds()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(i == 0
                ? ReviewResult("duplicate-tool-id",
                    ReviewIssue("dup-a", "logic", "confirmed", "A", "问题A", "方案A"),
                    ReviewIssue("dup-b", "fact", "confirmed", "B", "问题B", "方案B"))
                : ReviewResult("duplicate-tool-id",
                    ReviewIssue("dup-b", "fact", "confirmed", "B 新版", "第二轮新版B", "第二轮方案B")));
            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            await StartSourceReviewAsync(ctx, vm, "A 与 B 材料");
            Assert.True(await vm.SubmitReviewIssueFeedbackAsync("dup-b", "只协商 B"));

            Assert.Equal(2, vm.ReviewState.Rounds.Count);
            Assert.NotEqual(vm.ReviewState.Rounds[0].AssistantMessageId, vm.ReviewState.Rounds[1].AssistantMessageId);
            List<ChatMessageItemViewModel> toolBubbles = vm.Messages.Where(m => m.Model.ToolCalls.Count > 0).ToList();
            Assert.Equal(2, toolBubbles.Count);
            Assert.Equal(vm.ReviewState.Rounds[0].AssistantMessageId, toolBubbles[0].Id);
            Assert.Equal(vm.ReviewState.Rounds[1].AssistantMessageId, toolBubbles[1].Id);
            Assert.Equal(1, toolBubbles[0].ReviewRoundCard!.Round);
            Assert.Equal(2, toolBubbles[1].ReviewRoundCard!.Round);
            Assert.Single(toolBubbles[1].ReviewRoundCard!.Issues);
            Assert.Equal("第二轮新版B", toolBubbles[1].ReviewRoundCard!.Issues.Single(i => i.Id == "dup-b").Problem);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task SubmitReviewSelfCorrection_OnlyAcceptedConsumesRound_InvalidDoesNotBlockNextCallInBatch_AndAllFilteredRetries()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            string validFirstArgs = JsonSerializer.Serialize(new
            {
                issues = new[] { ReviewIssue("c1", "logic", "confirmed", "原句1", "初版1", "建议1"), ReviewIssue("c2", "logic", "confirmed", "原句2", "初版2", "建议2") }
            }, JsonOpts);
            ctx.Chat.Handler = (i, _, _, _, _) =>
            {
                if (i == 0)
                {
                    return Task.FromResult(new ChatResult
                    {
                        IsStream = true,
                        ToolCalls = new List<ToolCallInfo>
                        {
                            new() { Id = "batch-bad", Function = new ToolCallFunction { Name = "submit_review", Arguments = "{not-json" } },
                            new() { Id = "batch-good", Function = new ToolCallFunction { Name = "submit_review", Arguments = validFirstArgs } }
                        }
                    });
                }
                if (i == 1)
                {
                    return Task.FromResult(ReviewResult("non-target-round", ReviewIssue("c2-locked-or-other", "logic", "low", "错误ID", "非目标", "不应生成")));
                }
                return Task.FromResult(ReviewResult("self-corrected-round", ReviewIssue("c1", "logic", "confirmed", "原句1修正", "自纠后有效版本", "有效新建议")));
            };

            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            await StartSourceReviewAsync(ctx, vm, "材料原句");
            Assert.Equal(1, ctx.Chat.CallCount);
            Assert.Equal(1, vm.ReviewState.CurrentRound);
            Assert.Equal(2, vm.ReviewState.Issues.Count);
            Assert.DoesNotContain(vm.CurrentSessionData.Messages, m => m.IsTool && m.Content.Contains("MULTIPLE_SUBMIT_REVIEW", StringComparison.Ordinal));
            Assert.Single(vm.Messages, m => m.ReviewRoundCard != null);
            ReviewTestExtensions.StrictlyPairedToolHistory(vm.CurrentSessionData);

            await vm.DecideReviewIssueAsync("c2", true);
            bool sent = await vm.SubmitReviewIssueFeedbackAsync("c1", "请只重新协商 c1");
            Assert.True(sent);
            Assert.Equal(3, ctx.Chat.CallCount);
            Assert.Equal(2, vm.ReviewState.CurrentRound);
            Assert.Equal(2, vm.ReviewState.Rounds.Count);
            Assert.Single(vm.ReviewState.Rounds[1].IssueIds);
            Assert.Equal("c1", vm.ReviewState.Rounds[1].IssueIds[0]);
            Assert.Equal(2, vm.ReviewState.Issues.Single(i => i.Id == "c1").Versions.Count);
            Assert.Equal("自纠后有效版本", vm.ReviewState.Issues[0].CurrentVersion.Problem);
            Assert.Single(vm.ReviewState.Issues.Single(i => i.Id == "c2").Versions);
            Assert.Equal(ReviewIssueStatuses.Accepted, vm.ReviewState.Issues[1].Status);
            Assert.Contains(vm.CurrentSessionData.Messages, m => m.IsTool && m.Content.Contains("NO_UPDATABLE_REVIEW_ITEMS", StringComparison.Ordinal));
            Assert.DoesNotContain(vm.Messages.SelectMany(m => m.ReviewRoundCard?.Issues ?? Enumerable.Empty<ReviewIssueItemViewModel>()), i => i.Problem == "非目标");
            Assert.All(vm.Messages.SelectMany(m => m.ReviewRoundCard?.Issues ?? Enumerable.Empty<ReviewIssueItemViewModel>()), i => Assert.Equal(string.Empty, i.CustomFeedback));
            ReviewTestExtensions.StrictlyPairedToolHistory(vm.CurrentSessionData);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task StagedFeedbackOverwrite_DoesNotRecordUnsentHistory_AndSendClearsCardFeedbackAndEditState()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(i == 0
                ? ReviewResult("stg-r1", ReviewIssue("st1", "logic", "confirmed", "暂存原句", "初版", "初案"))
                : ReviewResult("stg-r2", ReviewIssue("st1", "logic", "confirmed", "暂存原句", "协商新版", "新案")));
            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            await StartSourceReviewAsync(ctx, vm, "暂存原句正文");

            ReviewIssueItemViewModel card = vm.Messages.First(m => m.ReviewRoundCard != null).ReviewRoundCard!.Issues.Single();
            card.CustomFeedback = "第一版暂存";
            card.StageFeedbackCommand.Execute(null);
            ReviewIssueItemViewModel cardAfterFirstStage = vm.Messages.First(m => m.ReviewRoundCard != null).ReviewRoundCard!.Issues.Single();
            cardAfterFirstStage.CustomFeedback = "覆盖后的第二版暂存";
            cardAfterFirstStage.StageFeedbackCommand.Execute(null);

            ReviewIssueRecord issue = vm.ReviewState.Issues.Single();
            Assert.Equal("覆盖后的第二版暂存", issue.PendingFeedback);
            Assert.DoesNotContain(issue.History, h => h.Kind == "user_feedback");

            await vm.SendStagedReviewFeedbackAsync();
            Assert.Equal(2, vm.ReviewState.CurrentRound);
            Assert.Equal(string.Empty, issue.PendingFeedback);
            Assert.Single(issue.History, h => h.Kind == "user_feedback");
            Assert.Equal("覆盖后的第二版暂存", issue.History.Last(h => h.Kind == "user_feedback").Content);
            Assert.All(vm.Messages.SelectMany(m => m.ReviewRoundCard?.Issues ?? Enumerable.Empty<ReviewIssueItemViewModel>()), i => Assert.Equal(string.Empty, i.CustomFeedback));

            ChatMessageItemViewModel userItem = vm.Messages.First(m => m.IsUser);
            Assert.False(userItem.ShowEditButton);
            vm.BeginEdit(userItem);
            Assert.False(userItem.IsEditing);

            vm.CurrentSessionData.ExpansionMode = ExpansionModes.Auto;
            vm.SelectedModeIndex = 0;
            Assert.True(userItem.ShowEditButton);
            vm.CurrentSessionData.ExpansionMode = ExpansionModes.Review;
            vm.SelectedModeIndex = 1;
            Assert.False(userItem.ShowEditButton);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task BackgroundThreadEditorAssistRunsOnUi_AndEditContextMenuRoutesToPlacementTarget()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            const string body = "后台线程右键选中文字。其余段落。";
            string fullPath = await ctx.WriteNoteOnDiskAsync("后台线程右键", body);
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(fullPath))!;
            ctx.Workspace.SelectTab(tab);
            tab.SyncSelection(0, "后台线程右键选中文字。".Length);

            bool handlerOnUi = false;
            ctx.Chat.Handler = (_, _, _, _, _) =>
            {
                handlerOnUi = Avalonia.Threading.Dispatcher.UIThread.CheckAccess();
                return Task.FromResult(ReviewResult("bg-r1", ReviewIssue("bg1", "logic", "confirmed", "选中文字", "小问题", "小改")));
            };
            var mainVm = new MainWindowViewModel(
                ctx.Workspace,
                new SettingsViewModel(ctx.SettingsStore),
                ctx.SettingsStore,
                new SettingsWindowService(() => new SettingsWindow()),
                ctx.Clipboard,
                expansionChat: ctx.NewExpansionVm());

            bool started = await Task.Run(() => mainVm.StartEditorAiAssistAsync(ExpansionModes.Review, tab));
            Assert.True(started);
            Assert.True(handlerOnUi);
            Assert.True(mainVm.ExpansionChat.IsReviewMode);
            Assert.Equal("后台线程右键选中文字。", mainVm.ExpansionChat.CurrentSessionData.SourceTextSnapshot);

            var window = new MainWindow { DataContext = mainVm, Width = 1280, Height = 780 };
            window.Show();
            try
            {
                await TestVisualTreeExtensions.PumpUiAsync();
                TextEditor editor = window.GetVisualDescendants().OfType<TextEditor>().First(e => e.DataContext == tab);
                MenuItem[] editItems = editor.ContextMenu!.Items.OfType<MenuItem>().ToArray();
                void OpenAndInvoke(MenuItem item)
                {
                    editor.ContextMenu!.PlacementTarget = editor;
                    editor.ContextMenu.Open();
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                }

                editor.Select(0, 4);
                OpenAndInvoke(editItems.Single(m => Equals(m.Header, "剪切")));
                await TestVisualTreeExtensions.PumpUiAsync();
                Assert.Equal(body[4..], tab.Document.Text);

                OpenAndInvoke(editItems.Single(m => Equals(m.Header, "全选")));
                await TestVisualTreeExtensions.PumpUiAsync();
                Assert.Equal(tab.Document.TextLength, editor.SelectionLength);

                OpenAndInvoke(editItems.Single(m => Equals(m.Header, "撤销输入")));
                await TestVisualTreeExtensions.PumpUiAsync();
                Assert.Equal(body, tab.Document.Text);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task OpenHistory_LoadsTargetIssueDraftSilently_AndSessionReplacementClearsOldDraftBinding()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(i switch
            {
                0 => ReviewResult("hist-r1",
                    ReviewIssue("ha", "logic", "confirmed", "甲", "甲问题", "甲方案"),
                    ReviewIssue("hb", "fact", "confirmed", "乙", "乙问题", "乙方案")),
                1 => ReviewResult("hist-r2", ReviewIssue("cur1", "logic", "confirmed", "新", "新问题", "新方案")),
                _ => ReviewResult("hist-r" + i, ReviewIssue("shared-draft", "logic", "confirmed", "同ID", "新问题", "新方案"))
            });

            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            string firstPath = await ctx.WriteNoteOnDiskAsync("历史草稿源", "甲乙材料");
            EditorTabViewModel firstTab = (await ctx.Workspace.OpenNoteAsync(firstPath))!;
            ctx.Workspace.SelectTab(firstTab);
            Assert.True(await vm.StartFromEditorAsync(ExpansionModes.Review, "甲乙材料", "2026-12/历史草稿源.md", 0, 5));
            vm.OpenReviewIssueDetail("hb");
            vm.ReviewDetailDraft = "目标历史 B 专属草稿";
            await vm.ShutdownAsync();

            await vm.NewConversationAsync();
            Assert.Equal(string.Empty, vm.ReviewDetailDraft);
            Assert.Single(await ctx.Store.ListSessionsByPrefixAsync(ChatSessionIds.ExpansionHistoryPrefix));
            ChatSessionSummary targetSummary = (await ctx.Store.ListSessionsByPrefixAsync(ChatSessionIds.ExpansionHistoryPrefix)).Single();
            await vm.RefreshHistoryAsync();

            string secondPath = await ctx.WriteNoteOnDiskAsync("当前草稿源", "当前材料");
            EditorTabViewModel secondTab = (await ctx.Workspace.OpenNoteAsync(secondPath))!;
            ctx.Workspace.SelectTab(secondTab);
            Assert.True(await vm.StartFromEditorAsync(ExpansionModes.Review, "当前材料", "2026-12/当前草稿源.md", 0, 4));
            Assert.Equal(string.Empty, vm.ReviewDetailDraft);
            vm.OpenReviewIssueDetail("cur1");
            vm.ReviewDetailDraft = "当前会话非空草稿";

            var targetItem = new ExpansionHistoryItemViewModel(targetSummary, vm);
            await vm.OpenHistoryItemAsync(targetItem);

            Assert.False(vm.IsGenerating);
            Assert.Equal("hb", vm.ReviewState.SelectedIssueId);
            Assert.Equal("目标历史 B 专属草稿", vm.ReviewDetailDraft);
            Assert.Equal("目标历史 B 专属草稿", vm.ReviewState.Issues.Single(i => i.Id == "hb").DetailDraft);
            await vm.ShutdownAsync();
            using var verifyStore = new ChatDatabaseStore(ctx.Paths);
            ChatSessionData persisted = await verifyStore.LoadSessionAsync(ChatSessionIds.Expansion);
            Assert.Equal("目标历史 B 专属草稿", ReviewTestExtensions.IssuesDraftForTest(persisted, "hb"));

            await vm.NewConversationAsync();
            vm.InputPrompt = "为了建一个同 root ID 的新会话";
            Assert.True(await vm.StartFromEditorAsync(ExpansionModes.Review, "同 ID 材料", "2026-12/当前草稿源.md", 0, 5));
            ReviewIssueRecord sameRoot = vm.ReviewState.Issues[0];
            Assert.Equal("shared-draft", sameRoot.Id);
            Assert.Equal(string.Empty, vm.ReviewDetailDraft);
            sameRoot.DetailDraft = "同 root ID 新会话自己的草稿";
            vm.ReviewState.SelectedIssueId = sameRoot.Id;
            vm.ShowReviewChatCommand.Execute(null);
            Assert.Equal("同 root ID 新会话自己的草稿", vm.ReviewDetailDraft);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task SessionReplacementHoldsExclusiveGateDuringArchive_AndArchiveFailureReleasesGate()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ctx.Chat.Handler = (_, _, _, _, _) => Task.FromResult(new ChatResult { Content = "普通回复", IsStream = true });
            var vm = new ControllableArchiveExpansionChatViewModel(
                ctx.Workspace, ctx.Store, ctx.Search, ctx.Chat, ctx.ProfileManager, ctx.SettingsStore, ctx.Clipboard, ctx.Paths, ctx.Dialogs);
            await vm.InitializeAsync();
            vm.InputPrompt = "归档前原有用户消息";
            await vm.SendAsync();

            vm.PauseNextArchive = true;
            Task switching = vm.NewConversationAsync();
            await vm.ArchiveEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(vm.IsGenerating);
            Assert.False(vm.CanInteract);

            bool rightClickStarted = await vm.StartFromEditorAsync(ExpansionModes.Review, "不应替换进来的材料", "2026-12/归档期间右键.md", 0, 10);
            Assert.False(rightClickStarted);
            vm.InputPrompt = "归档期间发送草稿";
            await vm.SendAsync();
            Assert.Equal("归档期间发送草稿", vm.InputPrompt);
            Assert.Single(vm.CurrentSessionData.Messages, m => m.IsUser);

            vm.ArchiveRelease.SetResult();
            await switching.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(vm.IsGenerating);
            Assert.True(vm.CanInteract);
            Assert.Empty(vm.CurrentSessionData.Messages);
            Assert.Equal(string.Empty, vm.InputPrompt);
            Assert.Equal("已开始新的 AI 扩写会话。", vm.NoticeText);
            Assert.Single(await ctx.Store.ListSessionsByPrefixAsync(ChatSessionIds.ExpansionHistoryPrefix));

            vm.InputPrompt = "归档失败后仍保留";
            await vm.SendAsync();
            vm.FailNextArchive = true;
            await vm.NewConversationAsync();
            Assert.False(vm.IsGenerating);
            Assert.True(vm.CanInteract);
            Assert.NotEmpty(vm.CurrentSessionData.Messages);
            Assert.Contains("历史会话保存失败", vm.ErrorText);

            await vm.NewConversationAsync();
            Assert.Empty(vm.CurrentSessionData.Messages);
            Assert.True(vm.CanInteract);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    private sealed class ControllableArchiveExpansionChatViewModel : ExpansionChatViewModel
    {
        public ControllableArchiveExpansionChatViewModel(
            WorkspaceViewModel workspace,
            ChatDatabaseStore store,
            ISemanticSearchService search,
            IChatClient chatClient,
            ModelProfileManager profileManager,
            ISettingsStore settingsStore,
            IClipboardService clipboard,
            Infrastructure.AppPaths paths,
            IChatDialogService dialogs)
            : base(workspace, store, search, chatClient, profileManager, settingsStore, clipboard, null, paths, dialogs)
        {
        }

        public bool PauseNextArchive { get; set; }
        public bool FailNextArchive { get; set; }
        public TaskCompletionSource ArchiveEntered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ArchiveRelease { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<bool> ArchiveCurrentSessionAsync()
        {
            if (PauseNextArchive)
            {
                PauseNextArchive = false;
                ArchiveEntered.TrySetResult();
                await ArchiveRelease.Task;
            }
            if (FailNextArchive)
            {
                FailNextArchive = false;
                ErrorText = "历史会话保存失败，已取消本次切换以免丢失内容：模拟归档失败";
                return false;
            }
            return await base.ArchiveCurrentSessionAsync();
        }
    }

    [AvaloniaFact]
    public async Task ExpansionSendWithPendingAskSkipIsInsideTurnGate_DoesNotDuplicateUnexecutedUserMessages()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(i == 0
                ? new ChatResult
                {
                    IsStream = true,
                    ToolCalls = new List<ToolCallInfo>
                    {
                        new()
                        {
                            Id = "ask-window",
                            Function = new ToolCallFunction
                            {
                                Name = "ask_user",
                                Arguments = "{\"questions\":[{\"id\":\"q1\",\"question\":\"方向\",\"selectionMode\":\"single\",\"options\":[{\"id\":\"a\",\"label\":\"A\"}],\"allowCustomInput\":true}]}"
                            }
                        }
                    }
                }
                : new ChatResult { Content = "追问回复", IsStream = true });

            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            vm.InputPrompt = "原扩写输入";
            await vm.SendAsync();
            Assert.NotNull(vm.PendingAskUserCard);

            var followEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var followRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctx.Chat.Handler = async (i, _, _, _, token) =>
            {
                if (i == 1)
                {
                    followEntered.TrySetResult();
                    await followRelease.Task.WaitAsync(token);
                    return new ChatResult { Content = "跳过后的追问回复", IsStream = true };
                }
                return new ChatResult { Content = "不应有额外请求", IsStream = true };
            };

            vm.InputPrompt = "跳过卡片的新追问";
            Task first = vm.SendAsync();
            await followEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(vm.IsGenerating);
            vm.InputPrompt = "并发期间输入的新草稿";
            await vm.SendAsync();

            Assert.Equal("并发期间输入的新草稿", vm.InputPrompt);
            Assert.Equal(1, vm.CurrentSessionData.Messages.Count(m => m.IsUser && m.Content == "跳过卡片的新追问"));
            Assert.Equal(2, vm.CurrentSessionData.Messages.Count(m => m.IsUser));
            Assert.Equal(1, vm.CurrentSessionData.Messages.Count(m => m.IsTool && m.ToolCallId == "ask-window"));

            followRelease.SetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(2, ctx.Chat.CallCount);
            Assert.Equal(2, vm.CurrentSessionData.Messages.Count(m => m.IsUser));
            ReviewTestExtensions.StrictlyPairedToolHistory(vm.CurrentSessionData);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ApplyAccepted_WhenStoppedKeepsPartialReceiptsAndDoesNotIncrementApplyCountOrOverwriteStopNotice()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            const string source = "甲句锚点。\n\n乙句锚点。";
            string fullPath = await ctx.WriteNoteOnDiskAsync("部分回写停止", source);
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(fullPath))!;
            ctx.Workspace.SelectTab(tab);

            int applyHttpCount = 0;
            var secondApplyEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ctx.Chat.Handler = async (i, _, _, _, token) =>
            {
                if (i == 0)
                {
                    return ReviewResult("part-r1",
                        ReviewIssue("pa", "logic", "confirmed", "甲句锚点。", "甲要改", "改甲"),
                        ReviewIssue("pb", "logic", "confirmed", "乙句锚点。", "乙要改", "改乙"));
                }

                int call = Interlocked.Increment(ref applyHttpCount);
                if (call == 1)
                {
                    return ApplyEditReply("partial-edit-1", "甲句锚点。", "已写入甲句。");
                }
                if (call == 2)
                {
                    secondApplyEntered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                return new ChatResult { Content = "不应到达", IsStream = true };
            };

            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            Assert.True(await vm.StartFromEditorAsync(ExpansionModes.Review, source, "2026-12/部分回写停止.md", 0, source.Length));
            await vm.DecideReviewIssueAsync("pa", true);
            await vm.DecideReviewIssueAsync("pb", true);
            Assert.True(vm.CanApplyReview);

            Task applying = vm.ApplyAcceptedReviewAsync();
            await secondApplyEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(vm.IsApplyingReview);
            vm.StopGenerationCommand.Execute(null);
            await applying.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(vm.IsApplyingReview);
            Assert.False(vm.IsGenerating);
            Assert.Equal(0, vm.ReviewState.ApplyCount);
            Assert.Contains("已停止生成", vm.NoticeText);
            Assert.Contains("部分写入", vm.NoticeText);
            Assert.Contains("1 处", vm.NoticeText);
            Assert.Contains("部分写入 1 处", vm.ReviewState.LastApplySummary);
            Assert.Equal("已写入甲句。\n\n乙句锚点。", tab.Document.Text);
            Assert.Equal(source, await File.ReadAllTextAsync(fullPath));
            Assert.Contains(vm.Messages, m => m.ApplyReceipts.Count > 0);

            await vm.ShutdownAsync();
            using var store2 = new ChatDatabaseStore(ctx.Paths);
            ChatSessionData persisted = await store2.LoadSessionAsync(ChatSessionIds.Expansion);
            Assert.Equal(0, persisted.ReviewState.ApplyCount);
            Assert.Contains("已停止生成", persisted.ReviewState.LastApplySummary);
            Assert.Contains(persisted.Messages, m => m.ToolReceiptJson != null);

            // 非 token 取消的 Aborted 同样不计正常完成 ApplyCount。
            ctx.Chat.Handler = (_, _, _, _, _) => Task.FromResult(new ChatResult { Content = string.Empty, CompletionState = ChatCompletionState.UserCancelled });
            await vm.ApplyAcceptedReviewAsync();
            Assert.Equal(0, vm.ReviewState.ApplyCount);
            Assert.Contains("已中止", vm.ReviewState.LastApplySummary);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    private static async Task StartSourceReviewAsync(M5TestContext ctx, ExpansionChatViewModel vm, string text)
    {
        string fullPath = await ctx.WriteNoteOnDiskAsync("审计源笔记", text);
        EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(fullPath))!;
        ctx.Workspace.SelectTab(tab);
        Assert.True(await vm.StartFromEditorAsync(ExpansionModes.Review, text, "2026-12/审计源笔记.md", 0, text.Length));
    }

    private static object ReviewIssue(string id, string category, string certainty, string quote, string problem, string suggestion, string severity = "medium")
        => new { id, category, severity, certainty, quote, problem, suggestion };

    private static ChatResult ReviewResult(string callId, params object[] issues)
        => new()
        {
            ToolCalls = new List<ToolCallInfo>
            {
                new()
                {
                    Id = callId,
                    Function = new ToolCallFunction
                    {
                        Name = "submit_review",
                        Arguments = JsonSerializer.Serialize(new { issues }, JsonOpts)
                    }
                }
            },
            IsStream = true
        };

    private static RawHttpResponse ReviewHttpResult(string callId, params object[] issues)
        => RawHttpResponse.Json(JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        role = "assistant",
                        content = (string?)null,
                        tool_calls = new[]
                        {
                            new { id = callId, type = "function", function = new { name = "submit_review", arguments = JsonSerializer.Serialize(new { issues }, JsonOpts) } }
                        }
                    },
                    finish_reason = "tool_calls"
                }
            }
        }, JsonOpts));

    private static RawHttpResponse TextHttpResult(string text)
        => RawHttpResponse.Json(JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content = text }, finish_reason = "stop" } } }, JsonOpts));

    private static ChatResult ApplyEditReply(string id, string anchor = "原句A。", string content = "新句A（已改）。")
    {
        string args = JsonSerializer.Serialize(new
        {
            summary = "应用同意项",
            edits = new[] { new { mode = "replace", anchor, content } }
        }, JsonOpts);
        return new ChatResult
        {
            ToolCalls = new List<ToolCallInfo> { new() { Id = id, Function = new ToolCallFunction { Name = "apply_edit", Arguments = args } } },
            IsStream = true
        };
    }

    private static class ReviewTestExtensions
    {
        public static string IssuesDraftForTest(ChatSessionData session, string issueId)
            => session.ReviewState.Issues.Single(i => i.Id == issueId).DetailDraft;
        public static void StrictlyPairedToolHistory(ChatSessionData session)
        {
            List<ChatMessageData> ordered = session.Messages.OrderBy(m => m.Sequence).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                if (!ordered[i].IsAssistant || ordered[i].ToolCalls.Count == 0) continue;
                for (int k = 0; k < ordered[i].ToolCalls.Count; k++)
                {
                    int toolIndex = i + 1 + k;
                    Assert.True(toolIndex < ordered.Count, "assistant.tool_calls 后缺少配对 tool 消息");
                    Assert.Equal(ChatRoles.Tool, ordered[toolIndex].Role);
                    Assert.Equal(ordered[i].ToolCalls[k].Id, ordered[toolIndex].ToolCallId);
                }
            }
        }

    }
}
