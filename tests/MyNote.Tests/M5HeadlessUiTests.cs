using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class M5HeadlessUiTests
{
    private static async Task<(MainWindow Window, MainWindowViewModel Vm, M5TestContext Ctx)> CreateUiAsync(M5TestContext ctx)
    {
        var vm = new MainWindowViewModel(
            ctx.Workspace,
            new SettingsViewModel(ctx.SettingsStore),
            ctx.SettingsStore,
            new SettingsWindowService(() => new SettingsWindow()),
            ctx.Clipboard,
            qaChat: ctx.NewQaVm(),
            expansionChat: ctx.NewExpansionVm());

        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 780 };
        window.Show();
        await TestVisualTreeExtensions.PumpUiAsync();
        await vm.EnsureChatPanelsInitializedAsync();
        await TestVisualTreeExtensions.PumpUiAsync();
        return (window, vm, ctx);
    }

    private static void Click(Control control)
    {
        TopLevel top = TopLevel.GetTopLevel(control)!;
        Point center = control.TranslatePoint(new Point(Math.Max(2, control.Bounds.Width / 2), Math.Max(2, control.Bounds.Height / 2)), top)
            ?? new Point(10, 10);
        top.MouseMove(center);
        top.MouseDown(center, MouseButton.Left);
        top.MouseUp(center, MouseButton.Left);
    }

    private static List<Button> ButtonsInside(Control root)
        => root.GetVisualDescendants().OfType<Button>().ToList();

    [AvaloniaFact]
    public async Task QaBubble_StrictTwoButtons_UsesSelectableTextBlock_AndInputSwitchesToStopGeneration()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ctx.Chat.Handler = async (_, _, _, onDelta, ct) =>
        {
            onDelta?.Invoke("**加粗原文** 与 `code` 第一块");
            await Task.Delay(Timeout.Infinite, ct);
            return new ChatResult();
        };

        var (window, vm, _) = await CreateUiAsync(ctx);
        try
        {
            vm.SelectChatCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(window.FindByName<StackPanel>("ChatPanel").IsVisible);

            TextBox input = window.FindByName<TextBox>("ChatInputBox");
            input.Text = "请输出Markdown原文";
            await TestVisualTreeExtensions.PumpUiAsync();
            Button sendBtn = window.FindByName<Button>("QaSendButton");
            Button stopBtn = window.FindByName<Button>("QaStopButton");
            Assert.True(sendBtn.IsVisible);
            Assert.False(stopBtn.IsVisible);

            _ = vm.QaChat.SendAsync();
            await TestVisualTreeExtensions.PumpUiAsync(50);

            Assert.True(vm.QaChat.IsGenerating);
            Assert.False(sendBtn.IsVisible);
            Assert.True(stopBtn.IsVisible);
            Assert.Equal("停止生成", stopBtn.Content);
            Assert.False(window.FindByName<Button>("QaClearChatButton").IsEnabled);

            List<Border> bubbles = window.GetVisualDescendants().OfType<Border>()
                .Where(b => b.Name == "QaAssistantBubbleBorder" && b.IsEffectivelyVisible
                    && b.DataContext is ChatMessageItemViewModel { IsAssistant: true }).ToList();
            Assert.Single(bubbles);
            List<Button> btns = ButtonsInside(bubbles[0]);
            Assert.Equal(2, btns.Count);
            Assert.Equal(new[] { "复制", "重新生成" }, btns.Select(AutomationProperties.GetName).ToArray());
            Assert.True(btns[0].IsEnabled); // 复制可用
            Assert.False(btns[1].IsEnabled); // 生成中重新生成禁用

            // 生成中 重新生成 与 编辑 命令 CanExecute 禁用
            ChatMessageItemViewModel? existingAi = vm.QaChat.Messages.FirstOrDefault(m => m.IsAssistant);
            Assert.NotNull(existingAi);
            Assert.False(existingAi!.RegenerateCommand.CanExecute(null));

            // SelectableTextBlock 纯文本原样显示
            SelectableTextBlock bubbleText = bubbles[0].GetVisualDescendants().OfType<SelectableTextBlock>().First();
            Assert.Contains("**加粗原文**", bubbleText.Text);

            stopBtn.Command!.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync(80);
            Assert.False(vm.QaChat.IsGenerating);
            Assert.True(sendBtn.IsVisible);
            Assert.False(stopBtn.IsVisible);
            // 停止后部分文本保留且 IsStopped 标记独立
            Assert.Equal("**加粗原文** 与 `code` 第一块", vm.QaChat.Messages.Last().Model.Content);
            Assert.True(vm.QaChat.Messages.Last().Model.IsStopped);
            Assert.Contains(bubbles[0].GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "已停止" && t.IsVisible);
        }
        finally
        {
            await vm.QaChat.ShutdownAsync();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task QaBubble_CopyAndRegenerateButtons_WorkViaUi_AndSelectableTextBlockMouseDragCopiesExactSubstring()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(new ChatResult
        {
            Content = "前缀**加粗原文**后缀`反引号`尾部",
            IsStream = true
        });

        var (window, vm, _) = await CreateUiAsync(ctx);
        try
        {
            vm.SelectChatCommand.Execute(null);
            window.FindByName<TextBox>("ChatInputBox").Text = "问题一";
            await TestVisualTreeExtensions.PumpUiAsync();
            Click(window.FindByName<Button>("QaSendButton"));
            await WaitUntilAsync(() => vm.QaChat.Messages.Count == 2 && !vm.QaChat.IsGenerating);
            await TestVisualTreeExtensions.PumpUiAsync();

            Border bubble = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "QaAssistantBubbleBorder" && b.IsEffectivelyVisible && b.DataContext is ChatMessageItemViewModel { IsAssistant: true });
            List<Button> btns = ButtonsInside(bubble);
            Assert.Equal(2, btns.Count);
            Assert.Equal("复制", AutomationProperties.GetName(btns[0]));

            // 复制按钮 -> 剪贴板精确 Content
            btns[0].Command!.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync(50);
            Assert.True(ctx.Clipboard.LastText == "前缀**加粗原文**后缀`反引号`尾部",
                $"复制结果={ctx.Clipboard.LastText}，btns0.DataContext={((Control)btns[0]).DataContext?.GetType().Name}，bubble.DataContext={(bubble.DataContext as ChatMessageItemViewModel)?.Model.Role}/{(bubble.DataContext is ChatMessageItemViewModel bvm ? bvm.Content : null)}，Messages={string.Join("|", vm.QaChat.Messages.Select(m => m.Model.Role + ":" + m.Content))}");

            // 鼠标拖拽部分划选 SelectableTextBlock -> Copy() 得精确原始子串
            SelectableTextBlock textBlock = bubble.GetVisualDescendants().OfType<SelectableTextBlock>().First();
            Assert.True(textBlock.Bounds.Height > 10, $"文本块高度异常={textBlock.Bounds.Height}，宽度={textBlock.Bounds.Width}");
            Point startPt = textBlock.TranslatePoint(new Point(10, 14), window) ?? new Point(40, 40);
            Point endPt = textBlock.TranslatePoint(new Point(140, 14), window) ?? new Point(180, 40);
            window.MouseMove(startPt);
            window.MouseDown(startPt, MouseButton.Left);
            window.MouseMove(endPt, RawInputModifiers.LeftMouseButton);
            window.MouseUp(endPt, MouseButton.Left, RawInputModifiers.LeftMouseButton);
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.True(textBlock.SelectionEnd > textBlock.SelectionStart);
            string rawBlockText = textBlock.Text ?? string.Empty;
            Assert.Equal(rawBlockText.Substring(textBlock.SelectionStart, textBlock.SelectionEnd - textBlock.SelectionStart), textBlock.SelectedText);
            TopLevel top = TopLevel.GetTopLevel(textBlock)!;
            var clipboard = top.Clipboard ?? throw new InvalidOperationException("剪贴板不可用");
            textBlock.Copy();
            string? clip = await clipboard.TryGetTextAsync();
            Assert.Equal(textBlock.SelectedText, clip);
            Assert.Contains("**" + "加粗原文" + "**", textBlock.Text); // 未渲染 Markdown

            // 重新生成按钮 -> 不重复插 user
            btns[1].Command!.Execute(null);
            await WaitUntilAsync(() => ctx.Chat.CallCount == 2 && !vm.QaChat.IsGenerating);
            Assert.Equal(2, vm.QaChat.Messages.Count);
            Assert.Single(vm.QaChat.Messages, m => m.IsUser);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ExpansionBubble_HasNoLegacyFourButtons_UsesSelectableTextBlock_AndQaKeepsTwoButtons()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();

        var (window, vm, _) = await CreateUiAsync(ctx);
        try
        {
            vm.SelectExpansionCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();

            window.FindByName<TextBox>("ExpansionInputBox").Text = "纯输入首轮知识点";
            await TestVisualTreeExtensions.PumpUiAsync();
            Click(window.FindByName<Button>("ExpansionSendButton"));
            await WaitUntilAsync(() => vm.ExpansionChat.Messages.Count == 2 && !vm.ExpansionChat.IsGenerating);
            await TestVisualTreeExtensions.PumpUiAsync();

            Border bubble = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "ExpansionAssistantBubbleBorder" && b.IsEffectivelyVisible && b.DataContext is ChatMessageItemViewModel { IsAssistant: true });
            List<Button> btns = ButtonsInside(bubble);
            Assert.Empty(btns);
            SelectableTextBlock textBlock = bubble.GetVisualDescendants().OfType<SelectableTextBlock>().Single();
            Assert.Equal("默认AI回复0", textBlock.Text);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => Equals(AutomationProperties.GetName(b), "插入到光标后"));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => Equals(AutomationProperties.GetName(b), "插入到原文后"));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => Equals(AutomationProperties.GetName(b), "替换选中内容"));

            // 引用按钮：有历史禁用 + 提示显示
            Button quoteBtn = window.FindByName<Button>("QuoteCurrentSelectionButton");
            Assert.False(quoteBtn.IsEnabled);
            Assert.True(window.FindByName<TextBlock>("ExpansionQuoteDisabledHint").IsVisible);
            Assert.Contains("请先点击顶部‘新对话’", window.FindByName<TextBlock>("ExpansionQuoteDisabledHint").Text);

            // 打开笔记选区 -> 顶部新对话 -> 引用选区发送 -> 同样无四按钮
            string full = await ctx.WriteNoteOnDiskAsync("UI源笔记", "一段知识点原文，足够长度用于引用。");
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(full))!;
            tab.SelectRangeAndFocus(0, 8);
            tab.SyncSelection(0, 8);

            Button newChatBtn = window.FindByName<Button>("ExpansionNewChatButton");
            Assert.True(newChatBtn.IsEnabled);
            Click(newChatBtn);
            await WaitUntilAsync(() => vm.ExpansionChat.Messages.Count == 0);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(quoteBtn.IsEnabled);

            Click(quoteBtn);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(window.FindByName<Border>("DraftQuoteCard").IsVisible);
            window.FindByName<TextBox>("ExpansionInputBox").Text = "请扩写";
            await TestVisualTreeExtensions.PumpUiAsync();
            Click(window.FindByName<Button>("ExpansionSendButton"));
            await WaitUntilAsync(() => vm.ExpansionChat.Messages.Count == 2 && !vm.ExpansionChat.IsGenerating);
            await TestVisualTreeExtensions.PumpUiAsync();

            Border bubble2 = window.GetVisualDescendants().OfType<Border>().Last(b => b.Name == "ExpansionAssistantBubbleBorder" && b.IsEffectivelyVisible && b.DataContext is ChatMessageItemViewModel { IsAssistant: true });
            Assert.Empty(ButtonsInside(bubble2));

            // 用户气泡引用卡与 Content 分开显示
            TextBlock quoteLabel = window.GetVisualDescendants().OfType<TextBlock>()
                .First(t => t.Text != null && t.Text.StartsWith("引用自："));
            Assert.Contains("UI源笔记.md", quoteLabel.Text);

            // 问答两按钮保持不变
            vm.SelectChatCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            vm.QaChat.InputPrompt = "问一个问题";
            await vm.QaChat.SendAsync();
            await TestVisualTreeExtensions.PumpUiAsync();
            Border qaBubble = window.GetVisualDescendants().OfType<Border>().First(b => b.Name == "QaAssistantBubbleBorder" && b.IsEffectivelyVisible);
            Assert.Equal(new[] { "复制", "重新生成" }, ButtonsInside(qaBubble).Select(AutomationProperties.GetName).ToArray());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ExpansionLongDraftQuote_ScrollsInsideCard_AndKeepsInputAndSendVisible()
    {
        using var ctx = await M5TestContext.CreateAsync();
        var (window, vm, _) = await CreateUiAsync(ctx);
        try
        {
            vm.SelectExpansionCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();

            string longText = string.Join("\n", Enumerable.Range(1, 120).Select(i => $"第 {i} 段：这是一段需要被引用扩写的较长知识点内容，用于验证滚动区域。"));
            string full = await ctx.WriteNoteOnDiskAsync("长引用源笔记", longText);
            EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(full))!;
            tab.SelectRangeAndFocus(0, longText.Length);
            tab.SyncSelection(0, longText.Length);
            vm.SelectExpansionCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync(30);

            Button quoteButton = window.FindByName<Button>("QuoteCurrentSelectionButton");
            Assert.True(quoteButton.IsEffectivelyVisible && quoteButton.IsEnabled);
            Click(quoteButton);
            await TestVisualTreeExtensions.PumpUiAsync(50);
            window.UpdateLayout();

            Assert.True(vm.ExpansionChat.HasDraftQuoteCard);
            Border card = window.FindByName<Border>("DraftQuoteCard");
            ScrollViewer quoteScroll = window.FindByName<ScrollViewer>("DraftQuoteTextScrollViewer");
            Assert.True(card.IsEffectivelyVisible);
            Assert.True(quoteScroll.Extent.Height > quoteScroll.Viewport.Height,
                $"引用区应可滚动：Extent={quoteScroll.Extent.Height}，Viewport={quoteScroll.Viewport.Height}");
            Assert.True(quoteScroll.Bounds.Height <= 141, $"引用滚动区高度超限：{quoteScroll.Bounds.Height}");
            Assert.True(card.Bounds.Height < 300, $"引用卡总高度超限：{card.Bounds.Height}");

            TextBox input = window.FindByName<TextBox>("ExpansionInputBox");
            Button send = window.FindByName<Button>("ExpansionSendButton");
            Point inputBottom = input.TranslatePoint(new Point(0, input.Bounds.Height), window) ?? default;
            Point sendBottom = send.TranslatePoint(new Point(0, send.Bounds.Height), window) ?? default;
            Assert.True(inputBottom.Y <= window.ClientSize.Height, $"输入框底部超出窗口：{inputBottom.Y} > {window.ClientSize.Height}");
            Assert.True(sendBottom.Y <= window.ClientSize.Height, $"发送按钮底部超出窗口：{sendBottom.Y} > {window.ClientSize.Height}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task QaUserInlineEdit_AndRegenerate_ViaHeadlessButtons_TruncateCorrectly()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ctx.Chat.Handler = (i, _, _, _, _) => Task.FromResult(new ChatResult { Content = "A" + (i + 1), IsStream = true });

        var (window, vm, _) = await CreateUiAsync(ctx);
        try
        {
            vm.SelectChatCommand.Execute(null);
            for (int i = 1; i <= 2; i++)
            {
                vm.QaChat.InputPrompt = "U" + i;
                await vm.QaChat.SendAsync();
            }

            await TestVisualTreeExtensions.PumpUiAsync();
            Button editBtn = window.GetVisualDescendants().OfType<Button>()
                .First(b => Equals(AutomationProperties.GetName(b), "编辑") && b.IsVisible);
            Click(editBtn);
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.True(vm.QaChat.Messages[0].IsEditing);
            TextBox editBox = window.GetVisualDescendants().OfType<TextBox>()
                .First(t => t.Name == null && Equals(t.Text, "U1") && t.IsVisible);
            editBox.Text = "U1-UI改后";
            await TestVisualTreeExtensions.PumpUiAsync();
            Button confirm = window.GetVisualDescendants().OfType<Button>()
                .First(b => Equals(b.Content, "确认") && b.IsVisible);
            Click(confirm);
            await WaitUntilAsync(() => ctx.Chat.CallCount == 3 && !vm.QaChat.IsGenerating);

            Assert.Equal(2, vm.QaChat.Messages.Count); // 编辑首轮 U1 -> 删除其后 A1/U2/A2，生成新回复
            Assert.Equal("U1-UI改后", vm.QaChat.Messages[0].Model.Content);
            Assert.DoesNotContain(vm.QaChat.Messages, m => m.Model.Content == "U2");
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        int waited = 0;
        while (!condition() && waited < timeoutMs)
        {
            await TestVisualTreeExtensions.PumpUiAsync(20);
            waited += 20;
        }

        Assert.True(condition(), "Headless UI 等待条件超时");
    }
}
