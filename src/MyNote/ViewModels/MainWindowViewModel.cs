using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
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

    public MainWindowViewModel(
        WorkspaceViewModel workspace,
        SettingsViewModel settings,
        ISettingsStore settingsStore,
        ISettingsWindowService settingsWindowService,
        IClipboardService? clipboardService = null,
        IAppLogger? logger = null,
        string? runtimeTextOverride = null,
        ModelDownloadViewModel? modelSetup = null)
    {
        Workspace = workspace;
        Workspace.StatusChanged += message => StatusMessage = message;
        Settings = settings;
        _settingsStore = settingsStore;
        _settingsWindowService = settingsWindowService;
        _clipboardService = clipboardService;
        _logger = logger;
        _runtimeText = runtimeTextOverride ?? RuntimeInformation.FrameworkDescription;
        ModelSetup = modelSetup;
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

    public WorkspaceViewModel Workspace { get; }

    public SettingsViewModel Settings { get; }

    public string RuntimeText => _runtimeText + " · 固定 Solarized Light";

    [ObservableProperty]
    private int _selectedActivityIndex;

    [ObservableProperty]
    private string _leftPanelTitle = "笔记列表";

    [ObservableProperty]
    private string _notesSearchInput = string.Empty;

    [ObservableProperty]
    private string _chatInputDraft = string.Empty;

    [ObservableProperty]
    private string _expansionInputDraft = string.Empty;

    [ObservableProperty]
    private string _statusMessage = "就绪（正文手动保存 Ctrl+S，未保存草稿自动防抖缓存）";

    [ObservableProperty]
    private string _indexStatusText = "索引状态：未建立索引（M3 接入）";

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

    private void OnModelSetupReady()
    {
        void Apply()
        {
            IsModelSetupVisible = false;
            IsMainInterfaceVisible = true;
            _ = EnsureWorkspaceInitializedAsync();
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

    [RelayCommand]
    private void SelectNotes() => SelectedActivityIndex = 0;

    [RelayCommand]
    private void SelectChat() => SelectedActivityIndex = 1;

    [RelayCommand]
    private void SelectExpansion() => SelectedActivityIndex = 2;

    [RelayCommand]
    private void OpenSettings()
    {
        _settingsWindowService.ShowOrFocus(Settings);
        StatusMessage = "已打开/聚焦统一设置容器";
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
            _ => "扩写"
        };
        OnPropertyChanged(nameof(IsNotesActive));
        OnPropertyChanged(nameof(IsChatActive));
        OnPropertyChanged(nameof(IsExpansionActive));
        OnPropertyChanged(nameof(IsNotesPanelVisible));
        OnPropertyChanged(nameof(IsChatPanelVisible));
        OnPropertyChanged(nameof(IsExpansionPanelVisible));
    }
}
