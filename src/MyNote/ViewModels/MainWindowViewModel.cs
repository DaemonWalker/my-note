using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly ISettingsStore _settingsStore;
    private readonly ISettingsWindowService _settingsWindowService;
    private readonly IClipboardService? _clipboardService;
    private readonly IAppLogger? _logger;
    private readonly string _runtimeText;
    private readonly TaskCompletionSource _initializationCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _chatInitTask;
    private readonly object _chatInitSync = new();

    public MainWindowViewModel(
        WorkspaceViewModel workspace,
        SettingsViewModel settings,
        ISettingsStore settingsStore,
        ISettingsWindowService settingsWindowService,
        IClipboardService? clipboardService = null,
        IAppLogger? logger = null,
        string? runtimeTextOverride = null,
        ModelDownloadViewModel? modelSetup = null,
        SearchViewModel? searchPanel = null,
        QaChatViewModel? qaChat = null,
        ExpansionChatViewModel? expansionChat = null)
    {
        Workspace = workspace;
        Workspace.StatusChanged += message => StatusMessage = message;
        Settings = settings;
        SearchPanel = searchPanel ?? new SearchViewModel(workspace, settings, settingsStore);
        SearchPanel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SearchPanel.CurrentQuery))
            {
                OnPropertyChanged(nameof(NotesSearchInput));
            }
            else if (e.PropertyName == nameof(SearchPanel.IndexStatusText))
            {
                IndexStatusText = SearchPanel.IndexStatusText;
            }
        };
        _settingsStore = settingsStore;
        _settingsWindowService = settingsWindowService;
        _clipboardService = clipboardService;
        _logger = logger;
        _runtimeText = runtimeTextOverride ?? RuntimeInformation.FrameworkDescription;
        QaChat = qaChat ?? new QaChatViewModel(workspace);
        ExpansionChat = expansionChat ?? new ExpansionChatViewModel(workspace);
        ModelSetup = modelSetup;
        LeftPanelWidth = ClampLeftPanelWidth(settingsStore.Current.LeftPanelWidth);
        IsMainInterfaceVisible = modelSetup == null;
        IsModelSetupVisible = modelSetup != null;

        if (modelSetup != null)
        {
            modelSetup.ModelReady += OnModelSetupReady;
        }
    }

    public ModelDownloadViewModel? ModelSetup { get; }

    [ObservableProperty]
    private bool _isMainInterfaceVisible = true;

    [ObservableProperty]
    private bool _isModelSetupVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLeftPanelExpanded))]
    private bool _isLeftPanelCollapsed;

    public bool IsLeftPanelExpanded => !IsLeftPanelCollapsed;

    [ObservableProperty]
    private double _leftPanelWidth = AppSettings.DefaultLeftPanelWidth;

    public WorkspaceViewModel Workspace { get; }

    public SettingsViewModel Settings { get; }

    public SearchViewModel SearchPanel { get; }

    public QaChatViewModel QaChat { get; }

    public ExpansionChatViewModel ExpansionChat { get; }

    public Task EnsureChatPanelsInitializedAsync()
    {
        lock (_chatInitSync)
        {
            return _chatInitTask ??= InitializeChatPanelsCoreAsync();
        }
    }

    private async Task InitializeChatPanelsCoreAsync()
    {
        await QaChat.InitializeAsync();
        await ExpansionChat.InitializeAsync();
    }

    public async Task ShutdownChatAsync()
    {
        await Task.WhenAll(QaChat.ShutdownAsync(), ExpansionChat.ShutdownAsync());
    }

    public string RuntimeText => _runtimeText + " · 暖纸主题";

    [ObservableProperty]
    private int _selectedActivityIndex;

    [ObservableProperty]
    private string _leftPanelTitle = "笔记列表";

    public string NotesSearchInput
    {
        get => SearchPanel.CurrentQuery;
        set => SearchPanel.CurrentQuery = value;
    }

    [ObservableProperty]
    private string _chatInputDraft = string.Empty;

    [ObservableProperty]
    private string _expansionInputDraft = string.Empty;

    [ObservableProperty]
    private string _statusMessage = $"就绪（正文手动保存 {ShortcutText.Save}，未保存草稿自动防抖缓存）";

    [ObservableProperty]
    private string _indexStatusText = NoteIndexCoordinator.InitialStatusText;

    [ObservableProperty]
    private string _bubbleCopyStatus = string.Empty;

    public bool IsNotesActive => SelectedActivityIndex == 0;
    public bool IsChatActive => SelectedActivityIndex == 1;
    public bool IsExpansionActive => SelectedActivityIndex == 2;

    public bool IsNotesPanelVisible => SelectedActivityIndex == 0;
    public bool IsChatPanelVisible => SelectedActivityIndex == 1;
    public bool IsExpansionPanelVisible => SelectedActivityIndex == 2;

    public string BubbleSampleText =>
        "M0 纯文本气泡冒烟（SelectableTextBlock）：**这里不是粗体而是原文星号**，`代码反引号` 原样保留。\n" +
        "```\n三反引号代码块围栏也按纯文本显示\n```\n请用鼠标划选其中任意一段子串后复制验证。";

    public async Task InitializeAsync()
    {
        if (_initializationCompletion.Task.IsCompleted)
        {
            return;
        }

        try
        {
            await _settingsStore.LoadAsync();
            LeftPanelWidth = ClampLeftPanelWidth(_settingsStore.Current.LeftPanelWidth);
            Settings.LoadFromStore();
            if (_settingsStore.IsCorrupted)
            {
                StatusMessage = "设置文件损坏：已保留原文件与备份，未自动覆盖 API Key 等配置，请前往设置页查看。";
                _logger?.Log(AppLogLevel.Warn, _settingsStore.LastLoadError ?? "设置加载出现警告");
            }

            if (ModelSetup != null)
            {
                await ModelSetup.InitializeAsync();
            }
            else
            {
                IsMainInterfaceVisible = true;
                IsModelSetupVisible = false;
            }

            if (IsMainInterfaceVisible)
            {
                await EnsureWorkspaceInitializedAsync();
                await EnsureChatPanelsInitializedAsync();
                await StartIndexCoordinatorSafeAsync();
            }
        }
        finally
        {
            _initializationCompletion.TrySetResult();
        }
    }

    private Task? _workspaceInitTask;
    private readonly object _workspaceInitSync = new();

    private Task EnsureWorkspaceInitializedAsync()
    {
        lock (_workspaceInitSync)
        {
            return _workspaceInitTask ??= Workspace.InitializeWorkspaceAsync();
        }
    }

    private async Task StartIndexCoordinatorSafeAsync()
    {
        if (!SearchPanel.CanStartIndexCoordinator)
        {
            return;
        }

        try
        {
            await SearchPanel.StartIndexCoordinatorAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Error, "索引协调器启动失败", ex);
            IndexStatusText = "索引启动失败：" + ex.Message;
        }
    }

    private void OnModelSetupReady()
    {
        void Apply()
        {
            IsModelSetupVisible = false;
            IsMainInterfaceVisible = true;
            _ = InitializeWorkspaceAndIndexAsync();
        }

        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Apply();
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(Apply).GetAwaiter().GetResult();
        }
    }

    private async Task InitializeWorkspaceAndIndexAsync()
    {
        await EnsureWorkspaceInitializedAsync().ConfigureAwait(false);
        await EnsureChatPanelsInitializedAsync().ConfigureAwait(false);
        await StartIndexCoordinatorSafeAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private void SelectNotes() => SelectedActivityIndex = 0;

    [RelayCommand]
    private void SelectChat() => SelectedActivityIndex = 1;

    [RelayCommand]
    private void SelectExpansion() => SelectedActivityIndex = 2;

    public async Task<bool> StartEditorAiAssistAsync(
        string mode,
        EditorTabViewModel? tab = null,
        string? prompt = null)
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            return await Avalonia.Threading.Dispatcher.UIThread
                .InvokeAsync(() => StartEditorAiAssistAsync(mode, tab, prompt));
        }

        tab ??= Workspace.GetActiveEditorTab() ?? Workspace.GetFormattingTargetTab();
        if (tab == null || !Workspace.Tabs.Contains(tab))
        {
            StatusMessage = "当前没有激活的笔记编辑器，无法发起 AI 辅助。";
            ExpansionChat.NoticeText = StatusMessage;
            return false;
        }

        if (ExpansionChat.IsGenerating)
        {
            StatusMessage = "正在生成回复，请先点击“停止生成”再发起新的 AI 扩写或 AI 审计。";
            ExpansionChat.NoticeText = StatusMessage;
            return false;
        }

        tab.SyncSelectionFromView();
        int start = tab.SelectionLength > 0 ? tab.SelectionStart : 0;
        int length = tab.SelectionLength > 0 ? tab.SelectionLength : tab.Document.TextLength;
        string text = length > 0 ? tab.Document.GetText(start, length) : string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            StatusMessage = "当前笔记内容为空，无法发起 AI 扩写或 AI 审计。";
            ExpansionChat.NoticeText = StatusMessage;
            return false;
        }

        await EnsureChatPanelsInitializedAsync();
        string? relativePath = tab.RelativePath;
        try
        {
            if (string.IsNullOrWhiteSpace(relativePath) && tab.FilePath != null && Workspace.Paths != null)
            {
                relativePath = NotePathUtility.ToNotesRelativePath(Workspace.Paths.NotesDirectory, tab.FilePath);
            }
        }
        catch (Exception ex) when (ex is NoteOperationException or ArgumentException)
        {
            StatusMessage = "无法确定当前笔记在 notes/ 内的相对路径：" + ex.Message;
            ExpansionChat.ErrorText = StatusMessage;
            return false;
        }

        Workspace.SelectTab(tab);
        SelectedActivityIndex = 2;
        IsLeftPanelCollapsed = false;
        return await ExpansionChat.StartFromEditorAsync(
            mode,
            text,
            relativePath,
            start,
            start + length,
            prompt);
    }

    [RelayCommand]
    private void ToggleLeftPanel() => IsLeftPanelCollapsed = !IsLeftPanelCollapsed;

    public void SetLeftPanelWidth(double width)
        => LeftPanelWidth = ClampLeftPanelWidth(width);

    public async Task ResetLeftPanelWidthAsync()
    {
        LeftPanelWidth = AppSettings.DefaultLeftPanelWidth;
        await SaveLeftPanelWidthAsync().ConfigureAwait(false);
    }

    public async Task SaveLeftPanelWidthAsync()
    {
        if (_settingsStore.IsCorrupted)
        {
            return;
        }

        try
        {
            double width = LeftPanelWidth;
            await _settingsStore.UpdateAsync(s =>
            {
                s.LeftPanelWidth = width;
                return s;
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SettingsStoreException or IOException or UnauthorizedAccessException)
        {
            _logger?.Log(AppLogLevel.Warn, "保存左侧栏宽度失败", ex);
        }
    }

    private static double ClampLeftPanelWidth(double width)
    {
        if (double.IsNaN(width) || double.IsInfinity(width))
        {
            return AppSettings.DefaultLeftPanelWidth;
        }

        return Math.Clamp(width, AppSettings.MinLeftPanelWidth, AppSettings.MaxLeftPanelWidth);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        Settings.ReloadProfilesFromStore();
        _settingsWindowService.ShowOrFocus(Settings);
        StatusMessage = "已打开/聚焦统一设置容器";
    }

    [RelayCommand]
    private void OpenApiSettings()
    {
        Settings.ReloadProfilesFromStore();
        Settings.SelectedSettingsTabIndex = SettingsViewModel.ProfileSettingsTabIndex;
        _settingsWindowService.ShowOrFocus(Settings);
        StatusMessage = "已打开/聚焦 API 方案设置";
    }

    [RelayCommand]
    private async Task CopyBubbleSampleAsync()
    {
        if (_clipboardService == null)
        {
            BubbleCopyStatus = "当前环境不支持剪贴板服务";
            return;
        }

        try
        {
            await _clipboardService.SetTextAsync(BubbleSampleText);
            BubbleCopyStatus = "已复制气泡全文（也可鼠标部分划选复制）";
        }
        catch (Exception ex)
        {
            BubbleCopyStatus = "复制失败：" + ex.Message;
        }
    }

    partial void OnSelectedActivityIndexChanged(int value)
    {
        LeftPanelTitle = value switch
        {
            0 => "笔记列表",
            1 => "AI 问答",
            _ => "AI 辅助"
        };
        OnPropertyChanged(nameof(IsNotesActive));
        OnPropertyChanged(nameof(IsChatActive));
        OnPropertyChanged(nameof(IsExpansionActive));
        OnPropertyChanged(nameof(IsNotesPanelVisible));
        OnPropertyChanged(nameof(IsChatPanelVisible));
        OnPropertyChanged(nameof(IsExpansionPanelVisible));
    }
}
