using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MyNote.Models;

namespace MyNote.Services;

public sealed partial class RuleAChunker
{
    public const int MergeMinTokens = 80;
    public const int MergeRejectTokens = 350;
    public const int MaxBodyTokens = 450;
    public const int MaxPrefixTokens = 50;

    private readonly BgeTextEncoder _encoder;

    public RuleAChunker(BgeTextEncoder encoder)
    {
        _encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
    }

    public IReadOnlyList<NoteChunk> ChunkFile(string filePath, string markdown)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string noteTitle = Path.GetFileNameWithoutExtension(filePath);
        return Chunk(noteTitle, markdown);
    }

    public IReadOnlyList<NoteChunk> Chunk(string noteTitle, string markdown)
    {
        ArgumentNullException.ThrowIfNull(noteTitle);
        ArgumentNullException.ThrowIfNull(markdown);

        List<ParsedBlock> blocks = ParseBlocks(markdown);
        var result = new List<NoteChunk>();

        int index = 0;
        while (index < blocks.Count)
        {
            int sectionId = blocks[index].SectionId;
            string headingPath = blocks[index].HeadingPath;
            var pieces = new List<(int Start, int End)>();

            while (index < blocks.Count && blocks[index].SectionId == sectionId)
            {
                pieces.AddRange(SplitLongUnit(markdown, blocks[index].Start, blocks[index].End));
                index++;
            }

            int pieceIndex = 0;
            while (pieceIndex < pieces.Count)
            {
                int groupStart = pieces[pieceIndex].Start;
                int groupEnd = pieces[pieceIndex].End;
                int currentTokens = _encoder.CountTokens(markdown.Substring(groupStart, groupEnd - groupStart));
                pieceIndex++;

                while (currentTokens < MergeMinTokens && pieceIndex < pieces.Count)
                {
                    int nextEnd = pieces[pieceIndex].End;
                    int mergedTokens = _encoder.CountTokens(markdown.Substring(groupStart, nextEnd - groupStart));
                    if (mergedTokens > MergeRejectTokens)
                    {
                        break;
                    }

                    groupEnd = nextEnd;
                    currentTokens = mergedTokens;
                    pieceIndex++;
                }

                AddChunk(result, markdown, noteTitle, headingPath, groupStart, groupEnd);
            }
        }

        return result;
    }

    public BgeModelInput BuildChunkModelInput(NoteChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        return _encoder.EncodeDocument(chunk.EmbeddingInput);
    }

    private void AddChunk(
        List<NoteChunk> output,
        string markdown,
        string noteTitle,
        string headingPath,
        int start,
        int end)
    {
        TrimBounds(markdown, ref start, ref end);
        if (start >= end)
        {
            return;
        }

        string text = markdown.Substring(start, end - start);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        string fullPrefix = string.IsNullOrEmpty(headingPath)
            ? noteTitle
            : $"{noteTitle}\n{headingPath}";
        string prefix = _encoder.CountTokens(fullPrefix) > MaxPrefixTokens
            ? _encoder.TruncateToTokenCount(fullPrefix, MaxPrefixTokens, out _).TrimEnd()
            : fullPrefix;

        while (prefix.Length > 0 && _encoder.CountTokens(prefix) > MaxPrefixTokens)
        {
            int newLength = prefix.Length - 1;
            if (newLength > 0 && char.IsLowSurrogate(prefix[newLength]) && char.IsHighSurrogate(prefix[newLength - 1]))
            {
                newLength--;
            }

            prefix = prefix[..newLength].TrimEnd();
        }

        byte[] hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        output.Add(new NoteChunk
        {
            Text = text,
            StartOffset = start,
            EndOffset = end,
            HeadingPath = headingPath,
            ContentHash = Convert.ToHexString(hashBytes).ToLowerInvariant(),
            EmbeddingPrefix = prefix,
            EmbeddingInput = $"{prefix}\n{text}"
        });
    }

    private List<(int Start, int End)> SplitLongUnit(string markdown, int unitStart, int unitEnd)
    {
        TrimBounds(markdown, ref unitStart, ref unitEnd);
        var result = new List<(int Start, int End)>();
        int pos = unitStart;

        while (pos < unitEnd)
        {
            int s = pos;
            while (s < unitEnd && char.IsWhiteSpace(markdown[s]))
            {
                s++;
            }

            int e = unitEnd;
            while (e > s && char.IsWhiteSpace(markdown[e - 1]))
            {
                e--;
            }

            if (s >= e)
            {
                break;
            }

            string remaining = markdown.Substring(s, e - s);
            if (_encoder.CountTokens(remaining) <= MaxBodyTokens)
            {
                result.Add((s, e));
                pos = e;
                break;
            }

            bool splitAtBoundary = false;
            foreach (int candidate in FindNaturalBoundaries(markdown, s, e))
            {
                int be = candidate;
                while (be > s && char.IsWhiteSpace(markdown[be - 1]))
                {
                    be--;
                }

                if (be <= s)
                {
                    continue;
                }

                if (_encoder.CountTokens(markdown.Substring(s, be - s)) <= MaxBodyTokens)
                {
                    result.Add((s, be));
                    pos = candidate;
                    splitAtBoundary = true;
                    break;
                }
            }

            if (splitAtBoundary)
            {
                continue;
            }

            _encoder.TruncateToTokenCount(remaining, MaxBodyTokens, out int charsConsumed);
            if (charsConsumed <= 0)
            {
                throw new InvalidOperationException($"正文硬截断 charsConsumed={charsConsumed}，原段偏移 {s} 处无法推进。");
            }

            int rawEnd = Math.Min(s + charsConsumed, e);
            int he = rawEnd;
            while (he > s && char.IsWhiteSpace(markdown[he - 1]))
            {
                he--;
            }

            if (he > s)
            {
                result.Add((s, he));
            }

            pos = rawEnd > pos ? rawEnd : s + 1;
        }

        return result;
    }

    private static List<int> FindNaturalBoundaries(string markdown, int start, int end)
    {
        var set = new SortedSet<int>();
        for (int i = start; i < end; i++)
        {
            char c = markdown[i];
            if (c is '。' or '！' or '？' or '；' or ';' or '!' or '?')
            {
                set.Add(i + 1);
            }
            else if (c == '.' && (i + 1 == end || char.IsWhiteSpace(markdown[i + 1])))
            {
                set.Add(i + 1);
            }
            else if (c == '\n')
            {
                set.Add(i + 1);
            }

            if (i == start || markdown[i - 1] == '\n')
            {
                int j = i;
                int spaces = 0;
                while (j < end && markdown[j] == ' ' && spaces < 3)
                {
                    j++;
                    spaces++;
                }

                if (j + 1 < end && (markdown[j] is '-' or '*' or '+') && markdown[j + 1] == ' ')
                {
                    set.Add(i);
                }
                else if (j < end && char.IsDigit(markdown[j]))
                {
                    while (j < end && char.IsDigit(markdown[j]))
                    {
                        j++;
                    }

                    if (j + 1 < end && markdown[j] == '.' && markdown[j + 1] == ' ')
                    {
                        set.Add(i);
                    }
                }
            }
        }

        return set.OrderByDescending(x => x).ToList();
    }

    private List<ParsedBlock> ParseBlocks(string markdown)
    {
        var blocks = new List<ParsedBlock>();
        var levels = new string?[7];
        string currentHeadingPath = string.Empty;
        int sectionId = 0;
        bool inFence = false;
        char fenceChar = '\0';
        int fenceLength = 0;

        int paraStart = -1;
        int paraEnd = -1;

        void FlushParagraph()
        {
            if (paraStart >= 0 && paraEnd > paraStart)
            {
                int s = paraStart;
                int e = paraEnd;
                TrimBounds(markdown, ref s, ref e);
                if (s < e)
                {
                    blocks.Add(new ParsedBlock(s, e, currentHeadingPath, sectionId));
                }
            }

            paraStart = -1;
            paraEnd = -1;
        }

        void AppendLineToParagraph(int trimmedStart, int trimmedEnd)
        {
            if (trimmedStart >= trimmedEnd)
            {
                return;
            }

            if (paraStart < 0)
            {
                paraStart = trimmedStart;
            }

            paraEnd = trimmedEnd;
        }

        int position = 0;
        while (position < markdown.Length)
        {
            int newlineIndex = markdown.IndexOf('\n', position);
            int lineEndExclusive = newlineIndex >= 0 ? newlineIndex : markdown.Length;
            int nextPosition = newlineIndex >= 0 ? newlineIndex + 1 : markdown.Length;

            string lineForMatch = markdown.Substring(position, lineEndExclusive - position).TrimEnd('\r');
            int ts = position;
            int te = lineEndExclusive;
            while (ts < lineEndExclusive && char.IsWhiteSpace(markdown[ts]))
            {
                ts++;
            }

            while (te > ts && char.IsWhiteSpace(markdown[te - 1]))
            {
                te--;
            }

            bool isFenceMarker = TryParseFenceMarker(lineForMatch, out char markerChar, out int markerLength, out bool onlyMarkerAndSpace);
            if (!inFence && isFenceMarker)
            {
                AppendLineToParagraph(ts, te);
                inFence = true;
                fenceChar = markerChar;
                fenceLength = markerLength;
                position = nextPosition;
                continue;
            }

            if (inFence)
            {
                AppendLineToParagraph(ts, te);
                if (isFenceMarker && markerChar == fenceChar && markerLength >= fenceLength && onlyMarkerAndSpace)
                {
                    inFence = false;
                }

                position = nextPosition;
                continue;
            }

            Match headingMatch = AtxHeadingRegex().Match(lineForMatch);
            if (headingMatch.Success)
            {
                FlushParagraph();
                int level = headingMatch.Groups[1].Value.Length;
                string title = headingMatch.Groups[2].Success ? headingMatch.Groups[2].Value : string.Empty;
                title = ClosingHashSequenceRegex().Replace(title, string.Empty).Trim();
                levels[level] = title;
                for (int deeper = level + 1; deeper <= 6; deeper++)
                {
                    levels[deeper] = null;
                }

                currentHeadingPath = string.Join(" > ", levels.Skip(1).Where(v => v != null).Select(v => v!));
                sectionId++;
                position = nextPosition;
                continue;
            }

            if (ts < te)
            {
                AppendLineToParagraph(ts, te);
            }
            else
            {
                FlushParagraph();
            }

            position = nextPosition;
        }

        FlushParagraph();
        return blocks;
    }

    private static bool TryParseFenceMarker(string line, out char markerChar, out int markerLength, out bool onlyMarkerAndSpace)
    {
        markerChar = '\0';
        markerLength = 0;
        onlyMarkerAndSpace = false;

        int i = 0;
        int spaces = 0;
        while (i < line.Length && line[i] == ' ' && spaces < 3)
        {
            i++;
            spaces++;
        }

        if (i >= line.Length || (line[i] != '`' && line[i] != '~'))
        {
            return false;
        }

        char c = line[i];
        int runStart = i;
        while (i < line.Length && line[i] == c)
        {
            i++;
        }

        int run = i - runStart;
        if (run < 3)
        {
            return false;
        }

        markerChar = c;
        markerLength = run;
        onlyMarkerAndSpace = line.AsSpan(i).IndexOfAnyExcept(' ', '\t') < 0;
        return true;
    }

    private static void TrimBounds(string markdown, ref int start, ref int end)
    {
        while (start < end && char.IsWhiteSpace(markdown[start]))
        {
            start++;
        }

        while (end > start && char.IsWhiteSpace(markdown[end - 1]))
        {
            end--;
        }
    }

    private sealed record ParsedBlock(int Start, int End, string HeadingPath, int SectionId);

    [GeneratedRegex("^ {0,3}(#{1,6})(?:[ \\t]+(.*))?$", RegexOptions.Compiled)]
    private static partial Regex AtxHeadingRegex();

    [GeneratedRegex("(?:[ \\t]+#+)?[ \\t]*$", RegexOptions.Compiled)]
    private static partial Regex ClosingHashSequenceRegex();
}
