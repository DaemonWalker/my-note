using System.Text;
using Avalonia.Headless.XUnit;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class NoteIndexCoordinatorTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "mynote-m3-queue-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestModelPaths.SafeDeleteDir(_tempRoot);

    private AppPaths NewPaths(string caseName)
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, caseName));
        paths.EnsureDirectories();
        return paths;
    }

    private static string P(char c, int count = 120) => new(c, count);

    private static async Task WaitIdleAsync(NoteIndexCoordinator coordinator, TimeSpan? timeout = null)
        => await coordinator.WaitForIdleAsync(timeout ?? TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

    private static async Task<NoteIndexCoordinator> StartedCoordinatorAsync(
        AppPaths paths, INoteChangeNotifier notifier, FakeEmbedder embedder, IndexCoordinatorOptions? options = null)
    {
        var coordinator = new NoteIndexCoordinator(paths, notifier, embedder, M3IndexTestFactory.CreateEncoder(), NullAppLogger.Instance, options);
        await coordinator.StartAsync(TestContext.Current.CancellationToken);
        return coordinator;
    }

    [Fact]
    public async Task IncrementalSave_OnlyChangedChunkInferred_MergedGroupRecomputedAsWhole_WithExactCounts()
    {
        var paths = NewPaths("incremental");
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var fake = new FakeEmbedder();
        using var coordinator = await StartedCoordinatorAsync(paths, notifier, fake);

        string p1 = P('甲', 45);
        string p2 = P('乙', 45);
        string p3 = P('丙', 130);
        string md1 = $"# 测试笔记\n\n## 小节一\n\n{p1}\n\n{p2}\n\n## 小节二\n\n{p3}\n";
        await noteFiles.SaveContentAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-12/笔记.md"), md1);
        await WaitIdleAsync(coordinator);

        Assert.Equal(2, fake.DocumentCallCount);
        IndexSnapshot snap1 = coordinator.CurrentSnapshot;
        Assert.Equal(2, snap1.Chunks.Count);
        // 第一小节 45+45 合并为一个组片段
        IndexedChunkSnapshot groupChunk = snap1.Chunks[0];
        Assert.Equal(p1 + "\n\n" + p2, groupChunk.TextFrom(snap1));
        Assert.Equal(0, groupChunk.Ordinal);
        Assert.Equal(1, snap1.Chunks[1].Ordinal);

        string p3New = P('丁', 130);
        string md2 = md1.Replace(p3, p3New);
        await noteFiles.SaveContentAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-12/笔记.md"), md2);
        await WaitIdleAsync(coordinator);

        Assert.True(fake.DocumentCallCount == 3, "只修改一片时应仅对那一片做 ONNX 推理");
        Assert.All(fake.DocumentCalls.Skip(2), input => Assert.Contains(p3New, input));
        IndexSnapshot snap2 = coordinator.CurrentSnapshot;
        Assert.True(snap1.GetVector(0).SequenceEqual(snap2.VectorFor(c => c.HeadingPath.EndsWith("小节一"))), "未修改片段向量应复用不变");

        // 修改合并组内一段：整组按合并后完整正文哈希重算 1 次，其它未变化片段 0 次
        string p1New = P('戊', 45);
        string md3 = md2.Replace(p1, p1New);
        await noteFiles.SaveContentAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-12/笔记.md"), md3);
        await WaitIdleAsync(coordinator);

        Assert.True(fake.DocumentCallCount == 4, "合并组内一段变化应只对合并后整组重算 1 次推理");
        Assert.Contains(p1New, fake.DocumentCalls.Last());
        var finalGroup = coordinator.CurrentSnapshot.Chunks.First(c => c.HeadingPath.EndsWith("小节一"));
        string finalGroupText = finalGroup.Extract(coordinator.CurrentSnapshot);
        Assert.Equal(p1New + "\n\n" + p2, finalGroupText);
        Assert.Equal(TestModelPaths.ComputeSha256Hex(Encoding.UTF8.GetBytes(finalGroupText)), finalGroup.ContentHash);
    }

    [Fact]
    public async Task RenameAndHeadingOnlyChange_ReuseVectorsWithZeroOnnx_AndUpdatePathOffsetsAndHeadingPath()
    {
        var paths = NewPaths("rename");
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var fake = new FakeEmbedder();
        using var coordinator = await StartedCoordinatorAsync(paths, notifier, fake);

        string body = P('子', 140);
        string rel = "2026-12/旧文件名.md";
        string full = NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, rel);
        await noteFiles.SaveContentAsync(full, $"# 一级标题\n\n{body}\n");
        await WaitIdleAsync(coordinator);

        Assert.Equal(1, fake.DocumentCallCount);
        float[] vectorBefore = coordinator.CurrentSnapshot.GetVector(0).ToArray();
        long chunkIdBefore = coordinator.CurrentSnapshot.Chunks[0].ChunkId;

        // 只改文件名重命名（真实 NoteFileService 路径 -> trash/DB 事件）
        NoteInfo renamed = await noteFiles.RenameAsync(full, "全新笔记标题");
        await WaitIdleAsync(coordinator);

        Assert.True(fake.DocumentCallCount == 1, "仅改文件名重命名必须 0 次 ONNX 推理");
        Assert.Null(await coordinator.Store.GetFileByPathAsync("2026-12/旧文件名.md"));
        IndexedFileSnapshot fileAfterRename = Assert.Single(coordinator.CurrentSnapshot.Files);
        Assert.Equal("2026-12/全新笔记标题.md", fileAfterRename.RelativePath);
        Assert.Equal("全新笔记标题", fileAfterRename.Title);
        Assert.Equal(vectorBefore, coordinator.CurrentSnapshot.GetVector(0).ToArray());
        Assert.True(chunkIdBefore != 0);

        // 只改 Markdown 标题层级与文本，正文不动：前缀变、正文哈希不变，0 推理并更新偏移和标题路径
        string newMarkdown = $"## 修改后二级标题\n\n{body}\n";
        await noteFiles.SaveContentAsync(renamed.FilePath, newMarkdown);
        await WaitIdleAsync(coordinator);

        Assert.True(fake.DocumentCallCount == 1, "只改标题正文未变必须复用向量，0 次 ONNX");
        IndexedChunkSnapshot ch = Assert.Single(coordinator.CurrentSnapshot.Chunks);
        Assert.Equal("修改后二级标题", ch.HeadingPath);
        Assert.Equal(newMarkdown.IndexOf(body, StringComparison.Ordinal), ch.StartOffset);
        Assert.Equal(body, ch.Extract(coordinator.CurrentSnapshot));
        Assert.Equal(vectorBefore, coordinator.CurrentSnapshot.GetVector(0).ToArray());
    }

    [Fact]
    public async Task DuplicateBodyChunks_InSameFile_KeepTwoRecordsWithStablePositionalPairing()
    {
        var paths = NewPaths("dup");
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var fake = new FakeEmbedder();
        using var coordinator = await StartedCoordinatorAsync(paths, notifier, fake);

        string sameBody = P('重', 130);
        string third = P('异', 130);
        string md1 = $"# 甲节\n\n{sameBody}\n\n# 乙节\n\n{sameBody}\n\n# 丙节\n\n{third}\n";
        string full = NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-12/重复.md");
        await noteFiles.SaveContentAsync(full, md1);
        await WaitIdleAsync(coordinator);

        Assert.Equal(3, fake.DocumentCallCount);
        var firstDup = coordinator.CurrentSnapshot.Chunks.Where(c => c.HeadingPath is "甲节" or "乙节").OrderBy(c => c.StartOffset).ToList();
        Assert.Equal(2, firstDup.Count);
        Assert.Equal(firstDup[0].ContentHash, firstDup[1].ContentHash);

        string md2 = md1.Replace(third, P('改', 130));
        await noteFiles.SaveContentAsync(full, md2);
        await WaitIdleAsync(coordinator);

        // 第三段变化只推理 1 次；两个相同正文片段各自仍有一条独立记录
        Assert.Equal(4, fake.DocumentCallCount);
        var allChunks = coordinator.CurrentSnapshot.Chunks.OrderBy(c => c.StartOffset).ToList();
        Assert.Equal(3, allChunks.Count);
        Assert.Equal(2, allChunks.Count(c => c.ContentHash == firstDup[0].ContentHash));
        Assert.Equal(allChunks[0].ContentHash, allChunks[1].ContentHash);
        Assert.NotEqual(allChunks[0].ChunkId, allChunks[1].ChunkId);
        Assert.Equal(sameBody, allChunks[1].Extract(coordinator.CurrentSnapshot));
    }

    [Fact]
    public async Task RapidConsecutiveSaves_StaleInFlightResultDropped_FinalDbMatchesLastSavedContent()
    {
        var paths = NewPaths("rapid");
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var fake = new FakeEmbedder();
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int callIndex = 0;
        fake.BeforeDocumentAsync = async _ =>
        {
            if (Interlocked.Increment(ref callIndex) == 1)
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.ConfigureAwait(false);
            }
        };

        using var coordinator = await StartedCoordinatorAsync(paths, notifier, fake);
        string full = NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-12/快存.md");

        await noteFiles.SaveContentAsync(full, "版本一正文内容" + P('一', 90));
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        for (int v = 2; v <= 6; v++)
        {
            await noteFiles.SaveContentAsync(full, $"版本{v}最终正文标记{P((char)('一' + v), 90)}");
        }

        releaseFirst.TrySetResult();
        await WaitIdleAsync(coordinator);

        IndexedFileRecord? dbRow = await coordinator.Store.GetFileByPathAsync("2026-12/快存.md");
        Assert.NotNull(dbRow);
        Assert.Contains("版本6最终正文标记", dbRow!.IndexedText);
        Assert.DoesNotContain("版本一正文内容", dbRow.IndexedText);
        Assert.All(coordinator.CurrentSnapshot.Chunks, c => Assert.Contains("版本6", c.Extract(coordinator.CurrentSnapshot)));
        Assert.True(coordinator.DroppedStaleResultCount >= 1 || coordinator.CoalescedWorkItemCount >= 1,
            "快存旧任务结果应被过期拦截或在开始前合并跳过");
    }

    [AvaloniaFact]
    public async Task UnsavedDirtyDraft_IsNeverIndexed_OnlyManualSaveTriggersIndex()
    {
        var paths = NewPaths("draft");
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var draftStore = new DraftStore(paths, NullAppLogger.Instance);
        var fake = new FakeEmbedder();

        using var coordinator = await StartedCoordinatorAsync(paths, notifier, fake);
        await coordinator.WaitForIdleAsync();

        var workspace = new WorkspaceViewModel(paths, noteFiles, draftStore, new FakeNoteDialogService(),
            null, null, NullAppLogger.Instance, TimeSpan.FromMilliseconds(50), null);
        await workspace.InitializeWorkspaceAsync();
        try
        {
            string full = NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-12/草稿笔记.md");
            await noteFiles.CreateAsync("2026-12", "草稿笔记");
            EditorTabViewModel tab = (await workspace.OpenNoteAsync(full))!;
            tab.Document.Text = "已保存正文标记" + P('正', 90);
            Assert.True(await workspace.SaveTabAsync(tab));
            await WaitIdleAsync(coordinator);

            tab.Document.Text = "未保存脏草稿秘密标记XYZ";
            Assert.True(tab.IsDirty);
            await workspace.FlushDebounceNowAsync();
            await Task.Delay(200);

            Assert.Equal("已保存正文标记" + P('正', 90), await File.ReadAllTextAsync(full));
            Assert.DoesNotContain(coordinator.CurrentSnapshot.Files, f => f.IndexedText.Contains("未保存脏草稿秘密标记"));

            Assert.True(await workspace.SaveTabAsync(tab));
            await WaitIdleAsync(coordinator);
            Assert.Contains(coordinator.CurrentSnapshot.Files, f => f.IndexedText.Contains("未保存脏草稿秘密标记"));
        }
        finally
        {
            workspace.Dispose();
        }
    }

    [Fact]
    public async Task DeleteAndRename_DuringSlowInference_InvalidateOldPathResults_AndTrashNeverIndexed()
    {
        var paths = NewPaths("delren");
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var fake = new FakeEmbedder();
        using var coordinator = await StartedCoordinatorAsync(paths, notifier, fake);
        await coordinator.WaitForIdleAsync();

        string slowRel = "2026-12/将被删除.md";
        string slowFull = NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, slowRel);
        await noteFiles.CreateAsync("2026-12", "将被删除");
        await noteFiles.SaveContentAsync(slowFull, P('删', 140));
        await WaitIdleAsync(coordinator);

        fake.DocumentCalls.ToList();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int localCount = 0;
        fake.BeforeDocumentAsync = async _ =>
        {
            if (Interlocked.Increment(ref localCount) == 1)
            {
                entered.TrySetResult();
                await release.Task;
            }
        };

        await noteFiles.SaveContentAsync(slowFull, P('改', 140));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        string trashPath = await noteFiles.DeleteToTrashAsync(slowFull);
        release.TrySetResult();
        await WaitIdleAsync(coordinator);

        Assert.True(File.Exists(trashPath));
        Assert.Null(await coordinator.Store.GetFileByPathAsync(slowRel));
        Assert.Empty(coordinator.CurrentSnapshot.Files);
        Assert.Empty(coordinator.CurrentSnapshot.Chunks);

        string keepRel = "2026-12/在途改名源.md";
        string keepFull = NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, keepRel);
        await noteFiles.SaveContentAsync(keepFull, P('留', 140));
        await WaitIdleAsync(coordinator);

        var renEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int renCount = 0;
        fake.BeforeDocumentAsync = async _ =>
        {
            if (Interlocked.Increment(ref renCount) == 1)
            {
                renEntered.TrySetResult();
                await renRelease.Task;
            }
        };

        await noteFiles.SaveContentAsync(keepFull, "改名前在途正文" + P('在', 90));
        await renEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        NoteInfo renamedInfo = await noteFiles.RenameAsync(keepFull, "在途改名后目标");
        renRelease.TrySetResult();
        await WaitIdleAsync(coordinator);

        Assert.Null(await coordinator.Store.GetFileByPathAsync(keepRel));
        Assert.NotNull(await coordinator.Store.GetFileByPathAsync("2026-12/在途改名后目标.md"));
        Assert.Single(coordinator.CurrentSnapshot.Files);
        Assert.Equal(renamedInfo.FilePath, NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, coordinator.CurrentSnapshot.Files[0].RelativePath));

        await noteFiles.DeleteToTrashAsync(renamedInfo.FilePath);
        await WaitIdleAsync(coordinator);
        Assert.Empty(coordinator.CurrentSnapshot.Files);
        Assert.Empty(coordinator.CurrentSnapshot.Chunks);
    }

    [Fact]
    public async Task StartupReconcile_AddsNewUpdatesChangedSkipsUnchanged_CleansMissing_AndEmitsProgressStatus()
    {
        var paths = NewPaths("reconcile");
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var fake1 = new FakeEmbedder();

        await M3IndexTestFactory.WriteNoteFileAsync(paths, "2026-12/不变.md", "# 不变\n\n" + P('稳', 140));
        await M3IndexTestFactory.WriteNoteFileAsync(paths, "2026-12/会变.md", "# 会变\n\n" + P('旧', 140));
        await M3IndexTestFactory.WriteNoteFileAsync(paths, "2026-12/会消失.md", "# 消失\n\n" + P('消', 140));

        using (var c1 = await StartedCoordinatorAsync(paths, notifier, fake1))
        {
            await c1.WaitForIdleAsync();
            Assert.Equal(3, fake1.DocumentCallCount);
        }

        await File.WriteAllTextAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-12/会变.md"), "# 会变\n\n" + P('新', 140), new UTF8Encoding(false));
        File.Delete(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-12/会消失.md"));
        await M3IndexTestFactory.WriteNoteFileAsync(paths, "2026-12/新增.md", "# 新增\n\n" + P('增', 140));

        var fake2 = new FakeEmbedder();
        using var c2 = new NoteIndexCoordinator(paths, notifier, fake2, M3IndexTestFactory.CreateEncoder(), NullAppLogger.Instance);
        var statuses = new List<string>();
        c2.StatusTextChanged += (_, s) => { lock (statuses) { statuses.Add(s); } };
        await c2.StartAsync();
        await WaitIdleAsync(c2);

        // 只推理“会变”和“新增”两篇，不变文件 0 次推理，磁盘已删文件记录清理
        Assert.Equal(2, fake2.DocumentCallCount);
        Assert.True(c2.ReconcileSkippedUnchangedCount >= 1);
        Assert.Null(await c2.Store.GetFileByPathAsync("2026-12/会消失.md"));
        Assert.Equal(3, (await c2.Store.GetAllFilesAsync()).Count);
        Assert.Contains(c2.CurrentSnapshot.Files, f => f.RelativePath == "2026-12/会变.md" && f.IndexedText.Contains(P('新', 10)));
        Assert.Contains(c2.CurrentSnapshot.Files, f => f.RelativePath == "2026-12/新增.md");

        string[] captured;
        lock (statuses)
        {
            captured = statuses.ToArray();
        }

        Assert.Contains(captured, s => System.Text.RegularExpressions.Regex.IsMatch(s, @"^正在建立索引 \d+ / \d+…$"));
        Assert.Equal(NoteIndexCoordinator.ReadyStatusText, c2.CurrentStatusText);

        // 无待处理文件再次对账：直接常态且 0 新推理
        long beforeCalls = fake2.DocumentCallCount;
        long recSeq = c2.EnqueueStartupReconcile();
        await c2.WaitForBarrierAsync(recSeq);
        await WaitIdleAsync(c2);
        Assert.Equal(beforeCalls, fake2.DocumentCallCount);
        Assert.Equal(NoteIndexCoordinator.ReadyStatusText, c2.CurrentStatusText);
    }

    [Fact]
    public async Task FailingFile_DoesNotBlockQueue_BarrierReturnsFailureWithPaths_NextSaveRecovers()
    {
        var paths = NewPaths("failure");
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var fake = new FakeEmbedder();
        fake.ShouldFailDocument = input => input.Contains("坏文件正文标记");
        using var coordinator = await StartedCoordinatorAsync(paths, notifier, fake, new IndexCoordinatorOptions
        {
            MaxAttemptsPerFile = 2,
            RetryDelayMilliseconds = 10
        });
        await coordinator.WaitForIdleAsync();

        string badFull = NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-12/坏文件.md");
        await noteFiles.SaveContentAsync(badFull, "坏文件正文标记" + P('坏', 90));
        await noteFiles.SaveContentAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-12/好文件.md"),
            "正常正文关键词内容" + P('好', 90));
        await WaitIdleAsync(coordinator);

        Assert.Equal(2, fake.DocumentCalls.Count(x => x.Contains("坏文件正文标记")));
        Assert.Contains(coordinator.CurrentSnapshot.Files, f => f.RelativePath == "2026-12/好文件.md");

        var search = new SemanticSearchService(coordinator, fake, paths);
        SemanticSearchResult failed = await search.SearchAsync("测试", 5, null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(SemanticSearchStatus.IndexFailed, failed.Status);
        Assert.Contains(SearchConstants.PartialIndexFailureMessage, failed.ErrorMessage);
        Assert.Contains("2026-12/坏文件.md", failed.FailedNotePaths!);
        Assert.Empty(failed.MainResults);
        Assert.Empty(failed.LowScoreResults);

        fake.ShouldFailDocument = _ => false;
        await noteFiles.SaveContentAsync(badFull, "坏文件正文标记已修复" + P('修', 90));
        await WaitIdleAsync(coordinator);

        SemanticSearchResult ok = await search.SearchAsync("测试", 5, null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(SemanticSearchStatus.Success, ok.Status);
        Assert.NotEmpty(ok.MainResults);
    }
}

internal static class M3ChunkExtensions
{
    public static string TextFrom(this IndexedChunkSnapshot chunk, IndexSnapshot snapshot)
        => snapshot.ExtractOriginalText(chunk.FileId, chunk.StartOffset, chunk.EndOffset) ?? string.Empty;

    public static string Extract(this IndexedChunkSnapshot chunk, IndexSnapshot snapshot)
        => chunk.TextFrom(snapshot);

    public static float[] VectorFor(this IndexSnapshot snapshot, Func<IndexedChunkSnapshot, bool> predicate)
    {
        for (int i = 0; i < snapshot.Chunks.Count; i++)
        {
            if (predicate(snapshot.Chunks[i]))
            {
                return snapshot.GetVector(i).ToArray();
            }
        }

        throw new Xunit.Sdk.XunitException("快照中未找到满足条件的片段向量。");
    }
}
