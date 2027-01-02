using System.Text;
using Avalonia.Headless.XUnit;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class WorkspaceFeatureTests
{
    private static async Task<NoteInfo> CreateNoteWithText(WorkspaceTestContext ctx, string month, string title, string text)
    {
        NoteInfo info = await ctx.NoteFiles.CreateAsync(month, title);
        byte[] bytes = SafeFileWriter.Utf8NoBom.GetBytes(text);
        await File.WriteAllBytesAsync(info.FilePath, bytes);
        return info with { Length = bytes.Length };
    }

    [AvaloniaFact]
    public async Task Open_UniquePerCanonicalPath_DifferentMonthsAllowSameName_FocusesExisting()
    {
        var ctx = WorkspaceTestContext.Create();
        try
        {
            NoteInfo a = await CreateNoteWithText(ctx, "2026-12", "同名", "十二月正文");
            NoteInfo b = await CreateNoteWithText(ctx, "2026-11", "同名", "十一月正文");

            EditorTabViewModel? tabA1 = await ctx.Workspace.OpenNoteAsync(a.FilePath);
            EditorTabViewModel? tabB = await ctx.Workspace.OpenNoteAsync(b.FilePath);
            Assert.NotNull(tabA1);
            Assert.NotNull(tabB);
            Assert.NotSame(tabA1, tabB);
            Assert.Equal(2, ctx.Workspace.Tabs.Count);
            Assert.Same(tabB, ctx.Workspace.SelectedTab);
            Assert.Equal("同名", tabB!.BaseTitle);

            EditorTabViewModel? tabA2 = await ctx.Workspace.OpenNoteAsync(a.FilePath.ToUpperInvariant());
            Assert.Same(tabA1, tabA2);
            Assert.Equal(2, ctx.Workspace.Tabs.Count);
            Assert.Same(tabA1, ctx.Workspace.SelectedTab);
            Assert.True(ctx.Workspace.IsRecentlyActive(tabA1!));
        }
        finally
        {
            ctx.Dispose();
            WorkspaceTestContext.CleanupRoot(ctx.Paths);
        }
    }

    [AvaloniaFact]
    public async Task Save_CtrlSOnlyActiveTab_Utf8NoBom_ClearsStar_RemovesOnlyOwnDraft_SaveSeq_AndFailureKeepsDirty()
    {
        var ctx = WorkspaceTestContext.Create();
        try
        {
            NoteInfo a = await CreateNoteWithText(ctx, "2026-12", "A", "原始A");
            NoteInfo b = await CreateNoteWithText(ctx, "2026-12", "B", "原始B");
            var tabA = (await ctx.Workspace.OpenNoteAsync(a.FilePath))!;
            var tabB = (await ctx.Workspace.OpenNoteAsync(b.FilePath))!;

            tabA.Document.Insert(tabA.Document.TextLength, "+修改A");
            tabB.Document.Insert(tabB.Document.TextLength, "+修改B");
            Assert.True(tabA.IsDirty && tabB.IsDirty);

            ctx.Workspace.SelectTab(tabA);
            DateTime beforeWrite = File.GetLastWriteTimeUtc(a.FilePath);
            await Task.Delay(20);
            await ctx.Workspace.SaveActiveTabAsync();

            Assert.False(tabA.IsDirty);
            Assert.Equal("A", tabA.Title);
            Assert.True(tabB.IsDirty);
            Assert.Equal("B*", tabB.Title);
            Assert.Equal(0, tabB.SaveCount);

            byte[] aBytes = await File.ReadAllBytesAsync(a.FilePath);
            Assert.False(aBytes.Length >= 3 && aBytes[0] == 0xEF && aBytes[1] == 0xBB && aBytes[2] == 0xBF);
            Assert.Equal("原始A+修改A", Encoding.UTF8.GetString(aBytes));
            Assert.True(File.GetLastWriteTimeUtc(a.FilePath) >= beforeWrite);
            Assert.Single(ctx.SavedEvents);
            Assert.Equal(1, ctx.SavedEvents[0].SaveSequence);

            WorkspaceDraftState persisted = await ctx.DraftStore.LoadAsync();
            Assert.Equal(2, persisted.Tabs.Count);
            var pa = Assert.Single(persisted.Tabs, t => t.RelativePath.EndsWith("A.md"));
            var pb = Assert.Single(persisted.Tabs, t => t.RelativePath.EndsWith("B.md"));
            Assert.False(pa.IsDirty);
            Assert.Null(pa.DraftContent);
            Assert.True(pb.IsDirty);
            Assert.Equal(tabB.GetText(), pb.DraftContent);

            if (TestPlatform.CanSimulateSaveFailure)
            {
                using (TestPlatform.AcquireSaveFailureScope(a.FilePath))
                {
                    tabA.Document.Insert(tabA.Document.TextLength, "+写不进去");
                    await ctx.Workspace.FlushDebounceNowAsync();
                    bool ok = await ctx.Workspace.SaveTabAsync(tabA);
                    Assert.False(ok);
                    Assert.True(tabA.IsDirty);
                    Assert.EndsWith("*", tabA.Title);
                    Assert.Single(ctx.SavedEvents);

                    WorkspaceDraftState afterFail = await ctx.DraftStore.LoadAsync();
                    var failedEntry = Assert.Single(afterFail.Tabs, t => t.RelativePath.EndsWith("A.md"));
                    Assert.True(failedEntry.IsDirty);
                    Assert.Contains("+写不进去", failedEntry.DraftContent);
                }

                Assert.Equal("原始A+修改A", await File.ReadAllTextAsync(a.FilePath, Encoding.UTF8));
                Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(a.FilePath)!, "*.tmp"));
            }

            await ctx.Workspace.SaveTabAsync(tabB);
            Assert.Equal(2, ctx.SavedEvents.Count);
            Assert.True(ctx.SavedEvents[1].SaveSequence > ctx.SavedEvents[0].SaveSequence);
        }
        finally
        {
            ctx.Dispose();
            WorkspaceTestContext.CleanupRoot(ctx.Paths);
        }
    }

    [AvaloniaFact]
    public async Task OpenNoteAndSelect_AllFallbackPaths_KeywordOffset_AndFailureDoesNotSelectRandomRange()
    {
        var ctx = WorkspaceTestContext.Create();
        try
        {
            const string body = "第一行\n第二行 重复片段 与 目标词\n第三行\n第四行 重复片段\n第五行 唯一片段\n";
            NoteInfo note = await CreateNoteWithText(ctx, "2026-12", "定位", body);

            int targetOffset = body.IndexOf("目标词", StringComparison.Ordinal);
            NoteNavigationResult exact = await ctx.Workspace.OpenNoteAndSelectAsync(note.FilePath, targetOffset, 3, "目标词", 99);
            Assert.True(exact.Success);
            Assert.Equal(NoteLocationMode.ExactOffset, exact.Mode);
            Assert.Equal(targetOffset, exact.Tab!.SelectionStart);
            Assert.Equal("目标词", exact.Tab.Document.GetText(exact.Tab.SelectionStart, exact.Tab.SelectionLength));

            var tab = exact.Tab;
            string shiftedPrefix = "新增的前置行A\n新增的前置行B\n";
            tab.Document.Insert(0, shiftedPrefix);
            string currentText = tab.Document.Text;
            int firstDup = currentText.IndexOf("重复片段", StringComparison.Ordinal);
            int secondDup = currentText.IndexOf("重复片段", firstDup + 1, StringComparison.Ordinal);
            Assert.True(secondDup > firstDup);

            NoteNavigationResult byLine = await ctx.Workspace.OpenNoteAndSelectAsync(
                note.FilePath,
                secondDup - shiftedPrefix.Length,
                4,
                "重复片段",
                lineHint: currentText[..secondDup].Count(c => c == '\n') + 1);
            Assert.True(byLine.Success);
            Assert.Equal(NoteLocationMode.LineHint, byLine.Mode);
            Assert.Equal(secondDup, tab.SelectionStart);
            Assert.Equal("重复片段", tab.Document.GetText(tab.SelectionStart, tab.SelectionLength));

            int uniquePos = currentText.IndexOf("唯一片段", StringComparison.Ordinal);
            NoteNavigationResult global = await ctx.Workspace.OpenNoteAndSelectAsync(
                note.FilePath, 0, 4, "唯一片段", lineHint: 999);
            Assert.True(global.Success);
            Assert.Equal(NoteLocationMode.TextFallback, global.Mode);
            Assert.Equal(uniquePos, tab.SelectionStart);
            Assert.Equal("唯一片段", tab.Document.GetText(tab.SelectionStart, tab.SelectionLength));

            NoteNavigationResult keyword = await ctx.Workspace.OpenNoteAndSelectAsync(note.FilePath, 2, 5, null, 1);
            Assert.True(keyword.Success);
            Assert.Equal(NoteLocationMode.OffsetOnly, keyword.Mode);
            Assert.Equal(2, tab.SelectionStart);
            Assert.Equal(5, tab.SelectionLength);

            int keepStart = tab.SelectionStart, keepLen = tab.SelectionLength;
            NoteNavigationResult missing = await ctx.Workspace.OpenNoteAndSelectAsync(note.FilePath, 0, 99, "绝对找不到的片段XYZ", 2);
            Assert.False(missing.Located);
            Assert.Equal(NoteLocationMode.NotFound, missing.Mode);
            Assert.Equal(keepStart, tab.SelectionStart);
            Assert.Equal(keepLen, tab.SelectionLength);
            Assert.False(tab.SelectionLength == tab.Document.TextLength);

            NoteInfo dupNote = await CreateNoteWithText(ctx, "2026-12", "歧义", "dup---dup");
            NoteNavigationResult ambig = await ctx.Workspace.OpenNoteAndSelectAsync(dupNote.FilePath, 3, 3, "dup", null);
            Assert.False(ambig.Located);
            Assert.Equal(NoteLocationMode.Ambiguous, ambig.Mode);
            Assert.NotEqual(ambig.Tab!.Document.TextLength, ambig.Tab.SelectionLength);

            NoteNavigationResult missingFile = await ctx.Workspace.OpenNoteAndSelectAsync(
                Path.Combine(ctx.Paths.NotesDirectory, "2026-12", "missing.md"), 0, 1, "x");
            Assert.False(missingFile.Opened);
            Assert.Equal(NoteLocationMode.FileNotFound, missingFile.Mode);
        }
        finally
        {
            ctx.Dispose();
            WorkspaceTestContext.CleanupRoot(ctx.Paths);
        }
    }

    [AvaloniaFact]
    public async Task Rename_DirtyBlockedExactMessage_CleanOpenUpdatesTabAndRelativePersist_CollisionKeepsOriginal()
    {
        var ctx = WorkspaceTestContext.Create();
        try
        {
            NoteInfo dirty = await CreateNoteWithText(ctx, "2026-12", "脏笔记", "正文D");
            NoteInfo clean = await CreateNoteWithText(ctx, "2026-12", "干净笔记", "正文C");
            var dirtyTab = (await ctx.Workspace.OpenNoteAsync(dirty.FilePath))!;
            var cleanTab = (await ctx.Workspace.OpenNoteAsync(clean.FilePath))!;
            dirtyTab.Document.Insert(0, "未保存修改");

            bool dirtyResult = await ctx.Workspace.RenameNoteAsync(dirty.FilePath, "不应生效");
            Assert.False(dirtyResult);
            Assert.Contains("请先保存后再重命名", ctx.Dialogs.MessageTexts.Last());
            Assert.True(File.Exists(dirty.FilePath));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(dirty.FilePath)!, "不应生效.md")));
            Assert.Empty(ctx.RenamedEvents);

            bool ok = await ctx.Workspace.RenameNoteAsync(clean.FilePath, "重命名后");
            Assert.True(ok);
            Assert.Equal("重命名后.md", Path.GetFileName(cleanTab.FilePath));
            Assert.Equal("重命名后", cleanTab.BaseTitle);
            Assert.False(File.Exists(clean.FilePath));
            Assert.True(File.Exists(cleanTab.FilePath!));
            Assert.Equal("正文C", await File.ReadAllTextAsync(cleanTab.FilePath!, Encoding.UTF8));
            Assert.Single(ctx.RenamedEvents);
            Assert.Equal(clean.FilePath, ctx.RenamedEvents[0].OldPath);
            Assert.Equal(cleanTab.FilePath, ctx.RenamedEvents[0].NewPath);

            WorkspaceDraftState persisted = await ctx.DraftStore.LoadAsync();
            Assert.Contains(persisted.Tabs, t => t.RelativePath == "2026-12/重命名后.md");
            string rawJson = await File.ReadAllTextAsync(ctx.DraftStore.FilePath, Encoding.UTF8);
            Assert.DoesNotContain(ctx.Paths.Root, rawJson, StringComparison.OrdinalIgnoreCase);

            bool collision = await ctx.Workspace.RenameNoteAsync(cleanTab.FilePath!, "脏笔记");
            Assert.False(collision);
            Assert.True(File.Exists(cleanTab.FilePath!));
            Assert.Single(ctx.RenamedEvents);
        }
        finally
        {
            ctx.Dispose();
            WorkspaceTestContext.CleanupRoot(ctx.Paths);
        }
    }

    [AvaloniaFact]
    public async Task Delete_CancelZeroChange_ConfirmMovesTrashClosesDirtyTabWithoutTripleDialog_DropsOnlyTargetDraft()
    {
        var ctx = WorkspaceTestContext.Create();
        try
        {
            NoteInfo a = await CreateNoteWithText(ctx, "2026-12", "delA", "磁盘A");
            NoteInfo b = await CreateNoteWithText(ctx, "2026-12", "keepB", "磁盘B");
            var tabA = (await ctx.Workspace.OpenNoteAsync(a.FilePath))!;
            var tabB = (await ctx.Workspace.OpenNoteAsync(b.FilePath))!;
            tabA.Document.Insert(0, "A脏草稿");
            tabB.Document.Insert(0, "B脏草稿");
            await ctx.Workspace.FlushDebounceNowAsync();
            await ctx.Workspace.Notes.RefreshAsync();

            ctx.Dialogs.DefaultConfirmDelete = false;
            Assert.False(await ctx.Workspace.DeleteNoteAsync(a.FilePath));
            Assert.True(File.Exists(a.FilePath));
            Assert.True(TabsContains(ctx.Workspace, a.FilePath));
            Assert.Empty(ctx.DeletedEvents);
            Assert.Equal(0, ctx.Dialogs.DirtyCloseDialogCalls);
            Assert.False(Directory.EnumerateFiles(ctx.Paths.TrashDirectory).Any());

            ctx.Dialogs.DefaultConfirmDelete = true;
            Assert.True(await ctx.Workspace.DeleteNoteAsync(a.FilePath));
            Assert.False(File.Exists(a.FilePath));
            Assert.False(TabsContains(ctx.Workspace, a.FilePath));
            Assert.Single(ctx.DeletedEvents);
            Assert.Equal(0, ctx.Dialogs.DirtyCloseDialogCalls);
            Assert.True(tabB.IsDirty && TabsContains(ctx.Workspace, b.FilePath));

            string trashFile = Assert.Single(Directory.EnumerateFiles(ctx.Paths.TrashDirectory, "*.md"));
            Assert.StartsWith("delA", Path.GetFileName(trashFile));

            WorkspaceDraftState persisted = await ctx.DraftStore.LoadAsync();
            Assert.DoesNotContain(persisted.Tabs, t => t.RelativePath.EndsWith("delA.md"));
            var pb = Assert.Single(persisted.Tabs, t => t.RelativePath.EndsWith("keepB.md"));
            Assert.True(pb.IsDirty);
            Assert.Contains("B脏草稿", pb.DraftContent);

            var scanned = await ctx.NoteFiles.ScanAsync();
            Assert.DoesNotContain(scanned.SelectMany(g => g.Notes), n => n.FileName == "delA.md");
            Assert.True(ctx.Workspace.Notes.IsNoteListContainerVisible);
            Assert.True(TabsContains(ctx.Workspace, b.FilePath));
        }
        finally
        {
            ctx.Dispose();
            WorkspaceTestContext.CleanupRoot(ctx.Paths);
        }
    }

    [AvaloniaFact]
    public async Task CloseTab_Cancel_SaveAndClose_Discard_Clean_AndSaveFailureBranches()
    {
        var ctx = WorkspaceTestContext.Create();
        try
        {
            async Task<EditorTabViewModel> OpenDirty(string name)
            {
                NoteInfo n = await CreateNoteWithText(ctx, "2026-12", name, "基线" + name);
                var t = (await ctx.Workspace.OpenNoteAsync(n.FilePath))!;
                t.Document.Insert(0, "草稿" + name + "|");
                return t;
            }

            var a = await OpenDirty("A");
            var b = await OpenDirty("B");
            var c = await OpenDirty("C");
            var e = await OpenDirty("E");
            NoteInfo dInfo = await CreateNoteWithText(ctx, "2026-12", "Dclean", "干净正文");
            var d = (await ctx.Workspace.OpenNoteAsync(dInfo.FilePath))!;
            await ctx.Workspace.FlushDebounceNowAsync();

            ctx.Dialogs.DirtyCloseAnswers.Enqueue(DirtyTabCloseDecision.Cancel);
            Assert.False(await ctx.Workspace.CloseTabAsync(a));
            Assert.True(TabsContains(ctx.Workspace, a.FilePath));
            Assert.True(a.IsDirty);

            ctx.Dialogs.DirtyCloseAnswers.Enqueue(DirtyTabCloseDecision.SaveAndClose);
            Assert.True(await ctx.Workspace.CloseTabAsync(b));
            Assert.False(TabsContains(ctx.Workspace, b.FilePath));
            Assert.Contains("草稿B|基线B", await File.ReadAllTextAsync(b.FilePath!, Encoding.UTF8));

            ctx.Dialogs.DirtyCloseAnswers.Enqueue(DirtyTabCloseDecision.Discard);
            Assert.True(await ctx.Workspace.CloseTabAsync(c));
            Assert.False(TabsContains(ctx.Workspace, c.FilePath));
            Assert.Equal("基线C", await File.ReadAllTextAsync(c.FilePath!, Encoding.UTF8));

            WorkspaceDraftState persisted = await ctx.DraftStore.LoadAsync();
            Assert.Contains(persisted.Tabs, t => t.RelativePath.EndsWith("A.md") && t.IsDirty);
            Assert.Contains(persisted.Tabs, t => t.RelativePath.EndsWith("E.md") && t.IsDirty);
            Assert.DoesNotContain(persisted.Tabs, t => t.RelativePath.EndsWith("B.md") || t.RelativePath.EndsWith("C.md"));

            if (TestPlatform.CanSimulateSaveFailure)
            {
                using (TestPlatform.AcquireSaveFailureScope(e.FilePath!))
                {
                    ctx.Dialogs.DirtyCloseAnswers.Enqueue(DirtyTabCloseDecision.SaveAndClose);
                    Assert.False(await ctx.Workspace.CloseTabAsync(e));
                    Assert.True(TabsContains(ctx.Workspace, e.FilePath));
                    Assert.True(e.IsDirty);
                    WorkspaceDraftState stillDirty = await ctx.DraftStore.LoadAsync();
                    Assert.Contains(stillDirty.Tabs, t => t.RelativePath.EndsWith("E.md") && t.IsDirty);
                }
            }

            int closeCallsBeforeClean = ctx.Dialogs.DirtyCloseDialogCalls;
            Assert.True(await ctx.Workspace.CloseTabAsync(d));
            Assert.False(TabsContains(ctx.Workspace, d.FilePath));
            Assert.Equal(closeCallsBeforeClean, ctx.Dialogs.DirtyCloseDialogCalls);
            WorkspaceDraftState afterCleanClose = await ctx.DraftStore.LoadAsync();
            Assert.DoesNotContain(afterCleanClose.Tabs, t => t.RelativePath.EndsWith("Dclean.md"));
        }
        finally
        {
            ctx.Dispose();
            WorkspaceTestContext.CleanupRoot(ctx.Paths);
        }
    }

    [AvaloniaFact]
    public async Task Debounce_WritesDraftOnly_CrashRestoresAllAndActive_AndNormalExitWritesWithoutClearing()
    {
        var ctx = WorkspaceTestContext.Create(debounceDelay: TimeSpan.FromMilliseconds(80));
        try
        {
            await ctx.Workspace.InitializeWorkspaceAsync();
            NoteInfo a = await CreateNoteWithText(ctx, "2026-12", "崩溃A", "磁盘原文A");
            NoteInfo b = await CreateNoteWithText(ctx, "2026-12", "崩溃B", "磁盘原文B");
            var tabA = (await ctx.Workspace.OpenNoteAsync(a.FilePath))!;
            var tabB = (await ctx.Workspace.OpenNoteAsync(b.FilePath))!;
            tabA.Document.Insert(tabA.Document.TextLength, "+A崩溃前编辑");
            tabB.Document.Insert(tabB.Document.TextLength, "+B崩溃前编辑");
            ctx.Workspace.SelectTab(tabB);

            for (int i = 0; i < 100; i++)
            {
                if (ctx.DraftStore.Current.Tabs.Count == 2 && ctx.DraftStore.Current.Tabs.All(t => t.IsDirty))
                {
                    break;
                }

                await Task.Delay(30);
            }

            Assert.Equal(2, ctx.DraftStore.Current.Tabs.Count(t => t.IsDirty));
            Assert.Equal("磁盘原文A", await File.ReadAllTextAsync(a.FilePath, Encoding.UTF8));
            Assert.Equal("磁盘原文B", await File.ReadAllTextAsync(b.FilePath, Encoding.UTF8));
            ctx.Workspace.Dispose();

            WorkspaceViewModel restarted = await ctx.CreateRestartedWorkspaceAsync();
            Assert.Equal(2, restarted.Tabs.Count);
            Assert.Equal(tabA.BaseTitle, restarted.Tabs[0].BaseTitle);
            Assert.Equal(tabB.BaseTitle, restarted.Tabs[1].BaseTitle);
            Assert.Same(restarted.Tabs[1], restarted.SelectedTab);
            Assert.All(restarted.Tabs, t => Assert.True(t.IsDirty));
            Assert.Contains("+A崩溃前编辑", restarted.Tabs[0].GetText());
            Assert.Contains("+B崩溃前编辑", restarted.Tabs[1].GetText());
            restarted.Dispose();

            string root2 = TestVisualTreeExtensions.CreateTempCaseDir("mynote-exit-root");
            try
            {
                var paths2 = new AppPaths(root2);
                paths2.EnsureDirectories();
                var nf2 = new NoteFileService(paths2, null, NullAppLogger.Instance);
                NoteInfo clean = await nf2.CreateAsync("2026-12", "干净退出项");
                await File.WriteAllTextAsync(clean.FilePath, "干净磁盘", new UTF8Encoding(false));
                NoteInfo dirty = await nf2.CreateAsync("2026-12", "脏退出项");
                await File.WriteAllTextAsync(dirty.FilePath, "脏磁盘", new UTF8Encoding(false));

                var store2 = new DraftStore(paths2, NullAppLogger.Instance);
                var ws1 = new WorkspaceViewModel(paths2, nf2, store2, NullNoteDialogService.Instance, draftDebounceDelay: TimeSpan.FromSeconds(30));
                var cTab = (await ws1.OpenNoteAsync(clean.FilePath))!;
                var dTab = (await ws1.OpenNoteAsync(dirty.FilePath))!;
                dTab.Document.Insert(dTab.Document.TextLength, "+退出前新草稿");
                ws1.SelectTab(dTab);

                await ws1.PersistOnExitAsync();
                ws1.Dispose();

                WorkspaceDraftState exitState = await new DraftStore(paths2).LoadAsync();
                Assert.Equal(2, exitState.Tabs.Count);
                Assert.Contains(exitState.Tabs, t => t.RelativePath.EndsWith("干净退出项.md") && !t.IsDirty);
                Assert.Contains(exitState.Tabs, t => t.RelativePath.EndsWith("脏退出项.md") && t.IsDirty && t.DraftContent!.Contains("+退出前新草稿"));
                Assert.EndsWith("脏退出项.md", exitState.ActiveNoteRelativePath);
                Assert.Equal("脏磁盘", await File.ReadAllTextAsync(dirty.FilePath, Encoding.UTF8));

                var store3 = new DraftStore(paths2, NullAppLogger.Instance);
                var ws2 = new WorkspaceViewModel(paths2, nf2, store3, NullNoteDialogService.Instance);
                await ws2.InitializeWorkspaceAsync();
                Assert.Equal(2, ws2.Tabs.Count);
                Assert.EndsWith("干净退出项.md", ws2.Tabs[0].RelativePath);
                Assert.EndsWith("脏退出项.md", ws2.Tabs[1].RelativePath);
                Assert.Same(ws2.Tabs[1], ws2.SelectedTab);
                Assert.False(ws2.Tabs[0].IsDirty);
                Assert.True(ws2.Tabs[1].IsDirty);
                ws2.Dispose();
            }
            finally
            {
                TestModelPaths.SafeDeleteDir(root2);
            }
        }
        finally
        {
            ctx.Dispose();
            WorkspaceTestContext.CleanupRoot(ctx.Paths);
        }
    }

    [AvaloniaFact]
    public async Task Recovery_ExternalByteChangeShowsExactBanner_AndExternalDeleteRestoresDraftWithoutAutoCreatingMd()
    {
        var ctx = WorkspaceTestContext.Create();
        try
        {
            NoteInfo e = await CreateNoteWithText(ctx, "2026-12", "外部修改", "第一行\r\n第二行\r\n");
            var tabE = (await ctx.Workspace.OpenNoteAsync(e.FilePath))!;
            Assert.Equal(TestModelPaths.ComputeSha256Hex(await File.ReadAllBytesAsync(e.FilePath)), tabE.BaselineSha256);
            tabE.Document.Insert(tabE.Document.TextLength, "草稿追加");
            await ctx.Workspace.PersistWorkspaceSnapshotAsync();

            await File.WriteAllBytesAsync(e.FilePath, Encoding.UTF8.GetBytes("第一行\n第二行\n"));
            string externalBytesHash = TestModelPaths.ComputeSha256Hex(await File.ReadAllBytesAsync(e.FilePath));

            WorkspaceViewModel restored = await ctx.CreateRestartedWorkspaceAsync();
            Assert.True(restored.Tabs.Single().IsDirty);
            Assert.Contains("草稿追加", restored.Tabs.Single().GetText());
            Assert.True(restored.HasRestoreNotice);
            Assert.Contains("磁盘文件在外部有变动，当前恢复的是你未保存的草稿内容", restored.RestoreNoticeText);
            Assert.Empty(ctx.Dialogs.MessageTexts);
            Assert.Equal(externalBytesHash, TestModelPaths.ComputeSha256Hex(await File.ReadAllBytesAsync(e.FilePath)));

            var dismiss = restored.DismissRestoreNoticeCommand;
            dismiss.Execute(null);
            Assert.False(restored.HasRestoreNotice);
            Assert.True(await restored.SaveTabAsync(restored.Tabs[0]));
            Assert.Contains("草稿追加", await File.ReadAllTextAsync(e.FilePath, Encoding.UTF8));
            restored.Dispose();

            NoteInfo missing = await CreateNoteWithText(ctx, "2026-12", "将被外部删除", "原正文");
            var mTab = (await restored.OpenNoteAsync(missing.FilePath))!;
            mTab.Document.Insert(0, "删除前草稿:");
            await restored.PersistWorkspaceSnapshotAsync();
            File.Delete(missing.FilePath);
            Assert.False(File.Exists(missing.FilePath));

            WorkspaceViewModel restored2 = await ctx.CreateRestartedWorkspaceAsync();
            var restoredMissingTab = Assert.Single(restored2.Tabs, t => NotePathUtility.IsPathEqual(t.FilePath, missing.FilePath));
            Assert.True(restoredMissingTab.IsDirty);
            Assert.StartsWith("删除前草稿:", restoredMissingTab.GetText());
            Assert.True(restored2.HasRestoreNotice);
            Assert.Contains("原文件不存在", restored2.RestoreNoticeText);
            Assert.Contains("尚未写回磁盘", restored2.RestoreNoticeText);
            Assert.Empty(ctx.Dialogs.MessageTexts);
            await Task.Delay(200);
            Assert.False(File.Exists(missing.FilePath));

            Assert.True(await restored2.SaveTabAsync(restoredMissingTab));
            Assert.True(File.Exists(missing.FilePath));
            Assert.False(restoredMissingTab.IsDirty);
            Assert.DoesNotContain((await new DraftStore(ctx.Paths).LoadAsync()).Tabs, t => t.IsDirty);
            restored2.Dispose();
        }
        finally
        {
            ctx.Dispose();
            WorkspaceTestContext.CleanupRoot(ctx.Paths);
        }
    }

    [AvaloniaFact]
    public async Task PortablePaths_PersistedRelativePathsSurviveMovingWholeRoot()
    {
        string rootA = TestVisualTreeExtensions.CreateTempCaseDir("mynote-portable-A");
        string rootB = TestVisualTreeExtensions.CreateTempCaseDir("mynote-portable-B");
        try
        {
            var pathsA = new AppPaths(rootA);
            pathsA.EnsureDirectories();
            var filesA = new NoteFileService(pathsA, new NoteChangeNotifier());
            var storeA = new DraftStore(pathsA);
            var wsA = new WorkspaceViewModel(pathsA, filesA, storeA, NullNoteDialogService.Instance);
            NoteInfo n1 = await filesA.CreateAsync("2026-11", "便携一");
            await File.WriteAllTextAsync(n1.FilePath, "便携正文一", new UTF8Encoding(false));
            var t1 = (await wsA.OpenNoteAsync(n1.FilePath))!;
            t1.Document.Insert(0, "未保存:");
            await wsA.PersistOnExitAsync();

            string jsonA = await File.ReadAllTextAsync(storeA.FilePath, Encoding.UTF8);
            Assert.Contains("2026-11/便携一.md", jsonA);
            Assert.DoesNotContain(rootA, jsonA, StringComparison.OrdinalIgnoreCase);

            CopyDirectory(Path.Combine(rootA, "notes"), Path.Combine(rootB, "notes"));
            CopyDirectory(Path.Combine(rootA, "data"), Path.Combine(rootB, "data"));
            TestModelPaths.SafeDeleteDir(rootA);

            var pathsB = new AppPaths(rootB);
            pathsB.EnsureDirectories();
            var filesB = new NoteFileService(pathsB, new NoteChangeNotifier());
            var storeB = new DraftStore(pathsB);
            var wsB = new WorkspaceViewModel(pathsB, filesB, storeB, NullNoteDialogService.Instance);
            await wsB.InitializeWorkspaceAsync();

            var restoredTab = Assert.Single(wsB.Tabs);
            Assert.StartsWith(pathsB.NotesDirectory, restoredTab.FilePath);
            Assert.True(restoredTab.IsDirty);
            Assert.StartsWith("未保存:", restoredTab.GetText());
            Assert.False(wsB.HasRestoreNotice);
            Assert.False(File.Exists(n1.FilePath));
            wsB.Dispose();
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(rootA);
            TestModelPaths.SafeDeleteDir(rootB);
        }
    }

    [AvaloniaFact]
    public async Task WorkspaceInFlightDebounce_CannotResurrectDraftAfterRealSaveTabCleanup()
    {
        var ctx = WorkspaceTestContext.Create(debounceDelay: TimeSpan.FromSeconds(30));
        try
        {
            NoteInfo note = await CreateNoteWithText(ctx, "2026-12", "竞态保存", "磁盘基线");
            var tab = (await ctx.Workspace.OpenNoteAsync(note.FilePath))!;
            tab.Document.Text = "竞态时的脏草稿正文";

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            ctx.DraftStore.AfterSerializeBeforeCommitAsync = async _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    entered.TrySetResult();
                    await release.Task;
                }
            };

            Task oldDebounceWrite = ctx.Workspace.PersistWorkspaceSnapshotAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            Task<bool> saveTask = ctx.Workspace.SaveTabAsync(tab);
            Assert.True(await saveTask.WaitAsync(TimeSpan.FromSeconds(5)));
            release.TrySetResult();
            await oldDebounceWrite.WaitAsync(TimeSpan.FromSeconds(5));
            await ctx.Workspace.FlushPersistenceAsync();

            WorkspaceDraftState persisted = await new DraftStore(ctx.Paths).LoadAsync();
            var only = Assert.Single(persisted.Tabs);
            Assert.False(only.IsDirty);
            Assert.Null(only.DraftContent);
            Assert.Equal("竞态时的脏草稿正文", await File.ReadAllTextAsync(note.FilePath, Encoding.UTF8));
        }
        finally
        {
            ctx.Dispose();
            WorkspaceTestContext.CleanupRoot(ctx.Paths);
        }
    }

    private static bool TabsContains(WorkspaceViewModel ws, string? path)
        => ws.Tabs.Any(t => NotePathUtility.IsPathEqual(t.FilePath, path));

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
        }

        foreach (string dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
        }
    }
}
