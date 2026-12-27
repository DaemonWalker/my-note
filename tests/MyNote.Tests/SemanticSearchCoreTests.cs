using System.Security.Cryptography;
using System.Text;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class SemanticSearchCoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "mynote-m3-search-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestModelPaths.SafeDeleteDir(_tempRoot);

    private sealed record ChunkSpec(string Tag, int Ordinal, int Start, int End, string Body, double Score);

    private sealed record BuiltFile(string RelPath, string IndexedText, IReadOnlyList<IndexedChunkSnapshot> Chunks);

    private static (IndexSnapshot Snapshot, Dictionary<string, BuiltFile> ByRel) BuildSnapshot(
        params (string RelPath, List<ChunkSpec> Chunks)[] files)
    {
        var fileList = new List<IndexedFileSnapshot>();
        var chunkList = new List<IndexedChunkSnapshot>();
        var vectors = new List<float>();
        var byRel = new Dictionary<string, BuiltFile>(StringComparer.OrdinalIgnoreCase);
        long nextChunkId = 1000;
        long fileId = 1;

        foreach (var (rel, specs) in files)
        {
            // IndexedText 长度覆盖所有 chunk 最大 End 再加 32，以支持显式偏移子串测试
            int maxEnd = specs.Count == 0 ? 0 : specs.Max(s => s.End);
            string text = string.Join("|", specs.Select(s => s.Body));
            int neededLength = Math.Max(maxEnd, text.Length);
            if (text.Length < neededLength)
            {
                text = text.PadRight(neededLength, '。');
            }

            int cur = 0;
            var entries = new List<IndexedChunkSnapshot>();
            foreach (ChunkSpec s in specs.OrderBy(c => c.Start))
            {
                int start = s.Start >= 0 ? s.Start : cur;
                string body = s.Body;
                // 将 body 写到 IndexedText 对应位置保证 substring 与正文一致
                text = PlaceAt(text, start, body);
                int end = start + body.Length;
                cur = end;
                string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
                var entry = new IndexedChunkSnapshot(nextChunkId++, fileId, s.Ordinal, start, end, hash, s.Tag, chunkList.Count * SearchConstants.EmbeddingDimension);
                entries.Add(entry);
                chunkList.Add(entry);
                vectors.AddRange(FakeEmbedder.VectorForScore(s.Score));
            }

            var snapFile = new IndexedFileSnapshot(fileId, rel, SqliteIndexStore.ComputePathKey(rel),
                Path.GetFileNameWithoutExtension(rel), rel.Split('/')[0], "fh", text.Length, 0, 1, text);
            fileList.Add(snapFile);
            byRel[rel] = new BuiltFile(rel, text, entries);
            fileId++;
        }

        return (new IndexSnapshot(1, fileList, chunkList, vectors.ToArray()), byRel);
    }

    private static string PlaceAt(string source, int start, string value)
    {
        if (start < 0)
        {
            start = 0;
        }

        if (source.Length < start + value.Length)
        {
            source = source.PadRight(start + value.Length + 10, '。');
        }

        return source.Substring(0, start) + value + source.Substring(start + value.Length);
    }

    private static List<ChunkSpec> LinearChunks(string tagPrefix, double startScore, int count, int stepScoreStart = 0)
        => Enumerable.Range(0, count).Select(i => new ChunkSpec(
            tagPrefix + i, i, i * 60, i * 60 + 50, $"{tagPrefix}正文片段编号{i:000}标记正文", startScore - (i + stepScoreStart) * 0.001)).ToList();

    private static SemanticSearchService NewService(IndexSnapshot snapshot, FakeEmbedder embedder, AppPaths? paths = null)
    {
        var coordinator = new StubIndexCoordinator { CurrentSnapshot = snapshot };
        return new SemanticSearchService(coordinator, embedder, paths);
    }

    [Fact]
    public async Task ChunkExclusion_AndSemantics_CaseInsensitivePath_ScopedToSourceNoteOnly()
    {
        string bodyA = "完全相同的正文段落内容ABCDEF";
        string bodyB = "第二段其它正文内容GHIJKL";
        // 笔记 A：c0 [0, L) hash(bodyA)，c1 [50, 50+lenB) hash(bodyB)，c2 [120, 120+L) 与 c0 同 hash 不同位置
        int lenA = bodyA.Length;
        var fileAChunks = new List<ChunkSpec>
        {
            new("c0", 0, 0, lenA, bodyA, 0.95),
            new("c1", 5, 200, 200 + bodyB.Length, bodyB, 0.90),
            new("c2", 10, 300, 300 + lenA, bodyA, 0.85)
        };
        var fileBChunks = new List<ChunkSpec>
        {
            new("b0", 0, 0, lenA, bodyA, 0.92)
        };

        (IndexSnapshot snap, Dictionary<string, BuiltFile> files) = BuildSnapshot(
            ("2026-12/Alpha.md", fileAChunks),
            ("2026-12/Beta.md", fileBChunks));
        var service = NewService(snap, new FakeEmbedder());

        string hashA = files["2026-12/Alpha.md"].Chunks[0].ContentHash;
        Assert.Equal(hashA, files["2026-12/Alpha.md"].Chunks[2].ContentHash);
        Assert.Equal(hashA, files["2026-12/Beta.md"].Chunks[0].ContentHash);

        // 同时指定路径（大小写不同）、范围、哈希：三个维度同时满足才排除 -> 只排除 Alpha c0
        var ex = new ChunkExclusion("2026-12/alpha.MD", 0, lenA, hashA);
        SemanticSearchResult result = await service.SearchAsync("q", 10, null, new SemanticSearchOptions(new[] { ex }), TestContext.Current.CancellationToken);

        var returnedIds = result.MainResults.SelectMany(r => r.SourceChunks).Select(s => s.ChunkId).ToHashSet();
        Assert.DoesNotContain(files["2026-12/Alpha.md"].Chunks[0].ChunkId, returnedIds);
        Assert.Contains(files["2026-12/Alpha.md"].Chunks[1].ChunkId, returnedIds);
        Assert.True(returnedIds.Contains(files["2026-12/Alpha.md"].Chunks[2].ChunkId), "同笔记但不相交偏移范围不得被范围排除误删");
        Assert.True(returnedIds.Contains(files["2026-12/Beta.md"].Chunks[0].ChunkId), "其它笔记相同正文哈希不得被路径限定排除误删");

        // 仅哈希：排除源笔记所有该哈希片段，Beta 不受影响
        var hashOnly = new ChunkExclusion("2026-12/Alpha.md", null, null, hashA);
        var r2 = await service.SearchAsync("q", 10, null, new SemanticSearchOptions(new[] { hashOnly }), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(r2.MainResults, r => r.RelativePath.EndsWith("Alpha.md") && r.Text.Contains(bodyA));
        Assert.Contains(r2.MainResults, r => r.RelativePath.EndsWith("Beta.md"));

        // 仅范围：相交即排除（未指定哈希不做哈希限制）
        var rangeOnly = new ChunkExclusion("2026-12/Alpha.md", 180, 220, null);
        var r3 = await service.SearchAsync("q", 10, null, new SemanticSearchOptions(new[] { rangeOnly }), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(files["2026-12/Alpha.md"].Chunks[1].ChunkId, r3.MainResults.SelectMany(r => r.SourceChunks).Select(s => s.ChunkId));
        Assert.Contains(files["2026-12/Alpha.md"].Chunks[0].ChunkId, r3.MainResults.SelectMany(r => r.SourceChunks).Select(s => s.ChunkId));
    }

    [Fact]
    public async Task Exclusion_AppliedBeforeMerging_KeepsLegalAdjacentRecallAndBackfillsTopK()
    {
        string sourceBody = "源选区专有标记ORIGIN";
        string legal1 = "相邻合法段落一内容MARK1";
        string legal2 = "相邻合法段落二内容MARK2";
        var sourceChunks = new List<ChunkSpec>
        {
            new("src", 0, 0, sourceBody.Length, sourceBody, 0.99),
            new("leg1", 1, 100, 100 + legal1.Length, legal1, 0.90),
            new("leg2", 2, 200, 200 + legal2.Length, legal2, 0.88)
        };
        // 其它两篇笔记各 1 段用于递补
        (IndexSnapshot snap, Dictionary<string, BuiltFile> files) = BuildSnapshot(
            ("2026-12/Source.md", sourceChunks),
            ("2026-12/Other1.md", new List<ChunkSpec> { new("o1", 0, 0, 20, "其它笔记一参考内容O1", 0.80) }),
            ("2026-12/Other2.md", new List<ChunkSpec> { new("o2", 0, 0, 20, "其它笔记二参考内容O2", 0.75) }));

        var service = NewService(snap, new FakeEmbedder());

        // 不排除：ordinal 0,1,2 全部相邻合并，把源片段文本混入合并结果
        var noEx = await service.SearchAsync("q", 2, null, null, TestContext.Current.CancellationToken);
        Assert.Contains(sourceBody, noEx.MainResults[0].Text);
        Assert.True(noEx.MainResults[0].SourceChunks.Count >= 3);

        // 排除源片段后：源文本消失，相邻合法片段召回并递补到 Top-K
        ChunkSpec srcSpec = sourceChunks[0];
        var opt = new SemanticSearchOptions(new[]
        {
            new ChunkExclusion("2026-12/Source.md", srcSpec.Start, srcSpec.End, files["2026-12/Source.md"].Chunks[0].ContentHash)
        });
        var withEx = await service.SearchAsync("q", 2, null, opt, TestContext.Current.CancellationToken);

        Assert.Equal(2, withEx.MainResults.Count);
        Assert.All(withEx.MainResults, item =>
        {
            Assert.DoesNotContain(sourceBody, item.Text);
            Assert.True(item.SourceChunks.Count >= 1);
        });
        Assert.DoesNotContain(withEx.MainResults.SelectMany(r => r.SourceChunks), c => c.ChunkId == files["2026-12/Source.md"].Chunks[0].ChunkId);
        Assert.Contains(withEx.MainResults.SelectMany(r => r.SourceChunks), c => c.ChunkId == files["2026-12/Source.md"].Chunks[1].ChunkId);
        Assert.All(withEx.MainResults.Where(r => r.RelativePath == "2026-12/Source.md"), r => Assert.True(r.MergedStartOffset >= 100));
    }

    [Fact]
    public async Task AdjacentAndOverlappingChunks_MergeRangeAndMaxScore_AndTextFromSnapshotIndexedText()
    {
        var chunkSpecs = new List<ChunkSpec>
        {
            new("h0", 0, 0, 40, "第一段正文内容ABCDEFGHIJKLMNOPQRSTUVWXYZ01234567", 0.88),
            new("h1", 1, 60, 100, "第二段正文内容BBBBBBBBBBBBBBBBBBBBBBBBBBBB", 0.95),
            new("h2", 2, 120, 160, "第三段正文内容CCCCCCCCCCCCCCCCCCCCCCCCCCCC", 0.70)
        };
        // 偏移非相邻 ordinal（5 与 10）但范围重叠 -> 也合并
        var overlapSpecs = new List<ChunkSpec>
        {
            new("ov0", 5, 0, 90, "重叠范围正文前半段" + new string('前', 60), 0.92),
            new("ov1", 10, 40, 130, "重叠范围正文后半段" + new string('后', 60), 0.65)
        };

        (IndexSnapshot snap, Dictionary<string, BuiltFile> built) = BuildSnapshot(
            ("2026-12/Merge.md", chunkSpecs),
            ("2026-12/Overlap.md", overlapSpecs));

        var service = NewService(snap, new FakeEmbedder());
        var result = await service.SearchAsync("q", 5, null, null, TestContext.Current.CancellationToken);

        var mergedMain = result.MainResults.First(r => r.RelativePath.EndsWith("Merge.md"));
        Assert.Equal(built["2026-12/Merge.md"].Chunks.Min(c => c.StartOffset), mergedMain.MergedStartOffset);
        Assert.Equal(built["2026-12/Merge.md"].Chunks.Max(c => c.EndOffset), mergedMain.MergedEndOffset);
        Assert.Equal(0.95, mergedMain.RepresentativeScore, 6);
        Assert.Equal(3, mergedMain.SourceChunks.Count);
        Assert.Equal(mergedMain.MergedEndOffset - mergedMain.MergedStartOffset, mergedMain.Text.Length);

        IndexSnapshot usedSnap = snap;
        Assert.Equal(usedSnap.ExtractOriginalText(mergedMain.SourceChunks[0].FileId, mergedMain.MergedStartOffset, mergedMain.MergedEndOffset), mergedMain.Text);
        Assert.DoesNotContain("h1", mergedMain.Text, StringComparison.OrdinalIgnoreCase); // HeadingPath 不拼进正文
        Assert.True(mergedMain.SourceChunks.Zip(mergedMain.SourceChunks.Skip(1), (a, b) => b.StartOffset >= a.EndOffset).All(x => x));

        var overlapItem = result.MainResults.First(r => r.RelativePath.EndsWith("Overlap.md"));
        Assert.Equal(built["2026-12/Overlap.md"].Chunks.Min(c => c.StartOffset), overlapItem.MergedStartOffset);
        Assert.Equal(built["2026-12/Overlap.md"].Chunks.Max(c => c.EndOffset), overlapItem.MergedEndOffset);
        Assert.Equal(2, overlapItem.SourceChunks.Count);

    }

    [Fact]
    public async Task NonAdjacentOrdinalsWithoutOverlap_DoNotMerge()
    {
        var specs = new List<ChunkSpec>
        {
            new("n0", 0, 0, 30, "孤立片段零内容正文", 0.9),
            new("n2", 2, 100, 130, "孤立片段二内容正文", 0.85)
        };
        (IndexSnapshot snap, _) = BuildSnapshot(("2026-12/NonAdj2.md", specs));
        var result = await NewService(snap, new FakeEmbedder()).SearchAsync("q", 5, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(2, result.MainResults.Count);
        Assert.All(result.MainResults, r => Assert.Single(r.SourceChunks));
    }

    [Fact]
    public async Task PerNoteMaxTwo_AndWindowDoubling_BackfillsUntilTopKOrPoolExhausted()
    {
        // 单篇 16 个互不邻接片段占据最高分（每个 ordinal 间隔 2）
        var noteAChunks = Enumerable.Range(0, 16).Select(i => new ChunkSpec(
            "a" + i, i * 2, i * 80, i * 80 + 30, $"笔记A第{i}号非邻接段落正文", 0.95 - i * 0.001)).ToList();
        var noteBChunks = new List<ChunkSpec>
        {
            new("b0", 0, 0, 30, "笔记B唯一正文片段", 0.50)
        };
        (IndexSnapshot snap, _) = BuildSnapshot(("2026-12/DenseA.md", noteAChunks), ("2026-12/SparseB.md", noteBChunks));

        var result = await NewService(snap, new FakeEmbedder()).SearchAsync("q", 3, null, null, TestContext.Current.CancellationToken);
        Assert.Equal(3, result.MainResults.Count);
        Assert.Equal(2, result.MainResults.Count(r => r.RelativePath.EndsWith("DenseA.md")));
        Assert.True(result.MainResults.Any(r => r.RelativePath.EndsWith("SparseB.md")), "前 4K=12 全是同一篇被占位上限挡住后应扩窗到 8K 递补");

        // 全库只有这一篇：池耗尽后停止，返回该篇允许的 2 条，不死循环
        (IndexSnapshot onlyA, _) = BuildSnapshot(("2026-12/DenseA.md", noteAChunks));
        var onlyResult = await NewService(onlyA, new FakeEmbedder()).SearchAsync("q", 5, null, null, TestContext.Current.CancellationToken);
        Assert.Equal(2, onlyResult.MainResults.Count);

        // 合并导致窗口耗尽后的扩窗：前 4K=8 条全部相邻合并成一组，剩余条目需扩窗拿到
        var mergeHeavy = new List<ChunkSpec>();
        for (int i = 0; i < 8; i++)
        {
            mergeHeavy.Add(new ChunkSpec("m" + i, i, i * 50, i * 50 + 40, $"连续相邻合并正文第{i}号", 0.99 - i * 0.01));
        }
        (IndexSnapshot mergeSnap, _) = BuildSnapshot(
            ("2026-12/MergeAll.md", mergeHeavy),
            ("2026-12/Tail.md", new List<ChunkSpec> { new("t0", 0, 0, 30, "尾部笔记补充片段正文", 0.40) }));
        var mergeRes = await NewService(mergeSnap, new FakeEmbedder()).SearchAsync("q", 2, null, null, TestContext.Current.CancellationToken);
        Assert.Equal(2, mergeRes.MainResults.Count);
        Assert.Equal(8, mergeRes.MainResults[0].SourceChunks.Count);
        Assert.Contains(mergeRes.MainResults, r => r.RelativePath.EndsWith("Tail.md"));
    }

    [Fact]
    public async Task LowScorePool_IsIndependentFromBelowThreshold_NotMainRemainder_AndEmptyWhenThresholdOff()
    {
        var specs = new List<ChunkSpec>();
        // 20 篇不同文件各 1 段：前 12 段分数 0.9..0.68 高于阈值，后 8 段 0.58..0.51 低于阈值 0.60
        for (int i = 0; i < 20; i++)
        {
            double score = i < 12 ? 0.90 - i * 0.02 : 0.60 - (i - 12 + 1) * 0.01;
            specs.Add(new ChunkSpec("s" + i, 0, 0, 30, $"独立分数测试正文{i:00}号", score));
        }
        // 上面默认放同一个文件会触发 cap 2 和 ordinal 相邻合并，改为每段独立文件
        var files = specs.Select((s, i) => ($"2026-12/N{i:00}.md", new List<ChunkSpec> { s with { Start = 0, End = s.Body.Length } })).ToArray();
        (IndexSnapshot snap, _) = BuildSnapshot(files);

        var service = NewService(snap, new FakeEmbedder());
        var result = await service.SearchAsync("q", 3, 0.60, null, TestContext.Current.CancellationToken);

        Assert.True(result.ThresholdEnabled);
        Assert.Equal(3, result.MainResults.Count);
        Assert.True(result.MainResults.All(r => r.RepresentativeScore >= 0.60));
        Assert.Equal(3, result.LowScoreResults.Count);
        // 低分池是低于 0.60 的最高 3 条：0.59、0.58、0.57，而不是主池第 4~6 条
        Assert.Equal(0.59, result.LowScoreResults[0].RepresentativeScore, 5);
        Assert.Equal(0.58, result.LowScoreResults[1].RepresentativeScore, 5);
        Assert.Equal(0.57, result.LowScoreResults[2].RepresentativeScore, 5);

        var off = await service.SearchAsync("q", 3, null, null, TestContext.Current.CancellationToken);
        Assert.False(off.ThresholdEnabled);
        Assert.Empty(off.LowScoreResults);
        Assert.True(off.MainResults[0].RepresentativeScore >= off.MainResults[^1].RepresentativeScore);

        // 恰好等于阈值的候选进入主池而非低分池
        (IndexSnapshot eqSnap, _) = BuildSnapshot(("2026-12/Eq.md", new List<ChunkSpec>
        {
            new("eq", 0, 0, 20, "恰好等于阈值的分数片段", 0.60)
        }));
        var eqRes = await NewService(eqSnap, new FakeEmbedder()).SearchAsync("q", 2, 0.60, null, TestContext.Current.CancellationToken);
        Assert.Single(eqRes.MainResults);
        Assert.Empty(eqRes.LowScoreResults);
    }

    [Fact]
    public async Task ResultText_UsesSnapshotIndexedText_NotExternalDiskModification()
    {
        string expectedBody = "旧索引正文片段内容";
        string indexed = "# 标题\n\n" + expectedBody + "后续字\n";
        int start = indexed.IndexOf(expectedBody, StringComparison.Ordinal);
        var chunk = new IndexedChunkSnapshot(5001, 1, 0, start, start + expectedBody.Length, "hbody", "章节路径", 0);
        var snapFile = new IndexedFileSnapshot(1, "2026-12/原文版本.md", SqliteIndexStore.ComputePathKey("2026-12/原文版本.md"),
            "原文版本", "2026-12", "fh", indexed.Length, 0, 1, indexed);
        var snap2 = new IndexSnapshot(1, new[] { snapFile }, new[] { chunk }, FakeEmbedder.VectorForScore(0.8));

        var service = NewService(snap2, new FakeEmbedder(), new AppPaths(_tempRoot));
        var result = await service.SearchAsync("q", 3, null, null, TestContext.Current.CancellationToken);
        Assert.Single(result.MainResults);
        Assert.Equal(expectedBody, result.MainResults[0].Text);
        Assert.DoesNotContain("章节路径", result.MainResults[0].Text);
        Assert.Equal(1 + indexed[..start].Count(c => c == '\n'), result.MainResults[0].LineHint);
        Assert.True(Path.IsPathRooted(result.MainResults[0].NotePath));
        Assert.Equal("2026-12/原文版本.md", result.MainResults[0].RelativePath);
    }

    [Fact]
    public async Task BarrierSearch_WaitsOnlySequenceUpToBarrier_NotLaterContinuousSaves()
    {
        AppPaths paths = NewPaths("barrier");
        var notifier = new NoteChangeNotifier();
        var fake = new FakeEmbedder();
        var gateA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateLater = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        fake.BeforeDocumentAsync = async input =>
        {
            if (input.Contains("BARRIER_A_BODY"))
            {
                aStarted.TrySetResult();
                await gateA.Task.ConfigureAwait(false);
            }
            else if (input.Contains("LATER_SAVE_BODY"))
            {
                await gateLater.Task.ConfigureAwait(false);
            }
        };

        using var coordinator = new NoteIndexCoordinator(paths, notifier, fake, M3IndexTestFactory.CreateEncoder(), NullAppLogger.Instance);
        await coordinator.StartAsync();
        await coordinator.WaitForIdleAsync(TimeSpan.FromSeconds(10));

        await M3IndexTestFactory.WriteNoteFileAsync(paths, "2026-12/A.md", "# A\n\nBARRIER_A_BODY " + new string('甲', 90));
        long sA = coordinator.EnqueueIndexFile("2026-12/A.md");
        await aStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var progressMessages = new List<string>();
        var barrierCaptured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new InlineProgress(msg =>
        {
            lock (progressMessages)
            {
                progressMessages.Add(msg);
            }

            if (msg == SearchConstants.WaitingForIndexMessage)
            {
                barrierCaptured.TrySetResult();
            }
        });
        using var searchCts = new CancellationTokenSource();

        var searchService = new SemanticSearchService(coordinator, fake, paths);
        Task<SemanticSearchResult> searchTask = Task.Run(() =>
            searchService.SearchAsync("barrier", 5, null, null, searchCts.Token, progress), CancellationToken.None);

        await barrierCaptured.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 搜索已捕获 barrier 之后再持续入队 5 个高序号保存任务，且推理全部卡住
        for (int i = 0; i < 5; i++)
        {
            string rel = $"2026-12/Later{i}.md";
            await M3IndexTestFactory.WriteNoteFileAsync(paths, rel, "LATER_SAVE_BODY " + new string('后', 90));
            coordinator.EnqueueIndexFile(rel);
        }

        Assert.True(coordinator.CurrentSequence > sA);
        await Task.Delay(150);
        Assert.False(searchTask.IsCompleted, "barrier 前任务未完成时搜索应处于等待状态");

        // 只放行 barrier 任务 A；后续高序号任务仍然卡在 gateLater
        gateA.TrySetResult();
        SemanticSearchResult result = await searchTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(SemanticSearchStatus.Success, result.Status);
        Assert.True(coordinator.PendingCount > 0, "搜索返回时不应等待 barrier 之后排队的后续保存任务完成");
        Assert.True(result.MainResults.Any(r => r.RelativePath == "2026-12/A.md"), "结果应包含 barrier 内刚完成的最新索引");

        gateLater.TrySetResult();
        await coordinator.WaitForIdleAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task BarrierSearch_CancelOnlyCancelsSearch_NotBackgroundIndexing()
    {
        AppPaths paths = NewPaths("cancel");
        var notifier = new NoteChangeNotifier();
        var fake = new FakeEmbedder();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.BeforeDocumentAsync = async input =>
        {
            if (input.Contains("CANCEL_WAIT_BODY"))
            {
                started.TrySetResult();
                await gate.Task.ConfigureAwait(false);
            }
        };

        using var coordinator = new NoteIndexCoordinator(paths, notifier, fake, M3IndexTestFactory.CreateEncoder(), NullAppLogger.Instance);
        await coordinator.StartAsync();
        await coordinator.WaitForIdleAsync(TimeSpan.FromSeconds(10));

        await M3IndexTestFactory.WriteNoteFileAsync(paths, "2026-12/CancelTarget.md", "# C\n\nCANCEL_WAIT_BODY " + new string('取', 90));
        coordinator.EnqueueIndexFile("2026-12/CancelTarget.md");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var searchCts = new CancellationTokenSource();
        var progress = new InlineProgress(msg =>
        {
            if (msg == SearchConstants.WaitingForIndexMessage)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(50);
                    searchCts.Cancel();
                });
            }
        });

        var searchService = new SemanticSearchService(coordinator, fake, paths);
        SemanticSearchResult result = await searchService.SearchAsync("cancel test", 5, null, null, searchCts.Token, progress);

        Assert.Equal(SemanticSearchStatus.Canceled, result.Status);
        Assert.Empty(result.MainResults);
        Assert.Empty(result.LowScoreResults);
        Assert.True(coordinator.PendingCount > 0, "取消搜索后后台索引任务应继续存活");

        gate.TrySetResult();
        await coordinator.WaitForIdleAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(coordinator.CurrentSnapshot.Files, f => f.RelativePath == "2026-12/CancelTarget.md");
    }

    [Fact]
    public async Task IncludedRelativePaths_FiltersBeforeTopK_AllowsMultipleFromOneNote_AndDefaultUnchanged()
    {
        string otherRel = "2026-12/Other.md";
        string targetRel = "2026-12/Target.md";
        var otherChunks = Enumerable.Range(0, 16)
            .Select(i => new ChunkSpec($"o{i}", i * 5, i * 100, i * 100 + 20, $"其他笔记高分正文片段{i:00}", 0.99 - i * 0.001))
            .ToList();
        var targetChunks = Enumerable.Range(0, 8)
            .Select(i => new ChunkSpec($"t{i}", i * 5, i * 100, i * 100 + 20, $"当前笔记普通正文片段{i:00}", 0.80 - i * 0.001))
            .ToList();
        (IndexSnapshot snap, _) = BuildSnapshot((otherRel, otherChunks), (targetRel, targetChunks));
        var service = NewService(snap, new FakeEmbedder());

        SemanticSearchResult defaultResult = await service.SearchAsync("查询", 5, null);
        Assert.True(defaultResult.MainResults.Count > 0);
        Assert.True(defaultResult.MainResults.Count(r => r.RelativePath == otherRel) <= SearchConstants.MaxPerNoteResults);
        Assert.Contains(defaultResult.MainResults, r => r.RelativePath == otherRel);

        SemanticSearchResult scoped = await service.SearchAsync(
            "查询", 5, null,
            new SemanticSearchOptions(IncludedRelativePaths: new[] { "./2026-12\\Target.md" }));
        Assert.Equal(5, scoped.MainResults.Count);
        Assert.All(scoped.MainResults, item => Assert.Equal(targetRel, item.RelativePath));

        var exclusion = new ChunkExclusion(targetRel, 0, 40, null);
        SemanticSearchResult withExclusion = await service.SearchAsync(
            "查询", 5, null,
            new SemanticSearchOptions(new[] { exclusion }, new[] { targetRel }));
        Assert.Equal(5, withExclusion.MainResults.Count);
        Assert.All(withExclusion.MainResults, item =>
        {
            Assert.Equal(targetRel, item.RelativePath);
            Assert.False(item.MergedStartOffset < 40 && 0 < item.MergedEndOffset);
        });
    }

    private AppPaths NewPaths(string name)
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, name));
        paths.EnsureDirectories();
        return paths;
    }

    private sealed class InlineProgress : IProgress<string>
    {
        private readonly Action<string> _onReport;
        public InlineProgress(Action<string> onReport) => _onReport = onReport;
        public void Report(string value) => _onReport(value);
    }
}
