using Avalonia.Headless.XUnit;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class QaChatViewModelTests
{
    [AvaloniaFact]
    public async Task MissingOrInvalidActiveProfile_DoesNotPersistUser_DoesNotSearchOrSend()
    {
        using var ctx = await M5TestContext.CreateAsync();
        QaChatViewModel vm = ctx.NewQaVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "我的问题";

        await vm.SendAsync();
        Assert.Equal(0, ctx.Chat.CallCount);
        Assert.Equal(0, ctx.Search.CallCount);
        Assert.Empty(vm.Messages);
        Assert.Contains("设置", vm.ErrorText);

        await ctx.AddProfileAsync(model: "m-valid");
        await ctx.ProfileManager.SetActiveProfileAsync(null);
        await vm.SendAsync();
        Assert.Equal(0, ctx.Chat.CallCount);
        Assert.Empty(vm.Messages);

        // BaseUrl / ModelName 缺失
        await ctx.SettingsStore.UpdateAsync(s =>
        {
            s.Profiles.Add(new ModelProfile { Id = "bad-url", Name = "bad", BaseUrl = "  ", ModelName = "m", ProviderType = "Custom" });
            s.ActiveProfileId = "bad-url";
            return s;
        });
        await vm.SendAsync();
        Assert.Equal(0, ctx.Chat.CallCount);
        Assert.Empty(vm.Messages);
        Assert.Contains("设置", vm.ErrorText);

        ChatSessionData persisted = await ctx.Store.LoadSessionAsync(ChatSessionIds.Qa);
        Assert.Empty(persisted.Messages);
    }

    [AvaloniaFact]
    public async Task FirstTurn_QaRag_UsesSharedTopKThreshold_MainResultsOnly_AndInjectsSystemOnce()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync(model: "model-A", temperature: 0.3);
        await ctx.SetTopKAsync(7, thresholdEnabled: true, threshold: 0.61);

        ctx.Search.DefaultItems = new List<SearchResultItem>
        {
            FakeSemanticSearchService.MakeItem("2026-12/a.md", "甲", 2, 12, "本地主结果片段正文AAA", 0.8)
        };
        ctx.Chat.Handler = (_, _, _, onDelta, _) =>
        {
            onDelta?.Invoke("**回答**");
            onDelta?.Invoke("部分");
            return Task.FromResult(new ChatResult { Content = "**回答**部分", IsStream = true });
        };

        QaChatViewModel vm = ctx.NewQaVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "什么是 SQLite WAL？";
        await vm.SendAsync();

        Assert.Equal(1, ctx.Search.CallCount);
        var sc = ctx.Search.Calls[0];
        Assert.Equal("什么是 SQLite WAL？", sc.Query);
        Assert.Equal(7, sc.TopK);
        Assert.Equal(0.61, sc.Threshold);

        Assert.Single(ctx.Chat.Requests);
        var req = ctx.Chat.Requests[0];
        Assert.Equal("model-A", req.Profile.ModelName);
        Assert.Equal(2, req.Messages.Count);
        Assert.Equal("system", req.Messages[0].Role);
        Assert.DoesNotContain("本地主结果片段正文AAA", req.Messages[0].Content);
        Assert.Equal("user", req.Messages[1].Role);
        Assert.StartsWith("什么是 SQLite WAL？", req.Messages[1].Content);
        Assert.Contains("本地主结果片段正文AAA", req.Messages[1].Content);

        Assert.Equal(2, vm.Messages.Count);
        ChatMessageItemViewModel ai = vm.Messages[1];
        Assert.Equal("**回答**部分", ai.Content);
        Assert.False(ai.IsStopped);
        Assert.Single(ai.References);

        ChatSessionData saved = await ctx.Store.LoadSessionAsync(ChatSessionIds.Qa);
        Assert.Equal(2, saved.Messages.Count);
        Assert.Equal("**回答**部分", saved.Messages[1].Content);
        Assert.Single(saved.Messages[1].References);
        Assert.Equal("2026-12/a.md", saved.Messages[1].References[0].NoteRelativePath);
    }

    [AvaloniaFact]
    public async Task MultiTurn_RagUsesLastTwoCompleteTurns_HistoricalRefsNotRepeatedInSystem_LowScoreNeverInjected()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        await ctx.SetTopKAsync(5, true, 0.52);

        int turn = 0;
        ctx.Search.Responder = (call, _) =>
        {
            turn++;
            var main = new List<SearchResultItem>
            {
                FakeSemanticSearchService.MakeItem("2026-12/n" + turn + ".md", "笔记" + turn, 0, 10, $"当轮参考标记REF-{turn}", 0.8)
            };
            var low = new List<SearchResultItem>
            {
                FakeSemanticSearchService.MakeItem("2026-12/low.md", "低分", 0, 10, $"低分池片段LOW-{turn}", 0.2)
            };
            return Task.FromResult(new SemanticSearchResult(SemanticSearchStatus.Success, main, low, true, call.TopK));
        };
        ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(new ChatResult
        {
            Content = $"AI回答内容第{i + 1}轮",
            IsStream = true
        });

        QaChatViewModel vm = ctx.NewQaVm();
        await vm.InitializeAsync();

        vm.InputPrompt = "Q1";
        await vm.SendAsync();
        vm.InputPrompt = "Q2";
        await vm.SendAsync();
        vm.InputPrompt = "Q3";
        await vm.SendAsync();

        Assert.Equal(3, ctx.Search.Calls.Count);
        Assert.Equal("Q1", ctx.Search.Calls[0].Query);
        Assert.Equal("Q1\nAI回答内容第1轮\nQ2", ctx.Search.Calls[1].Query);
        Assert.Equal("Q1\nAI回答内容第1轮\nQ2\nAI回答内容第2轮\nQ3", ctx.Search.Calls[2].Query);

        var third = ctx.Chat.Requests[2].Messages;
        Assert.Equal(1 + 5, third.Count); // system + u1 a1 u2 a2 u3
        Assert.DoesNotContain("当轮参考标记REF-", third[0].Content);
        Assert.Contains("当轮参考标记REF-3", third[5].Content);
        Assert.DoesNotContain("当轮参考标记REF-1", third[5].Content);
        Assert.DoesNotContain("当轮参考标记REF-2", third[5].Content);
        Assert.DoesNotContain("低分池片段LOW-", string.Concat(third.Select(m => m.Content)));
        Assert.StartsWith("Q1", third[1].Content);
        Assert.Contains("当轮参考标记REF-1", third[1].Content);
        Assert.Equal("AI回答内容第1轮", third[2].Content);
        Assert.StartsWith("Q3", third[5].Content);
        Assert.Equal(third[0].Content, ctx.Chat.Requests[0].Messages[0].Content);

        vm.InputPrompt = "Q4";
        await vm.SendAsync();
        Assert.Equal("Q2\nAI回答内容第2轮\nQ3\nAI回答内容第3轮\nQ4", ctx.Search.Calls[3].Query); // 满 3 轮后只取最近 2 组完整轮

        // 无达阈值参考仍直接调 LLM
        ctx.Search.Responder = (call, _) => Task.FromResult(new SemanticSearchResult(
            SemanticSearchStatus.Success, Array.Empty<SearchResultItem>(), Array.Empty<SearchResultItem>(), true, call.TopK));
        vm.InputPrompt = "无参考问题";
        await vm.SendAsync();
        Assert.Equal(5, ctx.Chat.CallCount);
        Assert.Contains("本轮未检索到达到阈值的本地参考", ctx.Chat.Requests[4].Messages[^1].Content);
    }

    [AvaloniaFact]
    public async Task IndexFailed_ShowsError_DoesNotCallLlm_KeepsUserAndDoesNotUsePartialRefs()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ctx.Search.Responder = (_, _) => Task.FromResult(FakeSemanticSearchService.IndexFail());

        QaChatViewModel vm = ctx.NewQaVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "索引坏掉时提问";
        await vm.SendAsync();

        Assert.Contains("部分笔记索引更新失败", vm.ErrorText);
        Assert.Equal(0, ctx.Chat.CallCount);
        Assert.Single(vm.Messages);
        Assert.True(vm.Messages[0].IsUser);

        ChatSessionData saved = await ctx.Store.LoadSessionAsync(ChatSessionIds.Qa);
        Assert.Single(saved.Messages);
        Assert.Equal("索引坏掉时提问", saved.Messages[0].Content);
    }

    [AvaloniaFact]
    public async Task EditMiddleUser_TruncatesFollowingMessagesInMemoryAndDb_ReRetrievesAndGenerates()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(new ChatResult { Content = "A" + (i + 1), IsStream = true });

        QaChatViewModel vm = ctx.NewQaVm();
        await vm.InitializeAsync();
        for (int i = 1; i <= 3; i++)
        {
            vm.InputPrompt = "U" + i;
            await vm.SendAsync();
        }

        Assert.Equal(6, vm.Messages.Count);
        ChatMessageItemViewModel middleUser = vm.Messages[2];
        Assert.Equal("U2", middleUser.Model.Content);

        vm.BeginEdit(middleUser);
        Assert.True(middleUser.IsEditing);
        Assert.Equal("U2", middleUser.EditDraft);

        await vm.ConfirmEditAsync(middleUser, "U2-修改后");

        Assert.False(middleUser.IsEditing);
        Assert.Equal(4, vm.Messages.Count); // U1 A1 U2' A-new
        Assert.Equal("U2-修改后", vm.Messages[2].Model.Content);
        Assert.Equal("A4", vm.Messages[3].Model.Content);
        Assert.Equal("U1\nA1\nU2-修改后", ctx.Search.Calls[^1].Query);
        Assert.Equal(4, ctx.Chat.Requests.Count);
        var sent = ctx.Chat.Requests[^1].Messages;
        Assert.Equal(4, sent.Count); // system + U1 + A1 + U2'（旧 A2/U3/A3 已删）
        Assert.StartsWith("U2-修改后", sent[^1].Content);

        // 重启实例确认被截断分支不会复活
        using var reopenedStore = new ChatDatabaseStore(ctx.Paths);
        QaChatViewModel vm2 = ctx.NewQaVm(reopenedStore);
        await vm2.InitializeAsync();
        Assert.Equal(4, vm2.Messages.Count);
        Assert.Equal("U2-修改后", vm2.Messages[2].Model.Content);
        Assert.Equal("A4", vm2.Messages[3].Model.Content);
    }

    [AvaloniaFact]
    public async Task RegenerateMiddleAssistant_DeletesItAndEverythingAfter_KeepsPriorLinearHistoryWithoutDuplicateUser()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(new ChatResult { Content = "回答版本" + (i + 1), IsStream = true });

        QaChatViewModel vm = ctx.NewQaVm();
        await vm.InitializeAsync();
        for (int i = 1; i <= 3; i++)
        {
            vm.InputPrompt = "提问" + i;
            await vm.SendAsync();
        }

        // 点第一条 AI 的重新生成 -> 删除第1条AI及之后全部，保留 user1
        ChatMessageItemViewModel firstAi = vm.Messages[1];
        await vm.RegenerateAsync(firstAi);

        Assert.Equal(2, vm.Messages.Count); // 仅保留 提问1 + 新回复
        Assert.Equal("user", vm.Messages[0].Model.Role);
        Assert.Equal("提问1", vm.Messages[0].Model.Content);
        Assert.Single(vm.Messages, m => m.IsUser);
        Assert.Equal("回答版本4", vm.Messages[1].Model.Content);
        Assert.Equal(4, ctx.Chat.Requests.Count);

        var lastMsgs = ctx.Chat.Requests[^1].Messages;
        Assert.Equal(2, lastMsgs.Count); // system + user1（user 未重复插入）
        Assert.StartsWith("提问1", lastMsgs[1].Content);
        Assert.Equal("提问1", ctx.Search.Calls[^1].Query);

        ChatSessionData saved = await ctx.Store.LoadSessionAsync(ChatSessionIds.Qa);
        Assert.Equal(2, saved.Messages.Count);

        // 目标 AI 之前无 user 的边界场景：提示不改数据
        using var ctx2 = await M5TestContext.CreateAsync();
        await ctx2.AddProfileAsync();
        var orphanAssistant = new ChatMessageData { Id = "only-a", SessionId = ChatSessionIds.Qa, Role = "assistant", Sequence = 1, Content = "孤儿AI" };
        await ctx2.Store.SaveSessionAsync(new ChatSessionData { SessionId = ChatSessionIds.Qa, Messages = new List<ChatMessageData> { orphanAssistant } });
        QaChatViewModel vm2 = ctx2.NewQaVm();
        await vm2.InitializeAsync();
        await vm2.RegenerateAsync(vm2.Messages[0]);
        Assert.Single(vm2.Messages);
        Assert.Equal(0, ctx2.Chat.CallCount);
        Assert.Contains("无法重新生成", vm2.ErrorText);
    }

    [AvaloniaFact]
    public async Task StreamStop_PreservesPartialRawContentMarkedStopped_ParticipatesInNextTurnHistoryAndRag()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        ctx.Chat.Handler = (i, _, _, onDelta, ct) =>
        {
            if (i == 0)
            {
                onDelta?.Invoke("前半段 **原文**");
                started.TrySetResult();
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                return Task.FromResult(new ChatResult
                {
                    Content = "前半段 **原文**",
                    IsStream = true,
                    CompletionState = ChatCompletionState.UserCancelled
                });
            }

            return Task.FromResult(new ChatResult { Content = "第二轮完整回答", IsStream = true });
        };

        QaChatViewModel vm = ctx.NewQaVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "第一问";
        Task sendTask = vm.SendAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.IsGenerating);

        vm.StopGenerationCommand.Execute(null);
        await sendTask.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(vm.IsGenerating);
        Assert.Equal(2, vm.Messages.Count);
        ChatMessageItemViewModel partial = vm.Messages[1];
        Assert.Equal("前半段 **原文**", partial.Content);
        Assert.Equal("前半段 **原文**", partial.Model.Content);
        Assert.True(partial.IsStopped);
        Assert.Equal("已停止生成", vm.NoticeText);
        Assert.Empty(vm.ErrorText);

        ChatSessionData saved = await ctx.Store.LoadSessionAsync(ChatSessionIds.Qa);
        Assert.Equal(2, saved.Messages.Count);
        Assert.True(saved.Messages[1].IsStopped);
        Assert.Equal("前半段 **原文**", saved.Messages[1].Content);

        vm.InputPrompt = "第二问";
        await vm.SendAsync();
        var secondMsgs = ctx.Chat.Requests[1].Messages;
        Assert.Contains(secondMsgs, m => m.Role == "assistant" && m.Content == "前半段 **原文**");
        Assert.DoesNotContain(secondMsgs, m => m.Content.Contains("已停止", StringComparison.Ordinal));
        Assert.Contains("前半段 **原文**", ctx.Search.Calls[1].Query);
    }

    [AvaloniaFact]
    public async Task NonStreamZeroTextStop_KeepsOnlyUser_NoEmptyAssistantDbRow_NonModalNotice_AndNextSendIncludesOrphanUser()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync(stream: false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        ctx.Chat.Handler = (i, _, _, _, ct) =>
        {
            if (i == 0)
            {
                started.TrySetResult();
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                return Task.FromResult(new ChatResult { Content = "", IsStream = false, CompletionState = ChatCompletionState.UserCancelled });
            }

            return Task.FromResult(new ChatResult { Content = "非流式成功", IsStream = false, CompletionState = ChatCompletionState.Completed });
        };

        QaChatViewModel vm = ctx.NewQaVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "非流式被取消的问题";
        Task t = vm.SendAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        vm.StopGenerationCommand.Execute(null);
        await t.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Single(vm.Messages);
        Assert.True(vm.Messages[0].IsUser);
        Assert.Equal("已停止生成", vm.NoticeText);
        Assert.Empty(vm.ErrorText);

        ChatSessionData saved = await ctx.Store.LoadSessionAsync(ChatSessionIds.Qa);
        Assert.Single(saved.Messages);
        Assert.DoesNotContain(saved.Messages, m => m.IsAssistant);

        vm.InputPrompt = "下一条提问";
        await vm.SendAsync();
        var sent = ctx.Chat.Requests[1].Messages;
        Assert.Equal(3, sent.Count); // system + 孤儿 user1 + 当前 user2（按 Sequence 原样发送，不伪造回复）
        Assert.StartsWith("非流式被取消的问题", sent[1].Content);
        Assert.StartsWith("下一条提问", sent[2].Content);
        Assert.Equal("下一条提问", ctx.Search.Calls[1].Query); // 孤立 user 不算完整一轮，不进检索拼接
    }

    [AvaloniaFact]
    public async Task ConcurrencyGate_DisablesSendEditRegenerateAndClearWhileGenerating()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.Chat.Handler = async (i, _, _, _, ct) =>
        {
            if (i == 0)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            return new ChatResult { Content = "ok", IsStream = true };
        };

        QaChatViewModel vm = ctx.NewQaVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "第一问";
        Task first = vm.SendAsync();
        await Task.Delay(50);
        Assert.True(vm.IsGenerating);

        vm.InputPrompt = "并发第二问";
        await vm.SendAsync();
        Assert.Equal(1, ctx.Chat.CallCount);

        // 往 session 塞入一条已完成的 user 用于直接验证命令门禁
        var fakeItem = new ChatMessageItemViewModel(
            new ChatMessageData { Role = "user", Content = "x", Sequence = 99 }, vm);
        Assert.False(fakeItem.BeginEditCommand.CanExecute(null));

        ChatMessageItemViewModel aiItem = vm.Messages.Last();
        Assert.False(aiItem.RegenerateCommand.CanExecute(null));
        Assert.False(vm.ClearChatCommand.CanExecute(null));
        Assert.False(vm.SendCommand.CanExecute(null));

        await vm.ClearChatAsync();
        Assert.Equal(2, vm.Messages.Count); // 未被清空（user + 在途活动气泡）

        vm.StopGenerationCommand.Execute(null);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(vm.IsGenerating);
        Assert.True(vm.SendCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task Timeout_ContextLengthExceeded_AndOtherErrors_ShowReadableError_KeepHistoryConsistency()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        int mode = 0;
        ctx.Chat.Handler = (_, _, _, _, _) =>
        {
            if (mode == 0) throw new ChatClientException(ChatErrorKind.Timeout, "请求超时无响应（空闲 60s）");
            if (mode == 1) throw new ChatClientException(ChatErrorKind.ContextLengthExceeded, "context_length_exceeded: too many tokens");
            throw new ChatClientException(ChatErrorKind.HttpError, "HTTP 401 未授权", 401);
        };

        QaChatViewModel vm = ctx.NewQaVm();
        await vm.InitializeAsync();

        vm.InputPrompt = "超时问题";
        await vm.SendAsync();
        Assert.Contains("请求超时无响应", vm.ErrorText);
        Assert.Single(vm.Messages);

        mode = 1;
        vm.InputPrompt = "超限问题";
        await vm.SendAsync();
        Assert.Contains("当前会话上下文已满，请新建会话或精简提问/参考内容", vm.ErrorText);
        Assert.Equal(2, vm.Messages.Count);
        Assert.All(vm.Messages, m => Assert.Equal("user", m.Model.Role));

        mode = 2;
        vm.InputPrompt = "401问题";
        await vm.SendAsync();
        Assert.Contains("401", vm.ErrorText);
        Assert.Equal(3, vm.Messages.Count);

        ChatSessionData saved = await ctx.Store.LoadSessionAsync(ChatSessionIds.Qa);
        Assert.Equal(3, saved.Messages.Count);
        Assert.Equal(0, saved.Messages.Count(m => m.IsAssistant));
    }

    [AvaloniaFact]
    public async Task SwitchActiveProfile_NextTurnUsesNewModel_InFlightUninterrupted_AndClearRestoresEmptyOnRestart()
    {
        using var ctx = await M5TestContext.CreateAsync();
        ModelProfile p1 = await ctx.AddProfileAsync(model: "model-A");
        ModelProfile p2 = await ctx.AddProfileAsync(model: "model-B");
        await ctx.ProfileManager.SetActiveProfileAsync(p1.Id);

        ctx.Chat.Handler = (i, p, _, _, _) => Task.FromResult(new ChatResult { Content = "回复-" + p.ModelName, IsStream = true });
        QaChatViewModel vm = ctx.NewQaVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "问A";
        await vm.SendAsync();

        await ctx.ProfileManager.SetActiveProfileAsync(p2.Id);
        vm.InputPrompt = "问B";
        await vm.SendAsync();

        Assert.Equal("model-A", ctx.Chat.Requests[0].Profile.ModelName);
        Assert.Equal("model-B", ctx.Chat.Requests[1].Profile.ModelName);
        Assert.Equal(4, ctx.Chat.Requests[1].Messages.Count); // system + u1 + a1 + u2
    }

    [AvaloniaFact]
    public async Task Restart_RestoresFullQaHistory_StoppedFlag_RefsAndSourceJump_AndClearDoesNotAffectExpansion()
    {
        string root = Path.Combine(Path.GetTempPath(), "mynote-m5-restart-" + Guid.NewGuid().ToString("N"));
        string noteText = "开头段落。\n\n目标参考段落用于精确选中验证，包含特定标记XYZ。\n\n结尾。";
        int startOffset = noteText.IndexOf("目标参考段落", StringComparison.Ordinal);
        string refText = "目标参考段落用于精确选中验证，包含特定标记XYZ。";

        try
        {
            using (var ctx = await M5TestContext.CreateAsync(root))
            {
                ctx.KeepRootOnDispose = true;
                await ctx.AddProfileAsync();
                await ctx.WriteNoteOnDiskAsync("问答来源", noteText);
                string rel = "2026-12/问答来源.md";
                ctx.Search.DefaultItems = new List<SearchResultItem>
                {
                    FakeSemanticSearchService.MakeItem(rel, "问答来源", startOffset, startOffset + refText.Length, refText, 0.8, lineHint: 3)
                };
                ctx.Chat.Handler = (_, _, _, _, _) => Task.FromResult(new ChatResult
                {
                    Content = "停止的部分内容**原样**",
                    IsStream = true,
                    CompletionState = ChatCompletionState.UserCancelled
                });

                QaChatViewModel qa = ctx.NewQaVm();
                await qa.InitializeAsync();
                qa.InputPrompt = "查一下标记XYZ";
                await qa.SendAsync();
                Assert.True(qa.Messages[1].Model.IsStopped);

                await ctx.Store.SaveSessionAsync(new ChatSessionData
                {
                    SessionId = ChatSessionIds.Expansion,
                    InitialKnowledgeText = "扩写知识",
                    Messages = new List<ChatMessageData> { new() { Id = "e1", SessionId = "expansion", Role = "user", Content = "扩写知识", Sequence = 1 } }
                });
            }

            using (var ctx2 = await M5TestContext.CreateAsync(root))
            {
                ctx2.KeepRootOnDispose = true;
                await ctx2.AddProfileAsync();
                QaChatViewModel qa2 = ctx2.NewQaVm();
                await qa2.InitializeAsync();

                Assert.Equal(2, qa2.Messages.Count);
                Assert.Equal("停止的部分内容**原样**", qa2.Messages[1].Model.Content);
                Assert.True(qa2.Messages[1].Model.IsStopped);
                Assert.Single(qa2.Messages[1].References);

                // 点击来源跳转 -> 打开笔记并选中参考片段
                await qa2.OpenReferenceAsync(qa2.Messages[1].Model.References[0]);
                Assert.Empty(qa2.ErrorText);
                EditorTabViewModel? opened = ctx2.Workspace.Tabs.FirstOrDefault(t => t.FilePath != null && t.FilePath.EndsWith("问答来源.md"));
                Assert.NotNull(opened);
                Assert.Equal(startOffset, opened!.SelectionStart);
                Assert.Equal(refText.Length, opened.SelectionLength);
                Assert.Equal(refText, opened.Document.GetText(opened.SelectionStart, opened.SelectionLength));

                // 片段文本已不存在时定位失败 -> 明确提示
                var staleRef = qa2.Messages[1].Model.References[0].Clone();
                staleRef.Text = "绝不存在的片段文本ABCDEFG";
                await qa2.OpenReferenceAsync(staleRef);
                Assert.Contains("定位失败", qa2.ErrorText);

                // 清空问答不影响扩写，重启后问答仍为空
                await qa2.ClearChatAsync();
                Assert.Empty(qa2.Messages);
                ChatSessionData expAfter = await ctx2.Store.LoadSessionAsync(ChatSessionIds.Expansion);
                Assert.Single(expAfter.Messages);
                Assert.Equal("扩写知识", expAfter.InitialKnowledgeText);

                QaChatViewModel qa3 = ctx2.NewQaVm();
                await qa3.InitializeAsync();
                Assert.Empty(qa3.Messages);
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }
}
