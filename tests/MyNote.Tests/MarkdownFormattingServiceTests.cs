using Avalonia.Headless.XUnit;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class MarkdownFormattingServiceTests
{
    private static void AssertFormattedThenSingleUndo(
        string original,
        int selStart,
        int selLength,
        MarkdownFormatKind kind,
        string expectedText,
        int expectedCaret,
        int expectedSelectionLength,
        int headingLevel = 1)
    {
        var tab = new EditorTabViewModel("格式测试", original);
        tab.Document.UndoStack.ClearAll();
        tab.SyncSelection(selStart, selLength);
        Assert.False(tab.IsDirty);

        var service = new MarkdownFormattingService();
        service.Apply(tab, kind, headingLevel);

        Assert.Equal(expectedText, tab.Document.Text);
        Assert.True(tab.IsDirty, $"{kind} 后应标脏");
        Assert.Equal(tab.BaseTitle + "*", tab.Title);
        Assert.Equal(expectedCaret, tab.SelectionStart);
        Assert.Equal(expectedSelectionLength, tab.SelectionLength);
        Assert.True(tab.Document.UndoStack.CanUndo);

        Assert.True(tab.UndoOnce());
        Assert.Equal(original, tab.Document.Text);
        Assert.False(tab.UndoOnce(), "一次格式化应只占一个 Undo 组，第二次撤销不应还有未撤销单元");
    }

    [AvaloniaFact]
    public void Heading_H1H2H3_MultiLineAndReplaceOldLevel_AndNoSelection()
    {
        const string src = "# 旧一\n## 旧二\n### 旧三\n纯文本行";
        const string h1 = "# 旧一\n# 旧二\n# 旧三\n# 纯文本行";
        const string h2 = "## 旧一\n## 旧二\n## 旧三\n## 纯文本行";
        const string h3 = "### 旧一\n### 旧二\n### 旧三\n### 纯文本行";
        AssertFormattedThenSingleUndo(src, 0, src.Length, MarkdownFormatKind.Heading, h1, h1.Length, 0, 1);
        AssertFormattedThenSingleUndo(src, 0, src.Length, MarkdownFormatKind.Heading, h2, h2.Length, 0, 2);
        AssertFormattedThenSingleUndo(src, 0, src.Length, MarkdownFormatKind.Heading, h3, h3.Length, 0, 3);

        AssertFormattedThenSingleUndo("plain", 2, 0, MarkdownFormatKind.Heading, "# plain", 7, 0, 1);

        const string trailingNewlineSel = "a\nb\nc";
        const string trailExpected = "## a\n## b";
        AssertFormattedThenSingleUndo(trailingNewlineSel, 0, 4, MarkdownFormatKind.Heading,
            trailExpected + "\nc", trailExpected.Length, 0, 2);
    }

    [AvaloniaFact]
    public void Bold_Italic_Strike_InlineCode_SelectionAndEmpty_CaretAndUndo()
    {
        AssertFormattedThenSingleUndo("abcd", 1, 2, MarkdownFormatKind.Bold, "a**bc**d", 3, 2);
        AssertFormattedThenSingleUndo("ab", 1, 0, MarkdownFormatKind.Bold, "a****b", 3, 0);

        AssertFormattedThenSingleUndo("abcd", 1, 2, MarkdownFormatKind.Italic, "a*bc*d", 2, 2);
        AssertFormattedThenSingleUndo("ab", 1, 0, MarkdownFormatKind.Italic, "a**b", 2, 0);

        AssertFormattedThenSingleUndo("abcd", 1, 2, MarkdownFormatKind.Strikethrough, "a~~bc~~d", 3, 2);
        AssertFormattedThenSingleUndo("ab", 1, 0, MarkdownFormatKind.Strikethrough, "a~~~~b", 3, 0);

        AssertFormattedThenSingleUndo("abcd", 1, 2, MarkdownFormatKind.InlineCode, "a`bc`d", 2, 2);
        AssertFormattedThenSingleUndo("ab", 1, 0, MarkdownFormatKind.InlineCode, "a``b", 2, 0);
    }

    [AvaloniaFact]
    public void CodeBlock_MultiLineAndNoNewlineBoundaries_CaretAndUndo()
    {
        AssertFormattedThenSingleUndo("", 0, 0, MarkdownFormatKind.CodeBlock, "```\n\n```", 4, 0);

        const string src = "abcdef";
        AssertFormattedThenSingleUndo(src, 1, 2, MarkdownFormatKind.CodeBlock,
            "a\n```\nbc\n```\ndef", 6, 2);

        AssertFormattedThenSingleUndo("abc", 3, 0, MarkdownFormatKind.CodeBlock,
            "abc\n```\n\n```", 8, 0);

        AssertFormattedThenSingleUndo("first\nsecond\nthird", 0, 12, MarkdownFormatKind.CodeBlock,
            "```\nfirst\nsecond\n```\nthird", 4, 12);
    }

    [AvaloniaFact]
    public void Quote_UnorderedList_OrderedList_AllUniformPrefixOnEveryTargetLine()
    {
        AssertFormattedThenSingleUndo("l1\nl2\nl3", 0, 4, MarkdownFormatKind.Quote,
            "> l1\n> l2\nl3", 9, 0);
        AssertFormattedThenSingleUndo("l1\nl2\nl3", 4, 0, MarkdownFormatKind.Quote,
            "l1\n> l2\nl3", 7, 0);

        AssertFormattedThenSingleUndo("甲\n乙\n丙", 0, 5, MarkdownFormatKind.UnorderedList,
            "- 甲\n- 乙\n- 丙", "- 甲\n- 乙\n- 丙".Length, 0);
        AssertFormattedThenSingleUndo("甲\n乙\n丙", 0, 5, MarkdownFormatKind.OrderedList,
            "1. 甲\n1. 乙\n1. 丙", "1. 甲\n1. 乙\n1. 丙".Length, 0);

        AssertFormattedThenSingleUndo("", 0, 0, MarkdownFormatKind.OrderedList, "1. ", 3, 0);
    }

    [AvaloniaFact]
    public void HorizontalRule_StandaloneLine_BoundaryNewlines_CaretAndUndo()
    {
        AssertFormattedThenSingleUndo("abcd", 2, 0, MarkdownFormatKind.HorizontalRule,
            "ab\n---\ncd", 6, 0);
        AssertFormattedThenSingleUndo("abc", 0, 0, MarkdownFormatKind.HorizontalRule,
            "---\nabc", 3, 0);
        AssertFormattedThenSingleUndo("", 0, 0, MarkdownFormatKind.HorizontalRule,
            "---", 3, 0);
        AssertFormattedThenSingleUndo("a\nb", 2, 1, MarkdownFormatKind.HorizontalRule,
            "a\n---", 5, 0);
    }

    [AvaloniaFact]
    public void Link_SelectedTextAndPlaceholder_PlaceholderSelectionAndUndo()
    {
        AssertFormattedThenSingleUndo("正文", 0, 2, MarkdownFormatKind.Link,
            "[正文](链接地址)", 5, 4);
        var tab = new EditorTabViewModel("链接", "");
        tab.Document.UndoStack.ClearAll();
        new MarkdownFormattingService().Apply(tab, MarkdownFormatKind.Link);
        Assert.Equal("[链接文字](链接地址)", tab.Document.Text);
        Assert.Equal(1, tab.SelectionStart);
        Assert.Equal(4, tab.SelectionLength);
        Assert.Equal("链接文字", tab.Document.GetText(tab.SelectionStart, tab.SelectionLength));
        Assert.True(tab.IsDirty);
        Assert.True(tab.UndoOnce());
        Assert.Equal("", tab.Document.Text);
    }

    [AvaloniaFact]
    public async Task Formatting_WorksOnRealNoteTab_MarksDirtyWithoutWritingFile()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-fmt-disk");
        try
        {
            string dir = Path.Combine(root, "notes", "2026-12");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "fmt.md");
            byte[] initialBytes = System.Text.Encoding.UTF8.GetBytes("正文abc");
            await File.WriteAllBytesAsync(file, initialBytes);

            var tab = new EditorTabViewModel("fmt", "正文abc", file);
            tab.SyncSelection(2, 2);
            new MarkdownFormattingService().Apply(tab, MarkdownFormatKind.Bold);

            Assert.Equal("正文**ab**c", tab.Document.Text);
            Assert.True(tab.IsDirty);
            Assert.Equal(initialBytes, await File.ReadAllBytesAsync(file));
            Assert.True(tab.UndoOnce());
            Assert.Equal("正文abc", tab.Document.Text);
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }
}
