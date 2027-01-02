using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using MyNote.Infrastructure;
using MyNote.Services;
using MyNote.ViewModels;

namespace MyNote.Views;

public partial class MarkdownPreviewPresenter : UserControl, IMarkdownPreviewPresenter
{
    private readonly AppPaths _paths;
    private readonly IAppLogger? _logger;
    private readonly Func<bool>? _runtimeProbeForTests;
    private NativeWebView? _webView;
    private Uri? _pageUri;
    private TaskCompletionSource<bool>? _pageLoadCompletion;
    private readonly SemaphoreSlim _invokeGate = new(1, 1);
    private CancellationTokenSource _lifetimeCts = new();
    private bool _disposed;
    private long _navigationGeneration;
    private long _lastNavigatedGeneration = -1;
    private bool _navigationInFlight;
    private bool _adapterBroken;
    private string? _lastFallbackMessage;
    private PreviewFailureKind _failureKind;

    internal const string ShellReadyProbeScript = "typeof window.mynotePreview === 'object' && window.mynotePreview !== null";

    internal TimeSpan PageLoadTimeout { get; set; } = TimeSpan.FromSeconds(15);

    internal Func<string, CancellationToken, Task<string?>>? ScriptInvokerForTests { get; set; }

    internal TaskCompletionSource<bool>? PageLoadCompletionForTests => _pageLoadCompletion;

    internal NativeWebView? WebViewForTests => _webView;

    internal string? LastFallbackMessageForTests => _lastFallbackMessage;

    internal bool IsFallbackVisibleForSmoke => FallbackPanel.IsVisible;

    internal async Task<string?> EvaluateSmokeScriptAsync(string script, CancellationToken cancellationToken = default)
        => await InvokeScriptSerialAsync(script, cancellationToken);

    private enum PreviewFailureKind
    {
        None,
        Generic,
        ProcessExited,
        EngineDisconnected
    }

    public MarkdownPreviewPresenter()
        : this(ResolveAppPaths(), App.Services?.GetService<IAppLogger>())
    {
    }

    public MarkdownPreviewPresenter(AppPaths paths, IAppLogger? logger = null, Func<bool>? webViewRuntimeProbeForTests = null)
    {
        _paths = paths;
        _logger = logger;
        _runtimeProbeForTests = webViewRuntimeProbeForTests;
        InitializeComponent();
        Background = new SolidColorBrush(Color.Parse("#FAF8F2"));
    }

    public bool IsReady { get; private set; }

    public string? CurrentTabId { get; private set; }

    public long CurrentHtmlVersion { get; private set; }

    public event EventHandler<MarkdownPreviewLinkEventArgs>? LinkClicked;
    public event EventHandler<MarkdownPreviewShortcutEventArgs>? ShortcutRequested;
    public event EventHandler<MarkdownPreviewCopyCodeEventArgs>? CopyCodeRequested;
    public event EventHandler<MarkdownPreviewScrollEventArgs>? ScrollChanged;
    public event EventHandler? ReturnToEditRequested;

    private void OnFallbackReturnEditClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ReturnToEditRequested?.Invoke(this, EventArgs.Empty);
    }

    private static AppPaths ResolveAppPaths()
        => App.Services?.GetService<AppPaths>() ?? new AppPaths();

    public async Task<bool> EnsurePageLoadedAsync(Uri pageUri, CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() => EnsurePageLoadedAsync(pageUri, cancellationToken));
        }

        ObjectDisposedException.ThrowIf(_disposed, this);

        if (IsReady && _pageUri != null
            && string.Equals(_pageUri.AbsoluteUri, pageUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (_webView == null && !TryCheckWebViewRuntime())
        {
            ShowFallback(BuildPreviewUnavailableMessage("unavailable"), PreviewFailureKind.Generic);
            return false;
        }

        long generation = ++_navigationGeneration;
        _pageLoadCompletion?.TrySetResult(false);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pageLoadCompletion = completion;
        _navigationInFlight = false;
        _failureKind = PreviewFailureKind.None;
        _lastFallbackMessage = null;

        try
        {
            if (_webView != null && _adapterBroken)
            {
                DetachWebView(_webView);
                _webView = null;
            }

            if (_webView == null)
            {
                _adapterBroken = false;
                        _webView = CreateWebView();
                WebViewHost.Children.Add(_webView);
            }

            bool samePage = _pageUri != null
                && string.Equals(_pageUri.AbsoluteUri, pageUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
            bool needsNavigate = !samePage || !IsReady;
            _pageUri = pageUri;
            if (needsNavigate)
            {
                IsReady = false;
                _navigationInFlight = true;
                WebViewHost.IsVisible = true;
                _lastNavigatedGeneration = generation;
                _webView.Navigate(pageUri);
            }
            else
            {
                completion.TrySetResult(true);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            InvalidateLoadAttempt(generation, completion);
            throw;
        }
        catch (Exception ex)
        {
            InvalidateLoadAttempt(generation, completion);
            IsReady = false;
            _logger?.Log(AppLogLevel.Warn, "创建或导航预览 WebView 失败（阶段=create-or-navigate，类型=" + ex.GetType().Name + "）", ex);
            ShowFallback(BuildPreviewUnavailableMessage("unavailable"), PreviewFailureKind.Generic);
            return false;
        }

        Task timeoutTask = Task.Delay(PageLoadTimeout, CancellationToken.None);
        Task externalCancelTask = cancellationToken.CanBeCanceled
            ? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
            : Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
        Task lifetimeCancelTask = Task.Delay(Timeout.InfiniteTimeSpan, _lifetimeCts.Token);

        Task finished = await Task.WhenAny(completion.Task, timeoutTask, externalCancelTask, lifetimeCancelTask);

        if (_disposed || _lifetimeCts.IsCancellationRequested || ReferenceEquals(finished, lifetimeCancelTask))
        {
            InvalidateLoadAttempt(generation, completion);
            return false;
        }

        if (cancellationToken.IsCancellationRequested || ReferenceEquals(finished, externalCancelTask))
        {
            bool wasCurrent = InvalidateLoadAttempt(generation, completion);
            if (wasCurrent) IsReady = false;
            throw new OperationCanceledException(cancellationToken);
        }

        if (ReferenceEquals(finished, completion.Task))
        {
            bool ok = await completion.Task;
            if (generation != _navigationGeneration || _disposed)
            {
                return false;
            }

            if (ok)
            {
                IsReady = true;
                _navigationInFlight = false;
                HideFallback();
                return true;
            }

            IsReady = false;
            _navigationInFlight = false;
            if (!IsTerminalFailureKind(_failureKind))
            {
                ShowFallback(BuildPreviewUnavailableMessage("unavailable"), PreviewFailureKind.Generic);
            }

            return false;
        }

        if (generation != _navigationGeneration || _disposed)
        {
            return false;
        }

        InvalidateLoadAttempt(generation, completion);
        IsReady = false;
        _logger?.Log(AppLogLevel.Warn, "预览页面加载超时（阶段=timeout，origin=" + FormatOrigin(pageUri) + "）");
        ShowFallback(BuildPreviewUnavailableMessage("timeout"), PreviewFailureKind.Generic);
        return false;
    }

    internal static string BuildPreviewUnavailableMessage(string scenario)
    {
        if (OperatingSystem.IsWindows())
        {
            return scenario switch
            {
                "processExited" => "Markdown 预览进程已退出，可切回编辑态后重新进入预览，正文编辑与 Ctrl+S 保存不受影响。",
                "engineDisconnected" => "Markdown 预览引擎已断开，可切回编辑态后重新进入预览重试，或继续使用纯文本编辑与 Ctrl+S 保存。",
                _ => "Markdown 预览不可用：未检测到可用的 WebView2 运行时或初始化失败，可继续使用纯文本编辑与 Ctrl+S 保存。"
            };
        }

        return scenario switch
        {
            "processExited" => "Markdown 预览进程已退出，可切回编辑态后重新进入预览重试，或继续使用纯文本编辑与 Cmd+S 保存。",
            "engineDisconnected" => "Markdown 预览引擎已断开，可切回编辑态后重新进入预览重试，或继续使用纯文本编辑与 Cmd+S 保存。",
            _ => "Markdown 预览不可用：未能初始化系统预览组件（WKWebView）或加载超时，可继续使用纯文本编辑与 Cmd+S 保存。"
        };
    }

    private static bool IsTerminalFailureKind(PreviewFailureKind kind)
        => kind is PreviewFailureKind.ProcessExited or PreviewFailureKind.EngineDisconnected;

    private bool InvalidateLoadAttempt(long generation, TaskCompletionSource<bool> completion)
    {
        completion.TrySetResult(false);
        if (generation != _navigationGeneration) return false;
        _navigationGeneration++;
        _navigationInFlight = false;
        return true;
    }

    private static string FormatOrigin(Uri uri) => uri.GetLeftPart(UriPartial.Authority);

    private bool TryCheckWebViewRuntime()
    {
        if (_runtimeProbeForTests != null)
        {
            try
            {
                return _runtimeProbeForTests();
            }
            catch (Exception ex)
            {
                _logger?.Log(AppLogLevel.Warn, "预览运行时探针异常（阶段=runtime-probe，类型=" + ex.GetType().Name + "）", ex);
                ShowFallback(BuildPreviewUnavailableMessage("unavailable"), PreviewFailureKind.Generic);
                return false;
            }
        }

        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            if (WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebView2) is DetailedWebViewAdapterInfo info
                && (!info.IsInstalled || !info.IsSupported))
            {
                ShowFallback(BuildPreviewUnavailableMessage("unavailable"), PreviewFailureKind.Generic);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Warn, "WebView2 能力检测失败（阶段=runtime-check，类型=" + ex.GetType().Name + "）", ex);
            ShowFallback(BuildPreviewUnavailableMessage("unavailable"), PreviewFailureKind.Generic);
            return false;
        }
    }

    private NativeWebView CreateWebView()
    {
        var webView = new NativeWebView
        {
            Background = new SolidColorBrush(Color.Parse("#FAF8F2"))
        };
        if (OperatingSystem.IsWindows())
        {
            webView.AdapterPreference = new[] { WebViewAdapterType.WebView2 };
        }

        webView.EnvironmentRequested += OnEnvironmentRequested;
        webView.NavigationStarted += OnNavigationStarted;
        webView.NavigationCompleted += OnNavigationCompleted;
        webView.NewWindowRequested += OnNewWindowRequested;
        webView.WebMessageReceived += OnWebMessageReceived;
        webView.AdapterCreated += OnAdapterCreated;
        webView.AdapterDestroyed += OnAdapterDestroyed;
        webView.ProcessTerminated += OnProcessTerminated;
        return webView;
    }

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        e.EnableDevTools = false;
        if (e is WindowsWebView2EnvironmentRequestedEventArgs wv2 && OperatingSystem.IsWindows())
        {
            string dataFolder = Path.Combine(_paths.DataDirectory, "webview2");
            try { Directory.CreateDirectory(dataFolder); } catch { }
            wv2.UserDataFolder = dataFolder;
            wv2.Language = "zh-CN";
            wv2.ExperimentalOffscreen = false;
        }
        else if (e is AppleWKWebViewEnvironmentRequestedEventArgs apple)
        {
            ConfigureAppleEnvironment(apple);
        }
    }

    internal static void ConfigureAppleEnvironment(AppleWKWebViewEnvironmentRequestedEventArgs apple)
    {
        apple.UpgradeKnownHostsToHTTPS = false;
        apple.LimitsNavigationsToAppBoundDomains = false;
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        if (_disposed || !_navigationInFlight || _pageUri == null || _webView == null) return;
        if (IsReady || _pageLoadCompletion == null || _pageLoadCompletion.Task.IsCompleted) return;
        if (_lastNavigatedGeneration == _navigationGeneration) return;

        long currentGeneration = _navigationGeneration;
        TaskCompletionSource<bool> completion = _pageLoadCompletion;
        _lastNavigatedGeneration = currentGeneration;
        try
        {
            _webView.Navigate(_pageUri);
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Warn, "适配器就绪后导航失败（阶段=adapter-navigate，类型=" + ex.GetType().Name + "）", ex);
            InvalidateLoadAttempt(currentGeneration, completion);
        }
    }

    private void OnAdapterDestroyed(object? sender, WebViewAdapterEventArgs e) => HandleAdapterDestroyed();

    internal void HandleAdapterDestroyed()
    {
        if (_disposed) return;

        _adapterBroken = true;
        _navigationGeneration++;
        _navigationInFlight = false;
        IsReady = false;
        _pageLoadCompletion?.TrySetResult(false);
        _logger?.Log(AppLogLevel.Warn, "预览引擎适配器已断开（阶段=adapter-destroyed）");
        ShowFallback(BuildPreviewUnavailableMessage("engineDisconnected"), PreviewFailureKind.EngineDisconnected);
    }

    private void OnProcessTerminated(object? sender, WebViewProcessTerminatedEventArgs e) => HandleProcessTerminated();

    internal void HandleProcessTerminated()
    {
        if (_disposed) return;

        _navigationGeneration++;
        _navigationInFlight = false;
        IsReady = false;
        _pageLoadCompletion?.TrySetResult(false);
        _logger?.Log(AppLogLevel.Warn, "预览进程已退出（阶段=process-terminated）");
        ShowFallback(BuildPreviewUnavailableMessage("processExited"), PreviewFailureKind.ProcessExited);
    }

    private void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        Uri? request = e.Request;
        if (request == null)
        {
            e.Cancel = true;
            return;
        }

        bool isShell = _pageUri != null
            && string.Equals(request.GetLeftPart(UriPartial.Path), _pageUri.GetLeftPart(UriPartial.Path), StringComparison.OrdinalIgnoreCase);
        if (isShell)
        {
            return;
        }

        e.Cancel = true;
        if (_pageUri != null
            && string.Equals(request.GetLeftPart(UriPartial.Authority), _pageUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = Dispatcher.UIThread.InvokeAsync(() =>
            LinkClicked?.Invoke(this, new MarkdownPreviewLinkEventArgs { Href = request.AbsoluteUri }));
    }

    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
        => HandleNavigationCompleted(e.Request, e.IsSuccess);

    internal void HandleNavigationCompleted(Uri? request, bool isSuccess)
    {
        if (_disposed || request == null || _pageUri == null || !_navigationInFlight) return;
        if (!string.Equals(request.GetLeftPart(UriPartial.Path), _pageUri.GetLeftPart(UriPartial.Path), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        TaskCompletionSource<bool>? completion = _pageLoadCompletion;
        if (completion == null || completion.Task.IsCompleted) return;

        long generation = _navigationGeneration;
        if (!isSuccess)
        {
            if (InvalidateLoadAttempt(generation, completion))
            {
                IsReady = false;
                if (!IsTerminalFailureKind(_failureKind))
                {
                    ShowFallback(BuildPreviewUnavailableMessage("loadFailed"), PreviewFailureKind.Generic);
                }
            }

            return;
        }

        _ = VerifyShellAndCompleteAsync(generation, completion);
    }

    private async Task VerifyShellAndCompleteAsync(long generation, TaskCompletionSource<bool> completion)
    {
        string? probeResult = null;
        Exception? probeError = null;
        try
        {
            probeResult = await InvokeScriptSerialAsync(ShellReadyProbeScript, CancellationToken.None);
        }
        catch (Exception ex)
        {
            probeError = ex;
        }

        if (_disposed || generation != _navigationGeneration
            || !ReferenceEquals(completion, _pageLoadCompletion) || completion.Task.IsCompleted)
        {
            return;
        }

        if (probeError == null && TryReadJsonBool(probeResult))
        {
            IsReady = true;
            _navigationInFlight = false;
            HideFallback();
            completion.TrySetResult(true);
            return;
        }

        IsReady = false;
        if (probeError != null)
        {
            _logger?.Log(AppLogLevel.Warn, "预览就绪探针异常（阶段=probe，类型=" + probeError.GetType().Name + "）", probeError);
        }
        else
        {
            _logger?.Log(AppLogLevel.Warn, "预览就绪探针未通过（阶段=probe，结果=non-true）");
        }

        if (!IsTerminalFailureKind(_failureKind))
        {
            ShowFallback(BuildPreviewUnavailableMessage("loadFailed"), PreviewFailureKind.Generic);
        }

        InvalidateLoadAttempt(generation, completion);
    }

    private void OnNewWindowRequested(object? sender, WebViewNewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        Uri? request = e.Request;
        if (request == null || _disposed) return;
        if (_pageUri != null
            && string.Equals(request.GetLeftPart(UriPartial.Authority), _pageUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = Dispatcher.UIThread.InvokeAsync(() =>
            LinkClicked?.Invoke(this, new MarkdownPreviewLinkEventArgs { Href = request.AbsoluteUri }));
    }

    private void OnWebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        string? body = e.Body;
        if (!MarkdownPreviewBridgeMessageParser.TryParse(body, out MarkdownPreviewBridgeMessage? message) || message == null)
        {
            if (body?.Length > MarkdownPreviewBridgeMessageParser.MaxEnvelopeLength)
            {
                _logger?.Log(AppLogLevel.Warn, "忽略超过大小上限的预览 WebView 消息");
            }

            return;
        }

        _ = Dispatcher.UIThread.InvokeAsync(() => DispatchBridgeMessage(message));
    }

    internal void DispatchBridgeMessage(MarkdownPreviewBridgeMessage message)
    {
        if (_disposed) return;
        switch (message.Type)
        {
            case "openLink":
                LinkClicked?.Invoke(this, new MarkdownPreviewLinkEventArgs
                {
                    Href = message.Href ?? string.Empty,
                    Label = message.Label,
                    TabId = CurrentTabId
                });
                break;
            case "copyCode":
                CopyCodeRequested?.Invoke(this, new MarkdownPreviewCopyCodeEventArgs { Code = message.Code ?? string.Empty });
                break;
            case "shortcut":
                if (!string.IsNullOrEmpty(message.Action))
                {
                    ShortcutRequested?.Invoke(this, new MarkdownPreviewShortcutEventArgs { Action = message.Action });
                }

                break;
            case "scroll":
                if (!string.IsNullOrEmpty(message.TabId) && !string.Equals(message.TabId, CurrentTabId, StringComparison.Ordinal))
                {
                    return;
                }

                ScrollChanged?.Invoke(this, new MarkdownPreviewScrollEventArgs
                {
                    ScrollTop = message.ScrollTop,
                    TabId = message.TabId ?? CurrentTabId
                });
                break;
        }
    }

    public async Task<bool> UpdateBodyAsync(
        string html,
        double scrollTop,
        string tabId,
        long htmlVersion,
        string imageVersion,
        CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await Dispatcher.UIThread.InvokeAsync(() => UpdateBodyAsync(html, scrollTop, tabId, htmlVersion, imageVersion, cancellationToken));
        }

        if (_disposed) return false;

        if (!IsReady || _webView == null)
        {
            if (_pageUri == null || !await EnsurePageLoadedAsync(_pageUri, cancellationToken)) return false;
        }

        string script = $"window.mynotePreview.updateBody({JsonSerializer.Serialize(html)}, {scrollTop.ToString("R", CultureInfo.InvariantCulture)}, {JsonSerializer.Serialize(tabId)})";
        string? result = await InvokeScriptSerialAsync(script, cancellationToken);
        bool ok = TryReadJsonBool(result);
        if (ok)
        {
            CurrentTabId = tabId;
            CurrentHtmlVersion = htmlVersion;
            if (!string.IsNullOrWhiteSpace(imageVersion) && imageVersion != "0")
            {
                await RefreshImagesAsync(imageVersion, cancellationToken);
            }
        }

        return ok;
    }

    public async Task<bool> RefreshImagesAsync(string imageVersion, CancellationToken cancellationToken = default)
    {
        if (_disposed || _webView == null || !IsReady) return false;
        string script = $"window.mynotePreview.refreshImages({JsonSerializer.Serialize(imageVersion)})";
        string? result = await InvokeScriptSerialAsync(script, cancellationToken);
        return result != null;
    }

    public async Task<double?> GetScrollTopAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || _webView == null || !IsReady) return null;
        string? result = await InvokeScriptSerialAsync("window.mynotePreview.getScrollTop()", cancellationToken);
        if (result == null) return null;
        try { return JsonSerializer.Deserialize<double>(result); }
        catch (JsonException) { return null; }
    }

    private async Task<string?> InvokeScriptSerialAsync(string script, CancellationToken cancellationToken)
    {
        await _invokeGate.WaitAsync(cancellationToken);
        try
        {
            if (ScriptInvokerForTests != null)
            {
                return await ScriptInvokerForTests(script, cancellationToken);
            }

            if (_webView == null || _disposed) return null;
            return await _webView.InvokeScript(script);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Warn, "预览脚本执行失败（类型=" + ex.GetType().Name + "）", ex);
            return null;
        }
        finally
        {
            _invokeGate.Release();
        }
    }

    private static bool TryReadJsonBool(string? raw)
    {
        if (raw == null) return false;
        try { return JsonSerializer.Deserialize<bool>(raw); }
        catch (JsonException) { return false; }
    }

    public void FocusPreview()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(FocusPreview);
            return;
        }

        if (!_disposed && IsReady && _webView != null)
        {
            _webView.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
        }
    }

    public bool TryCopySelection()
    {
        if (_webView?.TryGetCommandManager() is { } commands)
        {
            commands.Copy();
            return true;
        }

        return false;
    }

    private void ShowFallback(string message, PreviewFailureKind kind)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            _lastFallbackMessage = message;
            _failureKind = kind;
            FallbackMessageText.Text = message;
            FallbackPanel.IsVisible = true;
            WebViewHost.IsVisible = false;
        }
        else
        {
            Dispatcher.UIThread.Post(() => ShowFallback(message, kind));
        }
    }

    private void HideFallback()
    {
        _lastFallbackMessage = null;
        _failureKind = PreviewFailureKind.None;
        FallbackPanel.IsVisible = false;
        WebViewHost.IsVisible = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.InvokeAsync(Dispose);
            return;
        }

        _disposed = true;
        _lifetimeCts.Cancel();
        _navigationGeneration++;
        _navigationInFlight = false;
        IsReady = false;
        _pageLoadCompletion?.TrySetResult(false);

        if (_webView != null)
        {
            DetachWebView(_webView);
            _webView = null;
        }

        _lifetimeCts.Dispose();
    }

    private void DetachWebView(NativeWebView webView)
    {
        webView.EnvironmentRequested -= OnEnvironmentRequested;
        webView.NavigationStarted -= OnNavigationStarted;
        webView.NavigationCompleted -= OnNavigationCompleted;
        webView.NewWindowRequested -= OnNewWindowRequested;
        webView.WebMessageReceived -= OnWebMessageReceived;
        webView.AdapterCreated -= OnAdapterCreated;
        webView.AdapterDestroyed -= OnAdapterDestroyed;
        webView.ProcessTerminated -= OnProcessTerminated;
        WebViewHost.Children.Remove(webView);
    }
}
