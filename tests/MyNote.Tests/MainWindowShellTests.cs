using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Media;
using Avalonia.Threading;
using MyNote.Infrastructure;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using AvaloniaEdit;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class MainWindowShellTests
{
    private static (MainWindow window, MainWindowViewModel vm, SettingsWindowService settingsService, string root) CreateWindow()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-shell-test");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var settingsStore = new SettingsStore(paths);
        var settingsService = new SettingsWindowService(() => new SettingsWindow());
        var clipboard = new AvaloniaClipboardService(() => null);
        var workspace = new WorkspaceViewModel(Path.Combine(paths.DataDirectory, "editor-smoke"), clipboard);
        var settingsVm = new SettingsViewModel(settingsStore);
        var vm = new MainWindowViewModel(workspace, settingsVm, settingsStore, settingsService, clipboard);

        var window = new MainWindow
        {
            DataContext = vm,
            Width = 1280,
            Height = 780
        };
        window.Show();
        return (window, vm, settingsService, root);
    }

    [AvaloniaFact]
    public async Task ActivityBar_SwitchesThreePanels_UpdatesHighlightAndChineseTitle_KeepsWorkspaceInstanceAndState()
    {
        var (window, vm, _, _) = CreateWindow();
        try
        {
            await TestVisualTreeExtensions.PumpUiAsync();

            Border activityBar = window.FindByName<Border>("ActivityBar");
            Border workspaceHost = window.FindByName<Border>("EditorWorkspaceHost");
            ItemsControl editorsControl = window.FindByName<ItemsControl>("EditorsItemsControl");
            List<TextEditor> editorsBefore = editorsControl.GetVisualDescendants().OfType<TextEditor>().ToList();

            Assert.Equal(48, activityBar.Bounds.Width, 1);
            Assert.Equal(2, editorsBefore.Count);

            // 精修暖纸主题覆盖 FluentTheme 关键 Brush
            Assert.Equal(Color.Parse("#FFFFFF"), Assert.IsType<SolidColorBrush>(window.FindByName<TextBox>("NotesSearchBox").Background).Color);
            Assert.Equal(Color.Parse("#EAE5D8"), Assert.IsType<SolidColorBrush>(window.FindByName<Button>("OpenSettingsButton").Background).Color);
            Assert.Equal(Color.Parse("#FAF8F2"), Assert.IsType<SolidColorBrush>(window.Background).Color);

            Button chatBtn = window.FindByName<Button>("ActivityChatButton");
            Button expansionBtn = window.FindByName<Button>("ActivityExpansionButton");
            Button notesBtn = window.FindByName<Button>("ActivityNotesButton");

            Assert.NotNull(chatBtn.Command);
            ClickButtonCenter(window, chatBtn);
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.Equal(1, vm.SelectedActivityIndex);
            Assert.True(vm.IsChatActive);
            Assert.False(vm.IsNotesActive);
            Assert.True(vm.IsChatPanelVisible);
            Assert.False(vm.IsNotesPanelVisible);
            Assert.Equal("AI 问答", vm.LeftPanelTitle);
            Assert.Equal("AI 问答", window.FindByName<TextBlock>("LeftPanelTitleText").Text);
            Assert.True(window.FindByName<StackPanel>("ChatPanel").IsVisible);
            Assert.False(window.FindByName<StackPanel>("NotesPanel").IsVisible);

            ClickButtonCenter(window, expansionBtn);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal("扩写", vm.LeftPanelTitle);
            Assert.True(vm.IsExpansionActive);
            Assert.True(window.FindByName<StackPanel>("ExpansionPanel").IsVisible);

            ClickButtonCenter(window, notesBtn);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal("笔记列表", vm.LeftPanelTitle);
            Assert.True(vm.IsNotesActive);

            // 常驻编辑器工作区实例与每个 TextEditor 实例均未重建
            Assert.Same(workspaceHost, window.FindByName<Border>("EditorWorkspaceHost"));
            List<TextEditor> editorsAfter = editorsControl.GetVisualDescendants().OfType<TextEditor>().ToList();
            Assert.Equal(editorsBefore.Count, editorsAfter.Count);
            for (int i = 0; i < editorsBefore.Count; i++)
            {
                Assert.Same(editorsBefore[i], editorsAfter[i]);
            }

            // 左侧输入状态跨切换保留
            TextBox notesSearch = window.FindByName<TextBox>("NotesSearchBox");
            notesSearch.Text = "WAL 索引查询";
            await TestVisualTreeExtensions.PumpUiAsync();
            vm.SelectChatCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            TextBox chatInput = window.FindByName<TextBox>("ChatInputBox");
            chatInput.Text = "问答草稿内容";
            await TestVisualTreeExtensions.PumpUiAsync();
            vm.SelectExpansionCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            window.FindByName<TextBox>("ExpansionInputBox").Text = "扩写草稿内容";
            vm.SelectNotesCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.Equal("WAL 索引查询", notesSearch.Text);
            Assert.Equal("WAL 索引查询", vm.NotesSearchInput);
            vm.SelectChatCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal("问答草稿内容", chatInput.Text);
            vm.SelectExpansionCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal("扩写草稿内容", window.FindByName<TextBox>("ExpansionInputBox").Text);

            // 默认尺寸下各列不重叠，缩放后工作区仍可用
            AssertLayoutHealthy(window, activityBar, workspaceHost);
            window.Width = 1024;
            window.Height = 640;
            await TestVisualTreeExtensions.PumpUiAsync();
            AssertLayoutHealthy(window, activityBar, workspaceHost);
            Assert.True(workspaceHost.Bounds.Width > 500);
        }
        finally
        {
            window.Close();
        }
    }

    private static void ClickButtonCenter(Window window, Button button)
    {
        Point point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)
            ?? new Point(20, 20);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static void AssertLayoutHealthy(Window window, Border activityBar, Border workspaceHost)
    {
        var notesPanelBorder = window.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Bounds.Left >= 47 && b.Bounds.Left < 50 && b.Bounds.Top < 50);
        Assert.NotNull(notesPanelBorder);
        Assert.True(activityBar.Bounds.Right <= notesPanelBorder!.Bounds.Left + 1.0);
        Assert.True(notesPanelBorder.Bounds.Right <= workspaceHost.Bounds.Left + 1.0);
        Assert.True(workspaceHost.Bounds.Width > 400);
        Assert.True(workspaceHost.Bounds.Height > 300);
        Assert.True(workspaceHost.Bounds.Bottom <= window.ClientSize.Height + 1.0);
    }

    [AvaloniaFact]
    public async Task SettingsButton_OpensAndFocusesSameUnifiedContainer()
    {
        var (window, vm, settingsService, root) = CreateWindow();
        try
        {
            await TestVisualTreeExtensions.PumpUiAsync();
            Button settingsBtn = window.FindByName<Button>("OpenSettingsButton");

            settingsBtn.Command!.Execute(settingsBtn.CommandParameter);
            await TestVisualTreeExtensions.PumpUiAsync();
            SettingsWindow? first = settingsService.CurrentInstance;
            Assert.NotNull(first);
            Assert.True(first!.IsVisible);
            Assert.Same(vm.Settings, first.DataContext);

            settingsBtn.Command.Execute(settingsBtn.CommandParameter);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Same(first, settingsService.CurrentInstance);
            Assert.Same(vm.Settings, settingsService.CurrentInstance!.DataContext);
            Assert.True(settingsService.CurrentInstance.IsVisible);

            // 在统一设置容器内保存一次，确认与 ISettingsStore 共用且写入 config/settings.json
            vm.Settings.TopKText = "8";
            vm.Settings.CustomModelDownloadBaseUrl = "https://model-mirror.example.com/root/";
            await vm.Settings.SaveSettingsCommand.ExecuteAsync(null);
            Assert.False(vm.Settings.SaveSettingsCommand.IsRunning);
            Assert.True(File.Exists(Path.Combine(root, "config", "settings.json")));

            first.Close();
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Null(settingsService.CurrentInstance);

            settingsBtn.Command.Execute(settingsBtn.CommandParameter);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.NotNull(settingsService.CurrentInstance);
            Assert.NotSame(first, settingsService.CurrentInstance);
        }
        finally
        {
            settingsService.CurrentInstance?.Close();
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task LeftPanel_ToggleViaButtonsAndCtrlB_CollapsesColumnAndRestores_KeepsWorkspaceAndEditors()
    {
        var (window, vm, _, _) = CreateWindow();
        try
        {
            await TestVisualTreeExtensions.PumpUiAsync();

            Grid columnsGrid = window.FindByName<Grid>("ShellColumnsGrid");
            Border activityBar = window.FindByName<Border>("ActivityBar");
            Border workspaceHost = window.FindByName<Border>("EditorWorkspaceHost");
            Border leftPanelBorder = window.FindByName<Border>("LeftPanelBorder");
            Button collapseBtn = window.FindByName<Button>("CollapseLeftPanelButton");
            Button toggleBtn = window.FindByName<Button>("ToggleLeftPanelButton");
            Button expandBtn = window.FindByName<Button>("ExpandLeftPanelButton");
            ItemsControl editorsControl = window.FindByName<ItemsControl>("EditorsItemsControl");
            List<TextEditor> editorsBefore = editorsControl.GetVisualDescendants().OfType<TextEditor>().ToList();
            TextBox notesSearch = window.FindByName<TextBox>("NotesSearchBox");
            notesSearch.Text = "侧栏收起前输入";
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.False(vm.IsLeftPanelCollapsed);
            Assert.True(vm.IsLeftPanelExpanded);
            Assert.Equal(292, columnsGrid.ColumnDefinitions[1].Width.Value);
            double workspaceWidthBefore = workspaceHost.Bounds.Width;
            Assert.False(expandBtn.IsVisible);

            // 左栏标题行收起按钮
            ClickButtonCenter(window, collapseBtn);
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.True(vm.IsLeftPanelCollapsed);
            Assert.False(vm.IsLeftPanelExpanded);
            Assert.Equal(0, columnsGrid.ColumnDefinitions[1].Width.Value);
            Assert.True(leftPanelBorder.Bounds.Width <= 0.5);
            Assert.Equal(48, activityBar.Bounds.Width, 1);
            Assert.True(workspaceHost.Bounds.Width >= workspaceWidthBefore + 290);
            Assert.True(expandBtn.IsVisible);
            Assert.True(window.FindByName<StackPanel>("NotesPanel").IsVisible);
            Assert.Equal("侧栏收起前输入", notesSearch.Text);

            // 活动栏底部展开按钮
            ClickButtonCenter(window, expandBtn);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.False(vm.IsLeftPanelCollapsed);
            Assert.Equal(292, columnsGrid.ColumnDefinitions[1].Width.Value);
            Assert.Equal(workspaceWidthBefore, workspaceHost.Bounds.Width, 1);
            Assert.False(expandBtn.IsVisible);

            // 编辑器顶栏常驻切换按钮
            ClickButtonCenter(window, toggleBtn);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(vm.IsLeftPanelCollapsed);
            Assert.Equal(0, columnsGrid.ColumnDefinitions[1].Width.Value);
            ClickButtonCenter(window, toggleBtn);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.False(vm.IsLeftPanelCollapsed);
            Assert.Equal(292, columnsGrid.ColumnDefinitions[1].Width.Value);

            // Ctrl+B 隧道快捷键往返
            window.KeyPress(Key.B, RawInputModifiers.Control, PhysicalKey.B, "b");
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(vm.IsLeftPanelCollapsed);
            Assert.Equal(0, columnsGrid.ColumnDefinitions[1].Width.Value);
            window.KeyPress(Key.B, RawInputModifiers.Control, PhysicalKey.B, "b");
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.False(vm.IsLeftPanelCollapsed);
            Assert.Equal(292, columnsGrid.ColumnDefinitions[1].Width.Value);

            Assert.Equal("侧栏收起前输入", notesSearch.Text);
            List<TextEditor> editorsAfter = editorsControl.GetVisualDescendants().OfType<TextEditor>().ToList();
            Assert.Equal(editorsBefore.Count, editorsAfter.Count);
            for (int i = 0; i < editorsBefore.Count; i++)
            {
                Assert.Same(editorsBefore[i], editorsAfter[i]);
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task TitleBar_CustomCaptionButtons_ToggleMaximize_AndSettingsUsesCustomChrome()
    {
        var (window, _, settingsService, _) = CreateWindow();
        SettingsWindow? settingsWindow = null;
        try
        {
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.Equal(WindowDecorations.BorderOnly, window.WindowDecorations);
            Button minBtn = window.FindByName<Button>("TitleBarMinimizeButton");
            Button maxBtn = window.FindByName<Button>("TitleBarMaximizeButton");
            Button closeBtn = window.FindByName<Button>("TitleBarCloseButton");
            Assert.Equal("最小化", Avalonia.Automation.AutomationProperties.GetName(minBtn));
            Assert.Equal("关闭", Avalonia.Automation.AutomationProperties.GetName(closeBtn));

            ClickButtonCenter(window, maxBtn);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal(WindowState.Maximized, window.WindowState);
            Assert.True(window.FindByName<Avalonia.Controls.Shapes.Path>("RestoreIcon").IsVisible);
            Assert.False(window.FindByName<Avalonia.Controls.Shapes.Path>("MaximizeIcon").IsVisible);

            ClickButtonCenter(window, maxBtn);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal(WindowState.Normal, window.WindowState);
            Assert.True(window.FindByName<Avalonia.Controls.Shapes.Path>("MaximizeIcon").IsVisible);

            settingsWindow = new SettingsWindow { DataContext = window.DataContext is MainWindowViewModel vm ? vm.Settings : null };
            settingsWindow.Show();
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal(WindowDecorations.BorderOnly, settingsWindow.WindowDecorations);
            Assert.NotNull(settingsWindow.FindByName<Button>("SettingsTitleBarMinimizeButton"));
            Assert.NotNull(settingsWindow.FindByName<Button>("SettingsTitleBarCloseButton"));
        }
        finally
        {
            settingsWindow?.Close();
            settingsService.CurrentInstance?.Close();
            window.Close();
        }
    }

}
