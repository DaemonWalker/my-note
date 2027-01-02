using MyNote.Infrastructure;
using MyNote.Models;

namespace MyNote.Services;

public interface IKeywordSearchService
{
    Task<IReadOnlyList<KeywordSearchResultItem>> SearchAsync(string query, CancellationToken cancellationToken = default);
}

public sealed class KeywordSearchService : IKeywordSearchService
{
    private readonly AppPaths _paths;
    private readonly IAppLogger? _logger;

    public KeywordSearchService(AppPaths paths, IAppLogger? logger = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _logger = logger;
    }

    public Task<IReadOnlyList<KeywordSearchResultItem>> SearchAsync(string query, CancellationToken cancellationToken = default)
        => Task.Run(() => SearchCore(query, cancellationToken), cancellationToken);

    private IReadOnlyList<KeywordSearchResultItem> SearchCore(string query, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<KeywordSearchResultItem>();
        }

        string term = query.Trim();
        string notesRoot = Path.GetFullPath(_paths.NotesDirectory);
        var results = new List<(DateTimeOffset LastWrite, KeywordSearchResultItem Item)>();
        if (!Directory.Exists(notesRoot))
        {
            return Array.Empty<KeywordSearchResultItem>();
        }

        foreach (string dir in Directory.EnumerateDirectories(notesRoot, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string month = Path.GetFileName(dir);
            if (!NotePathUtility.IsValidMonthName(month) || NotePathPolicy.HasLinkSegments(notesRoot, dir))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!file.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    || NotePathPolicy.HasLinkSegments(notesRoot, file))
                {
                    continue;
                }

                string fileName = Path.GetFileName(file);
                string relative;
                try
                {
                    relative = NotePathUtility.ToNotesRelativePath(notesRoot, file);
                }
                catch (NoteOperationException)
                {
                    continue;
                }

                var info = new FileInfo(file);
                byte[] bytes;
                try
                {
                    bytes = File.ReadAllBytes(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger?.Log(AppLogLevel.Warn, $"关键词搜索读取笔记失败：{file}：{ex.Message}");
                    continue;
                }

                string text = SafeFileWriter.DecodeUtf8Bytes(bytes);
                string title = Path.GetFileNameWithoutExtension(fileName);
                bool fileNameMatched = fileName.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || title.Contains(term, StringComparison.OrdinalIgnoreCase);
                int first = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                bool contentMatched = first >= 0;

                if (!fileNameMatched && !contentMatched)
                {
                    continue;
                }

                int lineHint = contentMatched ? 1 + text.AsSpan(0, first).Count('\n') : 1;
                string matchedText = contentMatched ? text.Substring(first, term.Length) : string.Empty;
                string snippet = contentMatched ? BuildSnippet(text, first, term.Length) : string.Empty;

                results.Add((new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero), new KeywordSearchResultItem(
                    Path.GetFullPath(file), relative, fileName, title, month,
                    fileNameMatched, contentMatched, contentMatched ? first : -1,
                    matchedText, lineHint, snippet)));
            }
        }

        return results
            .OrderByDescending(r => r.Item.Month, StringComparer.Ordinal)
            .ThenByDescending(r => r.LastWrite)
            .ThenBy(r => r.Item.FileName, StringComparer.OrdinalIgnoreCase)
            .Select(r => r.Item)
            .ToList();
    }

    private static string BuildSnippet(string text, int matchOffset, int matchLength)
    {
        const int before = 36;
        const int after = 64;
        int start = Math.Max(0, matchOffset - before);
        int end = Math.Min(text.Length, matchOffset + matchLength + after);
        string core = text.Substring(start, end - start).Replace("\r\n", " ").Replace('\n', ' ').Replace('\t', ' ');
        string prefix = start > 0 ? "…" : string.Empty;
        string suffix = end < text.Length ? "…" : string.Empty;
        return prefix + core + suffix;
    }
}
