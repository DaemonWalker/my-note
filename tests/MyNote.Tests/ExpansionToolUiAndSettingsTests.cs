using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class ExpansionToolUiAndSettingsTests
{
    private static async Task PumpUntilAsync(Func<bool> condition, int timeoutMs = 6000, Func<string>? diagnostic = null)
    {
        int elapsed = 0;
        while (!condition() && elapsed < timeoutMs)
        {
            await TestVisualTreeExtensions.PumpUiAsync(20);
            elapsed += 20;
        }
        Assert.True(condition(), "等待 Headless UI 条件超时 " + (diagnostic?.Invoke() ?? string.Empty));
    }

    private static void Click(Control control)
    {
        TopLevel top = TopLevel.GetTopLevel(control)!;
        Point center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), top) ?? new Point(10, 10);
        top.MouseMove(center);
        top.MouseDown(center, MouseButton.Left);
        top.MouseUp(center, MouseButton.Left);
    }

    [AvaloniaFact]
    public async Task AskUserCardUi_320pxPanel_NoOverflow_SubmitButtonAndOptionsAccessible_ReceiptLinksWork()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Json("""{"choices":[{"message":{"content":null,"tool_calls":[{"id":"ui_q1","type":"function","function":{"name":"ask_user","arguments":"{\"questions\":[{\"id\":\"q1\",\"question\":\"希望采用哪种修改方向并且文字很长以便测试换行？\",\"selectionMode\":\"single\",\"options\":[{\"id\":\"a\",\"label\":\"方案甲\",\"recommended\":true},{\"id\":\"b\",\"label\":\"方案乙\"}],\"allowCustomInput\":true}]}"}}]}}]}""");

        using var ctx = await M5TestContext.CreateAsync();
        using var client = new ChatClient();
        await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);

        string noteBody = "前文。\n\n需要扩写的原句。\n\n后文。";
        string full = await ctx.WriteNoteOnDiskAsync("UI工具笔记", noteBody);
        EditorTabViewModel tab = (await ctx.Workspace.OpenNoteAsync(full))!;
        int s = noteBody.IndexOf("需要扩写的原句。", StringComparison.Ordinal);

        var expansion = ctx.NewExpansionVm(chatClient: client);
        var mainVm = new MainWindowViewModel(
            ctx.Workspace,
            new SettingsViewModel(ctx.SettingsStore),
            ctx.SettingsStore,
            new SettingsWindowService(() => new SettingsWindow()),
            ctx.Clipboard,
            qaChat: ctx.NewQaVm(),
            expansionChat: expansion);
        mainVm.LeftPanelWidth = 320;

        var window = new MainWindow { DataContext = mainVm, Width = 1280, Height = 780 };
        window.Show();
        try
        {
            await TestVisualTreeExtensions.PumpUiAsync();
            await mainVm.EnsureChatPanelsInitializedAsync();
            mainVm.SelectExpansionCommand.Execute(null);
            tab.SelectRangeAndFocus(s, "需要扩写的原句。".Length);
            ctx.Workspace.NotifyEditorFocused(tab);
            expansion.QuoteCurrentSelection();
            Assert.True(expansion.HasDraftQuoteCard);
            Assert.True(expansion.CurrentSessionData.HasSourceSelection || expansion.HasDraftQuoteCard);
            expansion.InputPrompt = "先问再改";
            await expansion.SendAsync();
            await TestVisualTreeExtensions.PumpUiAsync(50);
            window.UpdateLayout();

            // 窄栏宽度约束为 320 后卡片不横向溢出
            var cardBorders = window.GetVisualDescendants().OfType<Border>()
                .Where(b => Equals(AutomationProperties.GetAutomationId(b), "AskUserCard") && b.IsEffectivelyVisible)
                .ToList();
            Assert.Single(cardBorders);
            Border cardBorder = cardBorders[0];
            Assert.True(cardBorder.Bounds.Width <= 310, $"卡片宽 {cardBorder.Bounds.Width} 超出 320 侧栏内边距");

            List<RadioButton> radios = cardBorder.GetVisualDescendants().OfType<RadioButton>().Where(r => r.IsEffectivelyVisible).ToList();
            Assert.Equal(2, radios.Count);
            Assert.StartsWith("方案甲（推荐）", AutomationProperties.GetName(radios[0]));
            Assert.StartsWith("AskUserOption_", AutomationProperties.GetAutomationId(radios[0]) ?? string.Empty);

            Button submit = cardBorder.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(AutomationProperties.GetName(b), "AskUserSubmitButton"));
            Assert.True(submit.IsEffectivelyVisible);
            Assert.True(submit.IsEnabled);

            int nextIndex = 0;
            server.Handler = _ => nextIndex++ switch
            {
                0 => RawHttpResponse.Json("""{"choices":[{"message":{"content":null,"tool_calls":[{"id":"ui_e2","type":"function","function":{"name":"apply_edit","arguments":"{\"summary\":\"替换选区\",\"edits\":[{\"mode\":\"replace\",\"anchor\":\"需要扩写的原句。\",\"content\":\"UI 工具写入的新句。\"}]}"}}]}}]}"""),
                _ => RawHttpResponse.Json("""{"choices":[{"message":{"content":"已完成写入。"}}]}""")
            };

            submit.BringIntoView();
            await TestVisualTreeExtensions.PumpUiAsync(50);
            window.UpdateLayout();
            Click(submit);
            await PumpUntilAsync(() => !expansion.IsGenerating && tab.IsDirty, 6000,
                () => $"req={server.Requests.Count} err={expansion.ErrorText} notice={expansion.NoticeText} msgs={expansion.Messages.Count} cardCollapsed={cardBorder.IsEffectivelyVisible}");

            Assert.Contains("UI 工具写入的新句。", tab.Document.Text);
            Assert.DoesNotContain("UI 工具写入的新句。", await File.ReadAllTextAsync(full));
            Assert.Contains("需要扩写的原句。", await File.ReadAllTextAsync(full));

            var receiptBorders = window.GetVisualDescendants().OfType<Border>()
                .Where(b => Equals(AutomationProperties.GetAutomationId(b), "ApplyReceiptCard") && b.IsEffectivelyVisible).ToList();
            Assert.Single(receiptBorders);
            Border receiptBorder = receiptBorders[0];
            Button viewLink = receiptBorder.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(AutomationProperties.GetName(b), "查看改动"));
            Button undoLink = receiptBorder.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(AutomationProperties.GetName(b), "撤销本次修改"));
            Assert.True(undoLink.IsEnabled);

            Click(viewLink);
            await TestVisualTreeExtensions.PumpUiAsync(30);
            Assert.True(receiptBorder.GetVisualDescendants().OfType<TextBlock>()
                .First(t => Equals(AutomationProperties.GetAutomationId(t), "ApplyReceiptDetailsText")).IsEffectivelyVisible);

            Click(undoLink);
            await PumpUntilAsync(() => !tab.Document.Text.Contains("UI 工具写入的新句。"));
            Assert.Contains("需要扩写的原句。", tab.Document.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SettingsToolLoopUi_DefaultTabAndNamesUnchanged_SavesToSameSettingsStore()
    {
        using var ctx = await M5TestContext.CreateAsync();
        var vm = new SettingsViewModel(ctx.SettingsStore);
        Assert.Equal("2", vm.ExpansionToolFailureRetryLimitText);
        Assert.Equal("8", vm.ExpansionToolMaxStepsText);
        Assert.Equal("8000", vm.ExpansionTurnOutputTokenBudgetText);

        vm.ExpansionToolFailureRetryLimitText = "9"; // 超范围钳制到 2
        vm.ExpansionToolMaxStepsText = "99";         // 超范围钳制到 50
        vm.ExpansionTurnOutputTokenBudgetText = "1200";
        await vm.SaveSettingsCommand.ExecuteAsync(null);
        Assert.StartsWith("设置已原子保存", vm.SaveStatusText);

        using var store2 = new SettingsStore(ctx.Paths.SettingsFile);
        AppSettings loaded = await store2.LoadAsync();
        Assert.Equal(2, loaded.ExpansionToolFailureRetryLimit);
        Assert.Equal(50, loaded.ExpansionToolMaxSteps);
        Assert.Equal(1200, loaded.ExpansionTurnOutputTokenBudget);

        var window = new SettingsWindow { DataContext = vm, Width = 1000, Height = 720 };
        window.Show();
        try
        {
            await TestVisualTreeExtensions.PumpUiAsync();
            TabControl tabs = window.FindByName<TabControl>("SettingsTabControl");
            Assert.Equal(0, vm.SelectedSettingsTabIndex);
            List<string> headers = tabs.Items.OfType<TabItem>().Select(t => (string)t.Header!).ToList();
            Assert.Equal(new[] { "检索设置", "本地模型与下载", "API 方案" }, headers);
            Assert.True(window.FindByName<TextBox>("ExpansionToolMaxStepsBox").IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public async Task AppSettings_LoadClampsInvalidPersistedToolBudgets_WithoutMarkingCorrupted()
    {
        string root = Path.Combine(Path.GetTempPath(), "mynote-cfg-clamp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureDirectories();
            await File.WriteAllTextAsync(paths.SettingsFile,
                "{\"TopK\":5,\"ExpansionToolFailureRetryLimit\":-3,\"ExpansionToolMaxSteps\":0,\"ExpansionTurnOutputTokenBudget\":999999}");
            using var store = new SettingsStore(paths);
            AppSettings loaded = await store.LoadAsync();
            Assert.False(store.IsCorrupted);
            Assert.Equal(0, loaded.ExpansionToolFailureRetryLimit);
            Assert.Equal(1, loaded.ExpansionToolMaxSteps);
            Assert.Equal(200000, loaded.ExpansionTurnOutputTokenBudget);
            Assert.True(File.Exists(paths.SettingsFile));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }
}
