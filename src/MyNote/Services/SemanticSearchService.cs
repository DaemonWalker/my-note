using System.Numerics.Tensors;
using MyNote.Infrastructure;
using MyNote.Models;

namespace MyNote.Services;

public interface ISemanticSearchService
{
    Task<SemanticSearchResult> SearchAsync(
        string queryText,
        int topK,
        double? thresholdOrNull,
        SemanticSearchOptions? options = null,
        CancellationToken cancellationToken = default,
        IProgress<string>? progress = null);
}

public sealed class SemanticSearchService : ISemanticSearchService
{
    private readonly IIndexCoordinator _coordinator;
    private readonly Func<ITextEmbedder> _embedderFactory;
    private readonly AppPaths? _paths;
    private readonly ISettingsStore? _settingsStore;

    public SemanticSearchService(IIndexCoordinator coordinator, ITextEmbedder embedder, AppPaths? paths = null, ISettingsStore? settingsStore = null)
        : this(coordinator, () => embedder, paths, settingsStore)
    {
    }

    public SemanticSearchService(IIndexCoordinator coordinator, Func<ITextEmbedder> embedderFactory, AppPaths? paths = null, ISettingsStore? settingsStore = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _embedderFactory = embedderFactory ?? throw new ArgumentNullException(nameof(embedderFactory));
        _paths = paths;
        _settingsStore = settingsStore;
    }

    public async Task<SemanticSearchResult> SearchWithSettingsAsync(
        string queryText,
        SemanticSearchOptions? options = null,
        CancellationToken cancellationToken = default,
        IProgress<string>? progress = null)
    {
        if (_settingsStore == null)
        {
            throw new InvalidOperationException("当前 SemanticSearchService 未配置 ISettingsStore，无法使用设置默认检索参数。");
        }

        AppSettings settings = _settingsStore.Current;
        double? threshold = settings.SimilarityThresholdEnabled ? settings.SimilarityThreshold : null;
        return await SearchAsync(queryText, settings.TopK, threshold, options, cancellationToken, progress).ConfigureAwait(false);
    }

    public async Task<SemanticSearchResult> SearchAsync(
        string queryText,
        int topK,
        double? thresholdOrNull,
        SemanticSearchOptions? options = null,
        CancellationToken cancellationToken = default,
        IProgress<string>? progress = null)
    {
        if (topK < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(topK), "Top-K 必须为 >= 1 的正整数。");
        }

        if (thresholdOrNull.HasValue && (double.IsNaN(thresholdOrNull.Value) || double.IsInfinity(thresholdOrNull.Value) || thresholdOrNull.Value < -1.0 || thresholdOrNull.Value > 1.0))
        {
            throw new ArgumentOutOfRangeException(nameof(thresholdOrNull), "相似度阈值必须在 [-1.0, 1.0] 范围内。");
        }

        bool thresholdEnabled = thresholdOrNull.HasValue;
        if (string.IsNullOrWhiteSpace(queryText))
        {
            return new SemanticSearchResult(SemanticSearchStatus.Success,
                Array.Empty<SearchResultItem>(), Array.Empty<SearchResultItem>(), thresholdEnabled, topK);
        }

        long barrier = _coordinator.CurrentSequence;
        if (!_coordinator.IsBarrierCompleted(barrier))
        {
            progress?.Report(SearchConstants.WaitingForIndexMessage);
        }

        try
        {
            IndexBarrierResult barrierResult = await _coordinator.WaitForBarrierAsync(barrier, cancellationToken).ConfigureAwait(false);
            if (barrierResult.HasFailures)
            {
                return SemanticSearchResult.IndexFailure(barrierResult.FailedRelativePaths, topK, thresholdEnabled);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return SemanticSearchResult.Canceled(topK, thresholdEnabled);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return SemanticSearchResult.Canceled(topK, thresholdEnabled);
        }

        progress?.Report("正在编码查询并检索…");

        float[] queryVector;
        try
        {
            queryVector = await _embedderFactory().EmbedQueryAsync(queryText, cancellationToken).ConfigureAwait(false);
            if (queryVector.Length != SearchConstants.EmbeddingDimension)
            {
                throw new InvalidDataException($"查询向量维度 {queryVector.Length} 与 {SearchConstants.EmbeddingDimension} 不符。");
            }

            IndexSnapshot snapshot = _coordinator.CurrentSnapshot;
            IReadOnlyList<ChunkExclusion> exclusions = options?.Exclusions ?? Array.Empty<ChunkExclusion>();
            List<string>? includedPaths = SemanticSearchOptions.NormalizeIncludedPaths(options?.IncludedRelativePaths);
            HashSet<string>? includedSet = includedPaths?.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var scored = ScoreSnapshot(snapshot, queryVector, thresholdOrNull, cancellationToken);
                List<ScoredChunk> abovePool = FilterIncludedPool(snapshot, scored.AboveThreshold, includedSet, cancellationToken);
                List<ScoredChunk> belowPool = thresholdEnabled
                    ? FilterIncludedPool(snapshot, scored.BelowThreshold, includedSet, cancellationToken)
                    : new List<ScoredChunk>();
                int maxPerNote = includedSet is { Count: 1 } ? topK : SearchConstants.MaxPerNoteResults;
                IReadOnlyList<SearchResultItem> main = SelectFromPool(snapshot, abovePool, topK, exclusions, maxPerNote, cancellationToken);
                IReadOnlyList<SearchResultItem> low = thresholdEnabled
                    ? SelectFromPool(snapshot, belowPool, topK, exclusions, maxPerNote, cancellationToken)
                    : Array.Empty<SearchResultItem>();
                cancellationToken.ThrowIfCancellationRequested();
                return new SemanticSearchResult(SemanticSearchStatus.Success, main, low, thresholdEnabled, topK);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return SemanticSearchResult.Canceled(topK, thresholdEnabled);
        }
    }

    private static (List<ScoredChunk> AboveThreshold, List<ScoredChunk> BelowThreshold) ScoreSnapshot(
        IndexSnapshot snapshot, float[] queryVector, double? thresholdOrNull, CancellationToken cancellationToken)
    {
        var all = new List<ScoredChunk>(snapshot.Chunks.Count);
        for (int i = 0; i < snapshot.Chunks.Count; i++)
        {
            if ((i & 255) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            IndexedChunkSnapshot c = snapshot.Chunks[i];
            float score = TensorPrimitives.Dot(snapshot.GetVector(i), queryVector);
            all.Add(new ScoredChunk(c, score));
        }

        all.Sort(CompareScoredChunk);
        if (!thresholdOrNull.HasValue)
        {
            return (all, new List<ScoredChunk>());
        }

        double t = thresholdOrNull.Value;
        var above = new List<ScoredChunk>();
        var below = new List<ScoredChunk>();
        foreach (ScoredChunk item in all)
        {
            if (item.Score >= t)
            {
                above.Add(item);
            }
            else
            {
                below.Add(item);
            }
        }

        return (above, below);
    }

    private sealed record ScoredChunk(IndexedChunkSnapshot Chunk, double Score);

    private static int CompareScoredChunk(ScoredChunk a, ScoredChunk b)
    {
        int byScore = b.Score.CompareTo(a.Score);
        if (byScore != 0)
        {
            return byScore;
        }

        int byFile = a.Chunk.FileId.CompareTo(b.Chunk.FileId);
        if (byFile != 0)
        {
            return byFile;
        }

        int byStart = a.Chunk.StartOffset.CompareTo(b.Chunk.StartOffset);
        return byStart != 0 ? byStart : a.Chunk.Ordinal.CompareTo(b.Chunk.Ordinal);
    }

    private static List<ScoredChunk> FilterIncludedPool(
        IndexSnapshot snapshot,
        List<ScoredChunk> pool,
        HashSet<string>? includedSet,
        CancellationToken cancellationToken)
    {
        if (includedSet == null) return pool;

        var fileIncluded = new Dictionary<long, bool>();
        var result = new List<ScoredChunk>();
        foreach (ScoredChunk item in pool)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!fileIncluded.TryGetValue(item.Chunk.FileId, out bool allowed))
            {
                allowed = snapshot.TryGetFile(item.Chunk.FileId, out IndexedFileSnapshot? file)
                    && file != null
                    && includedSet.Contains(SemanticSearchOptions.NormalizeRelativePath(file.RelativePath));
                fileIncluded[item.Chunk.FileId] = allowed;
            }

            if (allowed) result.Add(item);
        }

        return result;
    }

    private IReadOnlyList<SearchResultItem> SelectFromPool(
        IndexSnapshot snapshot,
        List<ScoredChunk> orderedThresholdPool,
        int topK,
        IReadOnlyList<ChunkExclusion> exclusions,
        int maxPerNote,
        CancellationToken cancellationToken)
    {
        var windowSize = SearchConstants.InitialWindowMultiplier * topK;
        var selected = new List<SearchResultItem>();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int windowCount = Math.Min(windowSize, orderedThresholdPool.Count);
            var filtered = new List<ScoredChunk>(windowCount);
            for (int i = 0; i < windowCount; i++)
            {
                ScoredChunk candidate = orderedThresholdPool[i];
                if (!IsExcluded(candidate.Chunk, snapshot, exclusions))
                {
                    filtered.Add(candidate);
                }
            }

            List<MergedGroup> groups = BuildMergedGroups(filtered);
            groups.Sort((a, b) =>
            {
                int byScore = b.RepresentativeScore.CompareTo(a.RepresentativeScore);
                if (byScore != 0)
                {
                    return byScore;
                }

                return a.MergedStartOffset.CompareTo(b.MergedStartOffset);
            });

            var noteCounts = new Dictionary<long, int>();
            selected = new List<SearchResultItem>(Math.Min(topK, groups.Count));
            foreach (MergedGroup group in groups)
            {
                noteCounts.TryGetValue(group.FileId, out int used);
                if (used >= maxPerNote)
                {
                    continue;
                }

                noteCounts[group.FileId] = used + 1;
                selected.Add(BuildResultItem(snapshot, group));
                if (selected.Count >= topK)
                {
                    break;
                }
            }

            if (selected.Count >= topK || windowSize >= orderedThresholdPool.Count)
            {
                break;
            }

            windowSize *= 2;
        }

        return selected;
    }

    private static bool IsExcluded(IndexedChunkSnapshot chunk, IndexSnapshot snapshot, IReadOnlyList<ChunkExclusion> exclusions)
    {
        if (exclusions.Count == 0)
        {
            return false;
        }

        string? relativePath = snapshot.TryGetFile(chunk.FileId, out IndexedFileSnapshot? file) ? file!.RelativePath : null;
        if (relativePath == null)
        {
            return true;
        }

        foreach (ChunkExclusion exclusion in exclusions)
        {
            if (exclusion.Matches(relativePath, chunk.StartOffset, chunk.EndOffset, chunk.ContentHash))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class MergedGroup
    {
        public required List<ScoredChunk> Items { get; init; }
        public required long FileId { get; init; }
        public int MergedStartOffset { get; set; }
        public int MergedEndOffset { get; set; }
        public double RepresentativeScore { get; set; }
    }

    private static List<MergedGroup> BuildMergedGroups(List<ScoredChunk> filteredInScoreOrder)
    {
        var groups = new List<MergedGroup>(filteredInScoreOrder.Count);
        foreach (ScoredChunk sc in filteredInScoreOrder)
        {
            groups.Add(new MergedGroup
            {
                Items = new List<ScoredChunk> { sc },
                FileId = sc.Chunk.FileId,
                MergedStartOffset = sc.Chunk.StartOffset,
                MergedEndOffset = sc.Chunk.EndOffset,
                RepresentativeScore = sc.Score
            });
        }

        bool mergedAny = true;
        while (mergedAny)
        {
            mergedAny = false;
            for (int i = 0; i < groups.Count && !mergedAny; i++)
            {
                for (int j = i + 1; j < groups.Count; j++)
                {
                    if (!CanMerge(groups[i], groups[j]))
                    {
                        continue;
                    }

                    MergeInto(groups[i], groups[j]);
                    groups.RemoveAt(j);
                    mergedAny = true;
                    break;
                }
            }
        }

        return groups;
    }

    private static bool CanMerge(MergedGroup a, MergedGroup b)
    {
        if (a.FileId != b.FileId)
        {
            return false;
        }

        foreach (ScoredChunk x in a.Items)
        {
            foreach (ScoredChunk y in b.Items)
            {
                if (Math.Abs(x.Chunk.Ordinal - y.Chunk.Ordinal) == 1)
                {
                    return true;
                }

                if (x.Chunk.StartOffset < y.Chunk.EndOffset && y.Chunk.StartOffset < x.Chunk.EndOffset)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void MergeInto(MergedGroup target, MergedGroup source)
    {
        target.Items.AddRange(source.Items);
        target.MergedStartOffset = Math.Min(target.MergedStartOffset, source.MergedStartOffset);
        target.MergedEndOffset = Math.Max(target.MergedEndOffset, source.MergedEndOffset);
        target.RepresentativeScore = Math.Max(target.RepresentativeScore, source.RepresentativeScore);
    }

    private SearchResultItem BuildResultItem(IndexSnapshot snapshot, MergedGroup group)
    {
        IndexedFileSnapshot file = snapshot.TryGetFile(group.FileId, out IndexedFileSnapshot? f)
            ? f!
            : throw new InvalidOperationException("快照中找不到片段对应文件。");

        string text = snapshot.ExtractOriginalText(group.FileId, group.MergedStartOffset, group.MergedEndOffset)
            ?? throw new InvalidOperationException("无法按合并偏移从索引原文截取片段。");

        string heading = group.Items
            .OrderByDescending(x => x.Score)
            .First().Chunk.HeadingPath;

        int lineHint = 1 + file.IndexedText.AsSpan(0, group.MergedStartOffset).Count('\n');
        var sourceChunks = group.Items
            .OrderBy(x => x.Chunk.StartOffset)
            .ThenBy(x => x.Chunk.Ordinal)
            .Select(x => new SourceChunkInfo(
                x.Chunk.ChunkId, x.Chunk.FileId, file.RelativePath, x.Chunk.Ordinal,
                x.Chunk.StartOffset, x.Chunk.EndOffset, x.Chunk.ContentHash, x.Chunk.HeadingPath, x.Score))
            .ToList();

        string notePath = _paths != null
            ? NotePathUtility.ResolveFromNotesRelativePath(_paths.NotesDirectory, file.RelativePath)
            : file.RelativePath;

        return new SearchResultItem
        {
            NotePath = notePath,
            RelativePath = file.RelativePath,
            NoteTitle = file.Title,
            Month = file.Month,
            MergedStartOffset = group.MergedStartOffset,
            MergedEndOffset = group.MergedEndOffset,
            Text = text,
            Summary = BuildSummary(text),
            HeadingPath = heading,
            RepresentativeScore = group.RepresentativeScore,
            SourceChunks = sourceChunks,
            LineHint = lineHint
        };
    }

    private static string BuildSummary(string text)
    {
        string flattened = text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
        return flattened.Length <= 160 ? flattened : flattened[..160] + "…";
    }
}
