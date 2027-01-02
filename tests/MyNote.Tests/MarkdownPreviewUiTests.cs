using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using AvaloniaEdit;
using Microsoft.Extensions.DependencyInjection;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class MarkdownPreviewUiTests
{
    private sealed class UiFakePresenter : IMarkdownPreviewPresenter
    {
        public bool IsReady { get; set; } = true;
        public string? CurrentTabId { get; private set; }
        public long CurrentHtmlVersion { get; private set; }
        public int UpdateBodyCalls { get; private set; }
        public int EnsureLoadedCalls { get; private set; }

        public event EventHandler<MarkdownPreviewLinkEventArgs>? LinkClicked;
        public event EventHandler<MarkdownPreviewShortcutEventArgs>? ShortcutRequested;
        public event EventHandler<MarkdownPreviewCopyCodeEventArgs>? CopyCodeRequested { add { } remove { } }
        public event EventHandler<MarkdownPreviewScrollEventArgs>? ScrollChanged { add { } remove { } }

        public Task<bool> EnsurePageLoadedAsync(Uri pageUri, CancellationToken cancellationToken = default)
        {
            EnsureLoadedCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> UpdateBodyAsync(string html, double scrollTop, string tabId, long htmlVersion, string imageVersion, CancellationToken cancellationToken = default)
        {
            UpdateBodyCalls++;
            CurrentTabId = tabId;
            CurrentHtmlVersion = htmlVersion;
            return Task.FromResult(true);
        }

        public Task<bool> RefreshImagesAsync(string imageVersion, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<double?> GetScrollTopAsync(CancellationToken cancellationToken = default) => Task.FromResult<double?>(null);
        public void FocusPreview() { }
        public bool TryCopySelection() => true;
        public void Dispose() { }

        public void EmitShortcut(string action) => ShortcutRequested?.Invoke(this, new MarkdownPreviewShortcutEventArgs { Action = action });
        public void EmitLink(string href) => LinkClicked?.Invoke(this, new MarkdownPreviewLinkEventArgs { Href = href, TabId = CurrentTabId });
    }

    private sealed class UiLoopback : IMarkdownPreviewLoopbackServer
    {
        public bool IsRunning { get; private set; }
        public string BaseUrl => "http://127.0.0.1:59888/uiloop/";
        public Uri PageUri => new(BaseUrl + "page");
        public int Port => 59888;
        public void EnsureStarted() => IsRunning = true;
        public void Dispose() => IsRunning = false;
    }

    private sealed class UiClipboard : IClipboardService
    {
        public string? Text { get; set; }
        public Task SetTextAsync(string text) { Text = text; return Task.CompletedTask; }
        public Task<string?> GetTextAsync() => Task.FromResult(Text);
    }

    private sealed class UiEnv : IDisposable
    {
        public required AppPaths Paths { get; init; }
        public required WorkspaceViewModel Workspace { get; init; }
        public required MainWindowViewModel MainVm { get; init; }
        public required MainWindow Window { get; init; }
        public required UiFakePresenter Presenter { get; init; }
        public required NoteFileService NoteFiles { get; init; }

        public void Dispose()
        {
            Window.Close();
            Workspace.Dispose();
        }
    }

    private static async Task<UiEnv> CreateEnvAsync(bool openOneNote = true)
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-preview-ui");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var settingsStore = new SettingsStore(paths);
        var noteFiles = new NoteFileService(paths, new NoteChangeNotifier(), NullAppLogger.Instance);
        var draftStore = new DraftStore(paths, NullAppLogger.Instance);
        var clipboard = new UiClipboard();
        var workspace = new WorkspaceViewModel(
            paths, noteFiles, draftStore, new FakeNoteDialogService(), clipboard, null, NullAppLogger.Instance,
            TimeSpan.FromMinutes(10), null, null, new UiLoopback(), null);
        var settingsVm = new SettingsViewModel(settingsStore);
        var mainVm = new MainWindowViewModel(
            workspace, settingsVm, settingsStore, new SettingsWindowService(() => new SettingsWindow()), clipboard);
        var window = new MainWindow { DataContext = mainVm, Width = 1280, Height = 780 };
        var fake = new UiFakePresenter();
        window.ConfigurePreviewPresenter(fake);
        window.Show();
        await TestVisualTreeExtensions.PumpUiAsync();

        if (openOneNote)
        {
            NoteInfo info = await noteFiles.CreateAsync("2026-12", "预览笔记");
            await File.WriteAllTextAsync(info.FilePath, "# 预览标题\n\n正文 **加粗** 内容\n", new UTF8Encoding(false));
            await workspace.OpenNoteAsync(info.FilePath);
            await TestVisualTreeExtensions.PumpUiAsync();
        }

        return new UiEnv
        {
            Paths = paths, Workspace = workspace, MainVm = mainVm, Window = window, Presenter = fake, NoteFiles = noteFiles
        };
    }

    private static readonly string[] FormatButtonNames =
    [
        "HeadingDropdownButton", "BoldButton", "ItalicButton", "StrikethroughButton", "InlineCodeButton",
        "CodeBlockButton", "QuoteButton", "UnorderedListButton", "OrderedListButton", "HorizontalRuleButton", "LinkButton"
    ];

    [AvaloniaFact]
    public async Task Toolbar_LayoutAndAvailability_MatchesContractAtMultipleSizes()
    {
        using UiEnv env = await CreateEnvAsync();
        try
        {
            foreach ((double width, double height) in new[] { (1280.0, 780.0), (1024.0, 640.0), (980.0, 640.0) })
            {
                env.Window.Width = width;
                env.Window.Height = height;
                await TestVisualTreeExtensions.PumpUiAsync();

                Button toggle = env.Window.FindByName<Button>("PreviewModeToggleButton");
                Button save = env.Window.FindByName<Button>("SaveActiveButton");
                Border toolbarBorder = env.Window.FindByName<Border>("FormattingToolbarBorder");

                Assert.Equal("PreviewModeToggleButton", AutomationProperties.GetAutomationId(toggle));
                Assert.Equal("预览", AutomationProperties.GetName(toggle));
                Assert.True(toggle.IsVisible);
                Assert.True(save.IsVisible && save.IsEnabled);
                Assert.All(FormatButtonNames, n => Assert.True(env.Window.FindByName<Button>(n).IsVisible));

                Point saveOrigin = save.TranslatePoint(new Point(0, 0), env.Window)!.Value;
                Point toggleOrigin = toggle.TranslatePoint(new Point(0, 0), env.Window)!.Value;
                Point linkOrigin = env.Window.FindByName<Button>("LinkButton").TranslatePoint(new Point(0, 0), env.Window)!.Value;
                Assert.Equal(saveOrigin.Y, toggleOrigin.Y, 1);
                Assert.True(toggleOrigin.X > saveOrigin.X);
                Assert.True(toggleOrigin.X > linkOrigin.X);
                double editToolbarHeight = toolbarBorder.Bounds.Height;

                var tab = env.Workspace.Tabs.Single();
                await env.Workspace.SetPreviewModeAsync(tab, true);
                await TestVisualTreeExtensions.PumpUiAsync();

                Assert.Equal(editToolbarHeight, toolbarBorder.Bounds.Height, 0.01);
                Assert.True(save.IsVisible && save.IsEnabled);
                Assert.All(FormatButtonNames, n => Assert.False(env.Window.FindByName<Button>(n).IsVisible));
                Assert.Equal("返回编辑", AutomationProperties.GetName(toggle));
                Assert.Contains(toggle.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "返回编辑");

                await env.Workspace.SetPreviewModeAsync(tab, false);
                await TestVisualTreeExtensions.PumpUiAsync();
                Assert.Equal("预览", AutomationProperties.GetName(toggle));
            }

            while (env.Workspace.Tabs.Count > 0)
            {
                Assert.True(await env.Workspace.CloseTabAsync(env.Workspace.Tabs[0]));
            }
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.False(env.Window.FindByName<Button>("PreviewModeToggleButton").IsVisible);
        }
        finally
        {
            env.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task PreviewOverlayAndEditors_ToggleVisibility_CtrlBAndWidthKeepModeAndEditorInstances()
    {
        using UiEnv env = await CreateEnvAsync();
        try
        {
            var tab = env.Workspace.Tabs.Single();
            TextEditor editor = env.Window.GetVisualDescendants().OfType<TextEditor>().First(e => ReferenceEquals(e.DataContext, tab));
            Assert.True(editor.IsVisible);
            Assert.False(env.Window.MarkdownPreviewPresenter.IsVisible);

            await env.Workspace.SetPreviewModeAsync(tab, true);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.False(editor.IsVisible);
            Assert.True(env.Window.MarkdownPreviewPresenter.IsVisible);

            bool beforeCollapse = env.MainVm.IsLeftPanelCollapsed;
            var toggleArgs = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.B, KeyModifiers = TestPlatform.PrimaryModifier };
            InvokeWindowKeyTunnel(env.Window, toggleArgs);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.NotEqual(beforeCollapse, env.MainVm.IsLeftPanelCollapsed);
            Assert.True(tab.IsPreviewMode);
            Assert.Same(editor, env.Window.GetVisualDescendants().OfType<TextEditor>().First(e => ReferenceEquals(e.DataContext, tab)));

            env.MainVm.ToggleLeftPanelCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(tab.IsPreviewMode);
            Assert.True(env.Window.MarkdownPreviewPresenter.IsVisible);
        }
        finally
        {
            env.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Shortcuts_CtrlEOnlyCtrl_CtrlShiftVNotOccupied_PlainPasteWorks_AndBridgeDedupes()
    {
        using UiEnv env = await CreateEnvAsync();
        try
        {
            var tab = env.Workspace.Tabs.Single();
            TextEditor editor = env.Window.GetVisualDescendants().OfType<TextEditor>().First(e => ReferenceEquals(e.DataContext, tab));
            if (TestPlatform.IsWindows)
            {
                Assert.Contains(editor.KeyBindings, kb => kb.Gesture is KeyGesture g && g.Key == Key.V
                    && g.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift));
                Assert.Single(editor.KeyBindings, kb => kb.Gesture is KeyGesture g && g.Key == Key.V
                    && g.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift));
            }
            else
            {
                Assert.Contains(editor.KeyBindings, kb => kb.Gesture is KeyGesture g && g.Key == Key.V
                    && g.KeyModifiers == (KeyModifiers.Meta | KeyModifiers.Shift));
                Assert.Contains(editor.KeyBindings, kb => kb.Gesture is KeyGesture g && g.Key == Key.V
                    && g.KeyModifiers == (KeyModifiers.Meta | KeyModifiers.Shift | KeyModifiers.Alt));
                Assert.Single(editor.KeyBindings, kb => kb.Gesture is KeyGesture g && g.Key == Key.V
                    && g.KeyModifiers == (KeyModifiers.Meta | KeyModifiers.Shift));
                Assert.Single(editor.KeyBindings, kb => kb.Gesture is KeyGesture g && g.Key == Key.V
                    && g.KeyModifiers == (KeyModifiers.Meta | KeyModifiers.Shift | KeyModifiers.Alt));
            }

            KeyModifiers primaryMod = TestPlatform.PrimaryModifier;
            var shiftE = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.E, KeyModifiers = primaryMod | KeyModifiers.Shift };
            InvokeWindowKeyTunnel(env.Window, shiftE);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.False(shiftE.Handled);
            Assert.False(tab.IsPreviewMode);

            var shiftV = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.V, KeyModifiers = primaryMod | KeyModifiers.Shift };
            InvokeWindowKeyTunnel(env.Window, shiftV);
            Assert.False(shiftV.Handled);

            IClipboard? clip = env.Window.Clipboard;
            Assert.NotNull(clip);
            var data = new DataTransfer();
            data.Add(DataTransferItem.CreateText("**纯文本原样** <b>标签</b>"));
            await clip!.SetDataAsync(data);
            editor.Select(0, 0);
            await env.Window.PastePlainTextIntoEditorAsync(editor);
            Assert.StartsWith("**纯文本原样** <b>标签</b>", tab.Document.Text);
            Assert.True(tab.UndoOnce());
            Assert.DoesNotContain("**纯文本原样**", tab.Document.Text);

            var ctrlE = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.E, KeyModifiers = primaryMod };
            InvokeWindowKeyTunnel(env.Window, ctrlE);
            Assert.True(ctrlE.Handled);
            await WaitForConditionAsync(() => tab.IsPreviewMode, TestPlatform.IsWindows ? "Ctrl+E 应切入预览态" : "Cmd+E 应切入预览态");
            var ctrlE2 = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.E, KeyModifiers = primaryMod };
            InvokeWindowKeyTunnel(env.Window, ctrlE2);
            Assert.True(ctrlE2.Handled);
            await WaitForConditionAsync(() => !tab.IsPreviewMode, TestPlatform.IsWindows ? "再次 Ctrl+E 应返回编辑态" : "再次 Cmd+E 应返回编辑态");

            await TestVisualTreeExtensions.PumpUiAsync(230);
            env.Presenter.EmitShortcut("togglePreview");
            env.Presenter.EmitShortcut("togglePreview");
            await WaitForConditionAsync(() => tab.IsPreviewMode, "重复桥接 togglePreview 只应翻转一次");
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(tab.IsPreviewMode);
        }
        finally
        {
            env.Window.Close();
        }
    }

    [AvaloniaFact]
    public async Task MissingWebView2Runtime_ShowsNonModalFallback_AndAllowsReturnToEdit()
    {
        var paths = new AppPaths(TestVisualTreeExtensions.CreateTempCaseDir("mynote-no-wv2-runtime"));
        paths.EnsureDirectories();
        var presenter = new MarkdownPreviewPresenter(paths, NullAppLogger.Instance, webViewRuntimeProbeForTests: () => false);
        var hostWindow = new Window { Width = 800, Height = 600, Content = presenter };
        hostWindow.Show();
        try
        {
            await TestVisualTreeExtensions.PumpUiAsync();
            bool ok = await presenter.EnsurePageLoadedAsync(new Uri("http://127.0.0.1:59999/token/page"));
            Assert.False(ok);
            Assert.False(presenter.IsReady);
            var fallback = presenter.FindByName<Border>("FallbackPanel");
            var backButton = presenter.FindByName<Button>("FallbackReturnEditButton");
            Assert.True(fallback.IsVisible);
            Assert.False(presenter.FindByName<Panel>("WebViewHost").IsVisible);
            Assert.Contains(TestPlatform.IsWindows ? "WebView2" : "WKWebView", presenter.FindByName<TextBlock>("FallbackMessageText").Text);

            bool returnRequested = false;
            presenter.ReturnToEditRequested += (_, _) => returnRequested = true;
            backButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.True(returnRequested);
        }
        finally
        {
            hostWindow.Close();
            presenter.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ModelMissing_ProductionDiBuildsWorkspaceAndPreview_WithoutLoadingOnnx()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-preview-no-model");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        Assert.False(File.Exists(Path.Combine(paths.EmbeddingModelDirectory, "model.onnx")));

        using ServiceProvider provider = MyNote.Program.BuildServiceProvider(paths, NullAppLogger.Instance);
        var ws = provider.GetRequiredService<WorkspaceViewModel>();
        var loopback = provider.GetRequiredService<IMarkdownPreviewLoopbackServer>();
        loopback.EnsureStarted();
        Assert.True(loopback.IsRunning);

        string notesDir = Path.Combine(paths.NotesDirectory, "2026-12");
        Directory.CreateDirectory(notesDir);
        string file = Path.Combine(notesDir, "无模型.md");
        await File.WriteAllTextAsync(file, "# 无模型预览\n\n表格与正文");

        var fake = new UiFakePresenter();
        var clipboard = new UiClipboard();
        ws.PreviewPresenter = fake;
        var settingsStore = new SettingsStore(paths);
        var mainVm = new MainWindowViewModel(
            ws, new SettingsViewModel(settingsStore), settingsStore,
            new SettingsWindowService(() => new SettingsWindow()), clipboard);

        var window = new MainWindow { DataContext = mainVm, Width = 1100, Height = 700 };
        window.ConfigurePreviewPresenter(fake);
        window.Show();
        await TestVisualTreeExtensions.PumpUiAsync();
        try
        {
            var tab = (await ws.OpenNoteAsync(file))!;
            await ws.SetPreviewModeAsync(tab, true);
            Assert.True(tab.IsPreviewMode);
            Assert.Equal(1, fake.UpdateBodyCalls);
            Assert.Contains("<h1>无模型预览</h1>", tab.CachedBodyHtml);
            Assert.False(File.Exists(Path.Combine(paths.EmbeddingModelDirectory, "model.onnx")));
        }
        finally
        {
            window.Close();
            ws.Dispose();
        }

        provider.Dispose();
        Assert.False(loopback.IsRunning);
    }

    private static void InvokeWindowKeyTunnel(MainWindow window, KeyEventArgs args)
    {
        var method = typeof(MainWindow).GetMethod("OnWindowKeyDownTunnel", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(window, [window, args]);
    }

    [AvaloniaFact]
    public async Task WebViewReroutedKeyEvents_DoNotAlsoTriggerWindowTunnel_SingleHandlerPerKeyEvent()
    {
        using UiEnv env = await CreateEnvAsync();
        try
        {
            var tab = env.Workspace.Tabs.Single();
            await env.Workspace.SetPreviewModeAsync(tab, true);
            await TestVisualTreeExtensions.PumpUiAsync();

            bool collapsedBefore = env.MainVm.IsLeftPanelCollapsed;
            int saveCountBefore = tab.SaveCount;

            foreach (Key key in new[] { Key.B, Key.S, Key.E })
            {
                var rerouted = new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = key,
                    KeyModifiers = TestPlatform.PrimaryModifier,
                    Source = env.Window.MarkdownPreviewPresenter
                };
                InvokeWindowKeyTunnel(env.Window, rerouted);
                Assert.False(rerouted.Handled);
            }

            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal(collapsedBefore, env.MainVm.IsLeftPanelCollapsed);
            Assert.True(tab.IsPreviewMode);
            Assert.Equal(saveCountBefore, tab.SaveCount);

            env.Presenter.EmitShortcut("toggleLeftPanel");
            await PumpUntilAsync(() => env.MainVm.IsLeftPanelCollapsed != collapsedBefore);
            Assert.NotEqual(collapsedBefore, env.MainVm.IsLeftPanelCollapsed);
            Assert.True(tab.IsPreviewMode);

            var editorArgs = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.B,
                KeyModifiers = TestPlatform.PrimaryModifier,
                Source = env.Window.GetVisualDescendants().OfType<TextEditor>().First(e => ReferenceEquals(e.DataContext, tab))
            };
            InvokeWindowKeyTunnel(env.Window, editorArgs);
            Assert.True(editorArgs.Handled);
            Assert.Equal(collapsedBefore, env.MainVm.IsLeftPanelCollapsed);
        }
        finally
        {
            env.Window.Close();
        }
    }

    private static async Task PumpUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 60 && !condition(); i++)
        {
            await TestVisualTreeExtensions.PumpUiAsync(20);
        }
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, string message)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            await TestVisualTreeExtensions.PumpUiAsync(20);
        }

        Assert.True(condition(), message);
    }
}
