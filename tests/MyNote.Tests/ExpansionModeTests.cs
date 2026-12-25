using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class ExpansionModeTests
{
    [Fact]
    public void ExpansionModes_NormalizeIndexAndSuggestions_AreConsistent()
    {
        Assert.Equal(ExpansionModes.Auto, ExpansionModes.Normalize(null));
        Assert.Equal(ExpansionModes.Auto, ExpansionModes.Normalize("unknown"));
        Assert.Equal(ExpansionModes.Auto, ExpansionModes.Normalize(""));
        Assert.Equal(ExpansionModes.Hypothesis, ExpansionModes.Normalize(ExpansionModes.Hypothesis));

        for (int i = 0; i < ExpansionModes.Keys.Count; i++)
        {
            Assert.Equal(i, ExpansionModes.GetIndex(ExpansionModes.Keys[i]));
            Assert.Equal(ExpansionModes.Keys[i], ExpansionModes.FromIndex(i));
            Assert.False(string.IsNullOrWhiteSpace(ExpansionModes.DisplayNames[i]));
            Assert.NotEmpty(ExpansionModes.GetPromptSuggestions(ExpansionModes.Keys[i]));
        }

        Assert.Equal(0, ExpansionModes.GetIndex("bad-key"));
        Assert.Equal(ExpansionModes.Auto, ExpansionModes.FromIndex(-1));
        Assert.Equal(ExpansionModes.Auto, ExpansionModes.FromIndex(99));
    }

    [Fact]
    public void BuildSystemPrompt_PerExpansionMode_ContainsDedicatedRulesAndReferencePolicy_QaIgnoresMode()
    {
        string auto = ChatPromptBuilder.BuildSystemPrompt(true, Array.Empty<ReferenceSnapshot>(), ExpansionModes.Auto);
        string excerpt = ChatPromptBuilder.BuildSystemPrompt(true, Array.Empty<ReferenceSnapshot>(), ExpansionModes.Excerpt);
        string insight = ChatPromptBuilder.BuildSystemPrompt(true, Array.Empty<ReferenceSnapshot>(), ExpansionModes.Insight);
        string hypothesis = ChatPromptBuilder.BuildSystemPrompt(true, Array.Empty<ReferenceSnapshot>(), ExpansionModes.Hypothesis);
        string procedure = ChatPromptBuilder.BuildSystemPrompt(true, Array.Empty<ReferenceSnapshot>(), ExpansionModes.Procedure);

        Assert.Contains("【本轮扩写模式：自动判断】", auto);
        Assert.Contains("【本轮扩写模式：摘录消化】", auto);
        Assert.Contains("【本轮扩写模式：感悟深化】", auto);
        Assert.Contains("【本轮扩写模式：假设验证】", auto);
        Assert.Contains("【本轮扩写模式：步骤固化】", auto);

        Assert.Contains("【本轮扩写模式：摘录消化】", excerpt);
        Assert.DoesNotContain("【本轮扩写模式：感悟深化】", excerpt);
        Assert.Contains("严禁编造原作者观点", excerpt);

        Assert.Contains("【本轮扩写模式：感悟深化】", insight);
        Assert.Contains("第一人称", insight);
        Assert.Contains("严禁总结升华", insight);

        Assert.Contains("【本轮扩写模式：假设验证】", hypothesis);
        Assert.Contains("未验证假设", hypothesis);
        Assert.Contains("证伪", hypothesis);

        Assert.Contains("【本轮扩写模式：步骤固化】", procedure);
        Assert.Contains("主步骤骨架", procedure);
        Assert.Contains("建议补充（未经实践）", procedure);

        foreach (string sys in new[] { auto, excerpt, insight, hypothesis, procedure })
        {
            Assert.Contains("参考使用规则：", sys);
            Assert.Contains(ChatPromptBuilder.NoAboveThresholdReferenceText, sys);
            Assert.Contains("推测", sys);
        }

        string qa = ChatPromptBuilder.BuildSystemPrompt(false, Array.Empty<ReferenceSnapshot>(), ExpansionModes.Procedure);
        Assert.Equal(ChatPromptBuilder.BuildSystemPrompt(false, Array.Empty<ReferenceSnapshot>()), qa);
        Assert.Contains(ChatPromptBuilder.QaRoleInstruction, qa);
        Assert.DoesNotContain("参考使用规则", qa);
    }

    [Fact]
    public void BuildChatMessages_UsesOriginalLabelModeDefaultInstructionAndKeepsExplicitPromptAndFollowUps()
    {
        var defaults = new Dictionary<string, string>
        {
            [ExpansionModes.Excerpt] = "摘录消化模式",
            [ExpansionModes.Insight] = "感悟深化模式",
            [ExpansionModes.Hypothesis] = "假设验证模式",
            [ExpansionModes.Procedure] = "步骤固化模式",
            [ExpansionModes.Auto] = "判断这段内容的类型"
        };

        foreach ((string mode, string fragment) in defaults)
        {
            var session = new ChatSessionData
            {
                SessionId = ChatSessionIds.Expansion,
                ExpansionMode = mode,
                Messages = new List<ChatMessageData>
                {
                    new() { Role = ChatRoles.User, Sequence = 1, QuotedText = "原文A", Content = "" },
                    new() { Role = ChatRoles.Assistant, Sequence = 2, Content = "回答A" },
                    new() { Role = ChatRoles.User, Sequence = 3, Content = "追问" }
                }
            };
            List<ChatMessage> msgs = ChatPromptBuilder.BuildChatMessages(session, Array.Empty<ReferenceSnapshot>(), "SYS");
            Assert.Equal("【原文】\n原文A\n\n【扩写要求】\n" + ChatPromptBuilder.GetDefaultExpansionInstruction(mode), msgs[1].Content);
            Assert.Contains(fragment, msgs[1].Content);
            Assert.Equal("追问", msgs[3].Content);
            Assert.DoesNotContain("【原文】", msgs[3].Content);

            session.Messages[0].Content = "自定义要求";
            msgs = ChatPromptBuilder.BuildChatMessages(session, Array.Empty<ReferenceSnapshot>(), "SYS");
            Assert.Equal("【原文】\n原文A\n\n【扩写要求】\n自定义要求", msgs[1].Content);

            var pure = new ChatSessionData
            {
                SessionId = ChatSessionIds.Expansion,
                ExpansionMode = mode,
                Messages = new List<ChatMessageData> { new() { Role = ChatRoles.User, Sequence = 1, Content = "纯输入内容" } }
            };
            Assert.Equal("纯输入内容", ChatPromptBuilder.BuildChatMessages(pure, Array.Empty<ReferenceSnapshot>(), "SYS")[1].Content);
        }
    }

    [Fact]
    public async Task SessionCloneClearAndChatDatabaseStore_RoundTripAndMigrateLegacyV1Schema()
    {
        var session = new ChatSessionData { SessionId = ChatSessionIds.Expansion, ExpansionMode = ExpansionModes.Hypothesis };
        ChatSessionData clone = session.Clone();
        Assert.Equal(ExpansionModes.Hypothesis, clone.ExpansionMode);

        string root = Path.Combine(Path.GetTempPath(), "mynote-expmode-legacy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string dbPath = Path.Combine(root, "chat.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA user_version = 1;
                    CREATE TABLE chat_sessions (
                        id TEXT PRIMARY KEY,
                        updated_at TEXT NOT NULL,
                        reference_notes_enabled INTEGER NOT NULL DEFAULT 1,
                        initial_knowledge_text TEXT NOT NULL DEFAULT '',
                        initial_prompt TEXT NOT NULL DEFAULT '',
                        source_note_relative_path TEXT NULL,
                        source_start_offset INTEGER NULL,
                        source_end_offset INTEGER NULL,
                        source_text_snapshot TEXT NULL,
                        original_references_json TEXT NOT NULL DEFAULT '[]',
                        accumulated_references_json TEXT NOT NULL DEFAULT '[]'
                    );
                    INSERT INTO chat_sessions(id, updated_at) VALUES ('legacy', '2026-01-01T00:00:00Z');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            using (var store = new ChatDatabaseStore(dbPath))
            {
                ChatSessionData legacy = await store.LoadSessionAsync("legacy");
                Assert.Equal(ExpansionModes.Auto, legacy.ExpansionMode);

                legacy.ExpansionMode = ExpansionModes.Procedure;
                await store.SaveSessionAsync(legacy);
                ChatSessionData reloaded = await store.LoadSessionAsync("legacy");
                Assert.Equal(ExpansionModes.Procedure, reloaded.ExpansionMode);
            }

            await using (var verify = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await verify.OpenAsync();
                await using var cmd = verify.CreateCommand();
                cmd.CommandText = "PRAGMA user_version;";
                Assert.Equal(3L, (long)(await cmd.ExecuteScalarAsync())!);
            }

            session.ClearExpansionHistoryAndSource();
            Assert.Equal(ExpansionModes.Auto, session.ExpansionMode);
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [AvaloniaFact]
    public async Task SelectedModeIndex_DrivesFirstTurnFollowUpAndEditPrompts_PersistsAcrossRestart()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            Assert.Equal(ExpansionModes.Auto, vm.CurrentModeKey);

            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Excerpt);
            Assert.Equal(ExpansionModes.Excerpt, vm.CurrentModeKey);
            Assert.Equal(ExpansionModes.GetPromptSuggestions(ExpansionModes.Excerpt), vm.PromptSuggestions.Select(p => p.Text).ToArray());

            vm.InputPrompt = "这段摘录讲什么";
            await vm.SendAsync();
            Assert.Contains("【本轮扩写模式：摘录消化】", ctx.Chat.Requests[0].Messages[0].Content);

            vm.InputPrompt = "再举个例子";
            await vm.SendAsync();
            Assert.Contains("【本轮扩写模式：摘录消化】", ctx.Chat.Requests[^1].Messages[0].Content);

            using var store2 = new ChatDatabaseStore(ctx.Paths);
            ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2);
            await vm2.InitializeAsync();
            Assert.Equal(ExpansionModes.Excerpt, vm2.CurrentModeKey);
            Assert.Equal(ExpansionModes.GetIndex(ExpansionModes.Excerpt), vm2.SelectedModeIndex);
            Assert.Equal(ExpansionModes.GetPromptSuggestions(ExpansionModes.Excerpt), vm2.PromptSuggestions.Select(p => p.Text).ToArray());

            vm2.InputPrompt = "换角度再讲一次";
            await vm2.SendAsync();
            Assert.Contains("【本轮扩写模式：摘录消化】", ctx.Chat.Requests[^1].Messages[0].Content);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Mode_ArchivedWithExpansionHistory_OpenHistoryRestoresMode_NewChatResetsMode()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Insight);
            vm.InputPrompt = "我觉得专注比时间长短重要";
            await vm.SendAsync();

            await vm.NewConversationAsync();
            Assert.Empty(vm.Messages);
            Assert.Equal(ExpansionModes.Auto, vm.CurrentModeKey);
            Assert.Equal(0, vm.SelectedModeIndex);

            await vm.RefreshHistoryAsync();
            Assert.Single(vm.HistoryItems);
            await vm.OpenHistoryItemAsync(vm.HistoryItems[0]);

            Assert.Equal(ExpansionModes.Insight, vm.CurrentModeKey);
            Assert.Equal(ExpansionModes.GetIndex(ExpansionModes.Insight), vm.SelectedModeIndex);
            Assert.Equal(ExpansionModes.GetPromptSuggestions(ExpansionModes.Insight), vm.PromptSuggestions.Select(p => p.Text).ToArray());

            vm.InputPrompt = "补充一下反例";
            await vm.SendAsync();
            Assert.Contains("【本轮扩写模式：感悟深化】", ctx.Chat.Requests[^1].Messages[0].Content);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task QuotedFirstTurn_ReapplyEmptyPromptWithNewMode_UsesModeDefaultInstruction_AndMidSessionModeSwitchAppliesToFollowUp()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            string full = await ctx.WriteNoteOnDiskAsync("模式边界源", "一段外部摘录的知识点正文");
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(full))!;
            tab.SelectRangeAndFocus(0, 8);
            tab.SyncSelection(0, 8);
            ctx.Workspace.NotifyEditorFocused(tab);

            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            vm.QuoteCurrentSelection();
            Assert.True(vm.HasDraftQuoteCard);
            await vm.SendAsync(); // auto 默认指令
            Assert.Contains("【本轮扩写模式：自动判断】", ctx.Chat.Requests[0].Messages[0].Content);
            Assert.Contains(ChatPromptBuilder.DefaultExpansionInstruction, ctx.Chat.Requests[0].Messages[1].Content);

            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Procedure);
            await vm.ReapplyModeToFirstTurnAsync();
            Assert.Equal(2, vm.Messages.Count);
            string lastUser = ctx.Chat.Requests[^1].Messages.Last(m => m.Role == "user").Content;
            Assert.Contains("【本轮扩写模式：步骤固化】", ctx.Chat.Requests[^1].Messages[0].Content);
            Assert.Contains("【原文】", lastUser);
            Assert.Contains("请按步骤固化模式扩写", lastUser);
            Assert.Empty(vm.ErrorText);

            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Insight);
            vm.InputPrompt = "接着追问一句";
            await vm.SendAsync();
            Assert.Contains("【本轮扩写模式：感悟深化】", ctx.Chat.Requests[^1].Messages[0].Content);
            Assert.Equal("接着追问一句", ctx.Chat.Requests[^1].Messages[^1].Content);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ApplyPromptSuggestion_FillsOrAppendsWithoutOverwritingOrAutoSending_ChipCommandWorks()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Procedure);

            vm.PromptSuggestions[0].ApplyCommand.Execute(null);
            string first = ExpansionModes.GetPromptSuggestions(ExpansionModes.Procedure)[0];
            Assert.Equal(first, vm.InputPrompt);
            Assert.Equal(0, ctx.Chat.CallCount);

            vm.ApplyPromptSuggestion(first);
            Assert.Equal(first, vm.InputPrompt);

            string second = ExpansionModes.GetPromptSuggestions(ExpansionModes.Procedure)[1];
            vm.ApplyPromptSuggestion(second);
            Assert.Equal(first + "\n" + second, vm.InputPrompt);

            await vm.SendAsync();
            Assert.Equal(1, ctx.Chat.CallCount);
            Assert.Contains(first + "\n" + second, ctx.Chat.Requests[0].Messages[1].Content);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ReapplyModeToFirstTurn_RerunsFirstTurnWithNewMode_PreservesPromptAndTruncatesFollowUps()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();

            vm.InputPrompt = "假设每天冥想十分钟能提升效率";
            await vm.SendAsync();
            vm.InputPrompt = "先说说反方观点";
            await vm.SendAsync();
            Assert.Equal(4, vm.Messages.Count);

            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Hypothesis);
            await vm.ReapplyModeToFirstTurnAsync();

            Assert.Equal(2, vm.Messages.Count);
            Assert.True(vm.Messages[0].IsUser);
            Assert.True(vm.Messages[1].IsAssistant);
            Assert.Equal("假设每天冥想十分钟能提升效率", vm.Messages[0].Model.Content);
            Assert.Contains("【本轮扩写模式：假设验证】", ctx.Chat.Requests[^1].Messages[0].Content);

            using var store2 = new ChatDatabaseStore(ctx.Paths);
            ChatSessionData persisted = await store2.LoadSessionAsync(ChatSessionIds.Expansion);
            Assert.Equal(ExpansionModes.Hypothesis, persisted.ExpansionMode);
            Assert.Equal(2, persisted.Messages.Count);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ApplyEditInsertAfterSource_AtOriginalEnd_KeepsQuoteIntactUndoableAndLeavesOtherNoteUntouched()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            string sourceText = "前言。\n\n被引用的摘录段落原文。\n\n结尾段。";
            string quote = "被引用的摘录段落原文。";
            int start = sourceText.IndexOf(quote, StringComparison.Ordinal);
            string sourcePath = await ctx.WriteNoteOnDiskAsync("源", sourceText);
            EditorTabViewModel sourceTab = (await ctx.Workspace.OpenNoteAsync(sourcePath))!;
            sourceTab.SyncSelection(start, quote.Length);

            ExpansionChatViewModel vm = ctx.NewExpansionVm();
            await vm.InitializeAsync();
            vm.QuoteCurrentSelection();
            vm.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Excerpt);
            string args = System.Text.Json.JsonSerializer.Serialize(new
            {
                summary = "插入消化段落",
                edits = new[] { new { mode = "insert_after", anchor = quote, content = "\n\n### 消化笔记\n解释正文" } }
            });
            ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(i == 0
                ? ToolResult("call_ins", args)
                : new ChatResult { Content = "已插入消化笔记", IsStream = true });
            await vm.SendAsync();

            string otherPath = await ctx.WriteNoteOnDiskAsync("其他", "另一篇笔记内容");
            EditorTabViewModel otherTab = (await ctx.Workspace.OpenNoteAsync(otherPath))!;

            int end = start + quote.Length;
            string expected = sourceText.Insert(end, "\n\n### 消化笔记\n解释正文");
            Assert.Equal(expected, sourceTab.Document.Text);
            Assert.Equal("另一篇笔记内容", otherTab.Document.Text);
            Assert.True(sourceTab.IsDirty);
            Assert.Equal(sourceText, await File.ReadAllTextAsync(sourcePath));
            Assert.True(sourceTab.UndoOnce());
            Assert.Equal(sourceText, sourceTab.Document.Text);
            Assert.False(sourceTab.IsDirty);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ApplyEditInsertAfterSource_ShiftedUniqueAnchor_StillFindsByContent()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            string sourceText = "第一段。\n\n被引用段落XYZ。\n\n第三段。";
            string quote = "被引用段落XYZ。";
            int start = sourceText.IndexOf(quote, StringComparison.Ordinal);
            string sourcePath = await ctx.WriteNoteOnDiskAsync("源移位", sourceText);
            EditorTabViewModel sourceTab = (await ctx.Workspace.OpenNoteAsync(sourcePath))!;
            sourceTab.SyncSelection(start, quote.Length);

            sourceTab.Document.Insert(0, "在最前面新增的一段说明。\n\n");
            string shiftedBefore = sourceTab.Document.Text;

            var exec = new ExpansionEditExecutor(ctx.Workspace, ctx.Paths);
            string args = System.Text.Json.JsonSerializer.Serialize(new
            {
                summary = "移位插入",
                edits = new[] { new { mode = "insert_after", anchor = quote, content = "\n\nAI补充段落" } }
            });
            ApplyEditExecutionOutcome outcome = await exec.ExecuteAsync(args, "t1", "2026-12/源移位.md", true);
            Assert.True(outcome.AllSucceeded, outcome.ResultJson);
            Assert.Equal(shiftedBefore.Insert(shiftedBefore.IndexOf(quote) + quote.Length, "\n\nAI补充段落"), sourceTab.Document.Text);
            Assert.True(sourceTab.UndoOnce());
            Assert.Equal(shiftedBefore, sourceTab.Document.Text);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ApplyEdit_MissingAnchor_DuplicateAnchor_AndDeletedFile_ReturnErrorsWithoutModification()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            string sourceText = "头。\n\n相同片段。\n\n尾。";
            string sourcePath = await ctx.WriteNoteOnDiskAsync("源异常", sourceText);
            EditorTabViewModel sourceTab = (await ctx.Workspace.OpenNoteAsync(sourcePath))!;
            var exec = new ExpansionEditExecutor(ctx.Workspace, ctx.Paths);

            string missingArgs = "{\"summary\":\"a\",\"edits\":[{\"mode\":\"replace\",\"anchor\":\"已被改掉的内容\",\"content\":\"X\"}]}";
            var miss = await exec.ExecuteAsync(missingArgs, "t1", "2026-12/源异常.md", true);
            Assert.False(miss.AllSucceeded);
            Assert.Contains("ANCHOR_NOT_FOUND", miss.ResultJson);
            Assert.Equal(sourceText, sourceTab.Document.Text);

            sourceTab.Document.Insert(0, "相同片段。");
            string dupDoc = sourceTab.Document.Text;
            string dupArgs = "{\"summary\":\"b\",\"edits\":[{\"mode\":\"replace\",\"anchor\":\"相同片段。\",\"content\":\"X\"}]}";
            var dup = await exec.ExecuteAsync(dupArgs, "t2", "2026-12/源异常.md", true);
            Assert.False(dup.AllSucceeded);
            Assert.Contains("ANCHOR_NOT_UNIQUE", dup.ResultJson);
            Assert.Equal(dupDoc, sourceTab.Document.Text);

            sourceTab.LoadSavedBaseline(await File.ReadAllTextAsync(sourcePath));
            Assert.True(await ctx.Workspace.CloseTabAsync(sourceTab));
            string rel = "2026-12/源异常.md";
            string reopenArgs = "{\"summary\":\"c\",\"edits\":[{\"mode\":\"insert_after\",\"anchor\":\"尾。\",\"content\":\"补充\"}]}";
            var reopened = await exec.ExecuteAsync(reopenArgs, "t3", rel, true);
            Assert.True(reopened.AllSucceeded, reopened.ResultJson);
            EditorTabViewModel reopenedTab = ctx.Workspace.Tabs.First(t => t.RelativePath == rel);
            Assert.NotSame(sourceTab, reopenedTab);
            reopenedTab.LoadSavedBaseline(await File.ReadAllTextAsync(sourcePath));
            Assert.True(await ctx.Workspace.CloseTabAsync(reopenedTab));
            File.Delete(sourcePath);
            var deleted = await exec.ExecuteAsync(reopenArgs, "t4", rel, true);
            Assert.False(deleted.AllSucceeded);
            Assert.Contains("NOTE_FILE_NOT_FOUND", deleted.ResultJson);
        }
        finally
        {
            ctx.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ExpansionPanelUI_ModeComboChipsAndReapply_AndApplyEditWritesWithoutLegacyButtons()
    {
        M5TestContext ctx = await M5TestContext.CreateAsync();
        try
        {
            await ctx.AddProfileAsync();
            ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(i == 0
                ? ToolResult("call_ui", "{\"summary\":\"插入\",\"edits\":[{\"mode\":\"insert_after\",\"anchor\":\"未验证的方法论草稿句子\",\"content\":\"\\n\\nAI回复0\"}]}")
                : new ChatResult { Content = "AI回复完成", IsStream = true });

            var vm = new MainWindowViewModel(
                ctx.Workspace,
                new SettingsViewModel(ctx.SettingsStore),
                ctx.SettingsStore,
                new SettingsWindowService(() => new SettingsWindow()),
                ctx.Clipboard,
                qaChat: ctx.NewQaVm(),
                expansionChat: ctx.NewExpansionVm());
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 780 };
            window.Show();
            try
            {
                await TestVisualTreeExtensions.PumpUiAsync();
                await vm.EnsureChatPanelsInitializedAsync();
                await TestVisualTreeExtensions.PumpUiAsync();

                vm.SelectExpansionCommand.Execute(null);
                await TestVisualTreeExtensions.PumpUiAsync();

                ComboBox modeCombo = window.FindByName<ComboBox>("ExpansionModeComboBox");
                Button reapplyBtn = window.FindByName<Button>("ReapplyModeFirstTurnButton");
                Assert.True(modeCombo.IsEffectivelyVisible);
                Assert.False(reapplyBtn.IsEffectivelyVisible);

                modeCombo.SelectedIndex = ExpansionModes.GetIndex(ExpansionModes.Hypothesis);
                await TestVisualTreeExtensions.PumpUiAsync(30);

                string sourceText = "引言\n\n未验证的方法论草稿句子\n\n备注";
                string quote = "未验证的方法论草稿句子";
                int start = sourceText.IndexOf(quote, StringComparison.Ordinal);
                string full = await ctx.WriteNoteOnDiskAsync("UI模式源", sourceText);
                EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(full))!;
                tab.SelectRangeAndFocus(start, quote.Length);
                tab.SyncSelection(start, quote.Length);
                ctx.Workspace.NotifyEditorFocused(tab);

                Click(window.FindByName<Button>("QuoteCurrentSelectionButton"));
                await TestVisualTreeExtensions.PumpUiAsync(30);
                window.FindByName<TextBox>("ExpansionInputBox").Text = "帮我验证一下";
                await TestVisualTreeExtensions.PumpUiAsync();
                Click(window.FindByName<Button>("ExpansionSendButton"));
                await WaitUntilAsync(() => tab.IsDirty && !vm.ExpansionChat.IsGenerating);
                await TestVisualTreeExtensions.PumpUiAsync(30);

                Assert.Contains("【本轮扩写模式：假设验证】", ctx.Chat.Requests[0].Messages[0].Content);
                Assert.True(reapplyBtn.IsEffectivelyVisible);
                Assert.Equal(sourceText.Insert(start + quote.Length, "\n\nAI回复0"), tab.Document.Text);
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => Equals(AutomationProperties.GetAutomationId(b), "ExpansionInsertAfterSourceButton"));
                Assert.Contains(window.GetVisualDescendants().OfType<Border>(), b => Equals(AutomationProperties.GetAutomationId(b), "ApplyReceiptCard") && b.IsEffectivelyVisible);
                Assert.True(tab.UndoOnce());
                Assert.Equal(sourceText, tab.Document.Text);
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

    private static ChatResult ToolResult(string id, string args) => new()
    {
        ToolCalls = new List<ToolCallInfo>
        {
            new() { Id = id, Function = new ToolCallFunction { Name = ExpansionToolSchemas.ApplyEditToolName, Arguments = args } }
        },
        IsStream = true
    };

    private static void Click(Control control)
    {
        Avalonia.Controls.TopLevel top = Avalonia.Controls.TopLevel.GetTopLevel(control)!;
        Point center = control.TranslatePoint(
            new Point(Math.Max(2, control.Bounds.Width / 2), Math.Max(2, control.Bounds.Height / 2)), top)
            ?? new Point(10, 10);
        top.MouseMove(center);
        top.MouseDown(center, MouseButton.Left);
        top.MouseUp(center, MouseButton.Left);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        int waited = 0;
        while (!condition() && waited < timeoutMs)
        {
            await TestVisualTreeExtensions.PumpUiAsync(20);
            waited += 20;
        }

        Assert.True(condition(), "Headless UI 等待条件超时");
    }
}
