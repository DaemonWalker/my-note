using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Helpers;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Renderers.Html.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace MyNote.Services;

public interface IMarkdownPreviewHtmlRenderer
{
    string RenderBodyHtml(string markdownText, string sourceNoteDirectory, string? loopbackBaseUrl = null);
}

public sealed class MarkdownPreviewHtmlRenderer : IMarkdownPreviewHtmlRenderer
{
    public const string DefaultLoopbackBaseUrl = "http://127.0.0.1:0/";
    public static readonly IReadOnlySet<string> AllowedImageExtensions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp"
        };

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseTaskLists()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .UseAutoLinks()
        .UseFootnotes()
        .DisableHtml()
        .Build();

    private readonly string _notesDirectory;

    public MarkdownPreviewHtmlRenderer(string notesDirectory)
    {
        if (string.IsNullOrWhiteSpace(notesDirectory))
        {
            throw new ArgumentException("笔记根目录不能为空。", nameof(notesDirectory));
        }

        _notesDirectory = Path.GetFullPath(notesDirectory);
    }

    public string RenderBodyHtml(string markdownText, string sourceNoteDirectory, string? loopbackBaseUrl = null)
    {
        MarkdownDocument document = Markdown.Parse(markdownText ?? string.Empty, Pipeline);
        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        var renderer = new HtmlRenderer(writer);
        Pipeline.Setup(renderer);
        renderer.ObjectRenderers.ReplaceOrAdd<CodeBlockRenderer>(new PreviewCodeBlockRenderer());
        renderer.ObjectRenderers.ReplaceOrAdd<LinkInlineRenderer>(new PreviewLinkInlineRenderer(_notesDirectory, sourceNoteDirectory, loopbackBaseUrl));
        renderer.ObjectWriteBefore += (_, obj) =>
        {
            if (obj is Table) renderer.Write("<div class=\"table-scroll\">");
        };
        renderer.ObjectWriteAfter += (_, obj) =>
        {
            if (obj is Table) renderer.WriteLine("</div>");
        };

        renderer.Render(document);
        writer.Flush();
        return writer.ToString();
    }

    internal static bool IsPathInsideNotes(string notesDirectory, string candidateFullPath, out string notesRelativePath)
    {
        notesRelativePath = string.Empty;
        try
        {
            string notesFull = Path.GetFullPath(notesDirectory);
            string prefix = notesFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(candidateFullPath);
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            notesRelativePath = Path.GetRelativePath(notesFull, full).Replace('\\', '/');
            return notesRelativePath.Length > 0 && notesRelativePath != ".."
                && !notesRelativePath.StartsWith("../", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
    }

    public static string ComputeImageFingerprint(string? bodyHtml, string notesDirectory)
    {
        if (string.IsNullOrEmpty(bodyHtml) || string.IsNullOrWhiteSpace(notesDirectory))
        {
            return "0";
        }

        const string marker = "data-mynote-img=\"1\"";
        var builder = new StringBuilder();
        int search = 0;
        while (search < bodyHtml.Length)
        {
            int markerIndex = bodyHtml.IndexOf(marker, search, StringComparison.Ordinal);
            if (markerIndex < 0) break;
            search = markerIndex + marker.Length;

            int tagStart = bodyHtml.LastIndexOf("<img", markerIndex, StringComparison.Ordinal);
            if (tagStart < 0) continue;
            int srcIndex = bodyHtml.LastIndexOf("src=\"", markerIndex, StringComparison.Ordinal);
            if (srcIndex < tagStart || srcIndex < 0) continue;
            int valueStart = srcIndex + 5;
            int valueEnd = bodyHtml.IndexOf('"', valueStart);
            if (valueEnd <= valueStart) continue;

            string imgSrc = bodyHtml.Substring(valueStart, valueEnd - valueStart).Replace("&amp;", "&", StringComparison.Ordinal);
            if (Uri.TryCreate(imgSrc, UriKind.Absolute, out Uri? uri))
            {
                string? encodedPath = GetQueryValue(uri.Query, "src");
                if (encodedPath == null) continue;
                string decoded;
                try { decoded = Uri.UnescapeDataString(encodedPath); }
                catch (UriFormatException) { continue; }
                string fullPath = Path.GetFullPath(Path.Combine(notesDirectory, decoded.Replace('/', Path.DirectorySeparatorChar)));
                if (IsPathInsideNotes(notesDirectory, fullPath, out string rel))
                {
                    try
                    {
                        if (File.Exists(fullPath))
                        {
                            var info = new FileInfo(fullPath);
                            builder.Append(rel).Append(':').Append(info.LastWriteTimeUtc.Ticks).Append(':').Append(info.Length).Append(';');
                        }
                        else
                        {
                            builder.Append(rel).Append(":missing;");
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        builder.Append(rel).Append(":unavailable;");
                    }
                }
            }
        }

        if (builder.Length == 0) return "0";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash.AsSpan(0, 12));
    }

    internal static string? GetQueryValue(string query, string key)
    {
        if (string.IsNullOrEmpty(query)) return null;
        string body = query[0] == '?' ? query[1..] : query;
        foreach (string part in body.Split('&'))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string name;
            try { name = Uri.UnescapeDataString(part[..eq]); }
            catch (UriFormatException) { continue; }
            if (string.Equals(name, key, StringComparison.Ordinal))
            {
                return part[(eq + 1)..];
            }
        }

        return null;
    }

    private static bool IsSafeLanguageClass(string? language)
        => !string.IsNullOrEmpty(language) && language.Length <= 32 && language.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '+' or '#' or '.' or '-');

    private sealed class PreviewCodeBlockRenderer : MarkdownObjectRenderer<HtmlRenderer, CodeBlock>
    {
        protected override void Write(HtmlRenderer renderer, CodeBlock obj)
        {
            string label = "text";
            string languageClass = "language-text";
            if (obj is FencedCodeBlock fenced)
            {
                string info = (fenced.Info ?? string.Empty).Trim();
                if (info.Length > 0)
                {
                    int space = info.IndexOfAny([' ', '\t']);
                    string first = space >= 0 ? info[..space] : info;
                    if (first.Length > 0)
                    {
                        label = first.Length > 40 ? first[..40] : first;
                        if (IsSafeLanguageClass(first))
                        {
                            languageClass = "language-" + first;
                        }
                    }
                }
            }

            renderer.Write("<div class=\"code-block\"><div class=\"code-header\"><span class=\"code-lang\">")
                .WriteEscape(label)
                .Write("</span><button type=\"button\" class=\"copy-code\">复制代码</button></div><pre><code class=\"")
                .Write(languageClass)
                .Write("\">");
            renderer.WriteLeafRawLines(obj, true, true, false);
            renderer.WriteLine("</code></pre></div>");
        }
    }

    private sealed class PreviewLinkInlineRenderer : LinkInlineRenderer
    {
        private readonly string _notesDirectory;
        private readonly string _sourceNoteDirectory;
        private readonly string _imageBaseUrl;

        public PreviewLinkInlineRenderer(string notesDirectory, string sourceNoteDirectory, string? loopbackBaseUrl)
        {
            _notesDirectory = Path.GetFullPath(notesDirectory);
            _sourceNoteDirectory = Path.GetFullPath(sourceNoteDirectory);
            _imageBaseUrl = string.IsNullOrWhiteSpace(loopbackBaseUrl)
                ? DefaultLoopbackBaseUrl
                : loopbackBaseUrl.EndsWith('/') ? loopbackBaseUrl : loopbackBaseUrl + "/";
        }

        protected override void Write(HtmlRenderer renderer, LinkInline link)
        {
            if (!link.IsImage)
            {
                base.Write(renderer, link);
                return;
            }

            string alt = ExtractAltText(link);
            string rawUrl = (link.Url ?? string.Empty).Trim();
            string rawLower = rawUrl.ToLowerInvariant();

            if (rawLower.StartsWith("http://", StringComparison.Ordinal) || rawLower.StartsWith("https://", StringComparison.Ordinal)
                || rawUrl.StartsWith("//", StringComparison.Ordinal))
            {
                renderer.Write("<span class=\"image-placeholder\">[网络图片]");
                if (alt.Length > 0)
                {
                    renderer.Write(' ').WriteEscape(alt);
                }

                renderer.Write("</span>");
                return;
            }

            if (TryBuildLocalImageUrl(rawUrl, out string? imageUrl))
            {
                renderer.Write("<img src=\"").WriteEscapeUrl(imageUrl)
                    .Write("\" alt=\"").WriteEscape(alt).Write("\" loading=\"lazy\" data-mynote-img=\"1\" />");
                return;
            }

            renderer.Write("<span class=\"image-placeholder\">[图片无法加载或格式不支持]");
            if (alt.Length > 0)
            {
                renderer.Write(' ').WriteEscape(alt);
            }

            renderer.Write("</span>");
        }

        private bool TryBuildLocalImageUrl(string rawUrl, out string? imageUrl)
        {
            imageUrl = null;
            if (rawUrl.Length == 0 || rawUrl.IndexOfAny(['\0', ':']) >= 0)
            {
                return false;
            }

            string noFragment = StripSuffix(rawUrl, '#');
            string noQuery = StripSuffix(noFragment, '?');
            string decoded;
            try { decoded = Uri.UnescapeDataString(noQuery); }
            catch (UriFormatException) { return false; }
            if (decoded.Length == 0 || decoded.IndexOfAny(['\0', ':']) >= 0 || Path.IsPathRooted(decoded)
                || decoded.StartsWith('/') || decoded.StartsWith('\\'))
            {
                return false;
            }

            string candidate;
            try
            {
                candidate = Path.GetFullPath(Path.Combine(_sourceNoteDirectory, decoded.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }

            if (!IsPathInsideNotes(_notesDirectory, candidate, out string notesRelative)
                || !AllowedImageExtensions.Contains(Path.GetExtension(candidate)))
            {
                return false;
            }

            imageUrl = _imageBaseUrl + "image?src=" + Uri.EscapeDataString(notesRelative);
            return true;
        }

        private static string StripSuffix(string value, char separator)
        {
            int index = value.IndexOf(separator);
            return index >= 0 ? value[..index] : value;
        }

        private static string ExtractAltText(ContainerInline container)
        {
            var sb = new StringBuilder();
            AppendInlineText(container, sb, depth: 0);
            string result = sb.ToString().Trim();
            return result.Length > 500 ? result[..500] : result;
        }

        private static void AppendInlineText(Inline? inline, StringBuilder sb, int depth)
        {
            if (inline == null || depth > 16) return;
            for (Inline? current = inline; current != null; current = current.NextSibling)
            {
                switch (current)
                {
                    case LiteralInline literal:
                        sb.Append(literal.Content.ToString());
                        break;
                    case CodeInline code:
                        sb.Append(code.Content);
                        break;
                    case LineBreakInline:
                        sb.Append(' ');
                        break;
                    case ContainerInline childContainer:
                        AppendInlineText(childContainer.FirstChild, sb, depth + 1);
                        break;
                }
            }
        }
    }

}
