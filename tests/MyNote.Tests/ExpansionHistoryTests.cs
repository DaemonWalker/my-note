using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using MyNote.Models;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class ExpansionHistoryTests
{
    [AvaloniaFact]
    public async Task NewConversation_ArchivesPreviousSessionToHistory_AndLeavesActiveSlotEmpty()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();

        vm.InputPrompt = "第一个知识点：光合作用";
        await vm.SendAsync();
        vm.InputPrompt = "补充举例";
        await vm.SendAsync();
        Assert.Equal(4, vm.Messages.Count);

        await vm.NewConversationAsync();

        Assert.Empty(vm.Messages);
        ChatSessionData activeDb = await ctx.Store.LoadSessionAsync(ChatSessionIds.Expansion);
        Assert.Empty(activeDb.Messages);

        await vm.RefreshHistoryAsync();
        ExpansionHistoryItemViewModel item = Assert.Single(vm.HistoryItems);
        Assert.Contains("第一个知识点：光合作用", item.PreviewTitle);
        Assert.Contains("4 条消息", item.MetaText);
        Assert.StartsWith(ChatSessionIds.ExpansionHistoryPrefix, item.SessionId);

        ChatSessionData archived = await ctx.Store.LoadSessionAsync(item.SessionId);
        Assert.Equal(4, archived.Messages.Count);
        Assert.Equal("补充举例", archived.Messages[2].Content);
        Assert.True(vm.HasHistoryRecords);
    }

    [AvaloniaFact]
    public async Task OpenHistoryItem_RestoresSessionForFollowUp_WithoutDuplicatingRowsOnSwitchBack()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ctx.Dialogs.DefaultAnswer = true;
        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();

        vm.InputPrompt = "知识点甲";
        await vm.SendAsync();
        string activeBeforeNew = vm.CurrentSessionData.SessionId;
        Assert.Equal(ChatSessionIds.Expansion, activeBeforeNew);

        await vm.NewConversationAsync();
        await vm.RefreshHistoryAsync();
        string historyAId = Assert.Single(vm.HistoryItems).SessionId;

        vm.InputPrompt = "知识点乙";
        await vm.SendAsync();
        Assert.Equal(2, vm.Messages.Count);

        await vm.ToggleHistoryCommand.ExecuteAsync(null);
        Assert.True(vm.IsHistoryOpen);
        ExpansionHistoryItemViewModel itemA = Assert.Single(vm.HistoryItems, i => i.SessionId == historyAId);

        await vm.OpenHistoryItemAsync(itemA);
        Assert.False(vm.IsHistoryOpen);
        Assert.Equal(2, vm.Messages.Count);
        Assert.Equal("知识点甲", vm.Messages[0].Content);
        Assert.Equal(historyAId, itemA.SessionId);

        ChatSessionData activeDb = await ctx.Store.LoadSessionAsync(ChatSessionIds.Expansion);
        Assert.Equal(2, activeDb.Messages.Count);
        Assert.Equal("知识点甲", activeDb.Messages[0].Content);

        // 当前切过来的乙会话也已自动归档，历史里应有甲、乙两条
        await vm.RefreshHistoryAsync();
        Assert.Equal(2, vm.HistoryItems.Count);

        // 再次打开甲：未修改切换应原地更新原历史行，不新增重复记录
        ExpansionHistoryItemViewModel itemAAgain = Assert.Single(vm.HistoryItems, i => i.SessionId == historyAId);
        await vm.OpenHistoryItemAsync(itemAAgain);
        await vm.RefreshHistoryAsync();
        Assert.Equal(2, vm.HistoryItems.Count);

        // 恢复后继续追问，并持久化到当前激活会话
        vm.InputPrompt = "继续追问甲";
        await vm.SendAsync();
        Assert.Equal(4, vm.Messages.Count);
        Assert.Equal(4, (await ctx.Store.LoadSessionAsync(ChatSessionIds.Expansion)).Messages.Count);
        Assert.Equal(2, (await ctx.Store.LoadSessionAsync(historyAId)).Messages.Count);
    }

    [AvaloniaFact]
    public async Task History_PersistsAcrossVmRecreation_DeleteRespectsCancelAndRemovesOnlyTargetRow()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();

        ExpansionChatViewModel vm1 = ctx.NewExpansionVm();
        await vm1.InitializeAsync();
        vm1.InputPrompt = "需要持久化的历史";
        await vm1.SendAsync();
        await vm1.NewConversationAsync();
        await vm1.RefreshHistoryAsync();
        string historyId = Assert.Single(vm1.HistoryItems).SessionId;

        await ctx.Store.SaveSessionAsync(new ChatSessionData
        {
            SessionId = ChatSessionIds.Qa,
            Messages = new List<ChatMessageData>
            {
                new() { Id = "q1", SessionId = ChatSessionIds.Qa, Role = ChatRoles.User, Content = "问答保留", Sequence = 1 }
            }
        });

        ExpansionChatViewModel vm2 = ctx.NewExpansionVm();
        await vm2.InitializeAsync();
        await vm2.ToggleHistoryAsync();
        Assert.True(vm2.IsHistoryOpen);
        Assert.True(vm2.HasHistoryRecords);
        ExpansionHistoryItemViewModel item = Assert.Single(vm2.HistoryItems);

        ctx.Dialogs.DefaultAnswer = false;
        await vm2.DeleteHistoryItemAsync(item);
        Assert.Single(vm2.HistoryItems);

        ctx.Dialogs.DefaultAnswer = true;
        await vm2.DeleteHistoryItemAsync(item);
        Assert.Empty(vm2.HistoryItems);
        Assert.False(vm2.HasHistoryRecords);
        Assert.Empty((await ctx.Store.LoadSessionAsync(historyId)).Messages);
        Assert.Single((await ctx.Store.LoadSessionAsync(ChatSessionIds.Qa)).Messages);
    }

    [AvaloniaFact]
    public async Task MainWindow_HistoryButtonInExpansionHeader_AndCollapseButtonAtActivityBarBottom()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ctx.Dialogs.DefaultAnswer = true;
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
        try
        {
            await TestVisualTreeExtensions.PumpUiAsync();
            await vm.EnsureChatPanelsInitializedAsync();
            await TestVisualTreeExtensions.PumpUiAsync();

            Border activityBar = window.FindByName<Border>("ActivityBar");
            Border leftPanel = window.FindByName<Border>("LeftPanelBorder");
            Button collapseBtn = window.FindByName<Button>("CollapseLeftPanelButton");
            Button expandBtn = window.FindByName<Button>("ExpandLeftPanelButton");
            Button historyBtn = window.FindByName<Button>("ExpansionHistoryButton");
            TextBlock titleText = window.FindByName<TextBlock>("LeftPanelTitleText");

            // << 移到活动栏底部，与 >> 互斥同位
            Assert.Contains(collapseBtn.GetVisualAncestors(), a => ReferenceEquals(a, activityBar));
            Assert.DoesNotContain(collapseBtn.GetVisualAncestors(), a => ReferenceEquals(a, leftPanel));
            Assert.True(collapseBtn.IsVisible);
            Assert.False(expandBtn.IsVisible);
            double collapseBottomY = collapseBtn.TranslatePoint(new Point(0, collapseBtn.Bounds.Height), window)!.Value.Y;
            Assert.True(collapseBottomY > activityBar.Bounds.Height - 70);

            Click(collapseBtn);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(vm.IsLeftPanelCollapsed);
            Assert.False(collapseBtn.IsVisible);
            Assert.True(expandBtn.IsVisible);
            Click(expandBtn);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.False(vm.IsLeftPanelCollapsed);
            Assert.True(collapseBtn.IsVisible);

            // 扩写标题栏右侧历史按钮：仅在扩写 Tab 可见
            Assert.False(historyBtn.IsVisible);
            Assert.Contains(historyBtn.GetVisualAncestors(), a => a is Border { Name: "LeftPanelBorder" });
            vm.SelectExpansionCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(historyBtn.IsVisible);
            Assert.True(historyBtn.TranslatePoint(new Point(0, 0), titleText)!.Value.X > 0);
            Assert.True(window.FindByName<Border>("ExpansionHistoryPanel").IsVisible == false);

            // 先产生一条历史，再从标题栏按钮打开历史面板并点击条目恢复
            vm.ExpansionChat.InputPrompt = "界面测试历史条目";
            await vm.ExpansionChat.SendAsync();
            await vm.ExpansionChat.NewConversationAsync();
            Assert.Empty(vm.ExpansionChat.Messages);

            Click(historyBtn);
            for (int i = 0; i < 30 && vm.ExpansionChat.HistoryItems.Count == 0; i++)
            {
                await Task.Delay(20);
                await TestVisualTreeExtensions.PumpUiAsync();
            }
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(vm.ExpansionChat.IsHistoryOpen);
            Assert.True(window.FindByName<Border>("ExpansionHistoryPanel").IsEffectivelyVisible);
            Assert.False(window.FindByName<TextBox>("ExpansionInputBox").IsEffectivelyVisible);

            Button openBtn = window.FindByName<ItemsControl>("ExpansionHistoryItemsControl")
                .GetVisualDescendants().OfType<Button>()
                .First(b => Equals(AutomationProperties.GetAutomationId(b), "ExpansionHistoryOpenButton"));
            Click(openBtn);
            await WaitUntilAsync(() => !vm.ExpansionChat.IsHistoryOpen && vm.ExpansionChat.Messages.Count == 2);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.False(window.FindByName<Border>("ExpansionHistoryPanel").IsEffectivelyVisible);
            Assert.True(window.FindByName<TextBox>("ExpansionInputBox").IsEffectivelyVisible);
            Assert.Equal("界面测试历史条目", vm.ExpansionChat.Messages[0].Content);
        }
        finally
        {
            window.Close();
        }
    }

    private static void Click(Control control)
    {
        Window top = Assert.IsAssignableFrom<Window>(TopLevel.GetTopLevel(control));
        Point center = control.TranslatePoint(new Point(Math.Max(2, control.Bounds.Width / 2), Math.Max(2, control.Bounds.Height / 2)), top)
            ?? new Point(10, 10);
        top.MouseMove(center);
        top.MouseDown(center, MouseButton.Left);
        top.MouseUp(center, MouseButton.Left);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 80 && !condition(); i++)
        {
            await Task.Delay(20);
            await TestVisualTreeExtensions.PumpUiAsync();
        }
    }
}
