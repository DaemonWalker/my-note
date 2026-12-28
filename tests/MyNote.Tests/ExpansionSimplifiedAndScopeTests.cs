using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class ExpansionSimplifiedAndScopeTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static ChatResult TextResult(string content, string? finishReason = null) => new()
    {
        Content = content,
        IsStream = false,
        CompletionState = ChatCompletionState.Completed,
        FinishReason = finishReason
    };

    private static async Task<(ExpansionChatViewModel Vm, M5TestContext Ctx, EditorTabViewModel Tab, string Body, string Quote)> NewQuotedAsync(
        string body,
        string quote)
    {
        var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        string full = await ctx.WriteNoteOnDiskAsync("源笔记", body);
        EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(full))!;
        int start = body.IndexOf(quote, StringComparison.Ordinal);
        Assert.True(start >= 0);
        tab.SyncSelection(start, quote.Length);
        var vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.QuoteCurrentSelection();
        Assert.True(vm.HasDraftQuoteCard);
        return (vm, ctx, tab, body, quote);
    }

    private static SearchResultItem SameNoteItem(int index, string text, string rel = "2026-12/源笔记.md", double score = 0.85)
    {
        int start = 1000 + index * 120;
        int end = start + text.Length;
        return FakeSemanticSearchService.MakeItem(rel, Path.GetFileNameWithoutExtension(rel), start, end, text, score,
            chunks: new List<SourceChunkInfo>
            {
                new(7000 + index, 50, rel, index, start, end, "ch" + index, "", score)
            });
    }

    [Fact]
    public void Route_TwoLevelLengthBoundariesExplicitOverridesAndLongOutput()
    {
        string source2000 = new('源', 2000);
        string source2001 = new('源', 2001);

        var at2000 = ExpansionIntentAnalyzer.Analyze(source2000, "请用完整工作流扩写", ExpansionModes.Auto, routingSourceMaterial: source2000);
        Assert.Equal(ExpansionExecutionModes.SimplifiedFull, at2000.ExecutionMode);

        var at2001 = ExpansionIntentAnalyzer.Analyze(source2001, "请用完整工作流扩写", ExpansionModes.Auto, routingSourceMaterial: source2001);
        Assert.Equal(ExpansionExecutionModes.Full, at2001.ExecutionMode);

        Assert.Equal(ExpansionExecutionModes.SimplifiedFull, ExpansionIntentAnalyzer.RouteExecutionMode("请扩写", 6, 2000));
        Assert.Equal(ExpansionExecutionModes.Full, ExpansionIntentAnalyzer.RouteExecutionMode("请扩写", 6, 2001));

        // 直接写/轻量模式优先轻量；明确简化完整流程可强制 SimplifiedFull
        Assert.Equal(ExpansionExecutionModes.Lightweight,
            ExpansionIntentAnalyzer.RouteExecutionMode("请直接写，轻量模式，不要计划", 9, 5000));
        Assert.Equal(ExpansionExecutionModes.SimplifiedFull,
            ExpansionIntentAnalyzer.RouteExecutionMode("请用简化完整流程处理", 0, 5000));

        // 短源内容但要求长文或逐任务执行 -> Full
        Assert.Equal(ExpansionExecutionModes.Full,
            ExpansionIntentAnalyzer.RouteExecutionMode("请用完整工作流写一万字长文", 1, 120));
        Assert.Equal(ExpansionExecutionModes.Full,
            ExpansionIntentAnalyzer.RouteExecutionMode("请用完整工作流逐章长文展开", 1, 120));
        Assert.Equal(ExpansionExecutionModes.Full,
            ExpansionIntentAnalyzer.RouteExecutionMode("请用逐任务完整流程处理", 1, 120));
        Assert.Equal(ExpansionExecutionModes.Full,
            ExpansionIntentAnalyzer.RouteExecutionMode("请按章节展开", 5, 120, "写成万字正文"));

        // 参考片段字数不计入源内容：sourceText 含选区，routingSourceMaterial 仍是源选区长度
        var noRefCount = ExpansionIntentAnalyzer.Analyze(
            source2000, "请用完整工作流扩写", ExpansionModes.Auto, routingSourceMaterial: source2000);
        Assert.Equal(ExpansionExecutionModes.SimplifiedFull, noRefCount.ExecutionMode);
    }

    [Fact]
    public void PromptBuilder_ExpansionHasVoiceAndStructureContract_QaHasNeither()
    {
        string expansion = ChatPromptBuilder.BuildSystemPrompt(true, Array.Empty<ReferenceSnapshot>());
        string qa = ChatPromptBuilder.BuildSystemPrompt(false, Array.Empty<ReferenceSnapshot>());

        Assert.Contains("【笔记正文口吻契约】", expansion);
        Assert.Contains("原笔记认为", expansion);
        Assert.Contains("原文指出", expansion);
        Assert.Contains("本文将扩写", expansion);
        Assert.Contains("改写后", expansion);
        Assert.Contains("参考某笔记可知", expansion);
        Assert.Contains("保持原意、限定条件、术语和技术准确性", expansion);
        Assert.Contains("【Markdown 正文组织要求】", expansion);

        Assert.DoesNotContain("【笔记正文口吻契约】", qa);
        Assert.DoesNotContain("【Markdown 正文组织要求】", qa);
    }

    [AvaloniaFact]
    public async Task ReferenceScope_QuotedOnlyCurrentNoteOtherParagraphs_PureInputNoSearch_QaGlobalUnchanged()
    {
        const string body = "开头背景段落内容。\n\n选区目标句：缓存一致性协议保证多副本读写顺序。\n\n同笔记其他段落甲介绍失效策略。\n\n同笔记其他段落乙介绍版本向量。";
        const string quote = "选区目标句：缓存一致性协议保证多副本读写顺序。";
        var (vm, ctx, _, _, _) = await NewQuotedAsync(body, quote);
        using (ctx)
        {
            ctx.Search.Responder = (_, _) => Task.FromResult(FakeSemanticSearchService.Ok(
                SameNoteItem(1, "同篇参考片段甲正文", score: 0.9),
                FakeSemanticSearchService.MakeItem("2026-12/别的笔记.md", "别的笔记", 0, 12, "其他笔记参考片段乙绝密标记", 0.99)));

            vm.InputPrompt = "直接写，扩写这段内容";
            await vm.SendAsync();
            Assert.Empty(vm.ErrorText);

            Assert.Equal(1, ctx.Search.CallCount); // 首轮仅检索 1 次
            Assert.Single(ctx.Search.Calls[0].IncludedRelativePaths!);
            Assert.Equal("2026-12/源笔记.md", ctx.Search.Calls[0].IncludedRelativePaths![0]);
            Assert.NotNull(ctx.Search.Calls[0].Exclusions);

            string sys = ctx.Chat.Requests[0].Messages[0].Content;
            string userContext = string.Concat(ctx.Chat.Requests[0].Messages.Where(m => m.Role == "user").Select(m => m.Content));
            Assert.DoesNotContain("同篇参考片段甲正文", sys);
            Assert.Contains("同篇参考片段甲正文", userContext);
            Assert.DoesNotContain("其他笔记参考片段乙绝密标记", sys + userContext);
            Assert.All(vm.CurrentSessionData.OriginalReferences, r => Assert.Equal("2026-12/源笔记.md", r.NoteRelativePath));

            vm.InputPrompt = "继续补充边界条件";
            await vm.SendAsync();
            Assert.Equal(2, ctx.Search.CallCount);
            Assert.Equal(new[] { "2026-12/源笔记.md" }, ctx.Search.Calls[1].IncludedRelativePaths);
            string followAll = string.Concat(ctx.Chat.Requests[^1].Messages.Select(m => m.Content));
            Assert.DoesNotContain("其他笔记参考片段乙绝密标记", followAll);
        }

        using var pureCtx = await M5TestContext.CreateAsync();
        await pureCtx.AddProfileAsync();
        pureCtx.Search.DefaultItems.Add(SameNoteItem(1, "全库其他笔记参考不应出现"));
        ExpansionChatViewModel pureVm = pureCtx.NewExpansionVm();
        await pureVm.InitializeAsync();
        pureVm.InputPrompt = "纯文本输入，直接写一段缓存击穿说明";
        await pureVm.SendAsync();
        Assert.Equal(0, pureCtx.Search.CallCount);
        Assert.Empty(pureVm.CurrentSessionData.OriginalReferences);
        Assert.Empty(pureVm.CurrentSessionData.AccumulatedReferences);
        Assert.Contains(ChatPromptBuilder.NoAboveThresholdReferenceText, pureCtx.Chat.Requests[0].Messages.Last(m => m.Role == "user").Content);

        using var qaCtx = await M5TestContext.CreateAsync();
        await qaCtx.AddProfileAsync();
        qaCtx.Search.DefaultItems.Add(FakeSemanticSearchService.MakeItem("2026-12/全局问答.md", "问答", 0, 10, "问答全局检索参考正文AAA", 0.9));
        QaChatViewModel qaVm = qaCtx.NewQaVm();
        await qaVm.InitializeAsync();
        qaVm.InputPrompt = "什么是缓存一致性？";
        await qaVm.SendAsync();
        Assert.Equal(1, qaCtx.Search.CallCount);
        Assert.Null(qaCtx.Search.Calls[0].IncludedRelativePaths);
        string qaSys = qaCtx.Chat.Requests[0].Messages[0].Content;
        string qaUser = qaCtx.Chat.Requests[0].Messages.Last(m => m.Role == "user").Content;
        Assert.DoesNotContain("问答全局检索参考正文AAA", qaSys);
        Assert.Contains("问答全局检索参考正文AAA", qaUser);
        Assert.DoesNotContain("【笔记正文口吻契约】", qaSys);
    }

    [AvaloniaFact]
    public async Task LegacyCrossNoteAccumulatedRefs_ExcludedFromEffectivePrompt_EvenWhenToggleOff()
    {
        const string body = "前言文字说明段落。\n\n源选区知识点正文内容ABCDEF。\n\n后续补充说明段落。";
        const string quote = "源选区知识点正文内容ABCDEF。";
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        string full = await ctx.WriteNoteOnDiskAsync("源笔记", body);
        EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(full))!;
        int selStart = body.IndexOf(quote, StringComparison.Ordinal);

        var legacy = new ChatSessionData
        {
            SessionId = ChatSessionIds.Expansion,
            SourceNoteRelativePath = "2026-12/源笔记.md",
            SourceStartOffset = selStart,
            SourceEndOffset = selStart + quote.Length,
            SourceTextSnapshot = quote,
            InitialKnowledgeText = quote,
            ReferenceNotesEnabled = false,
            OriginalReferences = new List<ReferenceSnapshot>
            {
                new() { NoteRelativePath = "2026-12/源笔记.md", StartOffset = 500, EndOffset = 520, Text = "当前笔记遗留有效参考AAA" },
                new() { NoteRelativePath = "2026-12/其他.md", StartOffset = 0, EndOffset = 20, Text = "其他笔记遗留参考BBB" }
            },
            AccumulatedReferences = new List<ReferenceSnapshot>
            {
                new() { NoteRelativePath = "2026-12/源笔记.md", StartOffset = 500, EndOffset = 520, Text = "当前笔记遗留有效参考AAA" },
                new() { NoteRelativePath = "2026-12/其他.md", StartOffset = 0, EndOffset = 20, Text = "其他笔记遗留参考BBB" },
                new() { NoteRelativePath = "2026-12/源笔记.md", StartOffset = selStart, EndOffset = selStart + 5, Text = "源选区重叠旧片段CCC" }
            },
            Messages = new List<ChatMessageData>
            {
                new() { Id = "u1", SessionId = ChatSessionIds.Expansion, Role = ChatRoles.User, Content = "初始扩写", QuotedText = quote, Sequence = 1, CreatedAt = DateTimeOffset.UtcNow },
                new() { Id = "a1", SessionId = ChatSessionIds.Expansion, Role = ChatRoles.Assistant, Content = "旧回复", Sequence = 2, CreatedAt = DateTimeOffset.UtcNow }
            }
        };
        await ctx.Store.SaveSessionAsync(legacy);

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        Assert.False(vm.ReferenceNotesEnabled);

        vm.InputPrompt = "继续补充细节";
        await vm.SendAsync();

        Assert.Equal(0, ctx.Search.CallCount); // 开关关闭不新检索
        string allSent = string.Concat(ctx.Chat.Requests[^1].Messages.Select(m => m.Content));
        Assert.Contains("当前笔记遗留有效参考AAA", allSent);
        Assert.DoesNotContain("其他笔记遗留参考BBB", allSent);
        Assert.DoesNotContain("源选区重叠旧片段CCC", allSent);
        ChatMessageData lastAssistant = vm.CurrentSessionData.Messages.Last(m => m.IsAssistant);
        Assert.All(lastAssistant.References, r => Assert.Equal("2026-12/源笔记.md", r.NoteRelativePath));

        // 纯输入旧会话即便残留参考也不注入
        legacy.SourceNoteRelativePath = null;
        legacy.SourceStartOffset = null;
        legacy.SourceEndOffset = null;
        legacy.AccumulatedReferences = new List<ReferenceSnapshot>
        {
            new() { NoteRelativePath = "2026-12/其他.md", StartOffset = 0, EndOffset = 20, Text = "纯输入残留其他笔记参考DDD" }
        };
        await ctx.Store.SaveSessionAsync(legacy);
        using var store2 = new ChatDatabaseStore(ctx.Paths);
        ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2);
        await vm2.InitializeAsync();
        vm2.InputPrompt = "纯输入追问";
        await vm2.SendAsync();
        string allSent2 = string.Concat(ctx.Chat.Requests[^1].Messages.Select(m => m.Content));
        Assert.DoesNotContain("纯输入残留其他笔记参考DDD", allSent2);
    }

    [AvaloniaFact]
    public async Task MainWindow_ReferenceToggle_RelabeledWithPreservedAutomationId()
    {
        string root = Path.Combine(Path.GetTempPath(), "mynote-ref-label-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureDirectories();
            var settingsStore = new SettingsStore(paths);
            var settingsService = new SettingsWindowService(() => new SettingsWindow());
            var clipboard = new FakeClipboardService();
            var workspace = new WorkspaceViewModel(Path.Combine(paths.DataDirectory, "ui"), clipboard);
            var vm = new MainWindowViewModel(workspace, new SettingsViewModel(settingsStore), settingsStore, settingsService, clipboard);
            var window = new MainWindow { DataContext = vm };
            try
            {
                window.Show();
                await TestVisualTreeExtensions.PumpUiAsync();
                CheckBox toggle = window.FindByName<CheckBox>("ReferenceNotesToggle");
                Assert.Equal("参考当前笔记其他段落", toggle.Content);
                Assert.Equal("ReferenceNotesToggle", AutomationProperties.GetAutomationId(toggle));
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [AvaloniaFact]
    public async Task SimplifiedFull_ThreeLlmCalls_LocalWritebackReplacesSelectionSingleUndoReceiptAndNoAutoSave()
    {
        const string body = "背景引言段落。\n\n缓存击穿是热点键失效后大量请求直接打到数据库。\n\n后文补充其他段落。";
        const string quote = "缓存击穿是热点键失效后大量请求直接打到数据库。";
        const string draft = "缓存击穿发生在热点键过期瞬间，大量并发请求同时回源数据库。工程上常用互斥锁重建或逻辑过期削峰，实施步骤为先抢锁再重建缓存。例如秒杀场景按热点键加锁，适用边界与限制条件在于控制锁等待开销。";
        var (vm, ctx, tab, _, _) = await NewQuotedAsync(body, quote);
        using (ctx)
        {
            ctx.Chat.Handler = (_, _, messages, _, _) =>
            {
                string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
                if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""
                        {"goal":"讲清缓存击穿","tasks":[
                          {"id":"c1","objective":"解释定义与成因","expectedOutput":"成因正文","completionCriteria":["准确"]},
                          {"id":"c2","objective":"说明缓解方案与边界","expectedOutput":"方案正文","completionCriteria":["完整"]}],
                         "outline":{"title":"缓存击穿提纲","items":[
                           {"id":"o1","heading":"成因","purpose":"解释","taskIds":["c1"],"keyPoints":["热点键过期"],"sourceKinds":["original"]},
                           {"id":"o2","heading":"缓解","purpose":"方案","taskIds":["c2"],"keyPoints":["互斥锁"],"sourceKinds":["inferred"]}]}}
                        """));
                if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult(draft));
                if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"passed":true,"score":96,"issues":[{"severity":"minor","dimension":"术语","description":"个别措辞可再精炼","action":"none"}]}"""));
                return Task.FromResult(TextResult("非预期请求"));
            };

            string diskBefore = await File.ReadAllTextAsync(tab.FilePath!);
            vm.InputPrompt = "请用完整工作流扩写这段内容"; // 源 <2000 字且未指定逐任务 -> SimplifiedFull
            await vm.SendAsync();

            Assert.Empty(vm.ErrorText);
            Assert.Equal(ExpansionExecutionModes.SimplifiedFull, vm.CurrentSessionData.ExecutionMode);
            Assert.Equal(string.Empty, vm.CurrentSessionData.ExpansionWorkflow.ActiveStage);
            Assert.Equal(3, ctx.Chat.CallCount); // Plan+Outline 1 + 草稿 1 + Review 1；minor 不触发修订
            Assert.DoesNotContain(ctx.Chat.Requests, r => r.Messages.Last().Content.Contains(ExpansionChatViewModel.TaskPhaseMarker, StringComparison.Ordinal));
            Assert.NotNull(vm.CurrentSessionData.ExpansionPlan);
            Assert.NotNull(vm.CurrentSessionData.ExpansionOutline);
            Assert.Equal(2, vm.CurrentSessionData.ExpansionPlan!.Tasks.Count);
            Assert.All(vm.CurrentSessionData.ExpansionPlan.Tasks, t => Assert.Equal(ExpansionPlanStatuses.Completed, t.Status));
            Assert.All(ctx.Chat.Requests, r => Assert.Contains("【笔记正文口吻契约】", r.Messages[0].Content));

            // 本地写回选区完整替换，不自动保存磁盘
            string expectedDoc = body.Replace(quote, draft, StringComparison.Ordinal);
            Assert.Equal(expectedDoc, tab.Document.Text);
            Assert.True(tab.IsDirty);
            Assert.Equal(diskBefore, await File.ReadAllTextAsync(tab.FilePath!));

            // 回执卡可见且支持精确撤销
            ChatMessageItemViewModel receiptBubble = vm.Messages.First(m => m.ApplyReceipts.Count > 0);
            ApplyReceiptViewModel receipt = Assert.Single(receiptBubble.ApplyReceipts);
            Assert.True(receipt.CanUndo);
            Assert.Equal(draft.Length, receipt.Data.Items[0].WrittenText.Length);

            await receipt.UndoCommand.ExecuteAsync(null);
            Assert.Equal(body, tab.Document.Text);
            Assert.True(receipt.Data.IsUndone);

            // 工作流快照持久化 ExecutionMode=simplified-full
            ChatSessionData persisted = await ctx.Store.LoadSessionAsync(ChatSessionIds.Expansion);
            Assert.Equal(ExpansionExecutionModes.SimplifiedFull, persisted.ExecutionMode);
            Assert.NotNull(persisted.ExpansionOutline);
            Assert.Contains("简化完整流程", vm.WorkflowSummaryText);
        }
    }

    [AvaloniaFact]
    public async Task SimplifiedFull_FourLlmCalls_WhenMajorIssue_DoesSingleOverallRevisionOnPureInput()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        int reviewCalls = 0;
        int revisionCalls = 0;
        string? revisionPrompt = null;

        ctx.Chat.Handler = (_, _, messages, _, _) =>
        {
            string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
            if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult("""{"goal":"分布式事务","tasks":[{"id":"c1","objective":"两阶段提交","expectedOutput":"机制正文","completionCriteria":["完整"]}],"outline":{"title":"事务提纲","items":[{"id":"o1","heading":"机制","purpose":"","taskIds":["c1"],"keyPoints":[],"sourceKinds":["original"]}]}}"""));
            if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult("第一版草稿：分布式事务通过两阶段提交协调各参与节点的提交顺序。"));
            if (lastUser.Contains(ExpansionChatViewModel.SimplifiedRevisionPhaseMarker, StringComparison.Ordinal))
            {
                revisionCalls++;
                revisionPrompt = lastUser;
                return Task.FromResult(TextResult("修订后的笔记正文：分布式事务通过两阶段提交协调参与者，回滚失败时记录补偿日志并支持重试恢复，同时说明协调者超时边界。"));
            }
            if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
            {
                reviewCalls++;
                return Task.FromResult(TextResult("""{"passed":false,"score":62,"issues":[{"severity":"major","dimension":"完整","description":"缺少回滚失败恢复说明","taskIds":["c1"],"action":"replan"}]}"""));
            }
            return Task.FromResult(TextResult("意外请求"));
        };

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "请用完整工作流解释两阶段提交";
        await vm.SendAsync();

        Assert.Empty(vm.ErrorText);
        Assert.Equal(ExpansionExecutionModes.SimplifiedFull, vm.CurrentSessionData.ExecutionMode);
        Assert.Equal(4, ctx.Chat.CallCount); // Plan+Outline + 草稿 + Review + 1 次整体修订（replan 动作也不走 DAG 任务循环）
        Assert.Equal(1, reviewCalls);
        Assert.Equal(1, revisionCalls);
        Assert.NotNull(revisionPrompt);
        Assert.Contains("缺少回滚失败恢复说明", revisionPrompt);
        Assert.Contains("第一版草稿", revisionPrompt);
        Assert.Contains("【笔记正文口吻契约】", revisionPrompt);
        Assert.Equal(1, vm.CurrentSessionData.ExpansionReview!.Iteration);
        Assert.True(vm.CurrentSessionData.ExpansionReview.Passed);
        Assert.Empty(vm.CurrentSessionData.ExpansionWorkflow.BestUnresolvedIssues);
        Assert.Empty(vm.CurrentSessionData.ExpansionReview.UnresolvedIssues);
        Assert.Contains("修订后的笔记正文", vm.Messages.Last().Content);
        Assert.DoesNotContain(ctx.Chat.Requests, r => r.Messages.Last().Content.Contains(ExpansionChatViewModel.TaskPhaseMarker, StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public async Task SimplifiedFull_PreviewOnlyAndBudgetTruncation_DoNotWriteNoteAndPreservePlanDraft()
    {
        const string body = "前文引导。\n\n待扩写源段落原文内容XYZ。\n\n后文结尾。";
        const string quote = "待扩写源段落原文内容XYZ。";
        var (vm, ctx, tab, _, _) = await NewQuotedAsync(body, quote);
        using (ctx)
        {
            ctx.Chat.Handler = (_, _, messages, _, _) =>
            {
                string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
                if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"goal":"预览","tasks":[{"id":"c1","objective":"说明原理","expectedOutput":"正文","completionCriteria":["准确"]}],"outline":{"title":"提纲","items":[{"id":"o1","heading":"原理","purpose":"","taskIds":["c1"],"keyPoints":[],"sourceKinds":["original"]}]}}"""));
                if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("预览草稿正文：直接陈述相关机制、操作步骤与适用边界条件，供用户确认后再决定是否写回。", "length"));
                if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"passed":true,"score":93,"issues":[]}"""));
                return Task.FromResult(TextResult("意外"));
            };

            vm.InputPrompt = "请用简化完整流程扩写，只预览不要写回";
            await vm.SendAsync();

            Assert.Equal(3, ctx.Chat.CallCount);
            Assert.Equal(body, tab.Document.Text);
            Assert.False(tab.IsDirty);
            Assert.Equal("预览草稿正文：直接陈述相关机制、操作步骤与适用边界条件，供用户确认后再决定是否写回。", vm.Messages.Last().Content);
            Assert.NotNull(vm.CurrentSessionData.ExpansionPlan);
            Assert.NotNull(vm.CurrentSessionData.ExpansionOutline);
            Assert.NotEmpty(vm.CurrentSessionData.ExpansionWorkflow.BestDraft);
            Assert.Contains("输出预算不足", vm.NoticeText);
        }
    }

    [AvaloniaFact]
    public async Task SimplifiedFull_WritebackAnchorNotFound_PreservesDraftInChatAndDoesNotTouchNote()
    {
        const string body = "前置段。\n\n原始选区锚点文字QWER。\n\n后置段。";
        const string quote = "原始选区锚点文字QWER。";
        const string draft = "本地生成的笔记正文，直接说明概念机制、操作步骤与适用边界，例如典型场景的条件限制，内容完整准确。";
        var (vm, ctx, tab, _, _) = await NewQuotedAsync(body, quote);
        using (ctx)
        {
            ctx.Chat.Handler = (_, _, messages, _, _) =>
            {
                string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
                if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
                {
                    // 模拟用户在生成期间手动改动了选区原文
                    int pos = tab.Document.Text.IndexOf(quote, StringComparison.Ordinal);
                    tab.Document.Replace(pos, quote.Length, "用户已手动改写的其他句子");
                    return Task.FromResult(TextResult("""{"goal":"g","tasks":[{"id":"c1","objective":"o","expectedOutput":"e","completionCriteria":["c"]}],"outline":{"title":"t","items":[{"id":"s1","heading":"h","purpose":"","taskIds":["c1"],"keyPoints":[],"sourceKinds":["original"]}]}}"""));
                }
                if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult(draft));
                if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"passed":true,"score":95,"issues":[]}"""));
                return Task.FromResult(TextResult("意外"));
            };

            vm.InputPrompt = "请用简化完整流程扩写";
            await vm.SendAsync();

            Assert.Contains("用户已手动改写的其他句子", tab.Document.Text);
            Assert.DoesNotContain(draft, tab.Document.Text);
            Assert.Contains("ANCHOR_NOT_FOUND", vm.NoticeText);
            Assert.Contains(vm.Messages, m => m.IsAssistant && m.Content == draft);
            Assert.NotEmpty(vm.CurrentSessionData.ExpansionWorkflow.BestDraft);
        }
    }

    [AvaloniaFact]
    public async Task SimplifiedFull_AskUserPauseRestartContinue_AndHistoryArchiveRestoreModeAndSummary()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        bool asked = false;
        const string draft = "恢复后生成的完整笔记正文，涵盖机制原理与适用边界。";

        ctx.Chat.Handler = (_, _, messages, _, _) =>
        {
            string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
            if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
            {
                if (!asked)
                {
                    asked = true;
                    return Task.FromResult(new ChatResult
                    {
                        Content = string.Empty,
                        ToolCalls = new List<ToolCallInfo>
                        {
                            new()
                            {
                                Id = "simplified_ask_1",
                                Function = new ToolCallFunction
                                {
                                    Name = ExpansionToolSchemas.AskUserToolName,
                                    Arguments = """{"questions":[{"id":"q_depth","question":"希望多深入？","selectionMode":"single","options":[{"id":"deep","label":"深入","recommended":true}]}]}"""
                                }
                            }
                        }
                    });
                }
                return Task.FromResult(TextResult("""{"goal":"缓存穿透","tasks":[{"id":"c1","objective":"机制与边界","expectedOutput":"正文","completionCriteria":["完整"]}],"outline":{"title":"穿透提纲","items":[{"id":"o1","heading":"机制","purpose":"","taskIds":["c1"],"keyPoints":[],"sourceKinds":["original"]}]}}"""));
            }
            if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult(draft));
            if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult("""{"passed":true,"score":95,"issues":[]}"""));
            return Task.FromResult(TextResult("意外"));
        };

        ExpansionChatViewModel vm1 = ctx.NewExpansionVm();
        await vm1.InitializeAsync();
        vm1.InputPrompt = "请用简化完整流程解释缓存穿透并说明边界";
        await vm1.SendAsync();

        Assert.Equal(ExpansionExecutionModes.SimplifiedFull, vm1.CurrentSessionData.ExecutionMode);
        Assert.Equal(ExpansionChatViewModel.StagePlan, vm1.CurrentSessionData.ExpansionWorkflow.ActiveStage);
        Assert.NotNull(vm1.PendingAskUserCard);

        using var store2 = new ChatDatabaseStore(ctx.Paths);
        ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2);
        await vm2.InitializeAsync();
        Assert.Equal(ExpansionExecutionModes.SimplifiedFull, vm2.CurrentSessionData.ExecutionMode);
        Assert.Equal(ExpansionChatViewModel.StagePlan, vm2.CurrentSessionData.ExpansionWorkflow.ActiveStage);
        Assert.Contains("简化完整流程", vm2.WorkflowSummaryText);
        Assert.NotNull(vm2.PendingAskUserCard);

        await vm2.SubmitAskUserCardAsync(vm2.PendingAskUserCard!);
        Assert.Empty(vm2.ErrorText);
        Assert.Null(vm2.PendingAskUserCard);
        Assert.Equal(ExpansionExecutionModes.SimplifiedFull, vm2.CurrentSessionData.ExecutionMode);
        Assert.Equal(string.Empty, vm2.CurrentSessionData.ExpansionWorkflow.ActiveStage);
        Assert.Equal(draft, vm2.CurrentSessionData.ExpansionWorkflow.BestDraft);
        Assert.Equal(draft, vm2.Messages.Last().Content);

        await vm2.NewConversationAsync();
        await vm2.RefreshHistoryAsync();
        Assert.NotEmpty(vm2.HistoryItems);
        await vm2.OpenHistoryItemAsync(vm2.HistoryItems[0]);

        Assert.Equal(ExpansionExecutionModes.SimplifiedFull, vm2.CurrentSessionData.ExecutionMode);
        Assert.NotNull(vm2.CurrentSessionData.ExpansionPlan);
        Assert.NotNull(vm2.CurrentSessionData.ExpansionOutline);
        Assert.Equal(draft, vm2.CurrentSessionData.ExpansionWorkflow.BestDraft);
        Assert.Contains("简化完整流程", vm2.WorkflowSummaryText);
    }

    [AvaloniaFact]
    public async Task FollowUpRouting_UsesInitialSourceLength_AndEditFirstTurnReroutes()
    {
        string source = new string('源', 2001);
        string richText = string.Concat(Enumerable.Repeat("直接陈述机制的完整正文段落。", 40));
        var (vm, ctx, _, _, _) = await NewQuotedAsync(source, source);
        using (ctx)
        {
            ctx.Chat.Handler = (_, _, _, _, _) => Task.FromResult(TextResult(richText));
            vm.InputPrompt = "直接写";
            await vm.SendAsync();
            Assert.Equal(ExpansionExecutionModes.Lightweight, vm.CurrentSessionData.ExecutionMode);

            // 编辑首轮改为完整工作流：>2000 源 -> Full；改成 2000 字选区可另行验证，这里用长文与轻量双向验证重新路由
            ChatMessageItemViewModel firstUser = vm.Messages[0];
            await vm.ConfirmEditAsync(firstUser, "请用完整工作流扩写");
            Assert.Equal(ExpansionExecutionModes.Full, vm.CurrentSessionData.ExecutionMode);

            // 编辑首轮为直接写 -> 回到 Lightweight
            await vm.ConfirmEditAsync(vm.Messages[0], "直接写，轻量模式");
            Assert.Equal(ExpansionExecutionModes.Lightweight, vm.CurrentSessionData.ExecutionMode);
        }

        string source2000 = new string('源', 2000);
        var (vm2, ctx2, _, _, _) = await NewQuotedAsync(source2000, source2000);
        using (ctx2)
        {
            ctx2.Chat.Handler = (_, _, messages, _, _) =>
            {
                string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
                if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"goal":"g","tasks":[{"id":"c1","objective":"o","expectedOutput":"e","completionCriteria":["c"]}],"outline":{"title":"t","items":[{"id":"s1","heading":"h","purpose":"","taskIds":["c1"],"keyPoints":[],"sourceKinds":["original"]}]}}"""));
                if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("笔记正文草稿内容。"));
                if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"passed":true,"score":95,"issues":[]}"""));
                return Task.FromResult(TextResult("继续补充后的普通回复"));
            };

            vm2.InputPrompt = "请用完整工作流扩写";
            await vm2.SendAsync();
            Assert.Equal(ExpansionExecutionModes.SimplifiedFull, vm2.CurrentSessionData.ExecutionMode);

            // 短追问触发完整路由时仍结合首轮 2000 字源长度 -> SimplifiedFull，不误切 Full；不因参考片段长度计入
            vm2.InputPrompt = "请用完整工作流再补充一版";
            await vm2.SendAsync();
            Assert.Equal(ExpansionExecutionModes.SimplifiedFull, vm2.CurrentSessionData.ExecutionMode);
        }
    }

    [AvaloniaFact]
    public async Task LightweightUpgrade_ShortSourceWithExplicitDirectWrite_UpgradesToSimplifiedFullNotPerTaskFull()
    {
        const string quote = "1、核心概念\n2、缓存对比\n3、应用步骤";
        const string body = "前言。\n\n" + quote + "\n\n后记。";
        const string simplifiedDraft = "笔记正文：核心概念、缓存对比与操作步骤均已完整覆盖，含边界说明。";
        var (vm, ctx, tab, _, _) = await NewQuotedAsync(body, quote);
        using (ctx)
        {
            int lightweightCalls = 0;
            ctx.Chat.Handler = (_, _, messages, _, _) =>
            {
                string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
                if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"goal":"补齐三点","tasks":[{"id":"c1","objective":"综合覆盖","kind":"analysis","expectedOutput":"e","completionCriteria":["c"]}],"outline":{"title":"t","items":[{"id":"s1","heading":"h","purpose":"","taskIds":["c1"],"keyPoints":[],"sourceKinds":["original"]}]}}"""));
                if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult(simplifiedDraft));
                if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"passed":true,"score":95,"issues":[]}"""));
                if (!lastUser.Contains("【工作流阶段：", StringComparison.Ordinal))
                {
                    lightweightCalls++;
                    return Task.FromResult(TextResult("只讲了一点点。"));
                }
                return Task.FromResult(TextResult("意外"));
            };

            vm.InputPrompt = "直接写"; // 显式轻量优先进入轻量，首轮源 <=2000 且非长文/逐任务 -> 自检升级 SimplifiedFull
            await vm.SendAsync();

            Assert.Empty(vm.ErrorText);
            Assert.Equal(1, lightweightCalls);
            Assert.Equal(ExpansionExecutionModes.SimplifiedFull, vm.CurrentSessionData.ExecutionMode);
            Assert.Equal(4, ctx.Chat.CallCount); // 1 轻量 + PlanOutline + 草稿 + Review（1 次审查通过无修订）
            Assert.NotNull(vm.CurrentSessionData.ExpansionPlan);
            Assert.DoesNotContain(ctx.Chat.Requests, r => r.Messages.Last().Content.Contains(ExpansionChatViewModel.TaskPhaseMarker, StringComparison.Ordinal));
            Assert.DoesNotContain(vm.Messages, m => m.Content == "只讲了一点点。");
            Assert.Contains(simplifiedDraft, tab.Document.Text); // SimplifiedFull 本地写回执行
        }
    }

    [AvaloniaFact]
    public async Task SimplifiedFull_RevisionStillHasMetaNarration_NotPassedKeepsUnresolvedAndShowsInDelivery()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        const string draft1 = "第一版笔记草稿，直接说明缓存一致性的基本概念。";
        const string badRevision = "原笔记认为加锁就能解决所有一致性问题，改写后不再讨论版本。";
        ctx.Chat.Handler = (_, _, messages, _, _) =>
        {
            string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
            if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult("""{"goal":"g","tasks":[{"id":"c1","objective":"o","kind":"analysis","expectedOutput":"e","completionCriteria":["c"]}],"outline":{"title":"t","items":[{"id":"s1","heading":"h","purpose":"","taskIds":["c1"],"keyPoints":[],"sourceKinds":["original"]}]}}"""));
            if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult(draft1));
            if (lastUser.Contains(ExpansionChatViewModel.SimplifiedRevisionPhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult(badRevision));
            if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult("""{"passed":false,"score":60,"issues":[{"severity":"major","dimension":"完整","description":"机制推导不充分","taskIds":["c1"],"action":"local_revision"}]}"""));
            return Task.FromResult(TextResult("意外"));
        };

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "请用简化完整流程解释缓存一致性";
        await vm.SendAsync();

        Assert.Empty(vm.ErrorText);
        Assert.Equal(4, ctx.Chat.CallCount); // 仍最多 4 次 LLM，不做第二轮模型审查或额外修订
        Assert.False(vm.CurrentSessionData.ExpansionReview!.Passed);
        Assert.NotEmpty(vm.CurrentSessionData.ExpansionReview.UnresolvedIssues);
        Assert.Contains(vm.CurrentSessionData.ExpansionReview.UnresolvedIssues, s => s.Contains("元叙述") || s.Contains("口吻"));
        Assert.NotEmpty(vm.CurrentSessionData.ExpansionWorkflow.BestUnresolvedIssues);
        Assert.Equal(vm.CurrentSessionData.ExpansionReview.UnresolvedIssues, vm.CurrentSessionData.ExpansionWorkflow.BestUnresolvedIssues);
        Assert.Equal(badRevision, vm.CurrentSessionData.ExpansionWorkflow.BestDraft);
        Assert.Equal(badRevision, vm.CurrentSessionData.ExpansionWorkflow.CurrentDraft);
        Assert.Contains(badRevision, vm.Messages.Last().Content);
        Assert.Contains("未解决问题（已达修订上限）", vm.Messages.Last().Content);
        Assert.Contains(vm.CurrentSessionData.ExpansionReview.UnresolvedIssues[0], vm.Messages.Last().Content);
        Assert.Contains(ExpansionChatViewModel.ReviewCapNoticePrefix, vm.NoticeText);
    }

    [AvaloniaFact]
    public async Task SimplifiedFull_LocalWritebackWithUnresolved_KeepsNoteCleanAndShowsUnresolvedOnReceiptBubble()
    {
        const string body = "前文引导。\n\n原始选区句子ABC。\n\n后文段落。";
        const string quote = "原始选区句子ABC。";
        const string badRevision = "缓存锁机制的基本说明，原笔记认为加锁即可。";
        var (vm, ctx, tab, _, _) = await NewQuotedAsync(body, quote);
        using (ctx)
        {
            ctx.Chat.Handler = (_, _, messages, _, _) =>
            {
                string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
                if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"goal":"g","tasks":[{"id":"c1","objective":"o","kind":"analysis","expectedOutput":"e","completionCriteria":["c"]}],"outline":{"title":"t","items":[{"id":"s1","heading":"h","purpose":"","taskIds":["c1"],"keyPoints":[],"sourceKinds":["original"]}]}}"""));
                if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("初版草稿正文。"));
                if (lastUser.Contains(ExpansionChatViewModel.SimplifiedRevisionPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult(badRevision));
                if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"passed":false,"score":60,"issues":[{"severity":"major","dimension":"完整","description":"初版缺少机制细节","action":"local_revision"}]}"""));
                return Task.FromResult(TextResult("意外"));
            };

            vm.InputPrompt = "请用简化完整流程扩写";
            await vm.SendAsync();

            Assert.Empty(vm.ErrorText);
            Assert.Equal(4, ctx.Chat.CallCount);
            Assert.False(vm.CurrentSessionData.ExpansionReview!.Passed);
            Assert.Equal(body.Replace(quote, badRevision, StringComparison.Ordinal), tab.Document.Text);
            Assert.DoesNotContain("未解决问题", tab.Document.Text); // 笔记正文保持干净

            ChatMessageItemViewModel receiptBubble = vm.Messages.Last(m => m.ApplyReceipts.Count > 0);
            Assert.Contains("未解决问题（已达修订上限）", receiptBubble.Content);
            Assert.Contains(vm.CurrentSessionData.ExpansionReview.UnresolvedIssues[0], receiptBubble.Content);
            Assert.True(receiptBubble.ApplyReceipts[0].CanUndo);

            await receiptBubble.ApplyReceipts[0].UndoCommand.ExecuteAsync(null);
            Assert.Equal(body, tab.Document.Text);
        }
    }

    [AvaloniaFact]
    public async Task SimplifiedFull_EmptyRevision_NotPassedPreservesPreviousBestDraftAndUnresolved()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        const string draft1 = "第一版笔记草稿，直接说明缓存一致性的基本概念与机制。";
        ctx.Chat.Handler = (_, _, messages, _, _) =>
        {
            string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
            if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult("""{"goal":"g","tasks":[{"id":"c1","objective":"o","kind":"analysis","expectedOutput":"e","completionCriteria":["c"]}],"outline":{"title":"t","items":[{"id":"s1","heading":"h","purpose":"","taskIds":["c1"],"keyPoints":[],"sourceKinds":["original"]}]}}"""));
            if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult(draft1));
            if (lastUser.Contains(ExpansionChatViewModel.SimplifiedRevisionPhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult("   \n "));
            if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult("""{"passed":false,"score":60,"issues":[{"severity":"major","dimension":"完整","description":"机制推导不充分","taskIds":["c1"],"action":"local_revision"}]}"""));
            return Task.FromResult(TextResult("意外"));
        };

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "请用简化完整流程解释缓存一致性";
        await vm.SendAsync();

        Assert.Empty(vm.ErrorText);
        Assert.Equal(4, ctx.Chat.CallCount);
        Assert.False(vm.CurrentSessionData.ExpansionReview!.Passed);
        Assert.Contains("机制推导不充分", vm.CurrentSessionData.ExpansionReview.UnresolvedIssues);
        Assert.Contains("机制推导不充分", vm.CurrentSessionData.ExpansionWorkflow.BestUnresolvedIssues);
        Assert.Equal(draft1, vm.CurrentSessionData.ExpansionWorkflow.BestDraft);
        Assert.Contains(draft1, vm.Messages.Last().Content);
        Assert.Contains("机制推导不充分", vm.Messages.Last().Content);
        Assert.Contains("整体修订未返回有效正文", vm.NoticeText);
        Assert.DoesNotContain("扩写与自检已完成", vm.NoticeText);
    }

    [AvaloniaFact]
    public async Task SimplifiedFull_LocalToneReviewerCatchesMetaNarration_EvenWhenModelReviewerPasses()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ctx.Chat.Handler = (_, _, messages, _, _) =>
        {
            string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
            if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult("""{"goal":"g","tasks":[{"id":"c1","objective":"o","expectedOutput":"e","completionCriteria":["c"]}],"outline":{"title":"t","items":[{"id":"s1","heading":"h","purpose":"","taskIds":["c1"],"keyPoints":[],"sourceKinds":["original"]}]}}"""));
            if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult("原笔记认为缓存淘汰策略只看容量大小，改写后补充了 LRU 说明。"));
            if (lastUser.Contains(ExpansionChatViewModel.SimplifiedRevisionPhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult("缓存淘汰策略依据使用频率与最近访问时间回收内存，LRU 是最常见的策略之一，适用边界为热点数据访问局部性。"));
            if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
                return Task.FromResult(TextResult("""{"passed":true,"score":95,"issues":[]}"""));
            return Task.FromResult(TextResult("意外"));
        };

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "请用简化完整流程解释缓存淘汰策略";
        await vm.SendAsync();

        Assert.Empty(vm.ErrorText);
        Assert.Equal(4, ctx.Chat.CallCount); // 本地 Reviewer 抓到口吻 major，触发 1 次整体修订（不跑 DAG、不做第二轮审查）
        Assert.Equal("缓存淘汰策略依据使用频率与最近访问时间回收内存，LRU 是最常见的策略之一，适用边界为热点数据访问局部性。",
            vm.CurrentSessionData.ExpansionWorkflow.BestDraft);
    }

    [AvaloniaFact]
    public async Task SimplifiedFull_SynthesisAskPauseAcrossRestart_ResumesDraftStageWithoutRedoingPlanOrSwitchingMode()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        bool draftAsked = false;
        int planOutlineCalls = 0;
        int draftCalls = 0;
        int reviewCalls = 0;

        ctx.Chat.Handler = (_, _, messages, _, _) =>
        {
            string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
            if (lastUser.Contains(ExpansionChatViewModel.PlanOutlinePhaseMarker, StringComparison.Ordinal))
            {
                planOutlineCalls++;
                return Task.FromResult(TextResult("""{"goal":"g","tasks":[{"id":"c1","objective":"o","expectedOutput":"e","completionCriteria":["c"]}],"outline":{"title":"t","items":[{"id":"s1","heading":"h","purpose":"","taskIds":["c1"],"keyPoints":[],"sourceKinds":["original"]}]}}"""));
            }
            if (lastUser.Contains(ExpansionChatViewModel.SimplifiedDraftPhaseMarker, StringComparison.Ordinal))
            {
                draftCalls++;
                if (!draftAsked)
                {
                    draftAsked = true;
                    return Task.FromResult(new ChatResult
                    {
                        Content = string.Empty,
                        ToolCalls = new List<ToolCallInfo>
                        {
                            new()
                            {
                                Id = "simplified_ask_synth",
                                Function = new ToolCallFunction
                                {
                                    Name = ExpansionToolSchemas.AskUserToolName,
                                    Arguments = """{"questions":[{"id":"q_style","question":"风格？","selectionMode":"single","options":[{"id":"plain","label":"直白","recommended":true}]}]}"""
                                }
                            }
                        }
                    });
                }
                return Task.FromResult(TextResult("缓存雪崩是大批键同时过期导致数据库压力骤增，可通过错峰过期与多级缓存降低风险，实施操作步骤需控制并发预热。"));
            }
            if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
            {
                reviewCalls++;
                return Task.FromResult(TextResult("""{"passed":true,"score":94,"issues":[]}"""));
            }
            return Task.FromResult(TextResult("意外"));
        };

        ExpansionChatViewModel vm1 = ctx.NewExpansionVm();
        await vm1.InitializeAsync();
        vm1.InputPrompt = "请用简化完整流程解释缓存雪崩机制";
        await vm1.SendAsync();

        Assert.Equal(ExpansionExecutionModes.SimplifiedFull, vm1.CurrentSessionData.ExecutionMode);
        Assert.Equal(ExpansionChatViewModel.StageSynthesis, vm1.CurrentSessionData.ExpansionWorkflow.ActiveStage);
        Assert.Equal(1, planOutlineCalls);
        Assert.Equal(1, draftCalls);
        Assert.NotNull(vm1.PendingAskUserCard);

        using var store2 = new ChatDatabaseStore(ctx.Paths);
        ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2);
        await vm2.InitializeAsync();
        Assert.Equal(ExpansionChatViewModel.StageSynthesis, vm2.CurrentSessionData.ExpansionWorkflow.ActiveStage);
        Assert.Equal(ExpansionExecutionModes.SimplifiedFull, vm2.CurrentSessionData.ExecutionMode);

        await vm2.SubmitAskUserCardAsync(vm2.PendingAskUserCard!);
        Assert.Empty(vm2.ErrorText);
        Assert.Equal(1, planOutlineCalls); // 未重做 Plan+Outline
        Assert.Equal(2, draftCalls); // 首次草稿暂停 1 次 + 恢复重发 1 次
        Assert.Equal(1, reviewCalls);
        Assert.Equal(ExpansionExecutionModes.SimplifiedFull, vm2.CurrentSessionData.ExecutionMode);
        Assert.Contains("缓存雪崩", vm2.Messages.Last().Content);
    }

    [AvaloniaFact]
    public async Task Full_LongSource_KeepsPerTaskWorkflowAndInjectsVoiceIntoAllPromptsAndFinalWriteback()
    {
        string quote = "分布式系统协议选区起始句。" + new string('机', 2050);
        string body = "前文引导段落。\n\n" + quote + "\n\n后文收束段落。";
        var (vm, ctx, _, _, _) = await NewQuotedAsync(body, quote);
        using (ctx)
        {
            string longDraft = "候选最佳正文：直接陈述分布式一致性协议、故障模型与适用边界，包含完整机制推导与工程取舍说明。" + new string('详', 160);
            ctx.Chat.Handler = (_, _, messages, _, _) =>
            {
                string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
                if (lastUser.Contains(ExpansionChatViewModel.PlanPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"goal":"分布式协议","tasks":[{"id":"t1","objective":"解释协议","dependencies":[],"inputs":[],"expectedOutput":"正文","completionCriteria":["准"],"kind":"section"},{"id":"t2","objective":"说明边界","dependencies":[],"inputs":[],"expectedOutput":"正文","completionCriteria":["全"],"kind":"section"}]}"""));
                if (lastUser.Contains(ExpansionChatViewModel.OutlinePhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"title":"协议提纲","items":[{"id":"o1","heading":"协议","purpose":"","taskIds":["t1"],"keyPoints":[],"sourceKinds":["inferred"]},{"id":"o2","heading":"边界","purpose":"","taskIds":["t2"],"keyPoints":[],"sourceKinds":["inferred"]}]}"""));
                if (lastUser.Contains(ExpansionChatViewModel.TaskPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"content":"逐任务产出的干净技术正文片段。","sourceKind":"inferred","sources":[]}"""));
                if (lastUser.Contains(ExpansionChatViewModel.SynthesisPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult(longDraft));
                if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
                    return Task.FromResult(TextResult("""{"passed":true,"score":97,"issues":[]}"""));
                return Task.FromResult(TextResult("已完成写回说明"));
            };

            vm.InputPrompt = "请用完整工作流扩写这段内容";
            await vm.SendAsync();

            Assert.Empty(vm.ErrorText);
            Assert.Equal(ExpansionExecutionModes.Full, vm.CurrentSessionData.ExecutionMode);
            Assert.Contains(vm.CurrentSessionData.ExpansionPlan!.Tasks, t => t.Artifact != null); // 逐任务机制确实执行
            int taskCalls = ctx.Chat.Requests.Count(r => r.Messages.Last().Content.Contains(ExpansionChatViewModel.TaskPhaseMarker, StringComparison.Ordinal));
            Assert.Equal(2, taskCalls);
            Assert.All(ctx.Chat.Requests.Where(r => r.Messages.Last().Content.Contains(ExpansionChatViewModel.TaskPhaseMarker, StringComparison.Ordinal)),
                r => Assert.Contains("【笔记正文口吻契约】", r.Messages.Last().Content));
            Assert.All(ctx.Chat.Requests.Where(r => r.Messages.Last().Content.Contains(ExpansionChatViewModel.SynthesisPhaseMarker, StringComparison.Ordinal)),
                r => Assert.Contains("【笔记正文口吻契约】", r.Messages.Last().Content));
            Assert.Contains("口吻", ctx.Chat.Requests.First(r => r.Messages.Last().Content.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal)).Messages.Last().Content);

            string finalSystem = ctx.Chat.Requests[^1].Messages[0].Content;
            string finalUser = ctx.Chat.Requests[^1].Messages.Last(m => m.Role == "user").Content;
            Assert.DoesNotContain("【通过审查的候选正文】", finalSystem);
            Assert.Contains("【通过审查的候选正文】", finalUser);
            Assert.Contains("【笔记正文口吻契约】", finalSystem);
            Assert.Contains("apply_edit 的 content", finalUser);
            Assert.Contains("原笔记认为", finalUser);
        }
    }
}
