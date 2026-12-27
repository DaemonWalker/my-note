using MyNote.Services;

namespace MyNote.Models;

public static class SearchConstants
{
    public const int InitialWindowMultiplier = 4;
    public const int MaxPerNoteResults = 2;
    public const int EmbeddingDimension = 512;
    public const int EmbeddingBlobBytes = EmbeddingDimension * sizeof(float);
    public const int DefaultTopK = 5;
    public const string LowScoreTemplate = "查看最接近的 {0} 条低分结果";
    public const string NoAboveThresholdMessage = "没有找到达到相似度阈值的结果";
    public const string WaitingForIndexMessage = "正在等待索引更新…";
    public const string PartialIndexFailureMessage = "部分笔记索引更新失败";
}

public sealed record ChunkExclusion
{
    public ChunkExclusion(string relativePath, int? startOffset = null, int? endOffset = null, string? contentHash = null)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("排除条件必须指定笔记相对路径。", nameof(relativePath));
        }

        string normalized = relativePath.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        if (startOffset is < 0 || endOffset is < 0 || (startOffset.HasValue && endOffset.HasValue && endOffset.Value < startOffset.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(startOffset), "排除偏移范围必须非负且 End >= Start。");
        }

        RelativePath = normalized;
        StartOffset = startOffset;
        EndOffset = endOffset;
        ContentHash = string.IsNullOrWhiteSpace(contentHash) ? null : contentHash.Trim();
    }

    public string RelativePath { get; }
    public int? StartOffset { get; }
    public int? EndOffset { get; }
    public string? ContentHash { get; }

    public bool Matches(string relativePath, int chunkStartOffset, int chunkEndOffset, string chunkContentHash)
    {
        if (!string.Equals(RelativePath, relativePath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (StartOffset.HasValue && chunkEndOffset <= StartOffset.Value)
        {
            return false;
        }

        if (EndOffset.HasValue && chunkStartOffset >= EndOffset.Value)
        {
            return false;
        }

        if (ContentHash != null && !string.Equals(ContentHash, chunkContentHash, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }
}

public sealed record SemanticSearchOptions(
    IReadOnlyList<ChunkExclusion>? Exclusions = null,
    IReadOnlyList<string>? IncludedRelativePaths = null)
{
    public static readonly SemanticSearchOptions Default = new();

    public static List<string>? NormalizeIncludedPaths(IReadOnlyList<string>? paths)
        => paths?.Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(NormalizeRelativePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static string NormalizeRelativePath(string path)
    {
        string normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized;
    }
}

public enum SemanticSearchStatus
{
    Success,
    Canceled,
    IndexFailed
}

public sealed record SourceChunkInfo(
    long ChunkId,
    long FileId,
    string RelativePath,
    int Ordinal,
    int StartOffset,
    int EndOffset,
    string ContentHash,
    string HeadingPath,
    double Score);

public sealed record SearchResultItem
{
    public required string NotePath { get; init; }
    public required string RelativePath { get; init; }
    public required string NoteTitle { get; init; }
    public required string Month { get; init; }
    public required int MergedStartOffset { get; init; }
    public required int MergedEndOffset { get; init; }
    public required string Text { get; init; }
    public required string Summary { get; init; }
    public required string HeadingPath { get; init; }
    public required double RepresentativeScore { get; init; }
    public required IReadOnlyList<SourceChunkInfo> SourceChunks { get; init; }
    public required int LineHint { get; init; }

    public int Length => MergedEndOffset - MergedStartOffset;
}

public sealed record SemanticSearchResult(
    SemanticSearchStatus Status,
    IReadOnlyList<SearchResultItem> MainResults,
    IReadOnlyList<SearchResultItem> LowScoreResults,
    bool ThresholdEnabled,
    int TopK,
    string? ErrorMessage = null,
    IReadOnlyList<string>? FailedNotePaths = null,
    double? QueryScoreMax = null)
{
    public static SemanticSearchResult Canceled(int topK, bool thresholdEnabled) =>
        new(SemanticSearchStatus.Canceled, Array.Empty<SearchResultItem>(), Array.Empty<SearchResultItem>(),
            thresholdEnabled, topK);

    public static SemanticSearchResult IndexFailure(IReadOnlyList<string> failedPaths, int topK, bool thresholdEnabled)
    {
        string detail = failedPaths.Count > 0 ? string.Join("、", failedPaths) : "未知文件";
        return new SemanticSearchResult(
            SemanticSearchStatus.IndexFailed,
            Array.Empty<SearchResultItem>(),
            Array.Empty<SearchResultItem>(),
            thresholdEnabled,
            topK,
            $"{SearchConstants.PartialIndexFailureMessage}：{detail}",
            failedPaths);
    }
}

public sealed record KeywordSearchResultItem(
    string FilePath,
    string RelativePath,
    string FileName,
    string NoteTitle,
    string Month,
    bool FileNameMatched,
    bool ContentMatched,
    int FirstMatchOffset,
    string MatchedText,
    int LineHint,
    string Snippet)
{
    public string SnippetDisplayText => ContentMatched
        ? Snippet
        : $"文件名命中：{FileName}";
}
