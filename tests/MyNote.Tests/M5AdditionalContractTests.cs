using Avalonia.Headless.XUnit;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class M5AdditionalContractTests
{
    [AvaloniaFact]
    public async Task PortableRootCopyRelocated_RestoredSession_JumpAndReplaceTargetNewRootNotes()
    {
        string rootA = Path.Combine(Path.GetTempPath(), "mynote-m5-migA-" + Guid.NewGuid().ToString("N"));
        string rootB = Path.Combine(Path.GetTempPath(), "mynote-m5-migB-" + Guid.NewGuid().ToString("N"));
        string noteBody = "起始行内容。\n\n被引用的知识点段落用于替换。\n\n结束行内容。";
        string quote = "被引用的知识点段落用于替换";
        int start = noteBody.IndexOf(quote, StringComparison.Ordinal);

        try
        {
            using (var ctxA = await M5TestContext.CreateAsync(rootA))
            {
                ctxA.KeepRootOnDispose = true;
                await ctxA.AddProfileAsync();
                string fullA = await ctxA.WriteNoteOnDiskAsync("迁移笔记", noteBody);
                EditorTabViewModel tabA = (await ctxA.Workspace.OpenNoteAsync(fullA))!;
                tabA.SelectRangeAndFocus(start, quote.Length);
                tabA.SyncSelection(start, quote.Length);
                ctxA.Search.DefaultItems = new List<SearchResultItem>
                {
                    FakeSemanticSearchService.MakeItem("2026-12/迁移笔记.md", "迁移笔记", start, start + quote.Length, quote, 0.9)
                };
                ctxA.Chat.Handler = (_, _, _, _, _) => Task.FromResult(new ChatResult { Content = "新根下替换结果", IsStream = true });

                ExpansionChatViewModel vmA = ctxA.NewExpansionVm();
                await vmA.InitializeAsync();
                vmA.QuoteCurrentSelection();
                await vmA.SendAsync();

                // 同时落盘工作区草稿（相对路径），并确认 draft-cache.json 存相对路径
                tabA.Document.Replace(0, 0, "脏前缀");
                await ctxA.Workspace.PersistWorkspaceSnapshotAsync();
                string draftJson = await File.ReadAllTextAsync(Path.Combine(rootA, "data", "draft-cache.json"));
                Assert.Contains("2026-12/迁移笔记.md", draftJson);
                Assert.DoesNotContain(rootA.Replace("\\", "\\\\"), draftJson);
            }

            // 整体复制目录到新位置（模拟便携包迁移）
            CopyDir(rootA, rootB);

            using (var ctxB = await M5TestContext.CreateAsync(rootB))
            {
                ctxB.KeepRootOnDispose = true;
                var wsB = new WorkspaceViewModel(ctxB.Paths, ctxB.NoteFiles, new DraftStore(ctxB.Paths), NullNoteDialogService.Instance);
                await wsB.InitializeWorkspaceAsync();
                Assert.Contains(wsB.Tabs, t => t.RelativePath == "2026-12/迁移笔记.md");
                // 关闭恢复出来的草稿 Tab 防干扰（直接丢弃内存文本差异：加载的是干净 Tab，草稿隔离）
                foreach (var t in wsB.Tabs.ToList())
                {
                    if (t.IsDirty)
                    {
                        t.LoadSavedBaseline(noteBody);
                        t.SyncSelection(0, 0);
                    }
                }

                var vmB = new ExpansionChatViewModel(wsB, ctxB.Store, ctxB.Search, ctxB.Chat, ctxB.ProfileManager, ctxB.SettingsStore, ctxB.Clipboard, paths: ctxB.Paths);
                await vmB.InitializeAsync();
                Assert.True(vmB.CurrentSessionData.HasSourceSelection);
                Assert.Equal("2026-12/迁移笔记.md", vmB.CurrentSessionData.SourceNoteRelativePath);

                string resolvedB = vmB.CurrentSessionData.ResolveSourceNotePath(ctxB.Paths.NotesDirectory)!;
                Assert.StartsWith(Path.GetFullPath(rootB), resolvedB, StringComparison.OrdinalIgnoreCase);

                // 在新根打开原笔记干净缓冲区并执行替换 -> 只改新根编辑器
                string cleanFullB = NotePathUtility.ResolveFromNotesRelativePath(ctxB.Paths.NotesDirectory, "2026-12/迁移笔记.md");
                string cleanTextB = await File.ReadAllTextAsync(cleanFullB);
                EditorTabViewModel? existingOpen = wsB.Tabs.FirstOrDefault(t => NotePathUtility.IsPathEqual(t.FilePath, cleanFullB));
                if (existingOpen != null)
                {
                    existingOpen.LoadSavedBaseline(cleanTextB);
                }
                else
                {
                    existingOpen = await wsB.OpenNoteAsync(cleanFullB);
                }

                var executor = new ExpansionEditExecutor(wsB, ctxB.Paths);
                string editArgs = System.Text.Json.JsonSerializer.Serialize(new
                {
                    summary = "在新根替换",
                    edits = new[] { new { mode = "replace", anchor = quote, content = "新根下替换结果" } }
                });
                ApplyEditExecutionOutcome applied = await executor.ExecuteAsync(editArgs, "call_replace", vmB.CurrentSessionData.SourceNoteRelativePath, true);
                Assert.True(applied.AllSucceeded, applied.ResultJson);
                string expected = cleanTextB.Replace(quote, "新根下替换结果");
                Assert.Equal(expected, existingOpen!.Document.Text);
                Assert.StartsWith(Path.GetFullPath(rootB), existingOpen.FilePath, StringComparison.OrdinalIgnoreCase);

                // 参考来源跳转同样定位到新根路径下文件
                vmB.ErrorText = string.Empty;
                await vmB.OpenReferenceAsync(new ReferenceSnapshot
                {
                    NoteRelativePath = "2026-12/迁移笔记.md",
                    StartOffset = 0,
                    EndOffset = 5,
                    Text = cleanTextB.Substring(0, 5)
                });
                Assert.Empty(vmB.ErrorText);
                Assert.StartsWith(Path.GetFullPath(rootB), existingOpen.FilePath, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(rootA);
            TestModelPaths.SafeDeleteDir(rootB);
        }
    }

    [AvaloniaFact]
    public async Task ExpansionStopButton_StreamPartialRetained_AsFollowUpHistoryRawContent()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.Chat.Handler = (i, _, _, onDelta, ct) =>
        {
            if (i == 0)
            {
                onDelta?.Invoke("扩写部分");
                onDelta?.Invoke("正文**保留**");
                started.TrySetResult();
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                return Task.FromResult(new ChatResult
                {
                    Content = "扩写部分正文**保留**",
                    IsStream = true,
                    CompletionState = ChatCompletionState.UserCancelled
                });
            }

            return Task.FromResult(new ChatResult { Content = "追问后的完整回复", IsStream = true });
        };

        string noteFull = await ctx.WriteNoteOnDiskAsync("扩写来源", "前言说明。\n\n引用知识点原文用于扩写验证。\n\n后记内容。");
        EditorTabViewModel sourceTab = (await ctx.Workspace.OpenNoteAsync(noteFull))!;
        const string quote = "引用知识点原文用于扩写验证。";
        int selStart = sourceTab.Document.Text.IndexOf(quote, StringComparison.Ordinal);
        sourceTab.SyncSelection(selStart, quote.Length);

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.QuoteCurrentSelection();
        vm.InputPrompt = "首轮知识点";
        Task first = vm.SendAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.IsGenerating);
        vm.StopGenerationCommand.Execute(null);
        await first.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(vm.IsGenerating);
        Assert.True(vm.Messages[1].Model.IsStopped);
        Assert.Equal("扩写部分正文**保留**", vm.Messages[1].Model.Content);
        Assert.DoesNotContain("已停止", vm.Messages[1].Model.Content);
        Assert.Equal("已停止生成", vm.NoticeText);

        vm.InputPrompt = "在停止基础上继续补充";
        await vm.SendAsync();
        var sent = ctx.Chat.Requests[1].Messages;
        Assert.Contains(sent, m => m.Role == "assistant" && m.Content == "扩写部分正文**保留**");
        Assert.Equal(2, ctx.Search.Calls.Count);
        Assert.Contains("扩写部分正文**保留**", ctx.Search.Calls[1].Query); // 被停止非空 assistant 计入最近 2 轮检索（有源选区时仅搜当前笔记）
        Assert.All(ctx.Search.Calls, c => Assert.Equal(new[] { "2026-12/扩写来源.md" }, c.IncludedRelativePaths));
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string file in Directory.GetFiles(src))
        {
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), overwrite: true);
        }

        foreach (string dir in Directory.GetDirectories(src))
        {
            CopyDir(dir, Path.Combine(dst, Path.GetFileName(dir)));
        }
    }
}
