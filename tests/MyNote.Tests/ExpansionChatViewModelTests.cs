using Avalonia.Headless.XUnit;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class ExpansionChatViewModelTests
{
    private static async Task<(ExpansionChatViewModel Vm, M5TestContext Ctx, EditorTabViewModel SourceTab, string QuotedText, int SelStart, int SelLen)> CreateQuotedVmAsync(
        string sourceBody = "前言介绍。\n\n核心知识点：光合作用把光能转化为化学能并储存于有机物中。\n\n后文补充说明。",
        string selectionNeedle = "核心知识点：光合作用把光能转化为化学能并储存于有机物中。")
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        string fullPath = await ctx.WriteNoteOnDiskAsync("源笔记", sourceBody);
        EditorTabViewModel tab = await ctx.Workspace.OpenNoteAsync(fullPath)
            ?? throw new InvalidOperationException("打开源笔记失败");
        int start = sourceBody.IndexOf(selectionNeedle, StringComparison.Ordinal);
        Assert.True(start >= 0);
        tab.SelectRangeAndFocus(start, selectionNeedle.Length);
        tab.SyncSelection(start, selectionNeedle.Length);

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        return (vm, ctx, tab, selectionNeedle, start, selectionNeedle.Length);
    }

    [AvaloniaFact]
    public async Task QuoteCard_FixedSnapshot_IgnoresCaretAndSelectionChanges_RequoteAndClear_AndDisabledWithHistory()
    {
        var (vm, ctx, tab, _, selStart, selLen) = await CreateQuotedVmAsync();
        using (ctx)
        {
            // 空选区 -> 提示且不生成卡片
            tab.SyncSelection(0, 0);
            vm.QuoteCurrentSelection();
            Assert.False(vm.HasDraftQuoteCard);
            Assert.Contains("当前没有选中的文字", vm.NoticeText);

            tab.SyncSelection(selStart, selLen);
            vm.QuoteCurrentSelection();
            Assert.True(vm.HasDraftQuoteCard);
            Assert.Equal("核心知识点：光合作用把光能转化为化学能并储存于有机物中。", vm.DraftQuotedText);
            Assert.Equal("2026-12/源笔记.md", vm.DraftSourceNoteRelativePath);
            Assert.Equal(selStart, vm.DraftSourceStartOffset);
            Assert.Equal(selStart + selLen, vm.DraftSourceEndOffset);
            Assert.Equal(vm.DraftQuotedText, vm.DraftSourceTextSnapshot);
            Assert.False(string.IsNullOrEmpty(vm.DraftSourceNoteDisplay));

            // 光标移动、切换选区、切 Tab 不改卡片
            tab.SyncSelection(0, 2);
            tab.NotifyEditorFocused();
            Assert.Equal("核心知识点：光合作用把光能转化为化学能并储存于有机物中。", vm.DraftQuotedText);
            Assert.Equal(selStart, vm.DraftSourceStartOffset);

            // 重新引用替换卡片
            tab.SyncSelection(0, 5);
            vm.RequoteSelectionCommand.Execute(null);
            Assert.Equal(tab.Document.GetText(0, 5), vm.DraftQuotedText);
            Assert.Equal(0, vm.DraftSourceStartOffset);

            // 清除引用
            vm.ClearDraftQuote();
            Assert.False(vm.HasDraftQuoteCard);
            Assert.Null(vm.DraftQuotedText);

            // 有历史后引用按钮禁用
            vm.InputPrompt = "纯文本首轮知识点";
            await vm.SendAsync();
            Assert.True(vm.HasHistory);
            Assert.False(vm.CanQuoteSelection);
            Assert.True(vm.ShowQuoteDisabledHint);
            Assert.Equal(QuoteSelectionDisabledHintText(), vm.QuoteDisabledHint);
            Assert.False(vm.QuoteCurrentSelectionCommand.CanExecute(null));
        }
    }

    private static string QuoteSelectionDisabledHintText() => ExpansionChatViewModel.QuoteSelectionDisabledHint;

    [AvaloniaFact]
    public async Task FirstTurnFourBranches_ExactFieldsAndMessages_AndEmptyRuleNeverWritesOrSends()
    {
        // 分支 1：有卡无 Prompt
        var (vm1, ctx1, _, quoted, _, _) = await CreateQuotedVmAsync();
        using (ctx1)
        {
            ctx1.Chat.Handler = (_, _, msgs, _, _) => Task.FromResult(new ChatResult
            {
                Content = "首轮默认扩写输出",
                IsStream = true
            });
            // 上面 CreateQuotedVmAsync 已选区
            // 先取消再重选
            vm1.QuoteCurrentSelection();
            Assert.True(vm1.HasDraftQuoteCard);
            vm1.InputPrompt = "";
            await vm1.SendAsync();

            Assert.Equal(quoted, vm1.CurrentSessionData.InitialKnowledgeText);
            Assert.Equal("", vm1.CurrentSessionData.InitialPrompt);
            var u1 = vm1.CurrentSessionData.Messages[0];
            Assert.Equal("", u1.Content);
            Assert.Equal(quoted, u1.QuotedText);
            Assert.False(vm1.Messages[0].HasBodyText); // 空 Prompt 文本块隐藏
            Assert.False(vm1.HasDraftQuoteCard); // 首轮发送后输入区引用卡清空隐藏

            var sent = ctx1.Chat.Requests[0].Messages;
            Assert.Equal("【知识点原文】\n" + quoted + "\n\n【扩写要求】\n请直接对以上知识点进行扩写。", sent[1].Content);
        }

        // 分支 2：有卡有 Prompt
        var (vm2, ctx2, _, quoted2, _, _) = await CreateQuotedVmAsync();
        using (ctx2)
        {
            vm2.QuoteCurrentSelection();
            vm2.InputPrompt = "请面向初学者举例说明";
            await vm2.SendAsync();
            var u = vm2.CurrentSessionData.Messages[0];
            Assert.Equal(quoted2, vm2.CurrentSessionData.InitialKnowledgeText);
            Assert.Equal("请面向初学者举例说明", vm2.CurrentSessionData.InitialPrompt);
            Assert.Equal("请面向初学者举例说明", u.Content);
            Assert.Contains("【扩写要求】\n请面向初学者举例说明", ctx2.Chat.Requests[0].Messages[1].Content);
        }

        // 分支 3：无卡有 Prompt（纯输入）
        using (var ctx3 = await M5TestContext.CreateAsync())
        {
            await ctx3.AddProfileAsync();
            ExpansionChatViewModel vm3 = ctx3.NewExpansionVm();
            await vm3.InitializeAsync();
            vm3.InputPrompt = "一段完整输入的知识点及要求";
            await vm3.SendAsync();
            Assert.Equal("一段完整输入的知识点及要求", vm3.CurrentSessionData.InitialKnowledgeText);
            Assert.Equal("", vm3.CurrentSessionData.InitialPrompt);
            var u = vm3.CurrentSessionData.Messages[0];
            Assert.Equal("一段完整输入的知识点及要求", u.Content);
            Assert.Null(u.QuotedText);
            Assert.False(u.HasSourceSelection);
            Assert.False(vm3.CurrentSessionData.HasSourceSelection);
            Assert.Null(u.SourceNoteRelativePath);
            Assert.False(vm3.CanReplace(vm3.Messages[1]));
        }

        // 分支 4：皆空（即使无激活档案也提示指定文案，不写库不检索不发请求）
        using (var ctx4 = await M5TestContext.CreateAsync())
        {
            ExpansionChatViewModel vm4 = ctx4.NewExpansionVm();
            await vm4.InitializeAsync();
            vm4.InputPrompt = "   ";
            await vm4.SendAsync();
            Assert.Contains("请先选中知识点或输入内容", vm4.NoticeText);
            Assert.Empty(vm4.Messages);
            Assert.Equal(0, ctx4.Chat.CallCount);
            Assert.Equal(0, ctx4.Search.CallCount);
            ChatSessionData persisted = await ctx4.Store.LoadSessionAsync(ChatSessionIds.Expansion);
            Assert.Empty(persisted.Messages);
        }
    }

    [AvaloniaFact]
    public async Task NewConversation_ConfirmCancelVsConfirm_EmptySessionOnlyClearsDrafts_AndDoesNotTouchQa()
    {
        var (vm, ctx, _, _, _, _) = await CreateQuotedVmAsync();
        using (ctx)
        {
            ctx.Dialogs.DefaultAnswer = false;
            vm.QuoteCurrentSelection();
            vm.InputPrompt = "Prompt草稿";
            await vm.SendAsync();
            vm.InputPrompt = "未发送的新草稿";
            // 有历史时再尝试重引用不可用，但输入草稿存在
            vm.InputPrompt = "未发送草稿文本";

            await vm.NewConversationAsync();
            Assert.Equal(1, ctx.Dialogs.ConfirmCallCount);
            Assert.Equal("开始新对话将清空当前扩写会话，是否继续？", ctx.Dialogs.LastMessage);
            Assert.Equal(2, vm.Messages.Count); // 取消零变更
            Assert.Equal("未发送草稿文本", vm.InputPrompt);
            Assert.NotNull(vm.CurrentSessionData.SourceNoteRelativePath);

            // 手动放一个草稿引用卡测确认清空
            ctx.Dialogs.DefaultAnswer = true;
            await vm.NewConversationAsync();
            Assert.Equal(2, ctx.Dialogs.ConfirmCallCount);
            Assert.Empty(vm.Messages);
            Assert.Empty(vm.InputPrompt);
            Assert.False(vm.HasDraftQuoteCard);
            Assert.Equal("", vm.CurrentSessionData.InitialKnowledgeText);
            Assert.Equal("", vm.CurrentSessionData.InitialPrompt);
            Assert.Null(vm.CurrentSessionData.SourceNoteRelativePath);
            Assert.Empty(vm.CurrentSessionData.AccumulatedReferences);
            Assert.True(vm.ReferenceNotesEnabled);

            ChatSessionData dbState = await ctx.Store.LoadSessionAsync(ChatSessionIds.Expansion);
            Assert.Empty(dbState.Messages);
            Assert.Empty(dbState.AccumulatedReferences);

            // 空白会话点击不弹窗，只清草稿
            vm.InputPrompt = "空白会话草稿";
            await vm.NewConversationAsync();
            Assert.Equal(2, ctx.Dialogs.ConfirmCallCount); // 未增加
            Assert.Equal("", vm.InputPrompt);

            // 不影响问答会话
            await ctx.Store.SaveSessionAsync(new ChatSessionData
            {
                SessionId = ChatSessionIds.Qa,
                Messages = new List<ChatMessageData> { new() { Id = "qa1", SessionId = ChatSessionIds.Qa, Role = "user", Content = "保留问答", Sequence = 1 } }
            });
            await vm.NewConversationAsync();
            Assert.Single((await ctx.Store.LoadSessionAsync(ChatSessionIds.Qa)).Messages);
        }
    }

    [AvaloniaFact]
    public async Task ReferenceAccumulation_DedupCeilHalfK_Total20Cap_ToggleOffKeepsInjectingAndReopenContinues()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        await ctx.SetTopKAsync(5, true, 0.52); // ceil(5/2)=3

        int searchIndex = 0;
        ctx.Search.Responder = (_, _) =>
        {
            searchIndex++;
            return searchIndex switch
            {
                1 => Task.FromResult(FakeSemanticSearchService.Ok(
                    FakeSemanticSearchService.MakeItem("2026-12/a.md", "A", 0, 10, "首轮参考A1", 0.9),
                    FakeSemanticSearchService.MakeItem("2026-12/b.md", "B", 0, 10, "首轮参考B1", 0.85))),
                2 => Task.FromResult(FakeSemanticSearchService.Ok(
                    FakeSemanticSearchService.MakeItem("2026-12/a.md", "A", 0, 10, "首轮参考A1", 0.92), // 重复（同范围重叠）
                    FakeSemanticSearchService.MakeItem("2026-12/c.md", "C", 0, 10, "新增参考C1", 0.88),
                    FakeSemanticSearchService.MakeItem("2026-12/d.md", "D", 0, 10, "新增参考D1", 0.87),
                    FakeSemanticSearchService.MakeItem("2026-12/e.md", "E", 0, 10, "新增参考E1", 0.86),
                    FakeSemanticSearchService.MakeItem("2026-12/f.md", "F", 0, 10, "超额参考F1不该加", 0.8))),
                _ => Task.FromResult(FakeSemanticSearchService.Ok(
                    FakeSemanticSearchService.MakeItem("2026-12/h.md", "H", 0, 10, "重开后新增H1", 0.9)))
            };
        };

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        Assert.True(vm.ReferenceNotesEnabled);

        vm.InputPrompt = "首轮纯输入知识点";
        await vm.SendAsync();
        Assert.Equal(2, vm.CurrentSessionData.OriginalReferences.Count);
        Assert.Equal(2, vm.CurrentSessionData.AccumulatedReferences.Count);

        vm.InputPrompt = "第一次追问";
        await vm.SendAsync();
        Assert.Equal(2, vm.CurrentSessionData.OriginalReferences.Count); // 首轮原始参考全程不变
        Assert.Equal(5, vm.CurrentSessionData.AccumulatedReferences.Count); // +3 封顶 ceil(5/2)
        ChatMessageData secondUser = vm.CurrentSessionData.Messages.First(m => m.Content == "第一次追问");
        Assert.Equal(3, secondUser.AddedReferenceIds.Count);
        Assert.Single(vm.CurrentSessionData.AccumulatedReferences, r => r.NoteRelativePath == "2026-12/a.md");

        // 关闭开关当轮不检索，已存参考仍注入 system
        vm.ReferenceNotesEnabled = false;
        int beforeSearchCount = ctx.Search.CallCount;
        vm.InputPrompt = "关开关追问";
        await vm.SendAsync();
        Assert.Equal(beforeSearchCount, ctx.Search.CallCount);
        Assert.Equal(5, vm.CurrentSessionData.AccumulatedReferences.Count);
        Assert.Contains("首轮参考A1", ctx.Chat.Requests[^1].Messages[0].Content);
        Assert.Contains("新增参考C1", ctx.Chat.Requests[^1].Messages[0].Content);

        // 重新开启继续追加
        vm.ReferenceNotesEnabled = true;
        vm.InputPrompt = "重开开关追问";
        await vm.SendAsync();
        Assert.Equal(6, vm.CurrentSessionData.AccumulatedReferences.Count);
        Assert.Contains("重开后新增H1", ctx.Chat.Requests[^1].Messages[0].Content);

        // 持久化开关状态重启恢复
        vm.ReferenceNotesEnabled = false;
        await Task.Delay(100);
        using var store2 = new ChatDatabaseStore(ctx.Paths);
        ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2);
        await vm2.InitializeAsync();
        Assert.False(vm2.ReferenceNotesEnabled);
        Assert.Equal(6, vm2.CurrentSessionData.AccumulatedReferences.Count);

        // TopK > 20 首轮与累计 20 封顶 + 单轮 cap
        await ctx.SetTopKAsync(30, false);
        using var ctxCap = await M5TestContext.CreateAsync();
        await ctxCap.AddProfileAsync();
        await ctxCap.SetTopKAsync(30, false);
        ctxCap.Search.DefaultItems = Enumerable.Range(1, 30)
            .Select(i => FakeSemanticSearchService.MakeItem($"2026-12/n{i:D2}.md", $"N{i}", 0, 5, $"参考正文{i}", 0.9 - i * 0.001))
            .ToList();
        ExpansionChatViewModel vmCap = ctxCap.NewExpansionVm();
        await vmCap.InitializeAsync();
        vmCap.InputPrompt = "大量参考";
        await vmCap.SendAsync();
        Assert.Equal(20, vmCap.CurrentSessionData.OriginalReferences.Count);
        Assert.Equal(20, vmCap.CurrentSessionData.AccumulatedReferences.Count);

        vmCap.ReferenceNotesEnabled = false;
        await Task.Delay(50);
        // 开关打开且累计已达 20 -> 不新增
        vmCap.ReferenceNotesEnabled = true;
        ctxCap.Search.DefaultItems = new List<SearchResultItem> { FakeSemanticSearchService.MakeItem("2026-12/other.md", "O", 0, 5, "另一篇", 0.99) };
        vmCap.InputPrompt = "再问";
        await vmCap.SendAsync();
        Assert.Equal(20, vmCap.CurrentSessionData.AccumulatedReferences.Count);
    }

    [AvaloniaFact]
    public async Task AccumulatedReferences_Cap19To20Exact()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        await ctx.SetTopKAsync(5, false); // ceil(5/2)=3

        ctx.Search.Responder = (_, _) =>
        {
            var items = new List<SearchResultItem>();
            for (int i = 0; i < 20; i++)
            {
                items.Add(FakeSemanticSearchService.MakeItem($"2026-12/doc{i}.md", "doc" + i, 0, 4, "片段" + i, 0.8));
            }
            return Task.FromResult(FakeSemanticSearchService.Ok(items.ToArray()));
        };

        // TopK=5 使首轮 MainResults 最多取 5 条？fake Responder 直接返回 20 条，VM 首轮 Take(20) -> 20
        // 这里改让首轮只返回 19 条（用独立 VM）
        int call = 0;
        ctx.Search.Responder = (_, _) =>
        {
            call++;
            if (call == 1)
            {
                return Task.FromResult(new SemanticSearchResult(
                    SemanticSearchStatus.Success,
                    Enumerable.Range(0, 19).Select(i => FakeSemanticSearchService.MakeItem($"2026-12/d{i}.md", "d" + i, 0, 4, "正文" + i)).ToList(),
                    Array.Empty<SearchResultItem>(), false, 5));
            }

            return Task.FromResult(FakeSemanticSearchService.Ok(
                FakeSemanticSearchService.MakeItem("2026-12/new1.md", "new1", 0, 4, "新片段一", 0.9),
                FakeSemanticSearchService.MakeItem("2026-12/new2.md", "new2", 0, 4, "新片段二", 0.88)));
        };

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "首轮";
        await vm.SendAsync();
        Assert.Equal(19, vm.CurrentSessionData.AccumulatedReferences.Count);

        vm.InputPrompt = "追问到20";
        await vm.SendAsync();
        Assert.Equal(20, vm.CurrentSessionData.AccumulatedReferences.Count);
        Assert.Single(vm.CurrentSessionData.Messages.Last(m => m.IsUser).AddedReferenceIds);
    }

    [AvaloniaFact]
    public async Task Exclusions_PassedToM3OnFirstAndFollowUp_ForQuotedSource_NotForPureInput()
    {
        var (vm, ctx, _, _, selStart, selLen) = await CreateQuotedVmAsync();
        using (ctx)
        {
            vm.QuoteCurrentSelection();
            vm.InputPrompt = "展开";
            await vm.SendAsync();
            vm.InputPrompt = "再补充";
            await vm.SendAsync();

            Assert.Equal(2, ctx.Search.Calls.Count);
            Assert.NotNull(ctx.Search.Calls[0].Exclusions);
            var ex = Assert.Single(ctx.Search.Calls[0].Exclusions!);
            Assert.Equal("2026-12/源笔记.md", ex.RelativePath);
            Assert.Equal(selStart, ex.StartOffset);
            Assert.Equal(selStart + selLen, ex.EndOffset);
            Assert.Single(ctx.Search.Calls[1].Exclusions!);
        }

        using var pureCtx = await M5TestContext.CreateAsync();
        await pureCtx.AddProfileAsync();
        ExpansionChatViewModel pureVm = pureCtx.NewExpansionVm();
        await pureVm.InitializeAsync();
        pureVm.InputPrompt = "纯输入";
        await pureVm.SendAsync();
        pureVm.InputPrompt = "追问";
        await pureVm.SendAsync();
        Assert.True(pureCtx.Search.Calls.All(c => c.Exclusions == null || c.Exclusions.Count == 0));
    }

    [AvaloniaFact]
    public async Task EditQuotedFirstTurn_OnlyChangesPrompt_ResetsAndReretrievesInitialRefs_KeepsWritebackMetadata()
    {
        var (vm, ctx, _, quoted, selStart, selLen) = await CreateQuotedVmAsync();
        using (ctx)
        {
            int s = 0;
            ctx.Search.Responder = (_, _) =>
            {
                s++;
                return Task.FromResult(FakeSemanticSearchService.Ok(
                    FakeSemanticSearchService.MakeItem($"2026-12/ref{s}.md", "R" + s, 0, 5, $"第{s}次检索参考片段", 0.8)));
            };
            ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(new ChatResult { Content = "AI-" + i, IsStream = true });

            vm.QuoteCurrentSelection();
            vm.InputPrompt = "旧Prompt";
            await vm.SendAsync();
            vm.InputPrompt = "追问一";
            await vm.SendAsync();
            Assert.Equal(4, vm.Messages.Count);

            ChatMessageItemViewModel firstUserItem = vm.Messages[0];
            vm.BeginEdit(firstUserItem);
            Assert.Equal("旧Prompt", firstUserItem.EditDraft); // 编辑框初始只填 Prompt
            await vm.ConfirmEditAsync(firstUserItem, "新Prompt要求");

            Assert.Equal("新Prompt要求", firstUserItem.Model.Content);
            Assert.Equal("新Prompt要求", vm.CurrentSessionData.InitialPrompt);
            Assert.Equal(quoted, firstUserItem.Model.QuotedText);
            Assert.Equal(quoted, vm.CurrentSessionData.InitialKnowledgeText);
            Assert.Equal(selStart, vm.CurrentSessionData.SourceStartOffset);
            Assert.Equal(selStart + selLen, vm.CurrentSessionData.SourceEndOffset);
            Assert.Equal(quoted, vm.CurrentSessionData.SourceTextSnapshot);

            Assert.Equal(2, vm.Messages.Count); // 首轮 user + 新 AI（追问轮已删）
            Assert.Equal(3, ctx.Search.Calls.Count);
            Assert.Equal(quoted + "\n新Prompt要求", ctx.Search.Calls[^1].Query);
            Assert.Single(vm.CurrentSessionData.OriginalReferences);
            Assert.Single(vm.CurrentSessionData.AccumulatedReferences);
            Assert.Contains("第3次检索参考片段", vm.CurrentSessionData.AccumulatedReferences[0].Text);
            Assert.DoesNotContain("追问一", ctx.Chat.Requests[^1].Messages.Select(m => m.Content));

            ChatSessionData persisted = await ctx.Store.LoadSessionAsync(ChatSessionIds.Expansion);
            Assert.Equal(2, persisted.Messages.Count);
            Assert.Equal("新Prompt要求", persisted.InitialPrompt);
        }
    }

    [AvaloniaFact]
    public async Task EditPureInputFirstTurn_UpdatesKnowledgeAndContent_ReretrievesInitialRefs()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "最初纯输入知识";
        await vm.SendAsync();
        vm.InputPrompt = "后续追问";
        await vm.SendAsync();

        ChatMessageItemViewModel first = vm.Messages[0];
        await vm.ConfirmEditAsync(first, "修改后的纯输入首轮全文");

        Assert.Equal("修改后的纯输入首轮全文", first.Model.Content);
        Assert.Equal("修改后的纯输入首轮全文", vm.CurrentSessionData.InitialKnowledgeText);
        Assert.Equal("", vm.CurrentSessionData.InitialPrompt);
        Assert.Equal(2, vm.Messages.Count);
        Assert.Equal("修改后的纯输入首轮全文", ctx.Search.Calls[^1].Query);
    }

    [AvaloniaFact]
    public async Task EditFollowUp_RollsBackAddedRefsSinceTargetTurn_KeepsOriginalRefsAndTargetUser()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        await ctx.SetTopKAsync(4, false); // ceil(4/2)=2

        ctx.Search.Responder = (_, index) =>
        {
            var list = new List<SearchResultItem>
            {
                FakeSemanticSearchService.MakeItem($"2026-12/s{index}_1.md", "S", 0, 5, $"第{index}轮检索片段1", 0.9),
                FakeSemanticSearchService.MakeItem($"2026-12/s{index}_2.md", "S2", 0, 5, $"第{index}轮检索片段2", 0.85)
            };
            return Task.FromResult(FakeSemanticSearchService.Ok(list.ToArray()));
        };
        ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(new ChatResult { Content = "AI轮" + (i + 1), IsStream = true });

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "首轮知识点";
        await vm.SendAsync(); // search call 0 -> 原始参考 s0_1, s0_2
        vm.InputPrompt = "追问1原文";
        await vm.SendAsync(); // search call 1 -> 追加 s1_1, s1_2（2条 = ceil(4/2)）
        vm.InputPrompt = "追问2原文";
        await vm.SendAsync(); // search call 2 -> 追加 s2_1, s2_2

        Assert.Equal(6, vm.CurrentSessionData.AccumulatedReferences.Count);
        Assert.Equal(2, vm.CurrentSessionData.OriginalReferences.Count);

        // 1) 编辑第二轮追问（追问2）：保留第一轮追加，只回滚追问2的追加并重新追加
        ChatMessageItemViewModel follow2Item = vm.Messages.First(m => m.Model.Content == "追问2原文");
        await vm.ConfirmEditAsync(follow2Item, "追问2修改后");
        Assert.Equal("追问2修改后", follow2Item.Model.Content);
        Assert.Equal(6, vm.Messages.Count); // 首轮u+a + 追问1u+a + 追问2'u+a = 6
        Assert.Equal(6, vm.CurrentSessionData.AccumulatedReferences.Count);
        Assert.Contains(vm.CurrentSessionData.AccumulatedReferences, r => r.Text == "第1轮检索片段1");
        Assert.DoesNotContain(vm.CurrentSessionData.AccumulatedReferences, r => r.Text == "第2轮检索片段1");

        // 2) 编辑追问1：回滚到追问1开始之前（只剩原始参考），保留最初知识点与 OriginalReferences
        ChatMessageItemViewModel follow1Item = vm.Messages.First(m => m.IsUser && m.Model.Content == "追问1原文");
        await vm.ConfirmEditAsync(follow1Item, "追问1全新内容");

        Assert.Equal(4, vm.Messages.Count); // 首轮u+a + 追问1'u + 新AI（原追问2分支全部删除）
        Assert.Equal("追问1全新内容", follow1Item.Model.Content);
        Assert.Equal("首轮知识点", vm.CurrentSessionData.InitialKnowledgeText);
        Assert.Equal(2, vm.CurrentSessionData.OriginalReferences.Count);
        Assert.Equal(4, vm.CurrentSessionData.AccumulatedReferences.Count); // 原始2 + 新追加2（最多2条）
        Assert.DoesNotContain(vm.CurrentSessionData.AccumulatedReferences, r => r.Text == "第1轮检索片段1"); // 旧追问1追加已回滚
        Assert.Contains(vm.CurrentSessionData.AccumulatedReferences, r => r.Text == "第4轮检索片段1"); // 新检索索引
        Assert.True(follow1Item.Model.AddedReferenceIds.Count <= 2);

        // 重启后状态一致（截断分支与参考回滚都持久化）
        using var store2 = new ChatDatabaseStore(ctx.Paths);
        ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2);
        await vm2.InitializeAsync();
        Assert.Equal(4, vm2.Messages.Count);
        Assert.Equal(4, vm2.CurrentSessionData.AccumulatedReferences.Count);
    }

    [AvaloniaFact]
    public async Task ThreeWriteback_InsertCaretTargetRules_SnapshotReplaceRules_SingleUndo_DiskUnchanged_IndexUntouched()
    {
        var (vm, ctx, sourceTab, _, selStart, selLen) = await CreateQuotedVmAsync();
        using (ctx)
        {
            string sourceText = sourceTab.Document.Text;
            string sourceDiskHashBefore = TestModelPaths.ComputeSha256Hex(await File.ReadAllBytesAsync(sourceTab.FilePath!));
            int savedNotifications = 0;
            ctx.Notifier.NoteSaved += (_, _) => savedNotifications++;

            ctx.Chat.Handler = (_, _, _, _, _) => Task.FromResult(new ChatResult
            {
                Content = "**扩写结果正文**\n第二行原文",
                IsStream = true
            });
            vm.QuoteCurrentSelection();
            vm.InputPrompt = "扩写";
            await vm.SendAsync();
            ChatMessageItemViewModel aiBubble = vm.Messages.Last(m => m.IsAssistant);
            Assert.True(vm.CanReplace(aiBubble));

            // 打开另一篇笔记 B 并设为最近激活编辑器，焦点在扩写面板时插入仍指向最近激活 B 光标
            string bPath = await ctx.WriteNoteOnDiskAsync("笔记B", "BBBB正文内容");
            EditorTabViewModel tabB = (await ctx.Workspace.OpenNoteAsync(bPath))!;
            string bTextBefore = tabB.Document.Text;
            tabB.SyncSelection(2, 0);
            // 焦点回到扩写输入（模拟：不触发编辑器 focus 事件）
            ctx.Workspace.NotifyEditorFocused(sourceTab); // 先确认 sourceTab 也能作为最近激活
            Assert.Equal(sourceTab, ctx.Workspace.RecentNoteTab);

            ctx.Workspace.NotifyEditorFocused(tabB);
            tabB.SyncSelection(2, 0);
            string bDiskBefore = TestModelPaths.ComputeSha256Hex(await File.ReadAllBytesAsync(bPath));

            await vm.InsertToCursorAsync(aiBubble);
            Assert.Equal(bTextBefore.Insert(2, aiBubble.Model.Content), tabB.Document.Text);
            Assert.True(tabB.IsDirty);
            Assert.EndsWith("*", tabB.Title);
            Assert.Equal(bDiskBefore, TestModelPaths.ComputeSha256Hex(await File.ReadAllBytesAsync(bPath)));
            Assert.Equal(sourceDiskHashBefore, TestModelPaths.ComputeSha256Hex(await File.ReadAllBytesAsync(sourceTab.FilePath!)));
            Assert.Equal(0, savedNotifications);
            Assert.Equal("**扩写结果正文**\n第二行原文", aiBubble.Model.Content);

            Assert.True(tabB.UndoOnce());
            Assert.Equal(bTextBefore, tabB.Document.Text);

            // 选区来源原 Tab 仍打开，最近激活为另一篇 -> 插入到当前最近激活编辑器
            tabB.SyncSelection(1, 0);
            ctx.Workspace.NotifyEditorFocused(tabB);
            await vm.InsertToCursorAsync(aiBubble);
            Assert.Contains(aiBubble.Model.Content, tabB.Document.Text);
            tabB.UndoOnce();

            // 替换：原选区未变 -> 精确替换成功，原 Tab 标脏不写盘，一次 Undo 恢复
            await vm.ReplaceSelectedSourceAsync(aiBubble);
            string expectedReplaced = sourceText.Substring(0, selStart) + aiBubble.Model.Content + sourceText[(selStart + selLen)..];
            Assert.Equal(expectedReplaced, sourceTab.Document.Text);
            Assert.True(sourceTab.IsDirty);
            Assert.Equal(sourceDiskHashBefore, TestModelPaths.ComputeSha256Hex(await File.ReadAllBytesAsync(sourceTab.FilePath!)));
            Assert.True(sourceTab.UndoOnce());
            Assert.Equal(sourceText, sourceTab.Document.Text);
            Assert.False(sourceTab.IsDirty);

            // 原范围被修改 -> 替换中止
            sourceTab.Document.Replace(selStart, 1, "X");
            string modifiedText = sourceTab.Document.Text;
            await vm.ReplaceSelectedSourceAsync(aiBubble);
            Assert.Equal(modifiedText, sourceTab.Document.Text);
            Assert.Contains("不一致", vm.NoticeText);
            // 恢复原字，再把源 Tab 关闭 -> 插入与替换都中止且其他笔记文本不变
            Assert.True(sourceTab.UndoOnce());

            tabB.SyncSelection(0, 0);
            string bBeforeClose = tabB.Document.Text;
            Assert.True(await ctx.Workspace.CloseTabAsync(sourceTab));
            await vm.InsertToCursorAsync(aiBubble);
            await vm.ReplaceSelectedSourceAsync(aiBubble);
            Assert.Equal(bBeforeClose, tabB.Document.Text);
            Assert.Equal(bTextBefore, tabB.Document.Text);
            Assert.Contains("已关闭", vm.NoticeText);

            // 复制 Markdown 精确原文
            await vm.CopyMessageAsync(aiBubble);
            Assert.Equal("**扩写结果正文**\n第二行原文", ctx.Clipboard.LastText);
        }
    }

    [AvaloniaFact]
    public async Task PureInputWriteback_ReplaceAlwaysDisabled_InsertOnlyNeedsAnyActiveEditor_AndCopyExact()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "纯输入来源知识点";
        ctx.Chat.Handler = (_, _, _, _, _) => Task.FromResult(new ChatResult { Content = "纯输入扩写正文**原样**", IsStream = true });
        await vm.SendAsync();
        ChatMessageItemViewModel ai = vm.Messages[1];

        Assert.False(vm.CanReplace(ai));
        Assert.False(ai.ReplaceSelectedCommand.CanExecute(null));

        // 无任何打开编辑器 Tab -> 插入中止
        await vm.InsertToCursorAsync(ai);
        Assert.Contains("没有打开的笔记编辑器", vm.NoticeText);

        string full = await ctx.WriteNoteOnDiskAsync("纯输入目标", "123456789");
        EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(full))!;
        tab.SyncSelection(3, 0);
        string beforeDisk = TestModelPaths.ComputeSha256Hex(await File.ReadAllBytesAsync(full));
        await vm.InsertToCursorAsync(ai);
        Assert.Equal("123" + ai.Model.Content + "456789", tab.Document.Text);
        Assert.True(tab.IsDirty);
        Assert.True(tab.UndoOnce());
        Assert.Equal("123456789", tab.Document.Text);
        Assert.Equal(beforeDisk, TestModelPaths.ComputeSha256Hex(await File.ReadAllBytesAsync(full)));

        await vm.ReplaceSelectedSourceAsync(ai);
        Assert.Equal("123456789", tab.Document.Text);
        Assert.Contains("需引用选区", vm.NoticeText);
    }

    [AvaloniaFact]
    public async Task ExpansionRestart_RestoresQuoteSourceSwitchAccumulatedPerTurnAddedStopState_AndPortablePathWriteback()
    {
        string root = Path.Combine(Path.GetTempPath(), "mynote-m5-exp-restart-" + Guid.NewGuid().ToString("N"));
        try
        {
            string noteBody = "前置说明文字。\n\n引用知识点原句ABCDEF。\n\n后续独立内容。";
            int selStart = noteBody.IndexOf("引用知识点", StringComparison.Ordinal);
            const string quote = "引用知识点原句ABCDEF";

            using (var ctx = await M5TestContext.CreateAsync(root))
            {
                ctx.KeepRootOnDispose = true;
                await ctx.AddProfileAsync();
                string full = await ctx.WriteNoteOnDiskAsync("便携源", noteBody);
                EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(full))!;
                tab.SyncSelection(selStart, quote.Length);
                ctx.Search.Responder = (_, idx) => Task.FromResult(FakeSemanticSearchService.Ok(
                    FakeSemanticSearchService.MakeItem($"2026-12/ref{idx}.md", "R" + idx, 0, 4, $"参考{idx}", 0.8)));
                ctx.Chat.Handler = (_, _, _, onDelta, _) =>
                {
                    onDelta?.Invoke("部分扩写输出");
                    return Task.FromResult(new ChatResult { Content = "部分扩写输出", IsStream = true, CompletionState = ChatCompletionState.UserCancelled });
                };

                ExpansionChatViewModel vm = ctx.NewExpansionVm();
                await vm.InitializeAsync();
                vm.QuoteCurrentSelection();
                Assert.True(vm.HasDraftQuoteCard);
                vm.InputPrompt = "首轮要求";
                await vm.SendAsync();
                vm.ReferenceNotesEnabled = false;
                await Task.Delay(100);

                Assert.Equal(2, vm.CurrentSessionData.Messages.Count);
            }

            using (var ctx2 = await M5TestContext.CreateAsync(root))
            {
                ctx2.KeepRootOnDispose = true;
                ExpansionChatViewModel vm2 = ctx2.NewExpansionVm();
                await vm2.InitializeAsync();

                Assert.Equal(2, vm2.Messages.Count);
                Assert.False(vm2.ReferenceNotesEnabled);
                Assert.Equal("引用知识点原句ABCDEF", vm2.CurrentSessionData.InitialKnowledgeText);
                Assert.Equal("首轮要求", vm2.CurrentSessionData.InitialPrompt);
                Assert.Equal("引用知识点原句ABCDEF", vm2.Messages[0].Model.QuotedText);
                Assert.Equal("部分扩写输出", vm2.Messages[1].Model.Content);
                Assert.True(vm2.Messages[1].Model.IsStopped);
                Assert.Equal("2026-12/便携源.md", vm2.CurrentSessionData.SourceNoteRelativePath);
                Assert.NotNull(vm2.CurrentSessionData.SourceNoteRelativePath);
                Assert.False(Path.IsPathRooted(vm2.CurrentSessionData.SourceNoteRelativePath!));
                Assert.Single(vm2.CurrentSessionData.AccumulatedReferences);
                Assert.True(vm2.CanQuoteSelection == false);

                // 在重启恢复的工作区打开相对路径指向的新根笔记并写回
                string newFull = await ctx2.WriteNoteOnDiskAsync("便携源", noteBody);
                EditorTabViewModel reopenedTab = (await ctx2.Workspace.OpenNoteAsync(newFull))!;
                string resolved = vm2.CurrentSessionData.ResolveSourceNotePath(ctx2.Paths.NotesDirectory)!;
                Assert.Equal(Path.GetFullPath(newFull), resolved);

                // 新 VM 发送一轮追问产生新回复以便写回（直接构造回复气泡也可，这里用现有已恢复停止 AI 写回）
                reopenedTab.SyncSelection(0, 0);
                await vm2.InsertToCursorAsync(vm2.Messages[1]);
                Assert.StartsWith("部分扩写输出", reopenedTab.Document.Text);
                Assert.True(reopenedTab.IsDirty);
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }
}
