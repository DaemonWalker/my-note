using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class WorkspaceViewModel : ViewModelBase
{
    private readonly IClipboardService? _clipboardService;
    private readonly Action<string>? _statusReporter;
    private readonly Infrastructure.IAppLogger? _logger;

    public Exception? LastSaveException { get; private set; }

    public WorkspaceViewModel(
        string smokeSaveDirectory,
        IClipboardService? clipboardService = null,
        Action<string>? statusReporter = null,
        Infrastructure.IAppLogger? logger = null)
    {
        _clipboardService = clipboardService;
        _statusReporter = statusReporter;
        _logger = logger;

        Tabs = new ObservableCollection<EditorTabViewModel>
        {
            new(
                "冒烟笔记 1",
                "# 冒烟笔记 1\n\n这是第一个编辑器 Tab 的独立内容。\n包含 **Markdown 加粗原文** 与 `行内代码`。\n第三行用于选区与滚动可见验证。\n",
                Path.Combine(smokeSaveDirectory, "smoke-note-1.md")),
            new(
                "冒烟笔记 2",
                "# 冒烟笔记 2\n\n这是第二个编辑器 Tab，Document、撤销栈与选择区相互独立。\n第二段用于写回与 Ctrl+Z 单步撤销验证。\n",
                Path.Combine(smokeSaveDirectory, "smoke-note-2.md"))
        };

        foreach (EditorTabViewModel tab in Tabs)
        {
            tab.FocusedByUser += OnEditorFocusedByUser;
            tab.OnActivateRequested = SelectTab;
        }

        SelectedTab = Tabs[0];
        RecentNoteTab = Tabs[0];
    }

    public ObservableCollection<EditorTabViewModel> Tabs { get; }

    [ObservableProperty]
    private EditorTabViewModel? _selectedTab;

    [ObservableProperty]
    private EditorTabViewModel? _recentNoteTab;

    [ObservableProperty]
    private string? _lastSavedTabId;

    public string RecentNoteTabDisplay =>
        RecentNoteTab == null ? "最近激活笔记 Tab：无" : $"最近激活笔记 Tab：{RecentNoteTab.BaseTitle}（{RecentNoteTab.Id[..8]}）";

    public string ActiveTabDisplay =>
        SelectedTab == null ? "当前选中 Tab：无" : $"当前选中 Tab：{SelectedTab.Title}";

    public event Action<string>? StatusChanged;

    private void ReportStatus(string message)
    {
        _statusReporter?.Invoke(message);
        StatusChanged?.Invoke(message);
    }

    public EditorTabViewModel? GetActiveEditorTab() => SelectedTab ?? RecentNoteTab;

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
    }

    [RelayCommand]
    public async Task SaveActiveTabAsync()
    {
        EditorTabViewModel? tab = GetActiveEditorTab();
        if (tab == null)
        {
            return;
        }

        try
        {
            bool saved = await tab.SaveAsync();
            if (saved)
            {
                LastSavedTabId = tab.Id;
                ReportStatus($"已保存「{tab.BaseTitle}」（仅当前激活 Tab）");
            }
        }
        catch (Exception ex)
        {
            LastSaveException = ex;
            _logger?.Log(Infrastructure.AppLogLevel.Error, $"保存「{tab.BaseTitle}」失败", ex);
            ReportStatus($"保存「{tab.BaseTitle}」失败：{ex.Message}");
        }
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
        ReportStatus("已包裹 **...**（单 Undo 组，可一次 Ctrl+Z 撤销）");
    }

    [RelayCommand]
    public void WritebackOnce()
    {
        EditorTabViewModel? tab = GetActiveEditorTab();
        if (tab == null)
        {
            return;
        }

        tab.ReplaceSelectionInSingleUndo("【M0程序化写回】");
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
        ReportStatus(undone ? "已执行一次撤销（Ctrl+Z）" : "当前没有可撤销的操作");
    }

    [RelayCommand]
    public async Task CopyActiveSelectionAsync()
    {
        EditorTabViewModel? tab = GetActiveEditorTab();
        if (tab == null || _clipboardService == null)
        {
            return;
        }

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
    }

    partial void OnRecentNoteTabChanged(EditorTabViewModel? value)
    {
        OnPropertyChanged(nameof(RecentNoteTabDisplay));
        OnPropertyChanged(nameof(ActiveTabDisplay));
    }

    private void OnEditorFocusedByUser(EditorTabViewModel tab)
    {
        RecentNoteTab = tab;
        if (!ReferenceEquals(SelectedTab, tab) && Tabs.Contains(tab))
        {
            SelectedTab = tab;
        }
    }
}
