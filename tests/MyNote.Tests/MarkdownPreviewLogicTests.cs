using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class MarkdownPreviewLogicTests
{
    private static string CreateNotesRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "mynote-md-logic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "2026-12"));
        return root;
    }

    private static string ExtractFirstLocalImageSrc(string html)
    {
        const string startToken = "<img src=\"";
        int s = html.IndexOf(startToken, StringComparison.Ordinal);
        Assert.True(s >= 0, "Expected an <img src> element in: " + html);
        int start = s + startToken.Length;
        int end = html.IndexOf('"', start);
        return html[start..end].Replace("&amp;", "&", StringComparison.Ordinal);
    }

    [Fact]
    public void Render_SupportsGfmElements_AndFootnotes_ButNotMathOrExtraEmphasisNoise()
    {
        string notes = CreateNotesRoot();
        var renderer = new MarkdownPreviewHtmlRenderer(notes);
        string md = """
            # 一级标题

            ## 二级标题

            ### H3 #### H4
            ###### H6

            **粗体** *斜体* ~~删除线~~ ^非上下标^ ~非下标~

            > 引用
            > > 嵌套引用

            1. 有序一
            2. 有序二

            - 无序一
            - [x] 已完成
            - [ ] 未完成

            ---

            `inline <code>`

            | 列 A | 列 B |
            |---|---:|
            | 单元格 | https://example.com/long/value |

            正文脚注[^fn1]

            [^fn1]: 脚注详细内容 **加粗**

            公式 $E=mc^2$ 与 $$\int_0^1 x dx$$ 原样
            """;

        string html = renderer.RenderBodyHtml(md, notes);
        Assert.Contains("<h1>一级标题</h1>", html);
        Assert.Contains("<h2>二级标题</h2>", html);
        Assert.Contains("<h6>H6</h6>", html);
        Assert.Contains("<strong>粗体</strong>", html);
        Assert.Contains("<em>斜体</em>", html);
        Assert.Contains("<del>删除线</del>", html);
        Assert.DoesNotContain("<sup>", html.Replace("<sup>1</sup>", "").Replace("<sup>1</sup>", ""));
        Assert.DoesNotContain("<sub>", html);
        Assert.DoesNotContain("<mark>", html);
        Assert.Contains("<blockquote>", html);
        Assert.Contains("<ol>", html);
        Assert.Contains("type=\"checkbox\"", html);
        Assert.Contains("disabled", html);
        Assert.Contains("<hr />", html);
        Assert.Contains("<code>", html);
        Assert.Contains("<div class=\"table-scroll\">", html);
        Assert.Contains("<table>", html);
        Assert.Contains("<div class=\"footnotes\">", html);
        Assert.Contains("脚注详细内容", html);
        Assert.Contains("class=\"footnote-ref\"", html);
        Assert.Contains("$E=mc^2$", html);
        Assert.Contains("$$", html);
        Assert.DoesNotContain("class=\"math", html);
    }

    [Fact]
    public void Render_DisablesRawHtml_AndEscapesMaliciousCodeInfoAndCodeContent()
    {
        string notes = CreateNotesRoot();
        var renderer = new MarkdownPreviewHtmlRenderer(notes);
        string md = """
            <script>alert(1)</script>
            <img src=x onerror=alert(1)>
            <style>body{display:none}</style>

            ```cs" onclick="evil()
            <tag a="1"> & "quote"
            ```

            ```mermaid
            graph TD; A-->B
            ```

            ```
            plain <block>
            ```

            ```weirdlang
            weird()
            ```
            """;

        string html = renderer.RenderBodyHtml(md, notes);
        Assert.DoesNotContain("<script>alert", html);
        Assert.DoesNotContain("<style>", html);
        Assert.DoesNotContain("<img src=x onerror", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.Contains("&lt;img src=x", html);

        Assert.Contains("<div class=\"code-block\">", html);
        Assert.Contains("<div class=\"code-header\">", html);
        Assert.Contains("<span class=\"code-lang\">", html);
        Assert.Contains("<button type=\"button\" class=\"copy-code\">复制代码</button>", html);
        Assert.Contains("class=\"language-text\"", html);
        Assert.DoesNotContain("onclick=", html);
        Assert.Contains("&lt;tag a=&quot;1&quot;&gt; &amp; &quot;quote&quot;", html);
        Assert.Contains("class=\"language-mermaid\"", html);
        Assert.DoesNotContain("<svg", html);
        Assert.Contains("plain &lt;block&gt;", html);
        Assert.Contains("class=\"language-weirdlang\"", html);
        Assert.Contains("<span class=\"code-lang\">text</span>", html);
    }

    [Fact]
    public void Render_Images_RespectsNetworkPlaceholderAndLocalWhitelistBoundary()
    {
        string root = Path.Combine(Path.GetTempPath(), "mynote-md-imgroot-" + Guid.NewGuid().ToString("N"));
        string notes = Path.Combine(root, "notes");
        string sourceDir = Path.Combine(notes, "2026-12");
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(Path.Combine(notes, "images"));
        File.WriteAllBytes(Path.Combine(notes, "images", "pic.png"), [1, 2, 3]);
        var renderer = new MarkdownPreviewHtmlRenderer(notes);

        string md = string.Join("\n\n", new[]
        {
            "![图A](images/../images/pic.png)",
            "![](../images/pic.png)",
            "![](..%2Fimages%2Fpic.png)",
            "![网](https://example.com/a.png)",
            "![网2](HTTP://example.com/b.jpg)",
            "![](https://example.com/empty-alt.png)",
            "![svg](ok.svg)",
            "![json](ok.json)",
            "![越界](../../config/secret.png)",
            "![盘符](C:/Windows/temp.png)",
            "![根斜杠](/images/pic.png)",
            "![协议](file:///C:/a.png)"
        });

        string html = renderer.RenderBodyHtml(md, sourceDir, "http://127.0.0.1:55555/tok/");
        Assert.Contains("src=\"http://127.0.0.1:55555/tok/image?src=", html);
        Assert.DoesNotContain("src=\"https://example.com", html);
        Assert.DoesNotContain("src=\"HTTP://", html);
        Assert.DoesNotContain("<img src=\"ok.svg", html);
        Assert.Contains("[网络图片] 网", html);
        Assert.Contains("<span class=\"image-placeholder\">[网络图片]</span>", html);
        Assert.Contains("[图片无法加载或格式不支持]", html);
        Assert.DoesNotContain(".svg\"", html);

        string src = ExtractFirstLocalImageSrc(html);
        Assert.StartsWith("http://127.0.0.1:55555/tok/image?src=", src);
        string encoded = MarkdownPreviewHtmlRenderer.GetQueryValue(new Uri(src).Query, "src")!;
        string notesRelative = Uri.UnescapeDataString(encoded);
        Assert.Equal("2026-12/images/pic.png", notesRelative);
    }

    [Fact]
    public void ComputeImageFingerprint_ChangesWhenImageFileChanges_NotWhenUnchanged()
    {
        string notes = CreateNotesRoot();
        string sourceDir = Path.Combine(notes, "2026-12");
        string imgPath = Path.Combine(sourceDir, "p.png");
        File.WriteAllBytes(imgPath, [10, 20, 30]);
        var renderer = new MarkdownPreviewHtmlRenderer(notes);
        string html = renderer.RenderBodyHtml("![a](p.png)", sourceDir, "http://127.0.0.1:50000/t/");

        string fp1 = MarkdownPreviewHtmlRenderer.ComputeImageFingerprint(html, notes);
        string fp1Again = MarkdownPreviewHtmlRenderer.ComputeImageFingerprint(html, notes);
        Assert.Equal(fp1, fp1Again);

        File.WriteAllBytes(imgPath, [10, 20, 30, 40, 50]);
        File.SetLastWriteTimeUtc(imgPath, DateTime.UtcNow.AddMinutes(5));
        string fp2 = MarkdownPreviewHtmlRenderer.ComputeImageFingerprint(html, notes);
        Assert.NotEqual(fp1, fp2);
    }

    [Fact]
    public void LinkResolver_HandlesRelativeNotesRootEncodingQueryAndAnchors()
    {
        string root = Path.Combine(Path.GetTempPath(), "mynote-md-links-" + Guid.NewGuid().ToString("N"));
        string notes = Path.Combine(root, "notes");
        Directory.CreateDirectory(Path.Combine(notes, "2026-12", "sub"));
        Directory.CreateDirectory(Path.Combine(notes, "2026-11"));
        string a = WriteNote(notes, "2026-12", "a.md");
        string b = WriteNote(notes, "2026-12", "同月 目标.md");
        string c = WriteNote(notes, "2026-11", "跨月.md");
        WriteNote(notes, "2026-12", Path.Combine("sub", "in.md"));

        Assert.Equal(b, MarkdownPreviewLinkResolver.Resolve(notes, a, "同月%20目标.md#标题").TargetFullPath);
        Assert.Equal(c, MarkdownPreviewLinkResolver.Resolve(notes, a, "../2026-11/跨月.md?x=2#h").TargetFullPath);
        Assert.Equal(c, MarkdownPreviewLinkResolver.Resolve(notes, a, "/2026-11/跨月.md").TargetFullPath);
        Assert.Equal(c, MarkdownPreviewLinkResolver.Resolve(notes, a, "..\\2026-11\\跨月.md").TargetFullPath);
        Assert.Equal(Path.Combine(notes, "2026-12", "sub", "in.md"),
            MarkdownPreviewLinkResolver.Resolve(notes, a, "./sub/in.md").TargetFullPath);

        Assert.Equal(MarkdownPreviewLinkKind.CurrentNoteAnchor,
            MarkdownPreviewLinkResolver.Resolve(notes, a, "#%E6%A0%87%E9%A2%98").Kind);

        var extMd = MarkdownPreviewLinkResolver.Resolve(notes, a, "https://example.com/doc.md#x");
        Assert.Equal(MarkdownPreviewLinkKind.ExternalHttp, extMd.Kind);
        Assert.Equal(MarkdownPreviewLinkKind.UnsupportedExternal, MarkdownPreviewLinkResolver.Resolve(notes, a, "mailto:a@b.com").Kind);
        Assert.Equal(MarkdownPreviewLinkKind.UnsupportedExternal, MarkdownPreviewLinkResolver.Resolve(notes, a, "javascript:alert(1)").Kind);
        Assert.Equal(MarkdownPreviewLinkKind.UnsupportedExternal, MarkdownPreviewLinkResolver.Resolve(notes, a, "//evil.example/x.md").Kind);

        foreach (string bad in new[]
        {
            "../../config/settings.json", "../../trash/old.md", "C:\\notes\\x.md", "/etc/passwd.md",
            "missing.md", "../notes-evil/x.md", "not-md.txt", "file:///C:/x.md"
        })
        {
            var r = MarkdownPreviewLinkResolver.Resolve(notes, a, bad);
            Assert.True(r.Kind is MarkdownPreviewLinkKind.InvalidLocal or MarkdownPreviewLinkKind.UnsupportedExternal, bad);
        }
    }

    private static string WriteNote(string notes, string month, string name)
    {
        string path = Path.Combine(notes, month, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "content");
        return path;
    }

    [Fact]
    public void BridgeParser_EnforcesWhitelistAndSizeLimits()
    {
        Assert.True(MarkdownPreviewBridgeMessageParser.TryParse("{\"type\":\"openLink\",\"href\":\"b.md\",\"label\":\"B\"}", out var link));
        Assert.Equal("b.md", link!.Href);

        Assert.True(MarkdownPreviewBridgeMessageParser.TryParse("{\"type\":\"copyCode\",\"code\":\"a<b\"}", out var code));
        Assert.Equal("a<b", code!.Code);

        Assert.True(MarkdownPreviewBridgeMessageParser.TryParse("{\"type\":\"shortcut\",\"action\":\"toggleLeftPanel\"}", out var sc));
        Assert.Equal("toggleLeftPanel", sc!.Action);

        Assert.False(MarkdownPreviewBridgeMessageParser.TryParse("{\"type\":\"shortcut\",\"action\":\"deleteAll\"}", out _));
        Assert.False(MarkdownPreviewBridgeMessageParser.TryParse("{\"type\":\"eval\",\"script\":\"x\"}", out _));
        Assert.False(MarkdownPreviewBridgeMessageParser.TryParse("not json", out _));
        Assert.False(MarkdownPreviewBridgeMessageParser.TryParse(new string('x', MarkdownPreviewBridgeMessageParser.MaxEnvelopeLength + 1), out _));
        string bigCode = "{\"type\":\"copyCode\",\"code\":\"" + new string('a', MarkdownPreviewBridgeMessageParser.MaxCodeLength + 1) + "\"}";
        Assert.False(MarkdownPreviewBridgeMessageParser.TryParse(bigCode, out _));
        Assert.False(MarkdownPreviewBridgeMessageParser.TryParse("{\"type\":\"scroll\",\"scrollTop\":\"NaN\"}", out _));
    }

    [Fact]
    public void ShortcutFilter_DeduplicatesRapidDuplicateEvents_AllowsLaterPress()
    {
        long now = 10_000;
        var filter = new MarkdownPreviewShortcutFilter(TimeSpan.FromMilliseconds(200), () => now);
        Assert.True(filter.ShouldDispatch("togglePreview"));
        now += 20;
        Assert.False(filter.ShouldDispatch("togglePreview"));
        Assert.True(filter.ShouldDispatch("save"));
        now += 50;
        Assert.False(filter.ShouldDispatch("save"));
        now += 200;
        Assert.True(filter.ShouldDispatch("togglePreview"));
    }
}
