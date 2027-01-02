using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AvaloniaEdit;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class M2WorkspaceUiTests
{
    private sealed record UiFixture(
        AppPaths Paths,
        NoteFileService NoteFiles,
        DraftStore DraftStore,
        FakeNoteDialogService Dialogs,
        WorkspaceViewModel Workspace,
        MainWindow Window);

    private static async Task<UiFixture> CreateUiAsync(TimeSpan? debounceDelay = null)
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-m2-ui");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var notifier = new NoteChangeNotifier();
        var files = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var store = new DraftStore(paths, NullAppLogger.Instance);
        var dialogs = new FakeNoteDialogService();
        var ws = new WorkspaceViewModel(paths, files, store, dialogs, null, null, NullAppLogger.Instance, debounceDelay, null);
        await ws.InitializeWorkspaceAsync();
        var window = new MainWindow { DataContext = new MainWindowViewModel(
            ws, new SettingsViewModel(new SettingsStore(paths)), new SettingsStore(paths),
            new SettingsWindowService(() => new SettingsWindow())), Width = 1280, Height = 780 };
        window.Show();
        await TestVisualTreeExtensions.PumpUiAsync();
        return new UiFixture(paths, files, store, dialogs, ws, window);
    }

    private static async Task DisposeUiAsync(UiFixture f)
    {
        if (f.Window.IsVisible)
        {
            f.Window.Close();
            for (int i = 0; i < 40 && f.Window.IsVisible; i++)
            {
                await TestVisualTreeExtensions.PumpUiAsync(20);
            }
        }

        f.Workspace.Dispose();
        TestModelPaths.SafeDeleteDir(f.Paths.Root);
    }

    private static async Task ClickAsync(Window window, Control control)
    {
        Point point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
            ?? new Point(50, 50);
        window.MouseMove(point);
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        await TestVisualTreeExtensions.PumpUiAsync(20);
    }

    private static void InvokeNoteMenuItem(Window window, NoteListItemViewModel note, string header)
    {
        Button moreButton = window.GetVisualDescendants().OfType<Button>()
            .First(b => ReferenceEquals(b.DataContext, note)
                && Equals(AutomationProperties.GetName(b), "更多笔记操作"));
        var flyout = Assert.IsType<MenuFlyout>(moreButton.Flyout);
        MenuItem menuItem = flyout.Items.OfType<MenuItem>().First(m => Equals(m.Header, header));
        menuItem.DataContext = note;
        menuItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string message)
    {
        for (int i = 0; i < 80; i++)
        {
            if (condition())
            {
                return;
            }

            await TestVisualTreeExtensions.PumpUiAsync(25);
        }

        Assert.True(condition(), message);
    }

    [AvaloniaFact]
    public async Task Ui_FormalWorkspaceNoSmokeTabs_11ToolbarControls_TargetRecentTabWhenSidebarFocused_SingleCtrlZ()
    {
        UiFixture f = await CreateUiAsync();
        try
        {
            Assert.Empty(f.Workspace.Tabs);
            Assert.True(f.Window.FindByName<TextBlock>("EmptyEditorPlaceholder").IsVisible);
            Assert.True(f.Window.FindByName<Grid>("NotesListContainer").IsVisible);

            var toolbar = f.Window.FindByName<Panel>("FormattingToolbar");
            var formatNames = new[]
            {
                "HeadingDropdownButton", "BoldButton", "ItalicButton", "StrikethroughButton", "InlineCodeButton",
                "CodeBlockButton", "QuoteButton", "UnorderedListButton", "OrderedListButton", "HorizontalRuleButton", "LinkButton"
            };
            foreach (string name in formatNames)
            {
                Button b = f.Window.FindByName<Button>(name);
                Assert.Contains(b, toolbar.GetVisualDescendants().OfType<Button>());
            }

            var headingFlyout = Assert.IsType<MenuFlyout>(f.Window.FindByName<Button>("HeadingDropdownButton").Flyout);
            Assert.Equal(3, headingFlyout.Items.Count);
            Assert.DoesNotContain(toolbar.Children.OfType<Button>(), b => Equals(b.Content, "程序化写回"));

            NoteInfo n1 = await f.NoteFiles.CreateAsync("2026-12", "笔记甲");
            await File.WriteAllTextAsync(n1.FilePath, "alpha beta gamma", new UTF8Encoding(false));
            NoteInfo n2 = await f.NoteFiles.CreateAsync("2026-12", "笔记乙");
            await File.WriteAllTextAsync(n2.FilePath, "第二篇 abc 正文", new UTF8Encoding(false));

            var t1 = (await f.Workspace.OpenNoteAsync(n1.FilePath))!;
            var t2 = (await f.Workspace.OpenNoteAsync(n2.FilePath))!;
            await TestVisualTreeExtensions.PumpUiAsync();

            ItemsControl editorsControl = f.Window.FindByName<ItemsControl>("EditorsItemsControl");
            List<TextEditor> editors = editorsControl.GetVisualDescendants().OfType<TextEditor>().ToList();
            Assert.Equal(2, editors.Count);

            TextEditor editor1 = editors[0];
            editor1.TextArea.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
            editor1.Select(0, 5);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal(5, t1.SelectionLength);

            f.Workspace.SelectTab(t2);
            editor1 = editors[0];
            TextEditor editor2 = editors[1];
            editor2.TextArea.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
            int selStart = t2.GetText().IndexOf("abc", StringComparison.Ordinal);
            editor2.Select(selStart, 3);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Same(t2, f.Workspace.RecentNoteTab);

            TextBox newNoteBox = f.Window.FindByName<TextBox>("NewNoteNameBox");
            newNoteBox.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
            newNoteBox.Text = "侧栏输入焦点时仍指向笔记乙";
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Same(t2, f.Workspace.RecentNoteTab);
            Assert.True(f.Workspace.IsRecentlyActive(t2));

            Button boldButton = f.Window.FindByName<Button>("BoldButton");
            await ClickAsync(f.Window, boldButton);

            Assert.Equal("第二篇 **abc** 正文", t2.GetText());
            Assert.Equal("alpha beta gamma", t1.GetText());
            Assert.True(t2.IsDirty);
            Assert.True(f.Workspace.RecentNoteTab == t2);
            Assert.Equal("第二篇 abc 正文", await File.ReadAllTextAsync(n2.FilePath, Encoding.UTF8));

            editor2.TextArea.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
            await TestVisualTreeExtensions.PumpUiAsync();
            f.Window.KeyPress(Key.Z, TestPlatform.PrimaryRawModifier, PhysicalKey.Z, "z");
            f.Window.KeyRelease(Key.Z, TestPlatform.PrimaryRawModifier, PhysicalKey.Z, "z");
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.Equal("第二篇 abc 正文", t2.GetText());

            t2.SyncSelection(0, 0);
            editor2.CaretOffset = 0;
            f.Workspace.FormatHeadingCommand.Execute("3");
            Assert.StartsWith("### 第二篇", t2.GetText());
            Assert.True(t2.UndoOnce());
            Assert.Equal("第二篇 abc 正文", t2.GetText());
        }
        finally
        {
            await DisposeUiAsync(f);
        }
    }

    [AvaloniaFact]
    public async Task Ui_LeftPanelMonthSelect_Create_CtrlSFromSidebar_Rename_DeleteToTrash()
    {
        UiFixture f = await CreateUiAsync();
        try
        {
            NoteInfo existingMay = await f.NoteFiles.CreateAsync("2026-05", "五月旧文");
            await File.WriteAllTextAsync(existingMay.FilePath, "五月内容", new UTF8Encoding(false));
            await f.Workspace.Notes.RefreshAsync();
            await TestVisualTreeExtensions.PumpUiAsync(50);

            Button mayHeader = f.Window.GetVisualDescendants().OfType<Button>()
                .First(b => b.DataContext is MonthGroupViewModel g && g.Month == "2026-05");
            await ClickAsync(f.Window, mayHeader);
            Assert.Equal("2026-05", f.Workspace.Notes.SelectedMonthGroup?.Month);
            Assert.True(f.Workspace.Notes.SelectedMonthGroup!.IsSelected);

            MonthGroupViewModel mayGroup = f.Workspace.Notes.SelectedMonthGroup!;
            Assert.True(mayGroup.IsExpanded);
            Button toggleMonthButton = f.Window.GetVisualDescendants().OfType<Button>()
                .First(b => ReferenceEquals(b.DataContext, mayGroup)
                    && Equals(AutomationProperties.GetName(b), "展开或收起月份"));
            await ClickAsync(f.Window, toggleMonthButton);
            Assert.False(mayGroup.IsExpanded);
            await ClickAsync(f.Window, toggleMonthButton);
            Assert.True(mayGroup.IsExpanded);

            Button beginNewButton = f.Window.FindByName<Button>("BeginNewNoteButton");
            Assert.True(beginNewButton.IsEffectivelyVisible);
            await ClickAsync(f.Window, beginNewButton);
            TextBox newBox = f.Window.FindByName<TextBox>("NewNoteNameBox");
            Assert.True(newBox.IsEffectivelyVisible);
            newBox.Text = "界面新建";
            await TestVisualTreeExtensions.PumpUiAsync();
            await ClickAsync(f.Window, f.Window.FindByName<Button>("NewNoteButton"));

            await WaitUntilAsync(() => f.Workspace.Tabs.Count == 1 && !f.Workspace.SelectedTab!.IsDirty, "新建笔记后应自动打开干净 Tab");
            string expectedNewPath = Path.Combine(f.Paths.NotesDirectory, "2026-05", "界面新建.md");
            Assert.True(File.Exists(expectedNewPath));
            Assert.Equal(expectedNewPath, f.Workspace.SelectedTab!.FilePath);
            Assert.Single(f.Window.FindByName<ItemsControl>("EditorsItemsControl").GetVisualDescendants().OfType<TextEditor>());

            var tab = f.Workspace.SelectedTab;
            tab.Document.Insert(0, "通过界面输入的正文");
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(tab.IsDirty);
            Assert.Contains("*", tab.Title);

            TextBox searchBox = f.Window.FindByName<TextBox>("NotesSearchBox");
            searchBox.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Same(tab, f.Workspace.RecentNoteTab);

            f.Window.KeyPress(Key.S, TestPlatform.PrimaryRawModifier, PhysicalKey.S, "s");
            f.Window.KeyRelease(Key.S, TestPlatform.PrimaryRawModifier, PhysicalKey.S, "s");
            await WaitUntilAsync(() => tab.SaveCount >= 1 && !tab.IsDirty, "Ctrl+S 应保存最近激活笔记 Tab");

            byte[] bytes = await File.ReadAllBytesAsync(expectedNewPath);
            Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            Assert.Equal("通过界面输入的正文", Encoding.UTF8.GetString(bytes));

            NoteListItemViewModel createdItem = f.Workspace.Notes.SelectedNote!;
            InvokeNoteMenuItem(f.Window, createdItem, "重命名");
            await TestVisualTreeExtensions.PumpUiAsync();
            TextBox renameBox = f.Window.GetVisualDescendants().OfType<TextBox>()
                .First(t => t.Name == "RenameNoteNameBox" && t.IsEffectivelyVisible);
            renameBox.Text = "界面重命名";
            await TestVisualTreeExtensions.PumpUiAsync();
            Button renameButton = f.Window.GetVisualDescendants().OfType<Button>()
                .First(b => b.Name == "RenameNoteButton" && b.IsEffectivelyVisible);
            await ClickAsync(f.Window, renameButton);

            string renamedPath = Path.Combine(f.Paths.NotesDirectory, "2026-05", "界面重命名.md");
            await WaitUntilAsync(() => File.Exists(renamedPath) && tab.FilePath == renamedPath, "重命名按钮应移动文件并更新打开 Tab 路径");
            Assert.False(File.Exists(expectedNewPath));
            Assert.Equal("界面重命名", tab.BaseTitle);

            f.Dialogs.DefaultConfirmDelete = true;
            await f.Workspace.Notes.RefreshAsync("2026-05", renamedPath);
            await TestVisualTreeExtensions.PumpUiAsync(30);
            InvokeNoteMenuItem(f.Window, f.Workspace.Notes.SelectedNote!, "删除");

            await WaitUntilAsync(() => !File.Exists(renamedPath) && f.Workspace.Tabs.Count == 0, "确认删除后应关闭 Tab 并移入 trash");
            Assert.True(Directory.EnumerateFiles(f.Paths.TrashDirectory, "*.md").Any());
            Assert.True(f.Window.FindByName<TextBlock>("EmptyEditorPlaceholder").IsVisible);
        }
        finally
        {
            await DisposeUiAsync(f);
        }
    }

    [AvaloniaFact]
    public async Task Ui_OpenNoteAndSelect_NativeSelectionScrollFocusPersistsAndCtrlCCopiesExactText()
    {
        UiFixture f = await CreateUiAsync();
        try
        {
            string marker = "需要高亮精确定位的正文片段";
            string text = string.Join("\n", Enumerable.Range(1, 90).Select(i => $"第{i}行 占位内容")) + "\n" + marker + "\n尾部";
            NoteInfo n = await f.NoteFiles.CreateAsync("2026-12", "滚动定位");
            await File.WriteAllTextAsync(n.FilePath, text, new UTF8Encoding(false));

            NoteNavigationResult result = await f.Workspace.OpenNoteAndSelectAsync(
                n.FilePath, startOffset: 3, length: 2, fallbackText: marker, lineHint: 91);
            Assert.True(result.Success);
            await TestVisualTreeExtensions.PumpUiAsync(50);

            TextEditor editor = f.Window.FindByName<ItemsControl>("EditorsItemsControl")
                .GetVisualDescendants().OfType<TextEditor>().Single(e => e.IsEffectivelyVisible);

            int expectedOffset = text.IndexOf(marker, StringComparison.Ordinal);
            Assert.Equal(expectedOffset, editor.SelectionStart);
            Assert.Equal(marker.Length, editor.SelectionLength);
            Assert.Equal(marker, editor.SelectedText);
            Assert.True(editor.IsKeyboardFocusWithin || editor.IsFocused || editor.TextArea.IsFocused);

            IClipboard clipboard = TopLevel.GetTopLevel(f.Window)!.Clipboard!;
            f.Window.KeyPress(Key.C, TestPlatform.PrimaryRawModifier, PhysicalKey.C, "c");
            f.Window.KeyRelease(Key.C, TestPlatform.PrimaryRawModifier, PhysicalKey.C, "c");
            await TestVisualTreeExtensions.PumpUiAsync(50);
            Assert.Equal(marker, await clipboard.TryGetTextAsync());

            await Task.Delay(120);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal(marker, editor.SelectedText);

            editor.Select(0, 0);
            editor.CaretOffset = 0;
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal(0, editor.SelectionLength);
            Assert.Equal(0, result.Tab!.SelectionLength);
        }
        finally
        {
            await DisposeUiAsync(f);
        }
    }

    [AvaloniaFact]
    public async Task Ui_DraftRestoreBannerNonBlocking_AndWindowCloseFullWrite_RestoresInNextWindow()
    {
        UiFixture f = await CreateUiAsync();
        WorkspaceViewModel? ws2 = null;
        MainWindow? window2 = null;
        try
        {
            NoteInfo n = await f.NoteFiles.CreateAsync("2026-12", "退出恢复");
            await File.WriteAllTextAsync(n.FilePath, "退出磁盘原文", new UTF8Encoding(false));
            var tab = (await f.Workspace.OpenNoteAsync(n.FilePath))!;
            tab.Document.Insert(tab.Document.TextLength, "+退出前未保存草稿");
            await f.Workspace.PersistWorkspaceSnapshotAsync();

            f.Window.Close();
            await WaitUntilAsync(() => !f.Window.IsVisible, "正常退出应在无确认框下写完全量草稿并关闭窗口");
            Assert.Equal(0, f.Dialogs.DirtyCloseDialogCalls);
            Assert.Empty(f.Dialogs.MessageTexts);

            Assert.True(File.Exists(ctxPath(f.DraftStore)));
            WorkspaceDraftState saved = await new DraftStore(f.Paths).LoadAsync();
            var entry = Assert.Single(saved.Tabs);
            Assert.True(entry.IsDirty);
            Assert.Contains("+退出前未保存草稿", entry.DraftContent);
            Assert.Equal("退出磁盘原文", await File.ReadAllTextAsync(n.FilePath, Encoding.UTF8));

            var store2 = new DraftStore(f.Paths, NullAppLogger.Instance);
            ws2 = new WorkspaceViewModel(f.Paths, f.NoteFiles, store2, f.Dialogs);
            window2 = new MainWindow { DataContext = new MainWindowViewModel(
                ws2, new SettingsViewModel(new SettingsStore(f.Paths)), new SettingsStore(f.Paths),
                new SettingsWindowService(() => new SettingsWindow())), Width = 1200, Height = 760 };
            window2.Show();
            await ws2.InitializeWorkspaceAsync();
            await TestVisualTreeExtensions.PumpUiAsync(30);

            var restoredTab = Assert.Single(ws2.Tabs);
            Assert.True(restoredTab.IsDirty);
            Assert.EndsWith("*", restoredTab.Title);
            Assert.Contains("+退出前未保存草稿", restoredTab.GetText());
            Assert.Same(restoredTab, ws2.SelectedTab);
        }
        finally
        {
            ws2?.Dispose();
            if (window2 != null)
            {
                window2.Close();
                await TestVisualTreeExtensions.PumpUiAsync(30);
            }

            f.Workspace.Dispose();
            TestModelPaths.SafeDeleteDir(f.Paths.Root);
        }
    }

    private static string ctxPath(DraftStore store) => store.FilePath;

    [AvaloniaFact]
    public async Task ModelGateMissing_BlocksMainInterfaceAndM2WorkspaceRestore_UntilRecheckPasses()
    {
        var (manifest, files) = CreateSyntheticBundle();
        string modelDir = TestVisualTreeExtensions.CreateTempCaseDir("mynote-m2-gate-models");
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-m2-gate-root");
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureDirectories();
            var nf = new NoteFileService(paths, new NoteChangeNotifier());
            NoteInfo n = await nf.CreateAsync("2026-12", "门后笔记");
            await File.WriteAllTextAsync(n.FilePath, "门后内容", new UTF8Encoding(false));
            var store = new DraftStore(paths);
            var ws = new WorkspaceViewModel(paths, nf, store, NullNoteDialogService.Instance);
            var openTab = (await ws.OpenNoteAsync(n.FilePath))!;
            openTab.Document.Insert(0, "草稿:");
            await ws.PersistWorkspaceSnapshotAsync();

            var ws2 = new WorkspaceViewModel(paths, nf, new DraftStore(paths), NullNoteDialogService.Instance);
            using var service = new ModelDownloadService(manifest: manifest, fixedSourceBaseUrls: new[] { "http://127.0.0.1:9" });
            var setup = new ModelDownloadViewModel(service, modelDir, autoStartDownload: false);
            var settingsStore = new SettingsStore(paths);
            await settingsStore.LoadAsync();
            var mainVm = new MainWindowViewModel(
                ws2, new SettingsViewModel(settingsStore), settingsStore,
                new SettingsWindowService(() => new SettingsWindow()),
                modelSetup: setup);

            await mainVm.InitializeAsync();
            Assert.False(mainVm.IsMainInterfaceVisible);
            Assert.True(mainVm.IsModelSetupVisible);
            Assert.Empty(ws2.Tabs);

            foreach (ModelFileSpec spec in manifest.Files)
            {
                Directory.CreateDirectory(modelDir);
                await File.WriteAllBytesAsync(Path.Combine(modelDir, spec.LocalFileName), files[spec.RemoteRelativePath]);
            }

            await setup.RecheckAsync();
            await mainVm.InitializeAsync();
            await TestVisualTreeExtensions.PumpUiAsync(50);

            Assert.True(mainVm.IsMainInterfaceVisible);
            Assert.False(mainVm.IsModelSetupVisible);
            await WaitUntilAsync(() => ws2.Tabs.Count == 1, "模型门禁通过进入主界面后应恢复 M2 草稿 Tab");
            Assert.True(ws2.Tabs[0].IsDirty);
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(modelDir);
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    private static (ModelManifest manifest, Dictionary<string, byte[]> files) CreateSyntheticBundle()
    {
        byte[][] contents = [MakeBytes(1000, 1), MakeBytes(1000, 2), MakeBytes(1000, 3)];
        string[] localNames = ["model.onnx", "vocab.txt", "config.json"];
        string[] remotePaths = ["onnx/model.onnx", "vocab.txt", "config.json"];
        var specs = new List<ModelFileSpec>();
        var files = new Dictionary<string, byte[]>();
        for (int i = 0; i < 3; i++)
        {
            specs.Add(new ModelFileSpec(localNames[i], remotePaths[i], contents[i].Length, TestModelPaths.ComputeSha256Hex(contents[i])));
            files[remotePaths[i]] = contents[i];
        }

        return (new ModelManifest(specs), files);
    }

    private static byte[] MakeBytes(int size, int seed)
    {
        var b = new byte[size];
        new Random(seed).NextBytes(b);
        return b;
    }
}
