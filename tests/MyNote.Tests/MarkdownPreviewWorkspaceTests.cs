using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class MarkdownPreviewWorkspaceTests
{
    private sealed class Harness : IDisposable
    {
        public AppPaths Paths { get; }
        public NoteChangeNotifier Notifier { get; } = new();
        public NoteFileService NoteFiles { get; }
        public DraftStore DraftStore { get; }
        public FakeNoteDialogService Dialogs { get; } = new();
        public CountingRenderer Renderer { get; }
        public FakeLoopbackServer Loopback { get; } = new();
        public FakePreviewPresenter Presenter { get; } = new();
        public RecordingClipboard Clipboard { get; } = new();
        public FakeExternalLinkOpener LinkOpener { get; } = new();
        public List<string> Statuses { get; } = new();
        public WorkspaceViewModel Workspace { get; }

        public Harness()
        {
            string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-preview-ws");
            Paths = new AppPaths(root);
            Paths.EnsureDirectories();
            NoteFiles = new NoteFileService(Paths, Notifier, NullAppLogger.Instance);
            DraftStore = new DraftStore(Paths, NullAppLogger.Instance);
            Renderer = new CountingRenderer(new MarkdownPreviewHtmlRenderer(Paths.NotesDirectory));
            Workspace = new WorkspaceViewModel(
                Paths, NoteFiles, DraftStore, Dialogs, Clipboard, Statuses.Add, NullAppLogger.Instance,
                TimeSpan.FromMinutes(10), null, Renderer, Loopback, LinkOpener)
            {
                PreviewPresenter = Presenter
            };
        }

        public async Task<NoteInfo> WriteNoteAsync(string month, string name, string text)
        {
            NoteInfo info = await NoteFiles.CreateAsync(month, name);
            await File.WriteAllTextAsync(info.FilePath, text, new UTF8Encoding(false));
            return info;
        }

        public void Dispose()
        {
            Workspace.Dispose();
            DraftStore.Dispose();
        }
    }

    private sealed class CountingRenderer : IMarkdownPreviewHtmlRenderer
    {
        private readonly IMarkdownPreviewHtmlRenderer _inner;
        private int _count;
        public Func<string, int, string>? Hook { get; set; }

        public CountingRenderer(IMarkdownPreviewHtmlRenderer inner) => _inner = inner;
        public int CallCount => Volatile.Read(ref _count);

        public string RenderBodyHtml(string markdownText, string sourceNoteDirectory, string? loopbackBaseUrl = null)
        {
            int call = Interlocked.Increment(ref _count);
            string html = _inner.RenderBodyHtml(markdownText, sourceNoteDirectory, loopbackBaseUrl);
            return Hook != null ? Hook(html, call) : html;
        }
    }

    private sealed class FakeLoopbackServer : IMarkdownPreviewLoopbackServer
    {
        public bool IsRunning { get; private set; }
        public string BaseUrl => "http://127.0.0.1:59999/faketoken123/";
        public Uri PageUri => new(BaseUrl + "page");
        public int Port => 59999;
        public int StartCalls { get; private set; }
        public void EnsureStarted() { IsRunning = true; StartCalls++; }
        public void Dispose() => IsRunning = false;
    }

    private sealed class FakePreviewPresenter : IMarkdownPreviewPresenter
    {
        public bool IsReady { get; set; } = true;
        public string? CurrentTabId { get; private set; }
        public long CurrentHtmlVersion { get; private set; }
        public List<(string Html, double ScrollTop, string TabId, long HtmlVersion, string ImageVersion)> Updates { get; } = new();
        public List<string> ImageRefreshes { get; } = new();
        public int EnsureLoadedCalls { get; private set; }
        public int FocusCalls { get; private set; }
        public bool SucceedUpdates { get; set; } = true;
        public double? ScrollTopToReturn { get; set; }
        public bool Disposed { get; private set; }

        public event EventHandler<MarkdownPreviewLinkEventArgs>? LinkClicked;
        public event EventHandler<MarkdownPreviewShortcutEventArgs>? ShortcutRequested;
        public event EventHandler<MarkdownPreviewCopyCodeEventArgs>? CopyCodeRequested;
        public event EventHandler<MarkdownPreviewScrollEventArgs>? ScrollChanged;

        public Task<bool> EnsurePageLoadedAsync(Uri pageUri, CancellationToken cancellationToken = default)
        {
            EnsureLoadedCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> UpdateBodyAsync(string html, double scrollTop, string tabId, long htmlVersion, string imageVersion, CancellationToken cancellationToken = default)
        {
            Updates.Add((html, scrollTop, tabId, htmlVersion, imageVersion));
            if (!SucceedUpdates) return Task.FromResult(false);
            CurrentTabId = tabId;
            CurrentHtmlVersion = htmlVersion;
            return Task.FromResult(true);
        }

        public Task<bool> RefreshImagesAsync(string imageVersion, CancellationToken cancellationToken = default)
        {
            ImageRefreshes.Add(imageVersion);
            return Task.FromResult(true);
        }

        public Task<double?> GetScrollTopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ScrollTopToReturn);

        public void FocusPreview() => FocusCalls++;
        public bool TryCopySelection() => true;

        public void RaiseShortcut(string action) => ShortcutRequested?.Invoke(this, new MarkdownPreviewShortcutEventArgs { Action = action });
        public void RaiseLink(string href, string? label = null) => LinkClicked?.Invoke(this, new MarkdownPreviewLinkEventArgs { Href = href, Label = label, TabId = CurrentTabId });
        public void RaiseCopy(string code) => CopyCodeRequested?.Invoke(this, new MarkdownPreviewCopyCodeEventArgs { Code = code });
        public void RaiseScroll(double top, string? tabId) => ScrollChanged?.Invoke(this, new MarkdownPreviewScrollEventArgs { ScrollTop = top, TabId = tabId });

        public void Dispose() => Disposed = true;
    }

    private sealed class RecordingClipboard : IClipboardService
    {
        public List<string> SetTexts { get; } = new();
        public string? LastText { get; private set; }
        public bool ThrowOnSet { get; set; }

        public Task SetTextAsync(string text)
        {
            if (ThrowOnSet) throw new InvalidOperationException("模拟剪贴板不可用");
            LastText = text;
            SetTexts.Add(text);
            return Task.CompletedTask;
        }

        public Task<string?> GetTextAsync() => Task.FromResult(LastText);
    }

    private sealed class FakeExternalLinkOpener : IExternalLinkOpener
    {
        public List<string> OpenedUrls { get; } = new();
        public void OpenUrl(string url) => OpenedUrls.Add(url);
    }

    [AvaloniaFact]
    public async Task PreviewEntry_SnapshotDedup_AndSharedPresenterScenes()
    {
        using var h = new Harness();
        NoteInfo a = await h.WriteNoteAsync("2026-12", "甲", "# 甲标题\n\n甲正文");
        NoteInfo b = await h.WriteNoteAsync("2026-12", "乙", "# 乙标题\n\n乙正文");
        var tabA = (await h.Workspace.OpenNoteAsync(a.FilePath))!;
        var tabB = (await h.Workspace.OpenNoteAsync(b.FilePath))!;
        h.Workspace.SelectTab(tabA);

        await h.Workspace.SetPreviewModeAsync(tabA, true);
        Assert.True(tabA.IsPreviewMode);
        Assert.False(tabA.IsEditorContentVisible);
        Assert.True(tabA.IsPreviewContentVisible);
        Assert.Equal(1, h.Renderer.CallCount);
        Assert.Single(h.Presenter.Updates);
        Assert.NotNull(tabA.CachedBodyHtml);

        await h.Workspace.SetPreviewModeAsync(tabA, true);
        Assert.True(tabA.IsPreviewMode);
        Assert.Equal(1, h.Renderer.CallCount);
        Assert.Single(h.Presenter.Updates);
        Assert.Empty(h.Presenter.ImageRefreshes);

        h.Presenter.ScrollTopToReturn = null;
        h.Workspace.HandlePreviewScroll(tabA.Id, 135);
        Assert.Equal(135, tabA.PreviewScrollTop);
        h.Workspace.SelectTab(tabB);
        await h.Workspace.LastPreviewRefreshTask;
        Assert.True(tabA.IsPreviewMode);
        Assert.False(tabB.IsPreviewMode);

        h.Workspace.SelectTab(tabA);
        await h.Workspace.LastPreviewRefreshTask;
        Assert.Equal(1, h.Renderer.CallCount);
        Assert.Single(h.Presenter.Updates);

        h.Workspace.SelectTab(tabB);
        await h.Workspace.SetPreviewModeAsync(tabB, true);
        Assert.Equal(2, h.Renderer.CallCount);
        Assert.Equal(2, h.Presenter.Updates.Count);
        tabA.PreviewScrollTop = 180;

        h.Workspace.SelectTab(tabA);
        await h.Workspace.LastPreviewRefreshTask;
        Assert.True(tabA.IsPreviewMode);
        Assert.Equal(2, h.Renderer.CallCount);
        Assert.Equal(3, h.Presenter.Updates.Count);
        Assert.Equal(180, h.Presenter.Updates[^1].ScrollTop);
        Assert.Equal(tabA.Id, h.Presenter.CurrentTabId);
        Assert.Contains("甲正文", h.Presenter.Updates[^1].Html);
    }

    [AvaloniaFact]
    public async Task EditModeTyping100_IsZeroCostForPreview_AndDirtyDraftStillWork()
    {
        using var h = new Harness();
        NoteInfo a = await h.WriteNoteAsync("2026-12", "打字", "初始");
        var tab = (await h.Workspace.OpenNoteAsync(a.FilePath))!;
        await h.Workspace.SetPreviewModeAsync(tab, true);
        await h.Workspace.SetPreviewModeAsync(tab, false);
        int markdigBefore = h.Renderer.CallCount;
        int updateBefore = h.Presenter.Updates.Count;

        for (int i = 0; i < 100; i++)
        {
            tab.Document.Insert(tab.Document.TextLength, "字");
        }

        Assert.False(tab.IsPreviewMode);
        Assert.True(tab.IsDirty);
        Assert.Equal(markdigBefore, h.Renderer.CallCount);
        Assert.Equal(updateBefore, h.Presenter.Updates.Count);
        await TestVisualTreeExtensions.PumpUiAsync();
        Assert.Equal(markdigBefore, h.Renderer.CallCount);
    }

    [AvaloniaFact]
    public async Task ApplyEditBatch_AndUndoReceipt_RenderOnceAfterBatch_AndStayInPreviewWithoutSavingMd()
    {
        using var h = new Harness();
        const string original = "甲段原文。\n\n乙段原文。\n\n丙段原文。";
        NoteInfo info = await h.WriteNoteAsync("2026-12", "扩写源", original);
        var tab = (await h.Workspace.OpenNoteAsync(info.FilePath))!;
        await h.Workspace.SetPreviewModeAsync(tab, true);
        int renderBefore = h.Renderer.CallCount;
        string? diskBefore = await File.ReadAllTextAsync(info.FilePath);

        string rel = info.RelativePath.Replace('\\', '/');
        string args = JsonSerializer.Serialize(new
        {
            summary = "三处修改",
            edits = new object[]
            {
                new { mode = "replace", anchor = "甲段原文", content = "甲段新内容" },
                new { mode = "replace", anchor = "乙段原文", content = "乙段新内容" },
                new { mode = "replace", anchor = "丙段原文", content = "丙段新内容" }
            }
        });

        var executor = new ExpansionEditExecutor(h.Workspace, h.Paths);
        ApplyEditExecutionOutcome outcome = await executor.ExecuteAsync(args, "tc1", rel, true);
        Assert.True(outcome.AllSucceeded, outcome.ResultJson);

        await h.Workspace.FlushPreviewUpdatesAsync();
        await TestVisualTreeExtensions.PumpUiAsync();
        await h.Workspace.FlushPreviewUpdatesAsync();

        Assert.Equal(renderBefore + 1, h.Renderer.CallCount);
        Assert.True(tab.IsPreviewMode);
        Assert.True(tab.IsDirty);
        Assert.Contains("甲段新内容", h.Presenter.Updates[^1].Html);
        Assert.Contains("乙段新内容", h.Presenter.Updates[^1].Html);
        Assert.Contains("丙段新内容", h.Presenter.Updates[^1].Html);
        Assert.Equal(diskBefore, await File.ReadAllTextAsync(info.FilePath));

        var (undoOk, _) = await executor.UndoReceiptAsync(outcome.Receipt!);
        Assert.True(undoOk);
        await h.Workspace.FlushPreviewUpdatesAsync();
        await TestVisualTreeExtensions.PumpUiAsync();
        await h.Workspace.FlushPreviewUpdatesAsync();

        Assert.Equal(renderBefore + 2, h.Renderer.CallCount);
        Assert.Equal(original, tab.Document.Text);
        Assert.Contains("甲段原文", h.Presenter.Updates[^1].Html);
    }

    [AvaloniaFact]
    public async Task BackgroundOpenEnsureEditModeFalse_PreservesExistingPreviewMode()
    {
        using var h = new Harness();
        NoteInfo a = await h.WriteNoteAsync("2026-12", "后台", "后台正文");
        var tab = (await h.Workspace.OpenNoteAsync(a.FilePath))!;
        await h.Workspace.SetPreviewModeAsync(tab, true);

        var reopened = await h.Workspace.OpenNoteAsync(a.FilePath, ensureEditMode: false);
        Assert.Same(tab, reopened);
        Assert.True(tab.IsPreviewMode);

        await h.Workspace.OpenNoteAsync(a.FilePath);
        Assert.False(tab.IsPreviewMode);
    }

    [AvaloniaFact]
    public async Task SaveInPreview_WritesFileClearsDirty_DoesNotRegenerateHtml()
    {
        using var h = new Harness();
        NoteInfo info = await h.WriteNoteAsync("2026-12", "保存", "旧内容");
        var tab = (await h.Workspace.OpenNoteAsync(info.FilePath))!;
        tab.Document.Replace(0, tab.Document.TextLength, "未保存的新内容");
        Assert.True(tab.IsDirty);

        await h.Workspace.SetPreviewModeAsync(tab, true);
        Assert.Equal(1, h.Renderer.CallCount);
        h.Workspace.SelectTab(tab);
        await h.Workspace.LastPreviewRefreshTask;

        Assert.True(await h.Workspace.SaveTabAsync(tab));
        Assert.False(tab.IsDirty);
        Assert.Equal("未保存的新内容", await File.ReadAllTextAsync(info.FilePath));
        Assert.Equal(1, h.Renderer.CallCount);
        Assert.True(tab.IsPreviewMode);

        await h.Workspace.FlushDebounceNowAsync();
        using var verifyStore = new DraftStore(h.Paths, NullAppLogger.Instance);
        WorkspaceDraftState savedState = await verifyStore.LoadAsync();
        Assert.NotEmpty(savedState.Tabs);
        Assert.All(savedState.Tabs, e => Assert.False(e.IsDirty));
    }

    [AvaloniaFact]
    public async Task LocalImageUpdate_SameText_RefreshesImagesWithoutMarkdigOrBodyReplacement()
    {
        using var h = new Harness();
        string imgDir = Path.Combine(h.Paths.NotesDirectory, "2026-12");
        Directory.CreateDirectory(imgDir);
        string imgPath = Path.Combine(imgDir, "pic.png");
        await File.WriteAllBytesAsync(imgPath, [1, 2, 3]);
        NoteInfo a = await h.WriteNoteAsync("2026-12", "带图", "![图](pic.png)");
        NoteInfo b = await h.WriteNoteAsync("2026-12", "另一个", "其他文本");
        var tabA = (await h.Workspace.OpenNoteAsync(a.FilePath))!;
        var tabB = (await h.Workspace.OpenNoteAsync(b.FilePath))!;

        h.Workspace.SelectTab(tabA);
        await h.Workspace.SetPreviewModeAsync(tabA, true);
        Assert.Equal(1, h.Renderer.CallCount);
        Assert.Single(h.Presenter.Updates);
        string firstImageVersion = h.Presenter.Updates[0].ImageVersion;

        h.Workspace.SelectTab(tabB);
        await h.Workspace.LastPreviewRefreshTask;
        h.Workspace.SelectTab(tabA);
        await h.Workspace.LastPreviewRefreshTask;
        Assert.Equal(1, h.Renderer.CallCount);
        Assert.Single(h.Presenter.Updates);

        await File.WriteAllBytesAsync(imgPath, [1, 2, 3, 4, 5, 6, 7, 8]);
        File.SetLastWriteTimeUtc(imgPath, DateTime.UtcNow.AddMinutes(10));

        h.Workspace.SelectTab(tabB);
        await h.Workspace.LastPreviewRefreshTask;
        h.Workspace.SelectTab(tabA);
        await h.Workspace.LastPreviewRefreshTask;

        Assert.Equal(1, h.Renderer.CallCount);
        Assert.Single(h.Presenter.Updates);
        Assert.Single(h.Presenter.ImageRefreshes);
        Assert.NotEqual(firstImageVersion, h.Presenter.ImageRefreshes[^1]);
    }

    [AvaloniaFact]
    public async Task FailedPush_ReusesCachedHtmlOnRetry_WithoutMarkdig()
    {
        using var h = new Harness();
        NoteInfo a = await h.WriteNoteAsync("2026-12", "重试", "重试内容");
        var tab = (await h.Workspace.OpenNoteAsync(a.FilePath))!;

        h.Presenter.SucceedUpdates = false;
        await h.Workspace.SetPreviewModeAsync(tab, true);
        Assert.Equal(1, h.Renderer.CallCount);
        Assert.Single(h.Presenter.Updates);
        Assert.Null(h.Presenter.CurrentTabId);
        Assert.NotNull(tab.CachedBodyHtml);

        h.Presenter.SucceedUpdates = true;
        await h.Workspace.SetPreviewModeAsync(tab, true);
        Assert.Equal(1, h.Renderer.CallCount);
        Assert.Equal(2, h.Presenter.Updates.Count);
        Assert.Equal(tab.Id, h.Presenter.CurrentTabId);
        Assert.Equal(tab.CachedBodyHtml, h.Presenter.Updates[^1].Html);
    }

    [AvaloniaFact]
    public async Task ConcurrentTextChangeDuringRender_DoesNotPushStaleHtml()
    {
        using var h = new Harness();
        NoteInfo a = await h.WriteNoteAsync("2026-12", "并发", "旧快照文本");
        var tab = (await h.Workspace.OpenNoteAsync(a.FilePath))!;

        var firstStarted = new ManualResetEventSlim(false);
        var releaseFirst = new ManualResetEventSlim(false);
        h.Renderer.Hook = (html, call) =>
        {
            if (call == 1)
            {
                firstStarted.Set();
                releaseFirst.Wait(TimeSpan.FromSeconds(10));
                return "<p>STALE_SHOULD_NEVER_APPEAR</p>";
            }

            return html;
        };

        Task entering = h.Workspace.SetPreviewModeAsync(tab, true);
        for (int i = 0; i < 100 && !firstStarted.IsSet; i++)
        {
            await TestVisualTreeExtensions.PumpUiAsync(10);
        }

        Assert.True(firstStarted.IsSet, "首次后台渲染应已开始");
        tab.Document.Replace(0, tab.Document.TextLength, "最新目标文本");
        releaseFirst.Set();
        await entering;
        await h.Workspace.FlushPreviewUpdatesAsync();

        Assert.True(h.Renderer.CallCount >= 2);
        Assert.NotEmpty(h.Presenter.Updates);
        Assert.All(h.Presenter.Updates, u => Assert.DoesNotContain("STALE_SHOULD_NEVER_APPEAR", u.Html));
        Assert.Contains("最新目标文本", h.Presenter.Updates[^1].Html);
    }

    [AvaloniaFact]
    public async Task RestartSnapshot_ExcludesPreviewFields_AndRestoresEditMode()
    {
        using var h = new Harness();
        NoteInfo a = await h.WriteNoteAsync("2026-12", "持久化", "正文持久化");
        var tab = (await h.Workspace.OpenNoteAsync(a.FilePath))!;
        await h.Workspace.SetPreviewModeAsync(tab, true);
        await h.Workspace.PersistWorkspaceSnapshotAsync();
        await h.Workspace.FlushPersistenceAsync();

        string draftFile = Path.Combine(h.Paths.DataDirectory, DraftStore.DefaultFileName);
        string json = await File.ReadAllTextAsync(draftFile);
        Assert.True(json.IndexOf("IsPreviewMode", StringComparison.OrdinalIgnoreCase) < 0);
        Assert.True(json.IndexOf("CachedBodyHtml", StringComparison.OrdinalIgnoreCase) < 0);
        Assert.True(json.IndexOf("PreviewScrollTop", StringComparison.OrdinalIgnoreCase) < 0);

        var files2 = new NoteFileService(h.Paths, h.Notifier, NullAppLogger.Instance);
        using var draft2 = new DraftStore(h.Paths, NullAppLogger.Instance);
        var ws2 = new WorkspaceViewModel(h.Paths, files2, draft2, h.Dialogs);
        try
        {
            await ws2.InitializeWorkspaceAsync();
            Assert.NotEmpty(ws2.Tabs);
            Assert.All(ws2.Tabs, t => Assert.False(t.IsPreviewMode));
            Assert.All(ws2.Tabs, t => Assert.Null(t.CachedBodyHtml));
        }
        finally
        {
            ws2.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task MarkdownLinks_OpenOrReuseEditMode_AndEnforceBoundariesAndProtocols()
    {
        using var h = new Harness();
        NoteInfo source = await h.WriteNoteAsync("2026-12", "源", "源内容");
        NoteInfo cross = await h.WriteNoteAsync("2026-11", "跨月 中文", "跨月内容");
        NoteInfo same = await h.WriteNoteAsync("2026-12", "同月", "同月内容");
        NoteInfo rootRel = await h.WriteNoteAsync("2026-11", "根路径", "根路径内容");

        var sourceTab = (await h.Workspace.OpenNoteAsync(source.FilePath))!;
        await h.Workspace.SetPreviewModeAsync(sourceTab, true);

        await h.Workspace.HandlePreviewLinkAsync("同月.md", "同月链接", sourceTab.Id);
        var sameTab = h.Workspace.Tabs.Single(t => t.RelativePath != null && t.RelativePath.EndsWith("同月.md"));
        Assert.False(sameTab.IsPreviewMode);

        await h.Workspace.HandlePreviewLinkAsync("../2026-11/" + Uri.EscapeDataString("跨月 中文") + ".md?x=1#段落", "跨月", sourceTab.Id);
        var crossTab = h.Workspace.Tabs.Single(t => t.RelativePath != null && t.RelativePath.EndsWith("跨月 中文.md"));
        Assert.False(crossTab.IsPreviewMode);

        await h.Workspace.HandlePreviewLinkAsync("/2026-11/" + Uri.EscapeDataString("根路径") + ".md", "根路径", sourceTab.Id);
        var rootTab = h.Workspace.Tabs.Single(t => t.RelativePath != null && t.RelativePath.EndsWith("根路径.md"));
        Assert.False(rootTab.IsPreviewMode);
        Assert.Single(h.Workspace.Tabs, t => t.RelativePath != null && t.RelativePath.EndsWith("根路径.md"));

        h.Workspace.SelectTab(sameTab);
        await h.Workspace.SetPreviewModeAsync(sameTab, true);
        int countBeforeReuse = h.Workspace.Tabs.Count;
        await h.Workspace.HandlePreviewLinkAsync("源.md", "回源", sameTab.Id);
        Assert.Equal(countBeforeReuse, h.Workspace.Tabs.Count);
        Assert.False(sourceTab.IsPreviewMode);
        Assert.Equal(sourceTab, h.Workspace.SelectedTab);

        await h.Workspace.SetPreviewModeAsync(sourceTab, true);
        h.Workspace.SelectTab(sourceTab);
        await h.Workspace.LastPreviewRefreshTask;
        int updatesBeforeAnchors = h.Presenter.Updates.Count;
        await h.Workspace.HandlePreviewLinkAsync("#安装步骤", "安装", sourceTab.Id);
        Assert.True(sourceTab.IsPreviewMode);
        Assert.Contains(h.Statuses, s => s.Contains("暂不支持笔记内标题定位"));
        Assert.Equal(updatesBeforeAnchors, h.Presenter.Updates.Count);

        await h.Workspace.HandlePreviewLinkAsync("https://example.com/guide.md#top", "外部 md", sourceTab.Id);
        Assert.Equal("https://example.com/guide.md#top", h.LinkOpener.OpenedUrls.Single());
        Assert.True(sourceTab.IsPreviewMode);

        await h.Workspace.HandlePreviewLinkAsync("mailto:test@example.com", null, sourceTab.Id);
        await h.Workspace.HandlePreviewLinkAsync("javascript:alert(1)", null, sourceTab.Id);
        Assert.Single(h.LinkOpener.OpenedUrls);
        Assert.Contains(h.Statuses, s => s.Contains("仅支持打开 http/https 外部链接"));

        int tabsBeforeInvalid = h.Workspace.Tabs.Count;
        int dialogsBefore = h.Dialogs.MessageTitles.Count + h.Dialogs.MessageTexts.Count;
        foreach (string bad in new[] { "../../config/settings.json", "../../trash/a.md", "C:\\Windows\\a.md", "不存在.md", "x.txt" })
        {
            await h.Workspace.HandlePreviewLinkAsync(bad, bad, sourceTab.Id);
        }

        Assert.Equal(tabsBeforeInvalid, h.Workspace.Tabs.Count);
        Assert.Equal(dialogsBefore, h.Dialogs.MessageTitles.Count + h.Dialogs.MessageTexts.Count);
        Assert.False(File.Exists(Path.Combine(h.Paths.Root, "config", "不存在.md")));
        Assert.True(sourceTab.IsPreviewMode);
    }

    [AvaloniaFact]
    public async Task AllExternalOpenEntryPoints_ForcePreviewTabBackToEdit_AndLocateSelection()
    {
        using var h = new Harness();
        NoteInfo info = await h.WriteNoteAsync("2026-12", "多入口", "目标定位词 abcdef 后续文本");
        var tab = (await h.Workspace.OpenNoteAsync(info.FilePath))!;

        await h.Workspace.SetPreviewModeAsync(tab, true);
        var noteItem = new NoteListItemViewModel(
            new NoteInfo(info.FilePath, info.RelativePath, info.FileName, info.Title, info.Month, DateTimeOffset.UtcNow, 10),
            _ => Task.CompletedTask);
        await h.Workspace.Notes.OpenItemAsync(noteItem);
        Assert.False(tab.IsPreviewMode);

        await h.Workspace.SetPreviewModeAsync(tab, true);
        var store = new SettingsStore(h.Paths);
        var search = new SearchViewModel(h.Workspace, new SettingsViewModel(store), store);
        int matchOffset = tab.Document.Text.IndexOf("abcdef", StringComparison.Ordinal);
        var kwModel = new KeywordSearchResultItem(
            info.FilePath, info.RelativePath, info.FileName, info.Title, info.Month,
            false, true, matchOffset, "abcdef", 1, "目标定位词 abcdef 后续文本");
        await search.OpenKeywordResultItemAsync(new KeywordResultItemViewModel(kwModel, _ => Task.CompletedTask));
        Assert.False(tab.IsPreviewMode);
        Assert.Equal("abcdef", tab.Document.GetText(tab.SelectionStart, tab.SelectionLength));

        await h.Workspace.SetPreviewModeAsync(tab, true);
        var kwFileOnly = new KeywordSearchResultItem(
            info.FilePath, info.RelativePath, info.FileName, info.Title, info.Month,
            true, false, 0, string.Empty, 1, string.Empty);
        await search.OpenKeywordResultItemAsync(new KeywordResultItemViewModel(kwFileOnly, _ => Task.CompletedTask));
        Assert.False(tab.IsPreviewMode);

        await h.Workspace.SetPreviewModeAsync(tab, true);
        var semModel = new SearchResultItem
        {
            NotePath = info.FilePath,
            RelativePath = info.RelativePath,
            NoteTitle = info.Title,
            Month = info.Month,
            MergedStartOffset = matchOffset,
            MergedEndOffset = matchOffset + 6,
            Text = "abcdef",
            Summary = "abcdef",
            HeadingPath = "",
            RepresentativeScore = 0.9,
            SourceChunks = Array.Empty<SourceChunkInfo>(),
            LineHint = 1
        };
        await search.OpenSemanticResultItemAsync(new SemanticResultItemViewModel(semModel, _ => Task.CompletedTask));
        Assert.False(tab.IsPreviewMode);
        Assert.Equal(matchOffset, tab.SelectionStart);
        Assert.Equal(6, tab.SelectionLength);

        await h.Workspace.SetPreviewModeAsync(tab, true);
        var qa = new QaChatViewModel(h.Workspace, paths: h.Paths);
        await qa.OpenReferenceAsync(new ReferenceSnapshot
        {
            NoteRelativePath = info.RelativePath.Replace('\\', '/'),
            StartOffset = matchOffset,
            EndOffset = matchOffset + 6,
            Text = "abcdef",
            LineHint = 1
        });
        Assert.True(string.IsNullOrEmpty(qa.ErrorText), qa.ErrorText);
        Assert.False(tab.IsPreviewMode);
        Assert.Equal("abcdef", tab.Document.GetText(tab.SelectionStart, tab.SelectionLength));
    }

    [AvaloniaFact]
    public async Task PreviewBridgeShortcutsCopyAndScroll_FollowDeduplicationAndLimits()
    {
        using var h = new Harness();
        NoteInfo info = await h.WriteNoteAsync("2026-12", "桥", "桥正文");
        var tab = (await h.Workspace.OpenNoteAsync(info.FilePath))!;

        var shortcutTasks = new List<Task>
        {
            h.Workspace.HandlePreviewShortcutAsync("togglePreview"),
            h.Workspace.HandlePreviewShortcutAsync("togglePreview")
        };
        await Task.WhenAll(shortcutTasks);
        Assert.True(tab.IsPreviewMode);
        Assert.Equal(1, h.Renderer.CallCount);

        await h.Workspace.HandlePreviewShortcutAsync("save");
        Assert.False(tab.IsDirty);
        Assert.True(tab.IsPreviewMode);

        int sidebarEvents = 0;
        h.Workspace.PreviewToggleLeftPanelRequested += () => sidebarEvents++;
        await h.Workspace.HandlePreviewShortcutAsync("toggleLeftPanel");
        Assert.Equal(1, sidebarEvents);
        Assert.True(tab.IsPreviewMode);

        h.Workspace.HandlePreviewScroll(tab.Id, 420);
        Assert.Equal(420, tab.PreviewScrollTop);
        h.Workspace.HandlePreviewScroll("other-tab-id", 99);
        Assert.Equal(420, tab.PreviewScrollTop);

        await h.Workspace.HandlePreviewCopyCodeAsync("int a = 1;\n<keep>");
        Assert.Equal("int a = 1;\n<keep>", h.Clipboard.LastText);

        h.Clipboard.ThrowOnSet = true;
        await h.Workspace.HandlePreviewCopyCodeAsync("second");
        Assert.Contains(h.Statuses, s => s.Contains("复制代码失败"));
        Assert.Single(h.Clipboard.SetTexts);

        await h.Workspace.HandlePreviewCopyCodeAsync(new string('x', MarkdownPreviewBridgeMessageParser.MaxCodeLength + 1));
        Assert.Single(h.Clipboard.SetTexts);
    }

    [AvaloniaFact]
    public async Task SlowRenderInTabA_CompletingAfterTabBActive_DoesNotOverwriteSharedPresenter()
    {
        using var h = new Harness();
        NoteInfo a = await h.WriteNoteAsync("2026-12", "慢A", "A 的正文内容");
        NoteInfo b = await h.WriteNoteAsync("2026-12", "快B", "B 的正文内容");
        var tabA = (await h.Workspace.OpenNoteAsync(a.FilePath))!;
        var tabB = (await h.Workspace.OpenNoteAsync(b.FilePath))!;
        h.Workspace.SelectTab(tabA);

        var aRenderStarted = new ManualResetEventSlim(false);
        var releaseA = new ManualResetEventSlim(false);
        h.Renderer.Hook = (html, _) =>
        {
            Assert.False(Avalonia.Threading.Dispatcher.UIThread.CheckAccess(), "Markdig 解析必须在后台线程执行");
            if (html.Contains("A 的正文内容"))
            {
                aRenderStarted.Set();
                releaseA.Wait(TimeSpan.FromSeconds(10));
            }

            return html;
        };

        Task enterA = h.Workspace.SetPreviewModeAsync(tabA, true);
        for (int i = 0; i < 100 && !aRenderStarted.IsSet; i++)
        {
            await TestVisualTreeExtensions.PumpUiAsync(10);
        }

        Assert.True(aRenderStarted.IsSet);
        h.Workspace.SelectTab(tabB);
        await h.Workspace.SetPreviewModeAsync(tabB, true);
        Assert.Equal(tabB.Id, h.Presenter.CurrentTabId);

        releaseA.Set();
        await enterA;
        await h.Workspace.LastPreviewRefreshTask;

        Assert.Equal(tabB.Id, h.Presenter.CurrentTabId);
        Assert.Equal("B 的正文内容", h.Workspace.SelectedTab?.GetText());
        Assert.NotNull(tabA.CachedBodyHtml);
        Assert.Contains("A 的正文内容", tabA.CachedBodyHtml);

        h.Workspace.SelectTab(tabA);
        await h.Workspace.LastPreviewRefreshTask;
        Assert.Equal(tabA.Id, h.Presenter.CurrentTabId);
        Assert.Equal(2, h.Renderer.CallCount);
    }

    [AvaloniaFact]
    public void BridgeMessageDispatch_FiltersStaleScrollAndRoutesWhitelistedMessages()
    {
        var paths = new AppPaths(TestVisualTreeExtensions.CreateTempCaseDir("mynote-dispatch-test"));
        var presenter = new MyNote.Views.MarkdownPreviewPresenter(paths, NullAppLogger.Instance);
        var links = new List<string>();
        var shortcuts = new List<string>();
        var copies = new List<string>();
        var scrolls = new List<double>();
        presenter.LinkClicked += (_, e) => links.Add(e.Href);
        presenter.ShortcutRequested += (_, e) => shortcuts.Add(e.Action);
        presenter.CopyCodeRequested += (_, e) => copies.Add(e.Code);
        presenter.ScrollChanged += (_, e) => scrolls.Add(e.ScrollTop);

        Assert.True(MarkdownPreviewBridgeMessageParser.TryParse("{\"type\":\"openLink\",\"href\":\"a.md\"}", out var m1));
        presenter.DispatchBridgeMessage(m1!);
        Assert.True(MarkdownPreviewBridgeMessageParser.TryParse("{\"type\":\"shortcut\",\"action\":\"save\"}", out var m2));
        presenter.DispatchBridgeMessage(m2!);
        Assert.True(MarkdownPreviewBridgeMessageParser.TryParse("{\"type\":\"copyCode\",\"code\":\"code\"}", out var m3));
        presenter.DispatchBridgeMessage(m3!);

        Assert.Equal("a.md", Assert.Single(links));
        Assert.Equal("save", Assert.Single(shortcuts));
        Assert.Equal("code", Assert.Single(copies));
        Assert.Empty(scrolls);
        presenter.Dispose();
    }

    [AvaloniaFact]
    public async Task PreviewPresenterControl_StaysUninitializedUntilUsed_AndDisposesSafelyInHeadless()
    {
        var paths = new AppPaths(TestVisualTreeExtensions.CreateTempCaseDir("mynote-presenter-headless"));
        var control = new MyNote.Views.MarkdownPreviewPresenter(paths, NullAppLogger.Instance);
        Assert.False(control.IsReady);
        control.Dispose();
        control.Dispose();
        await Task.CompletedTask;
    }
}
