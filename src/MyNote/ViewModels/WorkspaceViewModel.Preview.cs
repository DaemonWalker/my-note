using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class WorkspaceViewModel
{
    [RelayCommand]
    public async Task TogglePreviewModeAsync()
    {
        EditorTabViewModel? tab = SelectedTab ?? RecentNoteTab;
        if (tab == null || !Tabs.Contains(tab)) return;
        await SetPreviewModeAsync(tab, !tab.IsPreviewMode);
    }

    public async Task SetPreviewModeAsync(EditorTabViewModel tab, bool preview)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => SetPreviewModeAsync(tab, preview));
            return;
        }

        if (tab == null || !Tabs.Contains(tab) || _isExiting) return;

        if (!preview && tab.IsPreviewMode && PreviewPresenter != null
            && string.Equals(PreviewPresenter.CurrentTabId, tab.Id, StringComparison.Ordinal))
        {
            try
            {
                double? top = await PreviewPresenter.GetScrollTopAsync();
                if (top.HasValue && double.IsFinite(top.Value)) tab.PreviewScrollTop = top.Value;
            }
            catch (Exception ex)
            {
                _logger?.Log(MyNote.Infrastructure.AppLogLevel.Warn, "读取预览滚动位置失败（类型=" + ex.GetType().Name + "）");
            }
        }

        tab.IsPreviewMode = preview;
        NotifyPreviewUiPropertiesChanged();

        if (preview)
        {
            _lastPreviewRefreshTask = RefreshPreviewSafeAsync(tab);
            await _lastPreviewRefreshTask;
            if (Tabs.Contains(tab) && tab.IsPreviewMode && ReferenceEquals(SelectedTab, tab))
            {
                PreviewPresenter?.FocusPreview();
            }
        }
        else if (ReferenceEquals(SelectedTab, tab) && Tabs.Contains(tab))
        {
            tab.FocusEditor();
        }
    }

    private async Task RefreshPreviewSafeAsync(EditorTabViewModel tab)
    {
        try
        {
            await RefreshPreviewCoreAsync(tab);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger?.Log(MyNote.Infrastructure.AppLogLevel.Error, "Markdown 预览生成异常（类型=" + ex.GetType().Name + "）", ex);
            ReportStatus("Markdown 预览生成失败，正文编辑不受影响。");
        }
    }

    private async Task RefreshPreviewCoreAsync(EditorTabViewModel tab)
    {
        await tab.PreviewRenderGate.WaitAsync();
        try
        {
            for (int pass = 0; pass < 5; pass++)
            {
                if (_isExiting || !Tabs.Contains(tab) || !tab.IsPreviewMode) return;

                string sourceText = tab.GetText();
                string notesDir = GetPreviewNotesDirectory();
                string sourceDir = tab.FilePath != null
                    ? Path.GetDirectoryName(tab.FilePath) ?? notesDir
                    : notesDir;

                bool hasCached = IsSameSourceText(tab.LastRenderedSourceText, sourceText) && tab.CachedBodyHtml != null;
                if (!hasCached)
                {
                    IMarkdownPreviewLoopbackServer loopback = GetOrCreatePreviewLoopbackServer();
                    try
                    {
                        await Task.Run(loopback.EnsureStarted);
                    }
                    catch (Exception ex)
                    {
                        _logger?.Log(MyNote.Infrastructure.AppLogLevel.Warn, "预览回环服务启动失败（类型=" + ex.GetType().Name + "）");
                        ReportStatus("预览资源服务启动失败，暂时无法显示预览，可继续使用编辑态。");
                        return;
                    }

                    string loopbackBaseUrl = loopback.BaseUrl;
                    string html = await Task.Run(() => _previewHtmlRenderer!.RenderBodyHtml(sourceText, sourceDir, loopbackBaseUrl));

                    if (!Tabs.Contains(tab) || !tab.IsPreviewMode) return;
                    string latestText = tab.GetText();
                    if (!IsSameSourceText(sourceText, latestText))
                    {
                        continue;
                    }

                    tab.CachedBodyHtml = html;
                    tab.LastRenderedSourceText = sourceText;
                    tab.GeneratedHtmlVersion = Math.Max(1, tab.GeneratedHtmlVersion + 1);
                }

                tab.PreviewDirty = false;
                string imageFingerprint = MarkdownPreviewHtmlRenderer.ComputeImageFingerprint(tab.CachedBodyHtml, notesDir);
                IMarkdownPreviewPresenter? presenter = PreviewPresenter;
                if (presenter == null) return;
                if (!ReferenceEquals(SelectedTab, tab) || !tab.IsPreviewMode) return;

                if (string.Equals(presenter.CurrentTabId, tab.Id, StringComparison.Ordinal)
                    && presenter.CurrentHtmlVersion == tab.GeneratedHtmlVersion)
                {
                    if (!string.Equals(tab.LastRenderedImageFingerprint, imageFingerprint, StringComparison.Ordinal))
                    {
                        bool refreshed = await presenter.RefreshImagesAsync(imageFingerprint);
                        if (refreshed) tab.LastRenderedImageFingerprint = imageFingerprint;
                    }

                    return;
                }

                try
                {
                    IMarkdownPreviewLoopbackServer loopback = GetOrCreatePreviewLoopbackServer();
                    await Task.Run(loopback.EnsureStarted);
                    bool loaded = await presenter.EnsurePageLoadedAsync(loopback.PageUri);
                    if (!loaded)
                    {
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger?.Log(MyNote.Infrastructure.AppLogLevel.Warn, "预览视图初始化失败（类型=" + ex.GetType().Name + "）", ex);
                    ReportStatus("Markdown 预览初始化失败，可切回编辑态继续使用。");
                    return;
                }

                if (!Tabs.Contains(tab) || !ReferenceEquals(SelectedTab, tab) || !tab.IsPreviewMode) return;

                bool pushed = await presenter.UpdateBodyAsync(
                    tab.CachedBodyHtml!,
                    tab.PreviewScrollTop,
                    tab.Id,
                    tab.GeneratedHtmlVersion,
                    imageFingerprint);
                if (pushed)
                {
                    tab.LastRenderedImageFingerprint = imageFingerprint;
                }
                else
                {
                    ReportStatus("预览视图尚未就绪，重新进入预览将复用已生成内容重试。");
                }

                return;
            }

            tab.PreviewDirty = true;
            QueuePreviewDirtyCheck(tab);
        }
        finally
        {
            tab.PreviewRenderGate.Release();
        }
    }

    private static bool IsSameSourceText(string? snapshot, string current)
        => snapshot != null
            && snapshot.Length == current.Length
            && string.Equals(snapshot, current, StringComparison.Ordinal);

    private string GetPreviewNotesDirectory()
    {
        if (_paths != null) return _paths.NotesDirectory;
        EditorTabViewModel? tab = SelectedTab ?? Tabs.FirstOrDefault();
        if (tab?.FilePath != null) return Path.Combine(Path.GetDirectoryName(tab.FilePath) ?? ".", "notes");
        return Path.GetFullPath("notes");
    }

    private IMarkdownPreviewLoopbackServer GetOrCreatePreviewLoopbackServer()
    {
        if (_previewLoopbackServer != null) return _previewLoopbackServer;
        _previewLoopbackServer = new MarkdownPreviewLoopbackServer(GetPreviewNotesDirectory(), _logger);
        return _previewLoopbackServer;
    }

    private void OnPreviewTabTextChanged(EditorTabViewModel tab)
    {
        if (!tab.IsPreviewMode) return;
        tab.PreviewDirty = true;
        if (_previewBatchDepth == 0 && !_isExiting)
        {
            QueuePreviewDirtyCheck(tab);
        }
    }

    public IDisposable BeginPreviewUpdateBatch()
        => new PreviewBatchScope(this);

    private sealed class PreviewBatchScope : IDisposable
    {
        private WorkspaceViewModel? _owner;

        public PreviewBatchScope(WorkspaceViewModel owner)
        {
            _owner = owner;
            owner._previewBatchDepth++;
        }

        public void Dispose()
        {
            WorkspaceViewModel? owner = Interlocked.Exchange(ref _owner, null);
            if (owner == null) return;
            owner._previewBatchDepth = Math.Max(0, owner._previewBatchDepth - 1);
            if (owner._previewBatchDepth == 0) owner.FlushDirtyPreviewChecks();
        }
    }

    private void FlushDirtyPreviewChecks()
    {
        foreach (EditorTabViewModel tab in Tabs.Where(t => t.IsPreviewMode && t.PreviewDirty).ToList())
        {
            QueuePreviewDirtyCheck(tab);
        }
    }

    private void QueuePreviewDirtyCheck(EditorTabViewModel tab)
    {
        if (tab.PreviewCheckQueued) return;
        tab.PreviewCheckQueued = true;
        Dispatcher.UIThread.Post(async () =>
        {
            tab.PreviewCheckQueued = false;
            if (!Tabs.Contains(tab) || !tab.IsPreviewMode || !tab.PreviewDirty || _isExiting) return;
            _lastPreviewRefreshTask = RefreshPreviewSafeAsync(tab);
            await _lastPreviewRefreshTask;
        }, DispatcherPriority.Background);
    }

    public async Task FlushPreviewUpdatesAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => FlushPreviewUpdatesAsync());
            return;
        }

        await _lastPreviewRefreshTask;
        foreach (EditorTabViewModel tab in Tabs.Where(t => t.IsPreviewMode && t.PreviewDirty).ToList())
        {
            await RefreshPreviewSafeAsync(tab);
        }
    }

    public async Task HandlePreviewLinkAsync(string rawHref, string? label = null, string? tabId = null)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => HandlePreviewLinkAsync(rawHref, label, tabId));
            return;
        }

        string notesDir = GetPreviewNotesDirectory();
        EditorTabViewModel? sourceTab = tabId != null
            ? Tabs.FirstOrDefault(t => t.Id == tabId)
            : (SelectedTab?.IsPreviewMode == true ? SelectedTab : null);
        if (sourceTab == null || !Tabs.Contains(sourceTab) || !sourceTab.IsPreviewMode)
        {
            return;
        }

        string sourcePath = sourceTab.FilePath ?? Path.Combine(notesDir, sourceTab.RelativePath ?? "note.md");
        MarkdownPreviewLinkResolution resolution = MarkdownPreviewLinkResolver.Resolve(notesDir, sourcePath, rawHref, label);

        switch (resolution.Kind)
        {
            case MarkdownPreviewLinkKind.CurrentNoteAnchor:
                ReportStatus("暂不支持笔记内标题定位");
                return;

            case MarkdownPreviewLinkKind.ExternalHttp:
                try
                {
                    (_externalLinkOpener ?? new SystemExternalLinkOpener()).OpenUrl(resolution.ExternalUrl!);
                }
                catch (Exception ex)
                {
                    _logger?.Log(MyNote.Infrastructure.AppLogLevel.Warn, "打开外部链接失败（类型=" + ex.GetType().Name + "）");
                    ReportStatus("打开外部链接失败，请检查系统默认浏览器设置。");
                }

                return;

            case MarkdownPreviewLinkKind.UnsupportedExternal:
                ReportStatus("仅支持打开 http/https 外部链接");
                return;

            case MarkdownPreviewLinkKind.LocalNote:
            {
                if (_isOpeningPreviewLink) return;
                _isOpeningPreviewLink = true;
                try
                {
                    await OpenNoteAsync(resolution.TargetFullPath!, ensureEditMode: true);
                }
                finally
                {
                    _isOpeningPreviewLink = false;
                }

                return;
            }

            default:
                ReportStatus($"链接目标笔记不存在或不在笔记库内：{resolution.DisplayLabel}");
                return;
        }
    }

    public async Task HandlePreviewShortcutAsync(string action)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => HandlePreviewShortcutAsync(action));
            return;
        }

        if (action is not ("togglePreview" or "save" or "toggleLeftPanel")) return;
        if (!_previewShortcutFilter.ShouldDispatch(action)) return;

        switch (action)
        {
            case "togglePreview":
            {
                EditorTabViewModel? tab = SelectedTab ?? RecentNoteTab;
                if (tab != null && Tabs.Contains(tab))
                {
                    await SetPreviewModeAsync(tab, !tab.IsPreviewMode);
                }

                break;
            }
            case "save":
            {
                EditorTabViewModel? tab = SelectedTab ?? RecentNoteTab;
                if (tab != null && Tabs.Contains(tab))
                {
                    await SaveTabAsync(tab);
                }

                break;
            }
            case "toggleLeftPanel":
                PreviewToggleLeftPanelRequested?.Invoke();
                break;
        }
    }

    public async Task HandlePreviewCopyCodeAsync(string code)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => HandlePreviewCopyCodeAsync(code));
            return;
        }

        if (code == null || code.Length > MarkdownPreviewBridgeMessageParser.MaxCodeLength)
        {
            _logger?.Log(MyNote.Infrastructure.AppLogLevel.Warn, "忽略超长或无效的预览复制代码消息");
            return;
        }

        if (_clipboardService == null)
        {
            ReportStatus("当前无法访问剪贴板，复制代码失败。");
            return;
        }

        try
        {
            await _clipboardService.SetTextAsync(code);
            ReportStatus($"已复制代码块内容（{code.Length} 字符）");
        }
        catch (Exception ex)
        {
            _logger?.Log(MyNote.Infrastructure.AppLogLevel.Warn, "预览复制代码写剪贴板失败（类型=" + ex.GetType().Name + "）");
            ReportStatus("复制代码失败，请重试或手动划选复制。");
        }
    }

    public void HandlePreviewScroll(string? tabId, double scrollTop)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => HandlePreviewScroll(tabId, scrollTop));
            return;
        }

        if (!double.IsFinite(scrollTop) || string.IsNullOrEmpty(tabId)) return;
        EditorTabViewModel? tab = Tabs.FirstOrDefault(t => string.Equals(t.Id, tabId, StringComparison.Ordinal));
        if (tab == null || !Tabs.Contains(tab) || !tab.IsPreviewMode || !ReferenceEquals(SelectedTab, tab))
        {
            return;
        }

        tab.PreviewScrollTop = Math.Max(0, scrollTop);
    }
}
