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
            ShowFallback("Markdown 预览不可用：未检测到可用的 WebView2 运行时或初始化失败，可继续使用纯文本编辑与 Ctrl+S 保存。");
            return false;
        }

        try
        {
            if (_webView == null)
            {
                _webView = CreateWebView();
                WebViewHost.Children.Add(_webView);
            }

            bool samePage = _pageUri != null
                && string.Equals(_pageUri.AbsoluteUri, pageUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
            bool needsNavigate = !samePage || !IsReady;
            _pageUri = pageUri;
            if (_pageLoadCompletion == null || _pageLoadCompletion.Task.IsCompleted)
            {
                _pageLoadCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            if (needsNavigate)
            {
                IsReady = false;
                WebViewHost.IsVisible = true;
                _webView.Navigate(pageUri);
            }
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Warn, "创建预览 WebView 失败（类型=" + ex.GetType().Name + "）");
            IsReady = false;
            ShowFallback("Markdown 预览不可用：未检测到可用的 WebView2 运行时或初始化失败，可继续使用纯文本编辑与 Ctrl+S 保存。");
            return false;
        }

        TaskCompletionSource<bool>? completion = _pageLoadCompletion;
        if (completion == null) return false;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeCts.Token);
        Task finished = await Task.WhenAny(completion.Task, Task.Delay(TimeSpan.FromSeconds(15), linkedCts.Token));
        if (!ReferenceEquals(finished, completion.Task) || !await completion.Task)
        {
            IsReady = false;
            ShowFallback("Markdown 预览不可用：未检测到可用的 WebView2 运行时或初始化失败，可继续使用纯文本编辑与 Ctrl+S 保存。");
            return false;
        }

        HideFallback();
        return true;
    }

    private bool TryCheckWebViewRuntime()
    {
        if (_runtimeProbeForTests != null) return _runtimeProbeForTests();
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            if (WebViewAdapterInfo.GetAdapterInfo(WebViewAdapterType.WebView2) is DetailedWebViewAdapterInfo info
                && (!info.IsInstalled || !info.IsSupported))
            {
                ShowFallback("Markdown 预览不可用：未检测到可用的 WebView2 运行时或初始化失败，可继续使用纯文本编辑与 Ctrl+S 保存。");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Warn, "WebView2 能力检测失败（类型=" + ex.GetType().Name + "）");
            ShowFallback("Markdown 预览不可用：未检测到可用的 WebView2 运行时或初始化失败，可继续使用纯文本编辑与 Ctrl+S 保存。");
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
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        if (_disposed || _pageUri == null || _webView == null) return;
        if (_pageLoadCompletion == null || _pageLoadCompletion.Task.IsCompleted)
        {
            _pageLoadCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _webView.Navigate(_pageUri);
        }
    }

    private void OnAdapterDestroyed(object? sender, WebViewAdapterEventArgs e)
    {
        IsReady = false;
        if (!_disposed)
        {
            _pageLoadCompletion?.TrySetResult(false);
            ShowFallback("Markdown 预览引擎已断开，可切回编辑态后重新进入预览重试，或继续使用纯文本编辑与 Ctrl+S 保存。");
        }
    }

    private void OnProcessTerminated(object? sender, WebViewProcessTerminatedEventArgs e)
    {
        IsReady = false;
        if (!_disposed)
        {
            ShowFallback("Markdown 预览进程已退出，可切回编辑态后重新进入预览，正文编辑与 Ctrl+S 保存不受影响。");
        }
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
    {
        if (_disposed || e.Request == null || _pageUri == null) return;
        if (!string.Equals(e.Request.GetLeftPart(UriPartial.Path), _pageUri.GetLeftPart(UriPartial.Path), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        IsReady = e.IsSuccess;
        if (IsReady)
        {
            HideFallback();
        }

        _pageLoadCompletion?.TrySetResult(IsReady);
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
            if (_webView == null || _disposed) return null;
            return await _webView.InvokeScript(script);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or ObjectDisposedException)
        {
            _logger?.Log(AppLogLevel.Warn, "预览脚本执行失败（类型=" + ex.GetType().Name + "）");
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

    private void ShowFallback(string message)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            FallbackMessageText.Text = message;
            FallbackPanel.IsVisible = true;
            WebViewHost.IsVisible = false;
        }
        else
        {
            Dispatcher.UIThread.Post(() => ShowFallback(message));
        }
    }

    private void HideFallback()
    {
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
        IsReady = false;
        _pageLoadCompletion?.TrySetResult(false);

        if (_webView != null)
        {
            _webView.EnvironmentRequested -= OnEnvironmentRequested;
            _webView.NavigationStarted -= OnNavigationStarted;
            _webView.NavigationCompleted -= OnNavigationCompleted;
            _webView.NewWindowRequested -= OnNewWindowRequested;
            _webView.WebMessageReceived -= OnWebMessageReceived;
            _webView.AdapterCreated -= OnAdapterCreated;
            _webView.AdapterDestroyed -= OnAdapterDestroyed;
            _webView.ProcessTerminated -= OnProcessTerminated;
            WebViewHost.Children.Remove(_webView);
            _webView = null;
        }

        _lifetimeCts.Dispose();
    }
}
