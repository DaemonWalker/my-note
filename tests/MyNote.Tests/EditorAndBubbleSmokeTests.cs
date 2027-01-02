using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class EditorAndBubbleSmokeTests
{
    private static async Task<(MainWindow Window, MainWindowViewModel Vm, List<TextEditor> Editors)> ShowWorkspaceAsync(string root)
    {
        var settingsStore = new MyNote.Services.SettingsStore(Path.Combine(root, "config", "settings.json"));
        await settingsStore.LoadAsync();
        var settingsService = new MyNote.Views.SettingsWindowService(() => new SettingsWindow());
        MainWindow? windowRef = null;
        var workspace = new WorkspaceViewModel(
            Path.Combine(root, "data", "editor-smoke"),
            new MyNote.Services.AvaloniaClipboardService(() => windowRef?.Clipboard));

        var vm = new MainWindowViewModel(workspace, new SettingsViewModel(settingsStore), settingsStore, settingsService);
        var window = new MainWindow { DataContext = vm, Width = 1280, Height = 780 };;
        windowRef = window;
        window.Show();
        await TestVisualTreeExtensions.PumpUiAsync();

        ItemsControl editorsControl = window.FindByName<ItemsControl>("EditorsItemsControl");
        List<TextEditor> editors = editorsControl.GetVisualDescendants().OfType<TextEditor>().ToList();
        Assert.Equal(2, editors.Count);
        return (window, vm, editors);
    }

    [AvaloniaFact]
    public async Task Item1_Utf8Text_LoadsIntoDocumentText_AndWritesBackUtf8WithoutBom()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-item1");
        string sourceFile = Path.Combine(root, "utf8-source.md");
        string original = "# UTF-8 标题\n\n中文正文与 emoji 🚀，以及 **粗体** 标记。\n第二行 `code`。\n";
        await File.WriteAllTextAsync(sourceFile, original, new UTF8Encoding(false));

        string loaded = await File.ReadAllTextAsync(sourceFile, Encoding.UTF8);
        var tab = new EditorTabViewModel("UTF8测试", loaded, Path.Combine(root, "saved", "copy.md"));
        tab.Document.Text = original;

        // 修改后写回
        tab.SyncSelection(0, 0);
        tab.ReplaceSelectionInSingleUndo("【首行修改】");
        Assert.True(tab.IsDirty);

        bool saved = await tab.SaveAsync();
        Assert.True(saved);
        Assert.False(tab.IsDirty);
        Assert.Equal(1, tab.SaveCount);

        byte[] bytes = await File.ReadAllBytesAsync(tab.FilePath!);
        Assert.True(bytes.Length >= 3);
        Assert.False(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "不应写入 UTF-8 BOM");
        string written = Encoding.UTF8.GetString(bytes);
        Assert.Equal(tab.Document.Text, written);
        Assert.StartsWith("【首行修改】", written);
    }

    [AvaloniaFact]
    public async Task Item2_DocumentTextChanged_DrivesIsDirtyAndStar_AndSaveClearsStar()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-item2");
        var tab = new EditorTabViewModel("笔记A", "初始内容", Path.Combine(root, "note-a.md"));
        Assert.False(tab.IsDirty);
        Assert.Equal("笔记A", tab.Title);

        int textChangedCount = 0;
        tab.Document.TextChanged += (_, _) => textChangedCount++;

        tab.Document.Insert(tab.Document.TextLength, "新增内容");
        Assert.True(textChangedCount >= 1);
        Assert.True(tab.IsDirty);
        Assert.Equal("笔记A*", tab.Title);

        await tab.SaveAsync();
        Assert.False(tab.IsDirty);
        Assert.Equal("笔记A", tab.Title);
    }

    [AvaloniaFact]
    public async Task Item3_ActiveEditor_And_SelectionStartLength_ExposeCorrectRange()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-item3");
        var (window, vm, editors) = await ShowWorkspaceAsync(root);
        try
        {
            vm.Workspace.SelectTab(vm.Workspace.Tabs[1]);
            await TestVisualTreeExtensions.PumpUiAsync();

            EditorTabViewModel activeTab = Assert.IsType<EditorTabViewModel>(vm.Workspace.GetActiveEditorTab());
            Assert.Same(vm.Workspace.Tabs[1], activeTab);
            TextEditor activeEditor = editors[1];
            Assert.True(activeEditor.IsEffectivelyVisible);
            Assert.False(editors[0].IsEffectivelyVisible);

            activeEditor.Select(3, 5);
            activeTab.SyncSelection(activeEditor.SelectionStart, activeEditor.SelectionLength);

            Assert.Equal(3, activeEditor.SelectionStart);
            Assert.Equal(5, activeEditor.SelectionLength);
            Assert.Equal(3, activeTab.SelectionStart);
            Assert.Equal(5, activeTab.SelectionLength);
            Assert.Equal(activeTab.Document.GetText(3, 5), activeEditor.SelectedText);
            Assert.False(string.IsNullOrEmpty(activeEditor.SelectedText));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Item4_ProgrammaticSelection_ScrollsAndFocuses_AndUsesDDD6C1SelectionBrush()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-item4");
        var (window, vm, editors) = await ShowWorkspaceAsync(root);
        try
        {
            EditorTabViewModel tab = vm.Workspace.Tabs[0];
            TextEditor editor = editors[0];

            // 构造较长正文以验证滚动可见调用不报错
            tab.Document.Insert(tab.Document.TextLength, string.Concat(Enumerable.Repeat("\n后续行文本，用于滚动验证。", 80)));
            int start = tab.Document.Text.IndexOf("Markdown", StringComparison.Ordinal);
            Assert.True(start >= 0);
            int length = "Markdown".Length;

            tab.SelectRangeAndFocus(start, length);
            await TestVisualTreeExtensions.PumpUiAsync(30);

            Assert.Equal(start, editor.SelectionStart);
            Assert.Equal(length, editor.SelectionLength);
            Assert.Equal("Markdown", editor.SelectedText);
            Assert.True(editor.IsEffectivelyVisible);
            Assert.True(editor.IsKeyboardFocusWithin || editor.IsFocused || editor.TextArea.IsFocused,
                $"选区后编辑器应保持键盘焦点，实际 IsFocused={editor.IsFocused}, TextArea={editor.TextArea.IsFocused}");

            ISolidColorBrush brush = Assert.IsType<SolidColorBrush>(editor.TextArea.SelectionBrush);
            Assert.Equal(Color.Parse("#DDD6C1"), brush.Color);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Item5_ReplaceSelection_InsertAtCaret_AndOriginalSnapshotValidation()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-item5");
        var tab = new EditorTabViewModel("快照测试", "0123456789ABCDEF", Path.Combine(root, "s.md"));

        tab.SyncSelection(2, 4);
        Assert.Equal("2345", tab.ReadOriginalSnapshot(2, 4));
        Assert.Equal("2345", tab.Document.GetText(tab.SelectionStart, tab.SelectionLength));

        // 原选区快照在文档被修改后仍保持不变（ITextSource 不可变快照）
        var snapshot = tab.Document.CreateSnapshot(2, 4);
        string snapshotBefore = snapshot.Text;
        tab.ReplaceSelectionInSingleUndo("替换块");
        Assert.Contains("替换块", tab.Document.Text);
        Assert.DoesNotContain("2345", tab.Document.Text);
        Assert.Equal("2345", snapshotBefore);
        Assert.Equal("01替换块6789ABCDEF", tab.Document.Text);

        // 光标处插入
        var editor = new TextEditor { Document = tab.Document };
        editor.CaretOffset = tab.Document.TextLength;
        tab.Document.Insert(editor.CaretOffset, "|光标插入|");
        Assert.EndsWith("|光标插入|", tab.Document.Text);
        Assert.True(tab.IsDirty);
        await Task.CompletedTask;
    }

    [AvaloniaFact]
    public async Task Item6_WrapSelection_InOneUndoGroup_OneCtrlZUndoesWholeWrap()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-item6");
        var (window, vm, editors) = await ShowWorkspaceAsync(root);
        try
        {
            EditorTabViewModel tab = vm.Workspace.Tabs[0];
            TextEditor editor = editors[0];
            string original = tab.Document.Text;

            const string needle = "独立内容";
            int start = tab.Document.Text.IndexOf(needle, StringComparison.Ordinal);
            Assert.True(start >= 0);
            tab.SyncSelection(start, needle.Length);
            editor.Select(start, needle.Length);

            tab.WrapSelection("**", "**");
            Assert.Equal(original.Replace(needle, "**" + needle + "**"), tab.Document.Text);
            Assert.True(tab.IsDirty);
            Assert.True(tab.Document.UndoStack.CanUndo);

            // 方式一：一次 Document.UndoStack.Undo() 完整撤销
            Assert.True(tab.UndoOnce());
            Assert.Equal(original, tab.Document.Text);

            // 方式二：重新包裹后通过窗口真实 Ctrl+Z 按键撤销
            tab.SyncSelection(start, needle.Length);
            editor.Select(start, needle.Length);
            tab.WrapSelection("**", "**");
            string wrapped = tab.Document.Text;
            Assert.NotEqual(original, wrapped);

            ClickEditor(window, editor);
            await TestVisualTreeExtensions.PumpUiAsync();
            window.KeyPress(Key.Z, TestPlatform.PrimaryRawModifier, PhysicalKey.Z, "z");
            window.KeyRelease(Key.Z, TestPlatform.PrimaryRawModifier, PhysicalKey.Z, "z");
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.Equal(original, tab.Document.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Item7_ProgrammaticWriteback_InOneUndoGroup_OneCtrlZUndoesCompletely()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-item7");
        var (window, vm, editors) = await ShowWorkspaceAsync(root);
        try
        {
            EditorTabViewModel tab = vm.Workspace.Tabs[1];
            vm.Workspace.SelectTab(tab);
            TextEditor editor = editors[1];
            await TestVisualTreeExtensions.PumpUiAsync();

            string original = tab.Document.Text;
            tab.SyncSelection(0, 0);
            editor.CaretOffset = 0;
            tab.ReplaceSelectionInSingleUndo("【扩写写回测试正文】");
            Assert.StartsWith("【扩写写回测试正文】", tab.Document.Text);

            ClickEditor(window, editor);
            await TestVisualTreeExtensions.PumpUiAsync();
            window.KeyPress(Key.Z, TestPlatform.PrimaryRawModifier, PhysicalKey.Z, "z");
            window.KeyRelease(Key.Z, TestPlatform.PrimaryRawModifier, PhysicalKey.Z, "z");
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.Equal(original, tab.Document.Text);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Item8_CtrlS_OnlyTriggersCurrentActiveEditorSave()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-item8");
        var (window, vm, editors) = await ShowWorkspaceAsync(root);
        try
        {
            EditorTabViewModel tab0 = vm.Workspace.Tabs[0];
            EditorTabViewModel tab1 = vm.Workspace.Tabs[1];
            tab0.Document.Insert(tab0.Document.TextLength, "\nTab0 改动");
            tab1.Document.Insert(tab1.Document.TextLength, "\nTab1 改动");
            Assert.True(tab0.IsDirty && tab1.IsDirty);

            vm.Workspace.SelectTab(tab0);
            ClickEditor(window, editors[0]);
            await TestVisualTreeExtensions.PumpUiAsync();

            PressCtrlS(window);
            await WaitForAsync(() => tab0.SaveCount >= 1);

            Assert.Equal(1, tab0.SaveCount);
            Assert.Equal(0, tab1.SaveCount);
            Assert.False(tab0.IsDirty);
            Assert.Equal(tab0.BaseTitle, tab0.Title);
            Assert.True(tab1.IsDirty);
            Assert.EndsWith("*", tab1.Title);

            // 切换到第二个 Tab 再按 Ctrl+S：只有第二个被保存，第一个不再重复保存
            vm.Workspace.SelectTab(tab1);
            ClickEditor(window, editors[1]);
            await TestVisualTreeExtensions.PumpUiAsync();

            PressCtrlS(window);
            await WaitForAsync(() => tab1.SaveCount >= 1);

            Assert.Equal(1, tab0.SaveCount);
            Assert.Equal(1, tab1.SaveCount);
            Assert.False(tab1.IsDirty);
        }
        finally
        {
            window.Close();
        }
    }

    private static void ClickEditor(Window window, TextEditor editor)
    {
        editor.TextArea.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
        Point point = editor.TranslatePoint(new Point(30, 20), window) ?? new Point(150, 200);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
    }

    private static void PressCtrlS(Window window)
    {
        window.KeyPress(Key.S, TestPlatform.PrimaryRawModifier, PhysicalKey.S, "s");
        window.KeyRelease(Key.S, TestPlatform.PrimaryRawModifier, PhysicalKey.S, "s");
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int i = 0; i < 50; i++)
        {
            if (condition())
            {
                return;
            }

            await TestVisualTreeExtensions.PumpUiAsync(50);
        }

        Assert.True(condition(), "等待异步保存完成超时");
    }

    [AvaloniaFact]
    public async Task Item9_Clipboard_DataTransfer_SetDataAsync_TryGetTextAsync_AreUsable()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-item9");
        var (window, _, _) = await ShowWorkspaceAsync(root);
        try
        {
            TopLevel? topLevel = TopLevel.GetTopLevel(window);
            Assert.NotNull(topLevel);
            Assert.NotNull(topLevel.Clipboard);
            IClipboard clipboard = topLevel.Clipboard;

            var transfer = new DataTransfer();
            const string expected = "Avalonia 12 剪贴板文本 **保留星号**";
            transfer.Add(DataTransferItem.CreateText(expected));
            await clipboard.SetDataAsync(transfer);

            string? readBack = await clipboard.TryGetTextAsync();
            Assert.Equal(expected, readBack);

            // 通过服务封装（异步读取 TryGetDataAsync + TryGetTextAsync 扩展）也一致
            var service = new MyNote.Services.AvaloniaClipboardService(clipboard);
            await service.SetTextAsync("第二次写入");
            Assert.Equal("第二次写入", await service.GetTextAsync());
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Item10_FocusEvents_UseFocusChangedEventArgs_AndRecentNoteTabSurvivesSidebarFocus()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-item10");
        var (window, vm, editors) = await ShowWorkspaceAsync(root);
        try
        {
            FocusChangedEventArgs? lastGotArgs = null;
            FocusChangedEventArgs? lastLostArgs = null;
            editors[0].TextArea.GotFocus += (_, e) => lastGotArgs = e;
            editors[0].TextArea.LostFocus += (_, e) => lastLostArgs = e;

            vm.Workspace.SelectTab(vm.Workspace.Tabs[0]);
            ClickEditor(window, editors[0]);
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.NotNull(lastGotArgs);
            Assert.Same(vm.Workspace.Tabs[0], vm.Workspace.RecentNoteTab);

            vm.Workspace.SelectTab(vm.Workspace.Tabs[1]);
            ClickEditor(window, editors[1]);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Same(vm.Workspace.Tabs[1], vm.Workspace.RecentNoteTab);

            // 焦点进入左侧搜索框（位于笔记列表视图）
            vm.SelectNotesCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            TextBox searchBox = window.FindByName<TextBox>("NotesSearchBox");
            searchBox.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.True(searchBox.IsFocused || searchBox.IsKeyboardFocusWithin);
            Assert.Same(vm.Workspace.Tabs[1], vm.Workspace.RecentNoteTab);
            Assert.True(vm.Workspace.IsRecentlyActive(vm.Workspace.Tabs[1]));
            Assert.Contains("冒烟笔记 2", vm.Workspace.RecentNoteTabDisplay);

            // 切到 AI 问答面板聚焦输入框，最近激活笔记 Tab 仍不丢失
            vm.SelectChatCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            TextBox chatBox = window.FindByName<TextBox>("ChatInputBox");
            chatBox.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.Same(vm.Workspace.Tabs[1], vm.Workspace.RecentNoteTab);
            Assert.True(vm.Workspace.IsRecentlyActive(vm.Workspace.Tabs[1]));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Item11_SelectableTextBlock_ShowsLiteralMarkdown_AndPartialCopyReturnsExactSubstring()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-item11");
        var (window, vm, _) = await ShowWorkspaceAsync(root);
        try
        {
            string markdown = "**加粗原文**、`行内代码` 与 ```三反引号围栏``` 结尾";
            var block = new SelectableTextBlock
            {
                Text = markdown,
                Width = 400
            };
            var panel = new StackPanel();
            panel.Children.Add(block);
            window.Content = panel; // 替换为直接承载块以做纯控件验证
            window.Show();
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.Equal(markdown, block.Text);
            Assert.Contains("**加粗原文**", block.Text);
            Assert.Contains("`行内代码`", block.Text);
            Assert.Contains("```三反引号围栏```", block.Text);

            // 程序化部分划选精确子串
            const string needle = "加粗原文**、`行内";
            int start = markdown.IndexOf("加粗原文", StringComparison.Ordinal);
            block.SelectionStart = start;
            block.SelectionEnd = start + needle.Length;
            Assert.Equal(needle, block.SelectedText);

            // 真实剪贴板 Copy() 读取精确子串
            TopLevel? blockTop = TopLevel.GetTopLevel(block);
            Assert.NotNull(blockTop);
            Assert.NotNull(blockTop.Clipboard);
            IClipboard clipboard = blockTop.Clipboard;
            block.Copy();
            string? copied = await clipboard.TryGetTextAsync();
            Assert.Equal(needle, copied);

        }
        finally
        {
            window.Close();
        }
    }
}
