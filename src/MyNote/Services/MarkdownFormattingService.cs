using System.Text;
using System.Text.RegularExpressions;

namespace MyNote.Services;

public enum MarkdownFormatKind
{
    Heading = 1,
    Bold = 2,
    Italic = 3,
    Strikethrough = 4,
    InlineCode = 5,
    CodeBlock = 6,
    Quote = 7,
    UnorderedList = 8,
    OrderedList = 9,
    HorizontalRule = 10,
    Link = 11
}

public sealed record MarkdownEditResult(
    int ReplaceStart,
    int ReplaceLength,
    string ReplacementText,
    int CaretOffset,
    int SelectionLength);

public sealed class MarkdownFormattingService
{
    private static readonly Regex HeadingPrefixRegex = new(@"^#{1,6} ", RegexOptions.Compiled);

    public MarkdownEditResult Apply(
        ViewModels.EditorTabViewModel tab,
        MarkdownFormatKind kind,
        int headingLevel = 1)
    {
        ArgumentNullException.ThrowIfNull(tab);
        tab.SyncSelectionFromView();
        MarkdownEditResult edit = ComputeEdit(
            tab.Document.Text,
            tab.SelectionStart,
            tab.SelectionLength,
            kind,
            headingLevel);

        var doc = tab.Document;
        doc.UndoStack.StartUndoGroup();
        try
        {
            doc.Replace(edit.ReplaceStart, edit.ReplaceLength, edit.ReplacementText);
        }
        finally
        {
            doc.UndoStack.EndUndoGroup();
        }

        tab.SelectRangeAndFocus(edit.CaretOffset, edit.SelectionLength);
        return edit;
    }

    public MarkdownEditResult ComputeEdit(
        string text,
        int selectionStart,
        int selectionLength,
        MarkdownFormatKind kind,
        int headingLevel = 1)
    {
        ArgumentNullException.ThrowIfNull(text);
        int start = Math.Clamp(selectionStart, 0, text.Length);
        int length = Math.Clamp(selectionLength, 0, text.Length - start);
        int end = start + length;
        string selected = text.Substring(start, length);

        return kind switch
        {
            MarkdownFormatKind.Heading => ComputeLinePrefixTransform(
                text, start, length, end,
                line =>
                {
                    string prefix = new string('#', NormalizeHeadingLevel(headingLevel)) + " ";
                    return HeadingPrefixRegex.IsMatch(line) ? HeadingPrefixRegex.Replace(line, prefix) : prefix + line;
                }),
            MarkdownFormatKind.Bold => ComputeWrap(start, length, selected, "**", "**"),
            MarkdownFormatKind.Italic => ComputeWrap(start, length, selected, "*", "*"),
            MarkdownFormatKind.Strikethrough => ComputeWrap(start, length, selected, "~~", "~~"),
            MarkdownFormatKind.InlineCode => ComputeWrap(start, length, selected, "`", "`"),
            MarkdownFormatKind.CodeBlock => ComputeCodeBlock(text, start, length, end, selected),
            MarkdownFormatKind.Quote => ComputeLinePrefixTransform(text, start, length, end, line => "> " + line),
            MarkdownFormatKind.UnorderedList => ComputeLinePrefixTransform(text, start, length, end, line => "- " + line),
            MarkdownFormatKind.OrderedList => ComputeLinePrefixTransform(text, start, length, end, line => "1. " + line),
            MarkdownFormatKind.HorizontalRule => ComputeHorizontalRule(text, start, length, end),
            MarkdownFormatKind.Link => ComputeLink(start, length, selected),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };
    }

    public static int NormalizeHeadingLevel(int headingLevel)
        => headingLevel is 2 or 3 ? headingLevel : 1;

    private static MarkdownEditResult ComputeWrap(int start, int length, string selected, string prefix, string suffix)
    {
        string replacement = prefix + selected + suffix;
        return new MarkdownEditResult(start, length, replacement, start + prefix.Length, selected.Length);
    }

    private static MarkdownEditResult ComputeCodeBlock(string text, int start, int length, int end, string selected)
    {
        string before = start > 0 && text[start - 1] != '\n' ? "\n" : string.Empty;
        string after = end < text.Length && text[end] != '\n' ? "\n" : string.Empty;
        string body = selected.Length == 0
            ? "\n"
            : selected.EndsWith('\n') ? selected : selected + "\n";
        string replacement = before + "```\n" + body + "```" + after;
        int innerStart = start + before.Length + 4;
        return new MarkdownEditResult(start, length, replacement, innerStart, selected.Length);
    }

    private static MarkdownEditResult ComputeHorizontalRule(string text, int start, int length, int end)
    {
        string before = start > 0 && text[start - 1] != '\n' ? "\n" : string.Empty;
        string after = end < text.Length && text[end] != '\n' ? "\n" : string.Empty;
        string replacement = before + "---" + after;
        int caretAfterRule = start + before.Length + 3;
        return new MarkdownEditResult(start, length, replacement, caretAfterRule, 0);
    }

    private static MarkdownEditResult ComputeLink(int start, int length, string selected)
    {
        string label = length > 0 ? selected : "链接文字";
        const string url = "链接地址";
        string replacement = $"[{label}]({url})";
        if (length == 0)
        {
            return new MarkdownEditResult(start, length, replacement, start + 1, label.Length);
        }

        int urlStart = start + label.Length + 3;
        return new MarkdownEditResult(start, length, replacement, urlStart, url.Length);
    }

    private static MarkdownEditResult ComputeLinePrefixTransform(
        string text,
        int start,
        int length,
        int end,
        Func<string, string> transform)
    {
        int startLineNumber = GetLineNumberAt(text, start);
        int endLineNumber = GetLineNumberAt(text, end);
        if (length > 0 && endLineNumber > startLineNumber && IsLineStartOffset(text, end, endLineNumber))
        {
            endLineNumber--;
        }

        if (endLineNumber < startLineNumber)
        {
            endLineNumber = startLineNumber;
        }

        int spanStart = GetLineStartOffset(text, startLineNumber);
        int spanEnd = GetLineEndOffset(text, endLineNumber);

        var sb = new StringBuilder();
        int lineStart = spanStart;
        for (int lineNumber = startLineNumber; lineNumber <= endLineNumber; lineNumber++)
        {
            int lineEnd = GetLineEndOffset(text, lineNumber);
            string lineText = text.Substring(lineStart, lineEnd - lineStart);
            sb.Append(transform(lineText));
            if (lineNumber < endLineNumber)
            {
                int nextLineStart = GetLineStartOffset(text, lineNumber + 1);
                sb.Append(text, lineEnd, nextLineStart - lineEnd);
                lineStart = nextLineStart;
            }
        }

        string replacement = sb.ToString();
        return new MarkdownEditResult(spanStart, spanEnd - spanStart, replacement, spanStart + replacement.Length, 0);
    }

    private static int GetLineNumberAt(string text, int offset)
    {
        int line = 1;
        int limit = Math.Clamp(offset, 0, text.Length);
        for (int i = 0; i < limit; i++)
        {
            if (text[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    private static bool IsLineStartOffset(string text, int offset, int lineNumber)
        => lineNumber > 1 && GetLineStartOffset(text, lineNumber) == offset;

    private static int GetLineStartOffset(string text, int lineNumber)
    {
        if (lineNumber <= 1)
        {
            return 0;
        }

        int currentLine = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                currentLine++;
                if (currentLine == lineNumber)
                {
                    return i + 1;
                }
            }
        }

        return text.Length;
    }

    private static int GetLineEndOffset(string text, int lineNumber)
    {
        int lineStart = GetLineStartOffset(text, lineNumber);
        int index = text.IndexOf('\n', lineStart);
        if (index < 0)
        {
            return text.Length;
        }

        return index > lineStart && text[index - 1] == '\r' ? index - 1 : index;
    }
}
