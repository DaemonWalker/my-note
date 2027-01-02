using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public enum NoteLocationMode
{
    ExactOffset,
    LineHint,
    TextFallback,
    OffsetOnly,
    NotFound,
    Ambiguous,
    FileNotFound
}

public sealed record NoteNavigationResult(
    bool Opened,
    bool Located,
    NoteLocationMode Mode,
    EditorTabViewModel? Tab,
    int StartOffset,
    int Length,
    string? Message)
{
    public bool Success => Opened && Located;
}

public partial class WorkspaceViewModel : ViewModelBase, IDisposable
{
    private readonly IClipboardService? _clipboardService;
    private readonly Action<string>? _statusReporter;
    private readonly IAppLogger? _logger;
    private readonly AppPaths? _paths;
    private readonly NoteFileService? _noteFiles;
    private readonly DraftStore? _draftStore;
    private readonly INoteDialogService _dialogs;
    private readonly MarkdownFormattingService _formatter;
    private readonly TimeSpan _draftDebounceDelay;
    private readonly IMarkdownPreviewHtmlRenderer? _previewHtmlRenderer;
    private IMarkdownPreviewLoopbackServer? _previewLoopbackServer;
    private readonly bool _ownsPreviewLoopbackServer;
    private readonly IExternalLinkOpener? _externalLinkOpener;
    private readonly MarkdownPreviewShortcutFilter _previewShortcutFilter = new();
    private readonly Dictionary<EditorTabViewModel, EventHandler> _previewTextHandlers = new();
    private int _previewBatchDepth;
    private bool _isOpeningPreviewLink;
    private Task _lastPreviewRefreshTask = Task.CompletedTask;

    private readonly object _persistTrackSync = new();
    private readonly HashSet<Task> _inFlightPersists = new();
    private readonly object _debounceSync = new();
    private CancellationTokenSource? _debounceCts;
    private bool _isExiting;
    private Task? _initializeTask;
    private readonly object _initializeSync = new();

    public Exception? LastSaveException { get; private set; }

    public WorkspaceViewModel(
        string smokeSaveDirectory,
        IClipboardService? clipboardService = null,
        Action<string>? statusReporter = null,
        IAppLogger? logger = null)
    {
        _clipboardService = clipboardService;
        _statusReporter = statusReporter;
        _logger = logger;
        _dialogs = NullNoteDialogService.Instance;
        _formatter = new MarkdownFormattingService();
        _draftDebounceDelay = TimeSpan.FromSeconds(2);
        _previewHtmlRenderer = new MarkdownPreviewHtmlRenderer(Path.Combine(Path.GetFullPath(smokeSaveDirectory), "notes"));
        _externalLinkOpener = null;

        Tabs = new ObservableCollection<EditorTabViewModel>
        {
            new(
                "冒烟笔记 1",
                "# 冒烟笔记 1\n\n这是第一个编辑器 Tab 的独立内容。\n包含 **Markdown 加粗原文** 与 `行内代码`。\n第三行用于选区与滚动可见验证。\n",
                Path.Combine(smokeSaveDirectory, "smoke-note-1.md")),
            new(
                "冒烟笔记 2",
                $"# 冒烟笔记 2\n\n这是第二个编辑器 Tab，Document、撤销栈与选择区相互独立。\n第二段用于写回与 {ShortcutText.Undo} 单步撤销验证。\n",
                Path.Combine(smokeSaveDirectory, "smoke-note-2.md"))
        };

        Tabs.CollectionChanged += OnTabsCollectionChanged;
        foreach (EditorTabViewModel tab in Tabs)
        {
            AttachTab(tab);
        }

        SelectedTab = Tabs[0];
        RecentNoteTab = Tabs[0];
        Notes = new NotesListViewModel(this, null, _dialogs, logger);
    }

    public WorkspaceViewModel(
        AppPaths paths,
        NoteFileService noteFileService,
        DraftStore draftStore,
        INoteDialogService dialogService,
        IClipboardService? clipboardService = null,
        Action<string>? statusReporter = null,
        IAppLogger? logger = null,
        TimeSpan? draftDebounceDelay = null,
        MarkdownFormattingService? formatter = null,
        IMarkdownPreviewHtmlRenderer? previewHtmlRenderer = null,
        IMarkdownPreviewLoopbackServer? previewLoopbackServer = null,
        IExternalLinkOpener? externalLinkOpener = null)
    {
        _paths = paths;
        _noteFiles = noteFileService;
        _draftStore = draftStore;
        _dialogs = dialogService;
        _clipboardService = clipboardService;
        _statusReporter = statusReporter;
        _logger = logger;
        _draftDebounceDelay = draftDebounceDelay ?? TimeSpan.FromSeconds(2);
        _formatter = formatter ?? new MarkdownFormattingService();
        _previewHtmlRenderer = previewHtmlRenderer ?? new MarkdownPreviewHtmlRenderer(paths.NotesDirectory);
        _previewLoopbackServer = previewLoopbackServer;
        _ownsPreviewLoopbackServer = previewLoopbackServer == null;
        _externalLinkOpener = externalLinkOpener;

        Tabs = new ObservableCollection<EditorTabViewModel>();
        Tabs.CollectionChanged += OnTabsCollectionChanged;
        Notes = new NotesListViewModel(this, noteFileService, dialogService, logger);
    }

    public ObservableCollection<EditorTabViewModel> Tabs { get; }

    public NotesListViewModel Notes { get; }

    public bool IsDraftCacheEnabled => _draftStore != null;

    internal AppPaths? Paths => _paths;

    [ObservableProperty]
    private EditorTabViewModel? _selectedTab;

    [ObservableProperty]
    private EditorTabViewModel? _recentNoteTab;

    [ObservableProperty]
    private string? _lastSavedTabId;

    [ObservableProperty]
    private string _restoreNoticeText = string.Empty;

    [ObservableProperty]
    private bool _hasRestoreNotice;

    public string RecentNoteTabDisplay =>
        RecentNoteTab == null ? "最近激活笔记 Tab：无" : $"最近激活笔记 Tab：{RecentNoteTab.BaseTitle}（{RecentNoteTab.Id[..8]}）";

    public string ActiveTabDisplay =>
        SelectedTab == null ? "当前选中 Tab：无" : $"当前选中 Tab：{SelectedTab.Title}";

    public bool HasNoTabs => Tabs.Count == 0;

    public bool HasAnyTabs => Tabs.Count > 0;

    public bool IsPreviewContentVisible => SelectedTab?.IsPreviewMode == true;

    public bool IsFormattingButtonsVisible => SelectedTab?.IsPreviewMode != true;

    public string PreviewToggleButtonText => SelectedTab?.IsPreviewMode == true ? "返回编辑" : "预览";

    public string PreviewToggleButtonToolTip => SelectedTab?.IsPreviewMode == true
        ? $"返回 Markdown 编辑 ({ShortcutText.Preview})"
        : $"预览 Markdown 渲染效果 ({ShortcutText.Preview})";

    public IMarkdownPreviewPresenter? PreviewPresenter { get; set; }

    public Task LastPreviewRefreshTask => _lastPreviewRefreshTask;

    public event Action? PreviewToggleLeftPanelRequested;

    private void NotifyPreviewUiPropertiesChanged()
    {
        OnPropertyChanged(nameof(IsPreviewContentVisible));
        OnPropertyChanged(nameof(IsFormattingButtonsVisible));
        OnPropertyChanged(nameof(PreviewToggleButtonText));
        OnPropertyChanged(nameof(PreviewToggleButtonToolTip));
        OnPropertyChanged(nameof(HasAnyTabs));
    }

    public event Action<string>? StatusChanged;

    public Task InitializeWorkspaceAsync(CancellationToken cancellationToken = default)
    {
        lock (_initializeSync)
        {
            return _initializeTask ??= InitializeWorkspaceCoreAsync(cancellationToken);
        }
    }

    private async Task InitializeWorkspaceCoreAsync(CancellationToken cancellationToken)
    {
        if (_paths == null || _draftStore == null || _noteFiles == null)
        {
            return;
        }

        await Task.Run(() => Directory.CreateDirectory(_paths.NotesDirectory), cancellationToken).ConfigureAwait(false);
        WorkspaceDraftState state = await _draftStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        var notices = new List<string>();
        if (!string.IsNullOrWhiteSpace(_draftStore.LastLoadWarning))
        {
            notices.Add(_draftStore.LastLoadWarning!);
        }

        var restoredItems = new List<(WorkspaceDraftEntry Entry, string FullPath, string Text, string? Hash, DateTimeOffset? LastWrite, bool Dirty)>();

        foreach (WorkspaceDraftEntry entry in state.Tabs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath;
            try
            {
                fullPath = NotePathUtility.ResolveFromNotesRelativePath(_paths.NotesDirectory, entry.RelativePath);
            }
            catch (NoteOperationException ex)
            {
                notices.Add($"一条工作区记录路径无效已跳过（{ex.Message}）。");
                continue;
            }

            try
            {
                if (entry.IsDirty)
                {
                    string draftText = entry.DraftContent ?? string.Empty;
                    DateTimeOffset? lastWrite = null;
                    if (!File.Exists(fullPath))
                    {
                        notices.Add($"原文件不存在，尚未写回磁盘（已恢复未保存草稿，仅在明确保存时写回）：{entry.RelativePath}");
                    }
                    else
                    {
                        lastWrite = new DateTimeOffset(File.GetLastWriteTimeUtc(fullPath), TimeSpan.Zero);
                        string actualHash = await SafeFileWriter.ComputeFileSha256HexAsync(fullPath, cancellationToken).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(entry.BaselineSha256)
                            && !string.Equals(actualHash, entry.BaselineSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            notices.Add($"磁盘文件在外部有变动，当前恢复的是你未保存的草稿内容（{entry.RelativePath}）");
                        }
                    }

                    restoredItems.Add((entry, fullPath, draftText, entry.BaselineSha256, lastWrite, true));
                }
                else
                {
                    if (!File.Exists(fullPath))
                    {
                        notices.Add($"干净标签对应的原文件已被外部删除，未恢复该标签：{entry.RelativePath}");
                        continue;
                    }

                    byte[] bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
                    string text = SafeFileWriter.DecodeUtf8Bytes(bytes);
                    string hash = SafeFileWriter.ComputeSha256Hex(bytes);
                    DateTimeOffset lastWrite = new(File.GetLastWriteTimeUtc(fullPath), TimeSpan.Zero);
                    restoredItems.Add((entry, fullPath, text, hash, lastWrite, false));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.Log(AppLogLevel.Error, $"恢复 Tab 失败：{fullPath}", ex);
                notices.Add($"恢复 Tab 时读取失败已跳过（{entry.RelativePath}）：{ex.Message}");
            }
        }

        await RunOnUiAsync(() =>
        {
            foreach (var item in restoredItems)
            {
                if (Tabs.Any(t => NotePathUtility.IsPathEqual(t.FilePath, item.FullPath)))
                {
                    continue;
                }

                string baseTitle = Path.GetFileNameWithoutExtension(item.FullPath);
                var tab = new EditorTabViewModel(baseTitle, item.Text, item.FullPath, item.Entry.RelativePath, item.Hash)
                {
                    BaselineLastWriteTimeUtc = item.LastWrite
                };
                if (item.Dirty)
                {
                    tab.RestoreDraftBaseline(item.Text, item.Hash);
                }

                AttachTab(tab);
                Tabs.Add(tab);
            }

            EditorTabViewModel? active = null;
            if (!string.IsNullOrWhiteSpace(state.ActiveNoteRelativePath))
            {
                active = Tabs.FirstOrDefault(t => string.Equals(t.RelativePath, state.ActiveNoteRelativePath, StringComparison.OrdinalIgnoreCase));
            }

            active ??= Tabs.FirstOrDefault();
            if (active != null)
            {
                SelectTab(active);
            }
            else
            {
                SelectedTab = null;
                RecentNoteTab = null;
            }

            RestoreNoticeText = string.Join("\n", notices.Distinct(StringComparer.Ordinal));
            HasRestoreNotice = !string.IsNullOrWhiteSpace(RestoreNoticeText);
            OnPropertyChanged(nameof(HasNoTabs));
        }).ConfigureAwait(false);

        await Notes.RefreshAsync(state.SelectedMonth, cancellationToken: cancellationToken).ConfigureAwait(false);
        _logger?.Log(AppLogLevel.Info, $"M2 工作区恢复完成：恢复 Tab 数={Tabs.Count}，其中脏草稿数={Tabs.Count(t => t.IsDirty)}。");
    }

    [RelayCommand]
    private void DismissRestoreNotice()
    {
        HasRestoreNotice = false;
    }

    public EditorTabViewModel? GetActiveEditorTab() => SelectedTab ?? RecentNoteTab;

    public EditorTabViewModel? GetFormattingTargetTab() => RecentNoteTab ?? SelectedTab;

    public void ReportExternalStatus(string message) => ReportStatus(message);

    private void ReportStatus(string message)
    {
        _statusReporter?.Invoke(message);
        StatusChanged?.Invoke(message);
    }

    public void NotifyEditorFocused(EditorTabViewModel tab)
    {
        OnEditorFocusedByUser(tab);
    }

    public bool IsRecentlyActive(EditorTabViewModel tab) => ReferenceEquals(RecentNoteTab, tab);

    [RelayCommand]
    public void SelectTab(EditorTabViewModel? tab)
    {
        if (tab == null || !Tabs.Contains(tab))
        {
            return;
        }

        SelectedTab = tab;
        RecentNoteTab = tab;
        OnPropertyChanged(nameof(ActiveTabDisplay));
        NotifyPreviewUiPropertiesChanged();
        if (tab.IsPreviewMode)
        {
            _lastPreviewRefreshTask = RefreshPreviewSafeAsync(tab);
        }
    }

    public async Task<EditorTabViewModel?> OpenNoteAsync(string notePath, CancellationToken cancellationToken = default, bool ensureEditMode = true)
    {
        if (_paths == null || string.IsNullOrWhiteSpace(notePath))
        {
            ReportStatus("无法打开笔记：路径为空。");
            return null;
        }

        string fullPath = Path.GetFullPath(notePath);
        EditorTabViewModel? existing = Tabs.FirstOrDefault(t => NotePathUtility.IsPathEqual(t.FilePath, fullPath));
        if (existing != null)
        {
            if (ensureEditMode && existing.IsPreviewMode)
            {
                await SetPreviewModeAsync(existing, false).ConfigureAwait(false);
            }

            SelectTab(existing);
            if (ensureEditMode) existing.FocusEditor();
            await PersistWorkspaceSnapshotAsync().ConfigureAwait(false);
            return existing;
        }

        if (!File.Exists(fullPath))
        {
            ReportStatus($"笔记文件不存在，无法打开：{Path.GetFileName(fullPath)}");
            return null;
        }

        string relativePath;
        try
        {
            relativePath = NotePathUtility.ToNotesRelativePath(_paths.NotesDirectory, fullPath);
        }
        catch (NoteOperationException ex)
        {
            await _dialogs.ShowMessageAsync("打开笔记失败", ex.Message);
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = await Task.Run(() => File.ReadAllBytesAsync(fullPath, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            ReportStatus($"读取笔记失败：{ex.Message}");
            return null;
        }

        string text = SafeFileWriter.DecodeUtf8Bytes(bytes);
        string hash = SafeFileWriter.ComputeSha256Hex(bytes);
        DateTimeOffset lastWrite = new(File.GetLastWriteTimeUtc(fullPath), TimeSpan.Zero);

        EditorTabViewModel tab = await RunOnUiAsync(() =>
        {
            EditorTabViewModel? duplicate = Tabs.FirstOrDefault(t => NotePathUtility.IsPathEqual(t.FilePath, fullPath));
            if (duplicate != null)
            {
                return duplicate;
            }

            string baseTitle = Path.GetFileNameWithoutExtension(fullPath);
            var created = new EditorTabViewModel(baseTitle, text, fullPath, relativePath, hash)
            {
                BaselineLastWriteTimeUtc = lastWrite
            };
            AttachTab(created);
            Tabs.Add(created);
            return created;
        }).ConfigureAwait(false);

        if (ensureEditMode && tab.IsPreviewMode)
        {
            await SetPreviewModeAsync(tab, false).ConfigureAwait(false);
        }

        SelectTab(tab);
        if (ensureEditMode) tab.FocusEditor();
        await PersistWorkspaceSnapshotAsync().ConfigureAwait(false);
        return tab;
    }

    public async Task<NoteNavigationResult> OpenNoteAndSelectAsync(
        string notePath,
        int startOffset,
        int length,
        string? fallbackText = null,
        int? lineHint = null,
        CancellationToken cancellationToken = default,
        bool ensureEditMode = true)
    {
        EditorTabViewModel? tab = await OpenNoteAsync(notePath, cancellationToken, ensureEditMode).ConfigureAwait(false);
        if (tab == null)
        {
            return new NoteNavigationResult(false, false, NoteLocationMode.FileNotFound, null, 0, 0, "笔记文件不存在或无法打开。");
        }

        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded).GetTask();

        return await RunOnUiAsync(() => LocateInTab(tab, startOffset, length, fallbackText, lineHint)).ConfigureAwait(false);
    }

    private NoteNavigationResult LocateInTab(
        EditorTabViewModel tab,
        int startOffset,
        int length,
        string? fallbackText,
        int? lineHint)
    {
        string text = tab.Document.Text;
        int docLength = text.Length;
        bool offsetValid = startOffset >= 0 && length >= 0 && startOffset <= docLength && length <= docLength - startOffset;

        if (string.IsNullOrEmpty(fallbackText))
        {
            if (!offsetValid)
            {
                return new NoteNavigationResult(true, false, NoteLocationMode.NotFound, tab, 0, 0, "定位偏移超出当前文档范围。");
            }

            SelectTab(tab);
            tab.SelectRangeAndFocus(startOffset, length);
            return new NoteNavigationResult(true, true, NoteLocationMode.OffsetOnly, tab, startOffset, length, null);
        }

        if (offsetValid && length == fallbackText.Length
            && string.CompareOrdinal(text, startOffset, fallbackText, 0, length) == 0)
        {
            SelectTab(tab);
            tab.SelectRangeAndFocus(startOffset, length);
            return new NoteNavigationResult(true, true, NoteLocationMode.ExactOffset, tab, startOffset, length, null);
        }

        var matches = new List<int>();
        int search = 0;
        while (search <= text.Length - fallbackText.Length && matches.Count < 10000)
        {
            int idx = text.IndexOf(fallbackText, search, StringComparison.Ordinal);
            if (idx < 0)
            {
                break;
            }

            matches.Add(idx);
            search = idx + 1;
        }

        if (matches.Count == 0)
        {
            return new NoteNavigationResult(true, false, NoteLocationMode.NotFound, tab, 0, 0, "未能在当前笔记正文中找到目标片段，定位失败。");
        }

        var lineStarts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lineStarts.Add(i + 1);
            }
        }

        int LineOf(int offset)
        {
            int lo = 0, hi = lineStarts.Count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (lineStarts[mid] <= offset)
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return lo + 1;
        }

        if (lineHint.HasValue && lineHint.Value >= 1)
        {
            var nearby = matches
                .Select(m => new { Offset = m, LineDistance = Math.Abs(LineOf(m) - lineHint.Value), CharDistance = Math.Abs(m - (long)startOffset) })
                .Where(c => c.LineDistance <= 2)
                .OrderBy(c => c.LineDistance)
                .ThenBy(c => c.CharDistance)
                .ToList();

            if (nearby.Count > 0)
            {
                var top = nearby[0];
                if (nearby.Skip(1).Any(c => c.LineDistance == top.LineDistance && c.CharDistance == top.CharDistance))
                {
                    return new NoteNavigationResult(true, false, NoteLocationMode.Ambiguous, tab, 0, 0, "目标片段在行号提示附近存在多个相同匹配，定位有歧义。");
                }

                SelectTab(tab);
                tab.SelectRangeAndFocus(top.Offset, fallbackText.Length);
                return new NoteNavigationResult(true, true, NoteLocationMode.LineHint, tab, top.Offset, fallbackText.Length, null);
            }
        }

        var byCharDistance = matches
            .Select(m => new { Offset = m, CharDistance = Math.Abs(m - (long)startOffset) })
            .OrderBy(c => c.CharDistance)
            .ToList();
        if (byCharDistance.Count == 1 || byCharDistance[1].CharDistance > byCharDistance[0].CharDistance)
        {
            int best = byCharDistance[0].Offset;
            SelectTab(tab);
            tab.SelectRangeAndFocus(best, fallbackText.Length);
            return new NoteNavigationResult(true, true, NoteLocationMode.TextFallback, tab, best, fallbackText.Length, null);
        }

        return new NoteNavigationResult(true, false, NoteLocationMode.Ambiguous, tab, 0, 0, "目标片段在正文中多次出现且无法唯一确定位置，定位失败。");
    }

    [RelayCommand]
    public async Task SaveActiveTabAsync()
    {
        EditorTabViewModel? tab = GetActiveEditorTab();
        if (tab == null)
        {
            ReportStatus("当前没有打开的笔记 Tab，未执行保存。");
            return;
        }

        await SaveTabAsync(tab).ConfigureAwait(false);
    }

    public async Task<bool> SaveTabAsync(EditorTabViewModel? tab, CancellationToken cancellationToken = default)
    {
        if (tab == null || !Tabs.Contains(tab))
        {
            return false;
        }

        await tab.SaveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_noteFiles != null && tab.FilePath != null)
            {
                string content = await RunOnUiAsync(() => tab.GetText()).ConfigureAwait(false);
                await _noteFiles.SaveContentAsync(tab.FilePath, content, cancellationToken).ConfigureAwait(false);
                await RunOnUiAsync(() => tab.MarkSavedBaseline(content)).ConfigureAwait(false);
            }
            else
            {
                await tab.SaveAsync(cancellationToken).ConfigureAwait(false);
            }

            LastSavedTabId = tab.Id;
            await PersistWorkspaceSnapshotAsync().ConfigureAwait(false);
            ReportStatus($"已保存「{tab.BaseTitle}」（仅当前激活 Tab）");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            LastSaveException = ex;
            _logger?.Log(AppLogLevel.Error, $"保存「{tab.BaseTitle}」失败", ex);
            ReportStatus($"保存「{tab.BaseTitle}」失败：{ex.Message}（未写盘成功，保留 * 与草稿）");
            return false;
        }
        finally
        {
            tab.SaveGate.Release();
        }
    }

    public async Task<bool> CloseTabAsync(EditorTabViewModel tab)
    {
        ArgumentNullException.ThrowIfNull(tab);
        if (!Tabs.Contains(tab))
        {
            return false;
        }

        if (tab.IsDirty)
        {
            DirtyTabCloseDecision decision = await _dialogs.ShowDirtyTabCloseDialogAsync(tab.BaseTitle).ConfigureAwait(false);
            switch (decision)
            {
                case DirtyTabCloseDecision.Cancel:
                    ReportStatus($"已取消关闭「{tab.BaseTitle}」。");
                    return false;
                case DirtyTabCloseDecision.SaveAndClose:
                {
                    bool saved = await SaveTabAsync(tab).ConfigureAwait(false);
                    if (!saved)
                    {
                        ReportStatus($"「{tab.BaseTitle}」保存失败，Tab 保持打开。");
                        return false;
                    }

                    break;
                }
                case DirtyTabCloseDecision.Discard:
                    break;
            }
        }

        bool wasDirty = tab.IsDirty;
        RemoveTabFromCollection(tab);
        await PersistWorkspaceSnapshotAsync().ConfigureAwait(false);
        ReportStatus(wasDirty ? $"已不保存关闭「{tab.BaseTitle}」，对应草稿已丢弃。" : $"已关闭「{tab.BaseTitle}」。");
        return true;
    }

    public async Task<bool> RenameNoteAsync(string notePath, string newFileName)
    {
        if (_noteFiles == null)
        {
            return false;
        }

        string fullPath = Path.GetFullPath(notePath);
        EditorTabViewModel? openTab = Tabs.FirstOrDefault(t => NotePathUtility.IsPathEqual(t.FilePath, fullPath));
        if (openTab != null && openTab.IsDirty)
        {
            await _dialogs.ShowMessageAsync("重命名提示", "请先保存后再重命名");
            ReportStatus("请先保存后再重命名");
            return false;
        }

        NoteInfo renamed;
        try
        {
            renamed = await _noteFiles.RenameAsync(fullPath, newFileName).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NoteOperationException or IOException or UnauthorizedAccessException)
        {
            await _dialogs.ShowMessageAsync("重命名失败", ex.Message);
            ReportStatus("重命名失败：" + ex.Message);
            return false;
        }

        await RunOnUiAsync(() =>
        {
            EditorTabViewModel? tab = Tabs.FirstOrDefault(t => NotePathUtility.IsPathEqual(t.FilePath, fullPath));
            if (tab != null)
            {
                tab.FilePath = renamed.FilePath;
                tab.BaseTitle = renamed.Title;
                tab.RelativePath = renamed.RelativePath;
                if (File.Exists(renamed.FilePath))
                {
                    tab.BaselineLastWriteTimeUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(renamed.FilePath), TimeSpan.Zero);
                }
            }
        }).ConfigureAwait(false);

        await Notes.RefreshAsync(renamed.Month, renamed.FilePath).ConfigureAwait(false);
        await PersistWorkspaceSnapshotAsync().ConfigureAwait(false);
        ReportStatus($"已重命名为「{renamed.FileName}」（仅修改文件名，正文未变）");
        return true;
    }

    public async Task<bool> DeleteNoteAsync(string notePath)
    {
        if (_noteFiles == null)
        {
            return false;
        }

        string fullPath = Path.GetFullPath(notePath);
        string displayName = Path.GetFileName(fullPath);
        bool confirmed = await _dialogs.ConfirmDeleteAsync(displayName).ConfigureAwait(false);
        if (!confirmed)
        {
            ReportStatus($"已取消删除「{displayName}」，未做任何变更。");
            return false;
        }

        string trashPath;
        try
        {
            trashPath = await _noteFiles.DeleteToTrashAsync(fullPath).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NoteOperationException or IOException or UnauthorizedAccessException)
        {
            await _dialogs.ShowMessageAsync("删除失败", ex.Message);
            ReportStatus("删除失败：" + ex.Message);
            return false;
        }

        await RunOnUiAsync(() =>
        {
            EditorTabViewModel? openTab = Tabs.FirstOrDefault(t => NotePathUtility.IsPathEqual(t.FilePath, fullPath));
            if (openTab != null)
            {
                RemoveTabFromCollection(openTab);
            }
        }).ConfigureAwait(false);

        await Notes.RefreshAsync(SelectedMonthForRefresh()).ConfigureAwait(false);
        await PersistWorkspaceSnapshotAsync().ConfigureAwait(false);
        ReportStatus($"已删除并移入 trash：{Path.GetFileName(trashPath)}（对应打开 Tab 与草稿已清理）");
        return true;
    }

    private string? SelectedMonthForRefresh() => Notes.SelectedMonthGroup?.Month;

    public void ApplyFormatting(MarkdownFormatKind kind, int headingLevel = 1)
    {
        EditorTabViewModel? tab = GetFormattingTargetTab();
        if (tab == null || !Tabs.Contains(tab))
        {
            ReportStatus("当前没有可编辑的笔记 Tab，未执行格式化。");
            return;
        }

        _formatter.Apply(tab, kind, headingLevel);
        ReportStatus($"已应用格式化（纯 Markdown 原文，可一次 {ShortcutText.Undo} 撤销，正文尚未保存）");
    }

    [RelayCommand]
    private void FormatHeading(string? levelText)
    {
        int level = 1;
        if (int.TryParse(levelText, out int parsed))
        {
            level = MarkdownFormattingService.NormalizeHeadingLevel(parsed);
        }

        ApplyFormatting(MarkdownFormatKind.Heading, level);
    }

    [RelayCommand] private void FormatBold() => ApplyFormatting(MarkdownFormatKind.Bold);
    [RelayCommand] private void FormatItalic() => ApplyFormatting(MarkdownFormatKind.Italic);
    [RelayCommand] private void FormatStrikethrough() => ApplyFormatting(MarkdownFormatKind.Strikethrough);
    [RelayCommand] private void FormatInlineCode() => ApplyFormatting(MarkdownFormatKind.InlineCode);
    [RelayCommand] private void FormatCodeBlock() => ApplyFormatting(MarkdownFormatKind.CodeBlock);
    [RelayCommand] private void FormatQuote() => ApplyFormatting(MarkdownFormatKind.Quote);
    [RelayCommand] private void FormatUnorderedList() => ApplyFormatting(MarkdownFormatKind.UnorderedList);
    [RelayCommand] private void FormatOrderedList() => ApplyFormatting(MarkdownFormatKind.OrderedList);
    [RelayCommand] private void FormatHorizontalRule() => ApplyFormatting(MarkdownFormatKind.HorizontalRule);
    [RelayCommand] private void FormatLink() => ApplyFormatting(MarkdownFormatKind.Link);

    private void RemoveTabFromCollection(EditorTabViewModel tab)
    {
        int index = Tabs.IndexOf(tab);
        bool wasSelected = ReferenceEquals(SelectedTab, tab);
        bool wasRecent = ReferenceEquals(RecentNoteTab, tab);

        DetachTab(tab);
        tab.DetachViewHandlers();
        tab.DetachDocumentEvents();
        tab.IsActiveTab = false;
        Tabs.Remove(tab);

        if (wasSelected)
        {
            EditorTabViewModel? next = Tabs.Count == 0 ? null : Tabs[Math.Min(index, Tabs.Count - 1)];
            SelectedTab = next;
            RecentNoteTab = next;
        }
        else if (wasRecent)
        {
            RecentNoteTab = SelectedTab;
        }

        OnPropertyChanged(nameof(HasNoTabs));
        OnPropertyChanged(nameof(ActiveTabDisplay));
        OnPropertyChanged(nameof(RecentNoteTabDisplay));
    }

    private void AttachTab(EditorTabViewModel tab)
    {
        tab.FocusedByUser += OnEditorFocusedByUser;
        tab.OnActivateRequested = SelectTab;
        tab.OnCloseRequested = CloseTabAsync;
        tab.Document.TextChanged += OnTabDocumentTextChanged;
        tab.PropertyChanged += OnTabPropertyChanged;
        EventHandler previewHandler = (_, _) => OnPreviewTabTextChanged(tab);
        _previewTextHandlers[tab] = previewHandler;
        tab.Document.TextChanged += previewHandler;
    }

    private void DetachTab(EditorTabViewModel tab)
    {
        tab.FocusedByUser -= OnEditorFocusedByUser;
        tab.Document.TextChanged -= OnTabDocumentTextChanged;
        tab.PropertyChanged -= OnTabPropertyChanged;
        if (_previewTextHandlers.Remove(tab, out EventHandler? handler))
        {
            tab.Document.TextChanged -= handler;
        }
    }

    private void OnTabsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasNoTabs));
        NotifyPreviewUiPropertiesChanged();
    }

    private void OnTabPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EditorTabViewModel.IsPreviewMode))
        {
            NotifyPreviewUiPropertiesChanged();
        }
    }

    private void OnTabDocumentTextChanged(object? sender, EventArgs e)
    {
        if (_draftStore == null || _isExiting)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            if (Tabs.Any(t => t.IsDirty))
            {
                ScheduleDebounceSave();
            }
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_isExiting && Tabs.Any(t => t.IsDirty))
                {
                    ScheduleDebounceSave();
                }
            });
        }
    }

    private void ScheduleDebounceSave()
    {
        CancellationToken token;
        var cts = new CancellationTokenSource();
        lock (_debounceSync)
        {
            try
            {
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
            }
            catch
            {
            }

            _debounceCts = cts;
            token = cts.Token;
        }

        TrackPersistTask(RunDebounceAsync(token));
    }

    private async Task RunDebounceAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(_draftDebounceDelay, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await PersistWorkspaceSnapshotAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Warn, "草稿防抖落盘失败（下次编辑或退出会重试）：" + ex.Message);
        }
    }

    public async Task FlushDebounceNowAsync()
    {
        lock (_debounceSync)
        {
            try
            {
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
                _debounceCts = null;
            }
            catch
            {
            }
        }

        await PersistWorkspaceSnapshotAsync().ConfigureAwait(false);
        await FlushPersistenceAsync().ConfigureAwait(false);
    }

    public async Task PersistWorkspaceSnapshotAsync()
    {
        if (_draftStore == null)
        {
            return;
        }

        WorkspaceDraftState snapshot = await RunOnUiAsync(CaptureStateOnUi).ConfigureAwait(false);
        Task<DraftWriteOutcome> writeTask = _draftStore.WriteAsync(snapshot, CancellationToken.None);
        TrackPersistTask(writeTask);
        try
        {
            await writeTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Error, "草稿/工作区状态落盘失败", ex);
            ReportStatus("草稿缓存写入失败（正文 .md 未受影响）：" + ex.Message);
        }
    }

    private WorkspaceDraftState CaptureStateOnUi()
    {
        EditorTabViewModel? active = SelectedTab ?? RecentNoteTab;
        var state = new WorkspaceDraftState
        {
            ActiveNoteRelativePath = active?.RelativePath,
            SelectedMonth = Notes.SelectedMonthGroup?.Month
        };

        foreach (EditorTabViewModel tab in Tabs)
        {
            if (string.IsNullOrWhiteSpace(tab.RelativePath))
            {
                continue;
            }

            state.Tabs.Add(new WorkspaceDraftEntry
            {
                RelativePath = tab.RelativePath!,
                IsDirty = tab.IsDirty,
                DraftContent = tab.IsDirty ? tab.GetText() : null,
                BaselineSha256 = tab.BaselineSha256,
                BaselineLastWriteTimeUtc = tab.BaselineLastWriteTimeUtc
            });
        }

        return state;
    }

    private void TrackPersistTask(Task task)
    {
        lock (_persistTrackSync)
        {
            _inFlightPersists.Add(task);
        }

        _ = task.ContinueWith(_ =>
        {
            lock (_persistTrackSync)
            {
                _inFlightPersists.Remove(task);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public async Task FlushPersistenceAsync()
    {
        while (true)
        {
            Task[] batch;
            lock (_persistTrackSync)
            {
                batch = _inFlightPersists.ToArray();
            }

            if (batch.Length == 0)
            {
                return;
            }

            try
            {
                await Task.WhenAll(batch).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    public async Task PersistOnExitAsync()
    {
        if (_draftStore == null)
        {
            return;
        }

        _isExiting = true;
        lock (_debounceSync)
        {
            try
            {
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
                _debounceCts = null;
            }
            catch
            {
            }
        }

        WorkspaceDraftState snapshot = await RunOnUiAsync(CaptureStateOnUi).ConfigureAwait(false);
        DraftWriteOutcome outcome = await _draftStore.WriteAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
        _logger?.Log(AppLogLevel.Info, $"正常退出已完整写入全部干净/脏 Tab 与激活项（草稿缓存绝不清空），generation={outcome.Generation}。");
    }

    [RelayCommand]
    public void HighlightSampleSelection()
    {
        EditorTabViewModel? tab = GetActiveEditorTab();
        if (tab == null)
        {
            return;
        }

        string text = tab.Document.Text;
        string needle = "Markdown";
        int start = text.IndexOf(needle, StringComparison.Ordinal);
        if (start < 0)
        {
            start = Math.Min(2, text.Length);
        }

        int length = Math.Min(12, text.Length - start);
        tab.SelectRangeAndFocus(start, length);
        ReportStatus($"已选中「{tab.BaseTitle}」偏移 {start} 起 {length} 字符并滚动聚焦");
    }

    [RelayCommand]
    public void WrapBoldOnce()
    {
        EditorTabViewModel? tab = GetActiveEditorTab();
        if (tab == null)
        {
            return;
        }

        tab.WrapSelection("**", "**");
        ReportStatus($"已包裹 **...**（单 Undo 组，可一次 {ShortcutText.Undo} 撤销）");
    }

    [RelayCommand]
    public void WritebackOnce()
    {
        EditorTabViewModel? tab = GetActiveEditorTab();
        if (tab == null)
        {
            return;
        }

        tab.ReplaceSelectionInSingleUndo("【程序化写回】");
        ReportStatus("已执行一次程序化写回（单 Undo 组）");
    }

    [RelayCommand]
    public void UndoActiveOnce()
    {
        EditorTabViewModel? tab = GetActiveEditorTab();
        if (tab == null)
        {
            return;
        }

        bool undone = tab.UndoOnce();
        ReportStatus(undone ? $"已执行一次撤销（{ShortcutText.Undo}）" : "当前没有可撤销的操作");
    }

    [RelayCommand]
    public async Task CopyActiveSelectionAsync()
    {
        EditorTabViewModel? tab = GetActiveEditorTab();
        if (tab == null || _clipboardService == null)
        {
            return;
        }

        tab.SyncSelectionFromView();
        string text = tab.SelectionLength > 0
            ? tab.Document.GetText(tab.SelectionStart, tab.SelectionLength)
            : string.Empty;
        if (string.IsNullOrEmpty(text))
        {
            ReportStatus("当前选区为空，未复制。");
            return;
        }

        await _clipboardService.SetTextAsync(text);
        ReportStatus($"已复制选区文本（{text.Length} 字符）到剪贴板");
    }

    [RelayCommand]
    public async Task PasteIntoActiveAsync()
    {
        EditorTabViewModel? tab = GetActiveEditorTab();
        if (tab == null || _clipboardService == null)
        {
            return;
        }

        string? text = await _clipboardService.GetTextAsync();
        if (string.IsNullOrEmpty(text))
        {
            ReportStatus("剪贴板中无文本，未粘贴。");
            return;
        }

        tab.ReplaceSelectionInSingleUndo(text);
        ReportStatus("已用剪贴板文本替换选区（单 Undo 组）");
    }

    partial void OnSelectedTabChanged(EditorTabViewModel? value)
    {
        foreach (EditorTabViewModel tab in Tabs)
        {
            tab.IsActiveTab = ReferenceEquals(tab, value);
        }

        if (value != null)
        {
            RecentNoteTab = value;
        }

        OnPropertyChanged(nameof(ActiveTabDisplay));
        OnPropertyChanged(nameof(RecentNoteTabDisplay));
        NotifyPreviewUiPropertiesChanged();
    }

    partial void OnRecentNoteTabChanged(EditorTabViewModel? value)
    {
        OnPropertyChanged(nameof(RecentNoteTabDisplay));
        OnPropertyChanged(nameof(ActiveTabDisplay));
    }

    private void OnEditorFocusedByUser(EditorTabViewModel tab)
    {
        if (!Tabs.Contains(tab))
        {
            return;
        }

        RecentNoteTab = tab;
        if (!ReferenceEquals(SelectedTab, tab))
        {
            SelectedTab = tab;
        }

        OnPropertyChanged(nameof(ActiveTabDisplay));
        OnPropertyChanged(nameof(RecentNoteTabDisplay));
    }

    internal static async Task RunOnUiAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Normal).GetTask().ConfigureAwait(false);
    }

    internal static Task<T> RunOnUiAsync<T>(Func<T> func)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return Task.FromResult(func());
        }

        return Dispatcher.UIThread.InvokeAsync(func, DispatcherPriority.Normal).GetTask();
    }

    public void Dispose()
    {
        lock (_debounceSync)
        {
            try
            {
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
            }
            catch
            {
            }

            _debounceCts = null;
        }

        if (_ownsPreviewLoopbackServer)
        {
            _previewLoopbackServer?.Dispose();
        }
    }
}
