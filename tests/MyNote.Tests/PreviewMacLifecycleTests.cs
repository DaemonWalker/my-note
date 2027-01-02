using System.Runtime.CompilerServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Platform;
using Avalonia.Threading;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class PreviewMacLifecycleTests
{
    [Fact]
    public void PreviewJs_PreservesBridgePriority_AndUsesPlatformPrimaryModifierWithoutBlockingCopy()
    {
        string js = ReadEmbeddedPreviewJs();
        int bridgeMethodStart = js.IndexOf("function sendToHost(obj)", StringComparison.Ordinal);
        Assert.True(bridgeMethodStart >= 0);
        int bridgeMethodEnd = js.IndexOf("function closestFrom", bridgeMethodStart, StringComparison.Ordinal);
        Assert.True(bridgeMethodEnd > bridgeMethodStart);
        string sendToHostBody = js[bridgeMethodStart..bridgeMethodEnd];

        int invokeCSharpIdx = sendToHostBody.IndexOf("window.invokeCSharpAction", StringComparison.Ordinal);
        int chromeWebViewIdx = sendToHostBody.IndexOf("window.chrome.webview.postMessage", StringComparison.Ordinal);
        int webkitHandlerIdx = sendToHostBody.IndexOf("postAvWebViewMessage", StringComparison.Ordinal);
        Assert.True(invokeCSharpIdx >= 0 && chromeWebViewIdx > invokeCSharpIdx && webkitHandlerIdx > chromeWebViewIdx);

        Assert.Contains("Mac|iPhone|iPad", js, StringComparison.Ordinal);
        Assert.Contains("e.metaKey && !e.ctrlKey", js, StringComparison.Ordinal);
        Assert.Contains("e.ctrlKey && !e.metaKey", js, StringComparison.Ordinal);
        Assert.Contains("if (!primaryDown || e.altKey || e.shiftKey) return;", js, StringComparison.Ordinal);
        Assert.Contains("key === 'e'", js, StringComparison.Ordinal);
        Assert.Contains("key === 's'", js, StringComparison.Ordinal);
        Assert.Contains("key === 'b'", js, StringComparison.Ordinal);
        Assert.DoesNotContain("key === 'c'", js, StringComparison.Ordinal);
        Assert.DoesNotContain("key === 'v'", js, StringComparison.Ordinal);

        Assert.Contains("window.mynotePreview = {", js, StringComparison.Ordinal);
        Assert.Contains("updateBody:", js, StringComparison.Ordinal);
        Assert.Contains("refreshImages:", js, StringComparison.Ordinal);
        Assert.Contains("getScrollTop:", js, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildPreviewUnavailableMessage_UsesPlatformSpecificComponentAndSaveKey()
    {
        string unavailable = MarkdownPreviewPresenter.BuildPreviewUnavailableMessage("unavailable");
        string timeout = MarkdownPreviewPresenter.BuildPreviewUnavailableMessage("timeout");
        string exited = MarkdownPreviewPresenter.BuildPreviewUnavailableMessage("processExited");
        string disconnected = MarkdownPreviewPresenter.BuildPreviewUnavailableMessage("engineDisconnected");

        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("WebView2", unavailable, StringComparison.Ordinal);
            Assert.Contains("Ctrl+S", unavailable, StringComparison.Ordinal);
            Assert.Contains("WebView2", timeout, StringComparison.Ordinal);
            Assert.Contains("Ctrl+S", exited, StringComparison.Ordinal);
            Assert.Contains("Ctrl+S", disconnected, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("WKWebView", unavailable, StringComparison.Ordinal);
            Assert.Contains("纯文本编辑", unavailable, StringComparison.Ordinal);
            Assert.Contains("Cmd+S", unavailable, StringComparison.Ordinal);
            Assert.Contains("WKWebView", timeout, StringComparison.Ordinal);
            Assert.Contains("Cmd+S", timeout, StringComparison.Ordinal);
            Assert.Contains("进程已退出", exited, StringComparison.Ordinal);
            Assert.Contains("Cmd+S", exited, StringComparison.Ordinal);
            Assert.Contains("引擎已断开", disconnected, StringComparison.Ordinal);
            Assert.Contains("Cmd+S", disconnected, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ConfigureAppleEnvironment_DisablesHttpsUpgradeAndAppBoundDomains_KeepsDefaultsUntouched()
    {
        var args = (AppleWKWebViewEnvironmentRequestedEventArgs)RuntimeHelpers.GetUninitializedObject(
            typeof(AppleWKWebViewEnvironmentRequestedEventArgs));
        args.EnableDevTools = false;
        args.UpgradeKnownHostsToHTTPS = true;
        args.LimitsNavigationsToAppBoundDomains = true;
        args.NonPersistentDataStore = false;
        args.ScriptHandlerMessageName = "customHandler";

        MarkdownPreviewPresenter.ConfigureAppleEnvironment(args);

        Assert.False(args.UpgradeKnownHostsToHTTPS);
        Assert.False(args.LimitsNavigationsToAppBoundDomains);
        Assert.False(args.NonPersistentDataStore);
        Assert.Equal("customHandler", args.ScriptHandlerMessageName);
    }

    [AvaloniaFact]
    public async Task MissingRuntimeProbe_ReturnsFalse_AndShowsPlatformSpecificFallbackWithoutThrowing()
    {
        var paths = new AppPaths(TestVisualTreeExtensions.CreateTempCaseDir("mynote-missing-runtime"));
        paths.EnsureDirectories();
        var presenter = new MarkdownPreviewPresenter(paths, NullAppLogger.Instance, webViewRuntimeProbeForTests: () => false);
        try
        {
            bool ok = await presenter.EnsurePageLoadedAsync(new Uri("http://127.0.0.1:59999/0123456789abcdef0123456789abcdef/page"));
            Assert.False(ok);
            Assert.False(presenter.IsReady);
            Assert.True(FallbackVisible(presenter));
            Assert.False(presenter.FindControl<Panel>("WebViewHost")!.IsVisible);
            string text = presenter.FindControl<TextBlock>("FallbackMessageText")!.Text ?? string.Empty;
            if (OperatingSystem.IsWindows())
            {
                Assert.Contains("WebView2", text, StringComparison.Ordinal);
                Assert.Contains("Ctrl+S", text, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("WKWebView", text, StringComparison.Ordinal);
                Assert.Contains("纯文本", text, StringComparison.Ordinal);
                Assert.Contains("Cmd+S", text, StringComparison.Ordinal);
            }
        }
        finally
        {
            presenter.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task Timeout_ThenLateProbeSuccess_DoesNotRestoreIsReadyOrHideFallback()
    {
        var (presenter, uri) = CreateScriptedPresenter(TimeSpan.FromMilliseconds(150));
        var probeGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int probeCalls = 0;
        presenter.ScriptInvokerForTests = (_, _) =>
        {
            probeCalls++;
            return probeGate.Task;
        };

        try
        {
            Task<bool> loading = presenter.EnsurePageLoadedAsync(uri);
            presenter.HandleNavigationCompleted(uri, true);
            await WaitUntilAsync(() => probeCalls == 1, TimeSpan.FromSeconds(2));

            bool timedOutResult = await loading.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(timedOutResult);
            Assert.False(presenter.IsReady);
            Assert.True(FallbackVisible(presenter));

            probeGate.TrySetResult("true");
            await Task.Delay(80);
            Dispatcher.UIThread.RunJobs();
            Assert.False(presenter.IsReady);
            Assert.True(FallbackVisible(presenter));
            Assert.False(string.IsNullOrWhiteSpace(presenter.LastFallbackMessageForTests));
        }
        finally
        {
            probeGate.TrySetResult("true");
            presenter.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ExternalCancellation_ThrowsWithoutFallback_AndIgnoresLateProbeSuccess()
    {
        var (presenter, uri) = CreateScriptedPresenter(TimeSpan.FromSeconds(10));
        var probeGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int probeCalls = 0;
        presenter.ScriptInvokerForTests = (_, _) =>
        {
            probeCalls++;
            return probeGate.Task;
        };
        using var cts = new CancellationTokenSource();

        try
        {
            Task<bool> loading = presenter.EnsurePageLoadedAsync(uri, cts.Token);
            presenter.HandleNavigationCompleted(uri, true);
            await WaitUntilAsync(() => probeCalls == 1, TimeSpan.FromSeconds(2));
            Assert.NotNull(presenter.PageLoadCompletionForTests);
            Assert.False(presenter.PageLoadCompletionForTests!.Task.IsCompleted);

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await loading.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(presenter.IsReady);
            Assert.False(FallbackVisible(presenter));

            probeGate.TrySetResult("true");
            presenter.HandleNavigationCompleted(uri, true);
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
            Assert.False(presenter.IsReady);
            Assert.False(FallbackVisible(presenter));
        }
        finally
        {
            probeGate.TrySetResult("true");
            presenter.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ReentrantLoad_SupersedesOldCompletionWithoutHanging_AndOnlyLatestCompletesReady()
    {
        var (presenter, uri) = CreateScriptedPresenter(TimeSpan.FromSeconds(10));
        presenter.ScriptInvokerForTests = (_, _) => Task.FromResult<string?>("true");

        try
        {
            Task<bool> first = presenter.EnsurePageLoadedAsync(uri);
            TaskCompletionSource<bool>? oldCompletion = presenter.PageLoadCompletionForTests;
            Assert.NotNull(oldCompletion);

            Task<bool> second = presenter.EnsurePageLoadedAsync(uri);
            Assert.NotNull(presenter.PageLoadCompletionForTests);
            Assert.NotSame(oldCompletion, presenter.PageLoadCompletionForTests);
            Assert.True(oldCompletion.Task.IsCompleted);
            Assert.False(await oldCompletion.Task);
            Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(2)));

            presenter.HandleNavigationCompleted(uri, true);
            Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(presenter.IsReady);
            Assert.False(FallbackVisible(presenter));

            presenter.HandleNavigationCompleted(uri, false);
            await Task.Delay(30);
            Assert.True(presenter.IsReady);
        }
        finally
        {
            presenter.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ProcessTermination_CompletesWaiter_AndSpecificFallbackIsNotOverwritten()
    {
        var (presenter, uri) = CreateScriptedPresenter(TimeSpan.FromSeconds(10));

        try
        {
            Task<bool> pending = presenter.EnsurePageLoadedAsync(uri);
            Assert.NotNull(presenter.PageLoadCompletionForTests);
            Assert.False(presenter.PageLoadCompletionForTests!.Task.IsCompleted);

            presenter.HandleProcessTerminated();
            bool result = await pending.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(result);
            Assert.False(presenter.IsReady);
            Assert.True(FallbackVisible(presenter));

            string text = presenter.FindControl<TextBlock>("FallbackMessageText")!.Text ?? string.Empty;
            Assert.Contains("进程已退出", text, StringComparison.Ordinal);
            Assert.Contains(OperatingSystem.IsWindows() ? "Ctrl+S" : "Cmd+S", text, StringComparison.Ordinal);
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(text, presenter.FindControl<TextBlock>("FallbackMessageText")!.Text);
        }
        finally
        {
            presenter.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task AdapterDestroyed_CompletesWaiter_RecreatesWebViewOnNextRetry_AndKeepsDisconnectMessage()
    {
        var (presenter, uri) = CreateScriptedPresenter(TimeSpan.FromSeconds(10));

        try
        {
            Task<bool> first = presenter.EnsurePageLoadedAsync(uri);
            var oldWebView = presenter.WebViewForTests;
            Assert.NotNull(oldWebView);

            presenter.HandleAdapterDestroyed();
            Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(2)));
            string disconnectText = presenter.FindControl<TextBlock>("FallbackMessageText")!.Text ?? string.Empty;
            Assert.Contains("引擎已断开", disconnectText, StringComparison.Ordinal);
            Assert.Contains(OperatingSystem.IsWindows() ? "Ctrl+S" : "Cmd+S", disconnectText, StringComparison.Ordinal);

            Task<bool> retry = presenter.EnsurePageLoadedAsync(uri);
            Assert.NotNull(presenter.WebViewForTests);
            Assert.NotSame(oldWebView, presenter.WebViewForTests);

            presenter.HandleNavigationCompleted(uri, true);
            Assert.True(await retry.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(presenter.IsReady);
            Assert.False(FallbackVisible(presenter));
        }
        finally
        {
            presenter.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ProbeFalse_ShowsFailureWithoutSettingIsReady()
    {
        var paths = new AppPaths(TestVisualTreeExtensions.CreateTempCaseDir("mynote-probe-false"));
        paths.EnsureDirectories();
        var presenter = new MarkdownPreviewPresenter(paths, NullAppLogger.Instance, webViewRuntimeProbeForTests: () => true)
        {
            PageLoadTimeout = TimeSpan.FromSeconds(10),
            ScriptInvokerForTests = (_, _) => Task.FromResult<string?>("false")
        };
        var uri = new Uri("http://127.0.0.1:43210/0123456789abcdef0123456789abcdef/page");
        try
        {
            Task<bool> loading = presenter.EnsurePageLoadedAsync(uri);
            presenter.HandleNavigationCompleted(uri, true);
            Assert.False(await loading.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.False(presenter.IsReady);
            Assert.True(presenter.FindControl<Border>("FallbackPanel")!.IsVisible);
        }
        finally
        {
            presenter.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ViewModel_EnsurePageReturnsFalse_DoesNotCallUpdateOrRetryEnsureAgain()
    {
        var paths = new AppPaths(TestVisualTreeExtensions.CreateTempCaseDir("mynote-vm-ensure-false"));
        paths.EnsureDirectories();
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        using var drafts = new DraftStore(paths, NullAppLogger.Instance);
        var logger = new RecordingLogger();
        var statuses = new List<string>();
        var loopback = new StubLoopback();
        var presenter = new StubPresenter { EnsureResult = false };
        var renderer = new MarkdownPreviewHtmlRenderer(paths.NotesDirectory);
        var workspace = new WorkspaceViewModel(
            paths, noteFiles, drafts, new FakeNoteDialogService(), null, statuses.Add, logger,
            TimeSpan.FromMinutes(10), null, renderer, loopback, null)
        {
            PreviewPresenter = presenter
        };
        try
        {
            NoteInfo note = await noteFiles.CreateAsync("2027-01", "cancel-preview.md");
            await File.WriteAllTextAsync(note.FilePath, "# 标题\n\n正文");
            EditorTabViewModel tab = (await workspace.OpenNoteAsync(note.FilePath))!;
            workspace.SelectTab(tab);

            await workspace.SetPreviewModeAsync(tab, true);

            Assert.True(tab.IsPreviewMode);
            Assert.Equal(1, presenter.EnsureCalls);
            Assert.Equal(0, presenter.UpdateCalls);
            Assert.DoesNotContain(logger.Entries, e => e.Level == AppLogLevel.Error);
        }
        finally
        {
            workspace.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task ViewModel_EnsurePageThrowsOperationCanceled_IsSilentWithoutErrorLog()
    {
        var paths = new AppPaths(TestVisualTreeExtensions.CreateTempCaseDir("mynote-vm-ensure-oce"));
        paths.EnsureDirectories();
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        using var drafts = new DraftStore(paths, NullAppLogger.Instance);
        var logger = new RecordingLogger();
        var statuses = new List<string>();
        var loopback = new StubLoopback();
        var presenter = new StubPresenter { EnsureError = new OperationCanceledException("user cancel") };
        var renderer = new MarkdownPreviewHtmlRenderer(paths.NotesDirectory);
        var workspace = new WorkspaceViewModel(
            paths, noteFiles, drafts, new FakeNoteDialogService(), null, statuses.Add, logger,
            TimeSpan.FromMinutes(10), null, renderer, loopback, null)
        {
            PreviewPresenter = presenter
        };
        try
        {
            NoteInfo note = await noteFiles.CreateAsync("2027-01", "cancel-oce.md");
            await File.WriteAllTextAsync(note.FilePath, "# 标题\n\n正文");
            EditorTabViewModel tab = (await workspace.OpenNoteAsync(note.FilePath))!;
            workspace.SelectTab(tab);

            await workspace.SetPreviewModeAsync(tab, true);

            Assert.Equal(1, presenter.EnsureCalls);
            Assert.Equal(0, presenter.UpdateCalls);
            Assert.DoesNotContain(logger.Entries, e => e.Level == AppLogLevel.Error);
            Assert.DoesNotContain(statuses, s => s.Contains("预览生成失败", StringComparison.Ordinal));
        }
        finally
        {
            workspace.Dispose();
        }
    }

    private sealed class RecordingLogger : IAppLogger
    {
        public string? LogDirectory => null;
        public List<(AppLogLevel Level, string Message)> Entries { get; } = new();
        public void Log(AppLogLevel level, string message, Exception? exception = null)
            => Entries.Add((level, message));
    }

    private sealed class StubLoopback : IMarkdownPreviewLoopbackServer
    {
        public bool IsRunning { get; private set; }
        public string BaseUrl => "http://127.0.0.1:59999/faketoken/";
        public Uri PageUri => new(BaseUrl + "page");
        public int Port => 59999;
        public void EnsureStarted() => IsRunning = true;
        public void Dispose() => IsRunning = false;
    }

    private sealed class StubPresenter : IMarkdownPreviewPresenter
    {
        public bool EnsureResult { get; init; }
        public Exception? EnsureError { get; init; }
        public int EnsureCalls { get; private set; }
        public int UpdateCalls { get; private set; }
        public bool IsReady => true;
        public string? CurrentTabId => null;
        public long CurrentHtmlVersion => 0;
        public event EventHandler<MarkdownPreviewLinkEventArgs>? LinkClicked { add { } remove { } }
        public event EventHandler<MarkdownPreviewShortcutEventArgs>? ShortcutRequested { add { } remove { } }
        public event EventHandler<MarkdownPreviewCopyCodeEventArgs>? CopyCodeRequested { add { } remove { } }
        public event EventHandler<MarkdownPreviewScrollEventArgs>? ScrollChanged { add { } remove { } }

        public Task<bool> EnsurePageLoadedAsync(Uri pageUri, CancellationToken cancellationToken = default)
        {
            EnsureCalls++;
            if (EnsureError != null) return Task.FromException<bool>(EnsureError);
            return Task.FromResult(EnsureResult);
        }

        public Task<bool> UpdateBodyAsync(string html, double scrollTop, string tabId, long htmlVersion, string imageVersion, CancellationToken cancellationToken = default)
        {
            UpdateCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> RefreshImagesAsync(string imageVersion, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<double?> GetScrollTopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<double?>(0);

        public void FocusPreview() { }
        public bool TryCopySelection() => false;
        public void Dispose() { }

    }

    private static bool FallbackVisible(MarkdownPreviewPresenter presenter)
        => presenter.FindControl<Border>("FallbackPanel")!.IsVisible;

    private static (MarkdownPreviewPresenter, Uri) CreateScriptedPresenter(TimeSpan timeout)
    {
        var paths = new AppPaths(TestVisualTreeExtensions.CreateTempCaseDir("mynote-presenter-state"));
        paths.EnsureDirectories();
        var presenter = new MarkdownPreviewPresenter(paths, NullAppLogger.Instance, webViewRuntimeProbeForTests: () => true)
        {
            PageLoadTimeout = timeout,
            ScriptInvokerForTests = (_, _) => Task.FromResult<string?>("true")
        };
        return (presenter, new Uri("http://127.0.0.1:43210/0123456789abcdef0123456789abcdef/page"));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition timed out.");
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static string ReadEmbeddedPreviewJs()
    {
        using var stream = typeof(MarkdownPreviewPresenter).Assembly.GetManifestResourceStream("MyNote.MarkdownPreview.preview.js");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

