using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class SelectableTextBlockMouseTests
{
    [AvaloniaFact]
    public async Task SelectableTextBlock_MouseDragSelectsSubstring_AndCopyPutsExactMarkdownOnClipboard()
    {
        string markdown = "前缀文字 **保留星号原文** 后缀文字";
        var block = new SelectableTextBlock
        {
            Text = markdown,
            FontSize = 20,
            Width = 500,
            Background = Brushes.Beige
        };
        var window = new Window { Width = 600, Height = 200, Content = block };
        window.Show();
        await TestVisualTreeExtensions.PumpUiAsync();

        // 找到 "保留星号原文" 的大致坐标：整块文本通过 TextBlock 渲染，先验证划选与坐标相关
        Point start = block.TranslatePoint(new Point(12, 14), window) ?? new Point(40, 40);
        Point end = block.TranslatePoint(new Point(140, 14), window) ?? new Point(150, 40);
        window.MouseMove(start);
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        window.MouseUp(end, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        await TestVisualTreeExtensions.PumpUiAsync();

        // 记录鼠标划选是否产生了部分选区；同时校验复制结果与 SelectedText 严格一致
        Assert.True(block.SelectionEnd > block.SelectionStart,
            $"鼠标拖拽未产生选区（SelectionStart={block.SelectionStart}, SelectionEnd={block.SelectionEnd}），SelectedText='{block.SelectedText}'");
        Assert.Equal(markdown.Substring(block.SelectionStart, block.SelectionEnd - block.SelectionStart), block.SelectedText);

        TopLevel? top = TopLevel.GetTopLevel(block);
        Assert.NotNull(top);
        Assert.NotNull(top.Clipboard);
        block.Copy();
        string? clip = await top.Clipboard!.TryGetTextAsync();
        Assert.Equal(block.SelectedText, clip);

        window.Close();
    }
}
