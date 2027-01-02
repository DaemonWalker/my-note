using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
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
public sealed class MacLifecycleAndMenuTests
{
    private class DesktopLifetimeProxy : DispatchProxy
    {
        public Window? MainWindowValue { get; set; }
        public IReadOnlyList<Window> WindowsValue { get; set; } = Array.Empty<Window>();
        public List<int> ShutdownCodes { get; } = new();
        public List<bool> TryShutdownResults { get; } = new();
        private EventHandler<ShutdownRequestedEventArgs>? _shutdownRequested;

        public static IClassicDesktopStyleApplicationLifetime Create(out DesktopLifetimeProxy handler)
        {
            var proxy = DispatchProxy.Create<IClassicDesktopStyleApplicationLifetime, DesktopLifetimeProxy>();
            handler = (DesktopLifetimeProxy)(object)proxy;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "get_MainWindow": return MainWindowValue;
                case "set_MainWindow":
                    MainWindowValue = (Window?)args![0];
                    return null;
                case "get_Windows": return WindowsValue;
                case "set_Windows":
                    WindowsValue = (IReadOnlyList<Window>)args![0]!;
                    return null;
                case "get_Args": return Array.Empty<string>();
                case "get_ShutdownMode": return ShutdownMode.OnMainWindowClose;
                case "add_ShutdownRequested":
                    _shutdownRequested += (EventHandler<ShutdownRequestedEventArgs>)args![0]!;
                    return null;
                case "remove_ShutdownRequested":
                    _shutdownRequested -= (EventHandler<ShutdownRequestedEventArgs>)args![0]!;
                    return null;
                case "TryShutdown":
                {
                    var e = new ShutdownRequestedEventArgs();
                    _shutdownRequested?.Invoke(this, e);
                    TryShutdownResults.Add(!e.Cancel);
                    return !e.Cancel;
                }
                case "Shutdown":
                    ShutdownCodes.Add((int)args![0]!);
                    return null;
                default:
                    return targetMethod?.ReturnType.IsValueType == true ? Activator.CreateInstance(targetMethod.ReturnType) : null;
            }
        }
    }

    private static void InvokeTunnel(MainWindow window, KeyEventArgs args)
    {
        var method = typeof(MainWindow).GetMethod("OnWindowKeyDownTunnel", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(window, new object[] { window, args });
    }

    private static void InvokeInputBoxHandler(MainWindow window, string name, KeyEventArgs args)
    {
        var method = typeof(MainWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(window, new object?[] { window, args });
    }

    private static async Task CloseWindowAndPumpAsync(Window window, Func<bool> closedCondition)
    {
        if (window.IsVisible)
        {
            window.Close();
        }

        for (int i = 0; i < 80 && !closedCondition(); i++)
        {
            await TestVisualTreeExtensions.PumpUiAsync(20);
        }
    }

    private sealed record SmokeWindowFixture(
        MainWindow Window,
        MainWindowViewModel Vm,
        WorkspaceViewModel Workspace,
        SettingsWindowService SettingsService,
        string RootDir);

    [Fact]
    public void EvaluateCloseBehavior_MacAndWindowsMatrix_MatchesContract()
    {
        Assert.Equal(MacCloseBehavior.PersistAndClose, MainWindow.EvaluateCloseBehavior(false, WindowCloseReason.WindowClosing, false, false));
        Assert.Equal(MacCloseBehavior.PersistAndClose, MainWindow.EvaluateCloseBehavior(false, WindowCloseReason.WindowClosing, true, false));
        Assert.Equal(MacCloseBehavior.HideAndKeepRunning, MainWindow.EvaluateCloseBehavior(true, WindowCloseReason.WindowClosing, false, false));
        Assert.Equal(MacCloseBehavior.PersistAndClose, MainWindow.EvaluateCloseBehavior(true, WindowCloseReason.WindowClosing, true, false));
        Assert.Equal(MacCloseBehavior.AllowImmediateClose, MainWindow.EvaluateCloseBehavior(true, WindowCloseReason.ApplicationShutdown, true, false));
        Assert.Equal(MacCloseBehavior.AllowImmediateClose, MainWindow.EvaluateCloseBehavior(true, WindowCloseReason.OSShutdown, false, false));
        Assert.Equal(MacCloseBehavior.AllowImmediateClose, MainWindow.EvaluateCloseBehavior(true, WindowCloseReason.WindowClosing, false, true));
    }

    [AvaloniaFact]
    public void BuildMacApplicationMenu_BuildsChineseAppleItemsWithoutAvaloniaDefaults_AndClicksFireOnce()
    {
        int about = 0, settings = 0, hide = 0, quit = 0;
        NativeMenu menu = App.BuildMacApplicationMenu(() => about++, () => settings++, () => hide++, () => quit++);

        Assert.Equal(6, menu.Items.Count);
        Assert.IsType<NativeMenuItemSeparator>(menu.Items[1]);
        Assert.IsType<NativeMenuItemSeparator>(menu.Items[3]);

        var items = menu.Items.OfType<NativeMenuItem>().Where(i => i is not NativeMenuItemSeparator).ToList();
        Assert.Equal(new[] { "关于 MyNote", "设置…", "隐藏 MyNote", "退出 MyNote" }, items.Select(i => i.Header));
        Assert.DoesNotContain(items, i => i.Header != null && i.Header.Contains("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.Null(items[0].Gesture);

        Assert.NotNull(items[1].Gesture);
        Assert.Equal(Key.OemComma, items[1].Gesture!.Key);
        Assert.Equal(KeyModifiers.Meta, items[1].Gesture!.KeyModifiers);
        Assert.Equal(Key.H, items[2].Gesture!.Key);
        Assert.Equal(KeyModifiers.Meta, items[2].Gesture!.KeyModifiers);
        Assert.Equal(Key.Q, items[3].Gesture!.Key);
        Assert.Equal(KeyModifiers.Meta, items[3].Gesture!.KeyModifiers);

        foreach (var item in items)
        {
            Assert.Null(item.Command);
        }

        void Click(int index) => ((INativeMenuItemExporterEventsImplBridge)menu.Items[index]).RaiseClicked();
        Click(0);
        Assert.Equal((1, 0, 0, 0), (about, settings, hide, quit));
        Click(2);
        Assert.Equal((1, 1, 0, 0), (about, settings, hide, quit));
        Click(4);
        Assert.Equal((1, 1, 1, 0), (about, settings, hide, quit));
        Click(5);
        Assert.Equal((1, 1, 1, 1), (about, settings, hide, quit));
        Click(2);
        Assert.Equal((1, 2, 1, 1), (about, settings, hide, quit));
    }

    [AvaloniaFact]
    public async Task MacQuit_DirtySettingsCancelsBeforePersist_CleanSettingsPersistsBeforeForceShutdown()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-mac-quit-settings");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var settingsVm = new SettingsViewModel(new SettingsStore(paths), paths: paths);
        var profile = ProfileEditorViewModel.CreateNewProfileTemplate(ProfileProviderTypes.DeepSeek);
        settingsVm.ProfileEditor = ProfileEditorViewModel.FromProfile(profile, new ChatClient(), isNewDraft: true);

        var dirtyWindow = new SettingsWindow { DataContext = settingsVm };
        try
        {
            Assert.False(dirtyWindow.HasUnsavedProfileChanges);
            Assert.False(App.ShouldCancelMacQuitForSettings(dirtyWindow));
            Assert.False(App.ShouldCancelMacQuitForSettings(null));

            settingsVm.ProfileEditor!.IsDirty = true;
            Assert.True(dirtyWindow.HasUnsavedProfileChanges);
            Assert.True(App.ShouldCancelMacQuitForSettings(dirtyWindow));

            var sequence = new List<string>();
            var focused = new List<SettingsWindow>();
            var fakeDesktop = DesktopLifetimeProxy.Create(out var desktopState);
            var app = new App
            {
                MacSettingsOverrideForTests = () => dirtyWindow,
                MacPersistOverrideForTests = () =>
                {
                    sequence.Add("persist");
                    return Task.CompletedTask;
                },
                MacFocusSettingsOverrideForTests = w =>
                {
                    focused.Add(w);
                    sequence.Add("focus");
                },
                MacForceShutdownOverrideForTests = () => sequence.Add("forceShutdown")
            };

            app.ResetMacQuitStateForTests();
            await app.CompleteMacQuitAsync(fakeDesktop);
            Assert.Equal(new[] { "focus" }, sequence);
            Assert.Equal(new[] { dirtyWindow }, focused);
            Assert.False(app.IsMacExitInProgress);
            Assert.False(app.IsMacExitPrepared);

            app.ResetMacQuitStateForTests();
            sequence.Clear();
            app.MacSettingsOverrideForTests = () => null;
            app.MacForceShutdownOverrideForTests = null;
            await app.CompleteMacQuitAsync(fakeDesktop);

            Assert.Equal(new[] { "persist" }, sequence);
            Assert.Equal(new[] { 0 }, desktopState.ShutdownCodes);
            Assert.True(app.IsMacExitPrepared);
            Assert.False(app.IsMacExitInProgress);
        }
        finally
        {
            settingsVm.ProfileEditor!.IsDirty = false;
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [AvaloniaFact]
    public async Task MacLifecycle_HideAndDockReopen_RestoresSameWindowWithoutDraftWriteOrDispose()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-mac-resident");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var noteFiles = new NoteFileService(paths, new NoteChangeNotifier());
        var draftStore = new DraftStore(paths, NullAppLogger.Instance);
        var workspace = new WorkspaceViewModel(
            paths, noteFiles, draftStore, NullNoteDialogService.Instance,
            draftDebounceDelay: TimeSpan.FromSeconds(60));
        var settingsStore = new SettingsStore(paths);
        var settingsService = new SettingsWindowService(() => new SettingsWindow());
        var vm = new MainWindowViewModel(
            workspace, new SettingsViewModel(settingsStore, paths: paths), settingsStore, settingsService);
        var window = new MainWindow { DataContext = vm };
        int closedCount = 0;
        window.Closed += (_, _) => closedCount++;

        try
        {
            window.Show();
            await TestVisualTreeExtensions.PumpUiAsync();
            NoteInfo note = await noteFiles.CreateAsync("2027-01", "驻留测试");
            EditorTabViewModel tab = (await workspace.OpenNoteAsync(note.FilePath))!;
            tab.Document.Insert(0, "未保存草稿");

            window.HideMainWindowForMacLifecycle();
            Assert.False(window.IsVisible);
            Assert.Equal(0, closedCount);

            App.RestoreHiddenWindow(window);
            Assert.True(window.IsVisible);
            Assert.Same(tab, Assert.Single(workspace.Tabs));

            window.Hide();
            Assert.False(window.IsVisible);
            var fakeDesktop = DesktopLifetimeProxy.Create(out _); fakeDesktop.MainWindow = window;
            App.RestoreMainWindowAfterDockReopen(fakeDesktop);
            Assert.True(window.IsVisible);
            Assert.Equal(0, closedCount);
            var reopenedDraftState = await new DraftStore(paths, NullAppLogger.Instance).LoadAsync();
            Assert.DoesNotContain(reopenedDraftState.Tabs, entry => entry.DraftContent != null && entry.DraftContent.Contains("未保存草稿", StringComparison.Ordinal));

            var settingsVm = new SettingsViewModel(settingsStore, paths: paths);
            settingsService.ShowOrFocus(settingsVm);
            SettingsWindow first = settingsService.CurrentInstance!;
            first.Hide();
            Assert.False(first.IsVisible);
            settingsService.ShowOrFocus(settingsVm);
            Assert.Same(first, settingsService.CurrentInstance);
            Assert.True(first.IsVisible);
            first.Close();
            await TestVisualTreeExtensions.PumpUiAsync();
        }
        finally
        {
            if (settingsService.CurrentInstance != null)
            {
                await CloseWindowAndPumpAsync(settingsService.CurrentInstance, () => settingsService.CurrentInstance == null);
            }

            await CloseWindowAndPumpAsync(window, () => closedCount > 0);
            workspace.Dispose();
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    private static async Task<bool> PumpUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var started = Environment.TickCount64;
        while (Environment.TickCount64 - started < timeoutMs)
        {
            if (condition())
            {
                return true;
            }

            await TestVisualTreeExtensions.PumpUiAsync(20);
        }

        return condition();
    }

    [AvaloniaFact]
    public async Task MacTitleBarAndShortcuts_MacChromeMetaTunnelImeAndPlainPasteAndSettingsKey()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-mac-shortcuts");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var noteFiles = new NoteFileService(paths, new NoteChangeNotifier());
        var draftStore = new DraftStore(paths);
        var workspace = new WorkspaceViewModel(paths, noteFiles, draftStore, NullNoteDialogService.Instance);
        var settingsStore = new SettingsStore(paths);
        var settingsService = new SettingsWindowService(() => new SettingsWindow());
        var vm = new MainWindowViewModel(
            workspace, new SettingsViewModel(settingsStore, paths: paths), settingsStore, settingsService,
            new AvaloniaClipboardService(() => null));
        var window = new MainWindow { DataContext = vm };
        SettingsWindow? settingsWindow = null;
        int closedCount = 0;
        window.Closed += (_, _) => closedCount++;

        try
        {
            window.Show();
            NoteInfo note = await noteFiles.CreateAsync("2027-01", "快捷键测试");
            await File.WriteAllTextAsync(note.FilePath, "初始正文");
            EditorTabViewModel tab = (await workspace.OpenNoteAsync(note.FilePath))!;
            await TestVisualTreeExtensions.PumpUiAsync(30);

            Assert.Equal(WindowDecorations.Full, window.WindowDecorations);
            Assert.Equal(76, window.TitleBarBrandPanel.Margin.Left);
            Assert.False(window.TitleBarMinimizeButton.IsVisible);
            Assert.False(window.TitleBarMaximizeButton.IsVisible);
            Assert.False(window.TitleBarCloseButton.IsVisible);
            Assert.Equal("Cmd+S", ShortcutText.Save);
            Assert.Contains("Cmd+S", vm.StatusMessage);
            Assert.Contains("Cmd+E", workspace.PreviewToggleButtonToolTip);

            TextEditor editor = window.GetVisualDescendants().OfType<TextEditor>()
                .First(e => ReferenceEquals(e.DataContext, tab));
            Assert.Contains("Menlo", editor.FontFamily.ToString(), StringComparison.Ordinal);
            Assert.Contains("PingFang SC", editor.FontFamily.ToString(), StringComparison.Ordinal);

            var pasteGestures = editor.KeyBindings
                .Where(kb => kb.Gesture?.Key == Key.V)
                .Select(kb => kb.Gesture!.KeyModifiers)
                .ToList();
            Assert.Equal(2, pasteGestures.Count);
            Assert.Contains(KeyModifiers.Meta | KeyModifiers.Shift, pasteGestures);
            Assert.Contains(KeyModifiers.Meta | KeyModifiers.Shift | KeyModifiers.Alt, pasteGestures);
            Assert.DoesNotContain(KeyModifiers.Control | KeyModifiers.Shift, pasteGestures);

            bool collapsedBefore = vm.IsLeftPanelCollapsed;
            var metaB = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.B, KeyModifiers = KeyModifiers.Meta, Source = window };
            InvokeTunnel(window, metaB);
            Assert.True(metaB.Handled);
            Assert.Equal(!collapsedBefore, vm.IsLeftPanelCollapsed);

            bool afterMetaB = vm.IsLeftPanelCollapsed;
            var ctrlB = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.B, KeyModifiers = KeyModifiers.Control, Source = window };
            InvokeTunnel(window, ctrlB);
            Assert.False(ctrlB.Handled);
            Assert.Equal(afterMetaB, vm.IsLeftPanelCollapsed);

            var webMetaB = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.B,
                KeyModifiers = KeyModifiers.Meta,
                Source = window.MarkdownPreviewPresenter
            };
            InvokeTunnel(window, webMetaB);
            Assert.False(webMetaB.Handled);
            Assert.Equal(afterMetaB, vm.IsLeftPanelCollapsed);

            var imeArgs = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.ImeProcessed, Source = window };
            InvokeTunnel(window, imeArgs);
            Assert.False(imeArgs.Handled);
            InvokeInputBoxHandler(window, "OnNewNoteNameBoxKeyDown", new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.ImeProcessed });
            InvokeInputBoxHandler(window, "OnRenameNoteNameBoxKeyDown", new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.ImeProcessed });
            var imeEnterBox = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.ImeProcessed, Source = window };
            InvokeInputBoxHandler(window, "OnNotesSearchBoxKeyDown", imeEnterBox);
            Assert.False(imeEnterBox.Handled);

            var metaS = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.S, KeyModifiers = KeyModifiers.Meta, Source = window };
            InvokeTunnel(window, metaS);
            Assert.True(metaS.Handled);
            Assert.True(await PumpUntilAsync(() => tab.SaveCount >= 1), "Cmd+S 隧道应触发保存");

            var ctrlS = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.S, KeyModifiers = KeyModifiers.Control, Source = window };
            InvokeTunnel(window, ctrlS);
            Assert.False(ctrlS.Handled);

            var metaE = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.E, KeyModifiers = KeyModifiers.Meta, Source = window };
            InvokeTunnel(window, metaE);
            Assert.True(metaE.Handled);

            var ctrlE = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.E, KeyModifiers = KeyModifiers.Control, Source = window };
            InvokeTunnel(window, ctrlE);
            Assert.False(ctrlE.Handled);

            var metaComma = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.OemComma, KeyModifiers = KeyModifiers.Meta, Source = window };
            InvokeTunnel(window, metaComma);
            Assert.True(metaComma.Handled);
            settingsWindow = settingsService.CurrentInstance;
            Assert.NotNull(settingsWindow);
            Assert.True(settingsWindow.IsVisible);
            settingsWindow.Close();
            Assert.True(await PumpUntilAsync(() => settingsService.CurrentInstance == null));

            var metaW = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.W, KeyModifiers = KeyModifiers.Meta, Source = window };
            InvokeTunnel(window, metaW);
            Assert.True(metaW.Handled);
            Assert.False(window.IsVisible);
            App.RestoreHiddenWindow(window);
            Assert.True(window.IsVisible);

            settingsWindow = new SettingsWindow();
            settingsWindow.Show();
            Assert.Equal(WindowDecorations.Full, settingsWindow.WindowDecorations);
            Assert.Equal(76, settingsWindow.SettingsTitleBarBrandPanel.Margin.Left);
            Assert.False(settingsWindow.SettingsTitleBarMinimizeButton.IsVisible);
            Assert.False(settingsWindow.SettingsTitleBarCloseButton.IsVisible);
            settingsWindow.WindowState = WindowState.Minimized;
            settingsWindow.Hide();
            settingsWindow.FocusForUnresolvedChanges();
            Assert.True(settingsWindow.IsVisible);
            Assert.Equal(WindowState.Normal, settingsWindow.WindowState);
            settingsWindow.Close();
            Assert.True(await PumpUntilAsync(() => !settingsWindow.IsVisible));
        }
        finally
        {
            if (settingsService.CurrentInstance is { } openSettings)
            {
                await CloseWindowAndPumpAsync(openSettings, () => settingsService.CurrentInstance == null);
            }

            await CloseWindowAndPumpAsync(window, () => closedCount > 0);
            workspace.Dispose();
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [AvaloniaFact]
    public async Task MacEditorRedo_CmdShiftZ_RedoExecutesExactlyOneStepPerKeyDown()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-mac-redo");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var noteFiles = new NoteFileService(paths, new NoteChangeNotifier());
        var draftStore = new DraftStore(paths);
        var workspace = new WorkspaceViewModel(paths, noteFiles, draftStore, NullNoteDialogService.Instance);
        var settingsStore = new SettingsStore(paths);
        var vm = new MainWindowViewModel(
            workspace, new SettingsViewModel(settingsStore, paths: paths), settingsStore,
            new SettingsWindowService(() => new SettingsWindow()));
        var window = new MainWindow { DataContext = vm };
        int closedCount = 0;
        window.Closed += (_, _) => closedCount++;

        try
        {
            window.Show();
            NoteInfo note = await noteFiles.CreateAsync("2027-01", "重做测试");
            await File.WriteAllTextAsync(note.FilePath, string.Empty);
            EditorTabViewModel tab = (await workspace.OpenNoteAsync(note.FilePath))!;
            await TestVisualTreeExtensions.PumpUiAsync(30);

            TextEditor editor = window.GetVisualDescendants().OfType<TextEditor>()
                .First(e => ReferenceEquals(e.DataContext, tab));
            Assert.Contains(editor.KeyBindings, kb => kb.Gesture is KeyGesture g
                && g.Key == Key.Z && g.KeyModifiers == (KeyModifiers.Meta | KeyModifiers.Shift));

            string prefix = tab.Document.Text;
            foreach (string piece in new[] { "a", "b", "c" })
            {
                tab.Document.UndoStack.StartUndoGroup();
                tab.Document.Insert(tab.Document.TextLength, piece);
                tab.Document.UndoStack.EndUndoGroup();
            }

            Assert.Equal(prefix + "abc", tab.Document.Text);
            tab.Document.UndoStack.Undo();
            tab.Document.UndoStack.Undo();
            Assert.Equal(prefix + "a", tab.Document.Text);

            editor.TextArea.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
            await TestVisualTreeExtensions.PumpUiAsync();

            window.KeyPress(Key.Z, RawInputModifiers.Meta | RawInputModifiers.Shift, PhysicalKey.Z, "z");
            await TestVisualTreeExtensions.PumpUiAsync(20);
            Assert.Equal(prefix + "ab", tab.Document.Text);

            window.KeyPress(Key.Z, RawInputModifiers.Meta | RawInputModifiers.Shift, PhysicalKey.Z, "z");
            await TestVisualTreeExtensions.PumpUiAsync(20);
            Assert.Equal(prefix + "abc", tab.Document.Text);
        }
        finally
        {
            await CloseWindowAndPumpAsync(window, () => closedCount > 0);
            workspace.Dispose();
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [AvaloniaFact]
    public async Task MacShutdownRequested_TryShutdownCancelsAndPersistsBeforeShutdown_AndRepeatedRequestsCoalesce()
    {
        var sequence = new List<string>();
        SettingsWindow? cleanSettings = null;
        var fakeDesktop = DesktopLifetimeProxy.Create(out var desktopState);
        var app = new App
        {
            MacSettingsOverrideForTests = () => cleanSettings,
            MacPersistOverrideForTests = async () =>
            {
                sequence.Add("persist-start");
                await Task.Delay(60);
                sequence.Add("persist-end");
            }
        };

        typeof(App).GetMethod("ConfigureMacLifecycleIfNeeded", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(app, new object[] { fakeDesktop });

        bool firstCancelled = !fakeDesktop.TryShutdown(0);
        Assert.True(firstCancelled);
        Assert.True(app.IsMacExitInProgress);

        bool secondCancelled = !fakeDesktop.TryShutdown(0);
        Assert.True(secondCancelled, "退出进行中再次 TryShutdown 也应先取消，避免并发跑两次收尾");

        Assert.True(await PumpUntilAsync(() => desktopState.ShutdownCodes.Count == 1, 3000));
        Assert.Equal(new[] { "persist-start", "persist-end" }, sequence.Where(s => s.StartsWith("persist")).ToArray());
        Assert.Equal(new[] { 0 }, desktopState.ShutdownCodes);
    }
}
