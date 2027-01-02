using MyNote.Infrastructure;

namespace MyNote.Services;

public enum MarkdownPreviewLinkKind
{
    ExternalHttp,
    LocalNote,
    CurrentNoteAnchor,
    UnsupportedExternal,
    InvalidLocal,
    Empty
}

public sealed record MarkdownPreviewLinkResolution(
    MarkdownPreviewLinkKind Kind,
    string? TargetFullPath = null,
    string? ExternalUrl = null,
    string DisplayLabel = "");

public static class MarkdownPreviewLinkResolver
{
    public static MarkdownPreviewLinkResolution Resolve(
        string notesDirectory,
        string sourceNoteFullPath,
        string? rawHref,
        string? displayLabel = null)
    {
        string label = string.IsNullOrWhiteSpace(displayLabel) ? (rawHref ?? string.Empty).Trim() : displayLabel.Trim();
        if (label.Length > 80) label = label[..80];

        if (string.IsNullOrWhiteSpace(rawHref))
        {
            return new MarkdownPreviewLinkResolution(MarkdownPreviewLinkKind.Empty, DisplayLabel: label);
        }

        string value = rawHref.Trim();
        if (value.StartsWith('#'))
        {
            return new MarkdownPreviewLinkResolution(MarkdownPreviewLinkKind.CurrentNoteAnchor, DisplayLabel: label);
        }

        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            return new MarkdownPreviewLinkResolution(MarkdownPreviewLinkKind.UnsupportedExternal, DisplayLabel: label);
        }

        int colonIndex = value.IndexOf(':');
        if (colonIndex > 0 && IsSchemeName(value.AsSpan(0, colonIndex)) && !(colonIndex == 1 && char.IsAsciiLetter(value[0])))
        {
            string scheme = value[..colonIndex];
            if ((string.Equals(scheme, "http", StringComparison.OrdinalIgnoreCase)
                || string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase))
                && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)
                && !string.IsNullOrEmpty(uri.Host))
            {
                return new MarkdownPreviewLinkResolution(MarkdownPreviewLinkKind.ExternalHttp, ExternalUrl: uri.AbsoluteUri, DisplayLabel: label);
            }

            return new MarkdownPreviewLinkResolution(MarkdownPreviewLinkKind.UnsupportedExternal, DisplayLabel: label);
        }

        string noFragment = StripAfter(value, '#');
        string noQuery = StripAfter(noFragment, '?');
        string decoded;
        try { decoded = Uri.UnescapeDataString(noQuery); }
        catch (UriFormatException)
        {
            return new MarkdownPreviewLinkResolution(MarkdownPreviewLinkKind.InvalidLocal, DisplayLabel: label);
        }

        if (decoded.Length == 0 || decoded.IndexOfAny(['\0', ':']) >= 0 || decoded.StartsWith("//", StringComparison.Ordinal))
        {
            return new MarkdownPreviewLinkResolution(MarkdownPreviewLinkKind.InvalidLocal, DisplayLabel: label);
        }

        string notesFull = Path.GetFullPath(notesDirectory);
        string relative = decoded.Replace('\\', '/');
        string baseDirectory;
        if (relative.StartsWith('/'))
        {
            relative = relative[1..];
            baseDirectory = notesFull;
        }
        else
        {
            baseDirectory = Path.GetDirectoryName(Path.GetFullPath(sourceNoteFullPath)) ?? notesFull;
        }

        if (relative.Length == 0 || Path.IsPathRooted(relative))
        {
            return new MarkdownPreviewLinkResolution(MarkdownPreviewLinkKind.InvalidLocal, DisplayLabel: label);
        }

        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(baseDirectory, relative));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new MarkdownPreviewLinkResolution(MarkdownPreviewLinkKind.InvalidLocal, DisplayLabel: label);
        }

        if (!MarkdownPreviewHtmlRenderer.IsPathInsideNotes(notesFull, candidate, out _)
            || NotePathPolicy.HasLinkSegments(notesFull, candidate)
            || !string.Equals(Path.GetExtension(candidate), ".md", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(candidate))
        {
            return new MarkdownPreviewLinkResolution(MarkdownPreviewLinkKind.InvalidLocal, DisplayLabel: label);
        }

        return new MarkdownPreviewLinkResolution(MarkdownPreviewLinkKind.LocalNote, TargetFullPath: candidate, DisplayLabel: label);
    }

    private static string StripAfter(string value, char marker)
    {
        int index = value.IndexOf(marker);
        return index >= 0 ? value[..index] : value;
    }

    private static bool IsSchemeName(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty || !char.IsAsciiLetter(span[0])) return false;
        for (int i = 1; i < span.Length; i++)
        {
            char c = span[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '+' && c != '-' && c != '.') return false;
        }

        return true;
    }
}
