using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public enum UnsavedProfileChangesDecision
{
    Save,
    Discard,
    Cancel
}

public partial class SettingsViewModel : ViewModelBase
{
    public const int RetrievalSettingsTabIndex = 0;
    public const int LocalModelSettingsTabIndex = 1;
    public const int ProfileSettingsTabIndex = 2;

    private readonly ISettingsStore _settingsStore;
    private readonly ModelProfileManager _profileManager;
    private readonly IChatClient _chatClient;
    private bool _suppressActiveProfileSync;
    private bool _suppressSelectionHandler;
    private bool _selectionPromptInProgress;

    public SettingsViewModel(
        ISettingsStore settingsStore,
        ModelProfileManager? profileManager = null,
        IChatClient? chatClient = null,
        AppPaths? paths = null)
    {
        _settingsStore = settingsStore;
        _profileManager = profileManager ?? new ModelProfileManager(settingsStore);
        _chatClient = chatClient ?? new ChatClient();
        ModelDirectory = paths?.EmbeddingModelDirectory
            ?? Path.Combine(AppPaths.ResolveProductionRoot(), "models", AppPaths.ModelFolderName);
        ProfileItems = new ObservableCollection<ModelProfileListItemViewModel>();
        _profileManager.Changed += (_, _) => ReloadProfilesFromStore();
        LoadFromStore();
    }

    internal Func<string, CancellationToken, Task<ModelIntegrityReport>>? IntegrityCheckerOverride { get; set; }

    internal Action<string>? OpenDirectoryActionForTests { get; set; }

    internal Func<string, Task<UnsavedProfileChangesDecision>>? UnsavedChangesPrompt { get; set; }

    internal Func<string, bool, Task<bool>>? DeleteProfilePrompt { get; set; }

    [ObservableProperty]
    private string _topKText = "5";

    [ObservableProperty]
    private bool _similarityThresholdEnabled = true;

    [ObservableProperty]
    private string _similarityThresholdText = Models.AppSettings.DefaultSimilarityThresholdValue.ToString("0.###", CultureInfo.InvariantCulture);

    [ObservableProperty]
    private string _customModelDownloadBaseUrl = string.Empty;

    [ObservableProperty]
    private string _expansionToolFailureRetryLimitText = AppSettings.DefaultExpansionToolFailureRetryLimit.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    private string _expansionToolMaxStepsText = AppSettings.DefaultExpansionToolMaxSteps.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    private string _expansionTurnOutputTokenBudgetText = AppSettings.DefaultExpansionTurnOutputTokenBudget.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    private string _saveStatusText = string.Empty;

    [ObservableProperty]
    private int _selectedSettingsTabIndex;

    [ObservableProperty]
    private string _corruptionNotice = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRecheckModel))]
    private bool _isModelChecking;

    [ObservableProperty]
    private string _modelCheckStatusText = "启动时已执行本地模型校验；也可手动点击“重新检查”重新核对文件大小与 SHA-256（不联网）。";

    [ObservableProperty]
    private string _modelCheckDetailsText = string.Empty;

    [ObservableProperty]
    private bool _hasModelCheckDetails;

    public string ModelDirectory { get; }

    public bool CanRecheckModel => !IsModelChecking;

    [ObservableProperty]
    private string _profilesSummaryText = "0 个方案";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProfileEditor))]
    [NotifyPropertyChangedFor(nameof(ProfileHeaderText))]
    [NotifyPropertyChangedFor(nameof(IsSelectedProfileActive))]
    private ProfileEditorViewModel? _profileEditor;

    [ObservableProperty]
    private bool _isAdvancedExpanded;

    [ObservableProperty]
    private ModelProfileListItemViewModel? _selectedProfileItem;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelectedProfileActive))]
    private string? _activeProfileId;

    [ObservableProperty]
    private string _profileStatusText = string.Empty;

    public ObservableCollection<ModelProfileListItemViewModel> ProfileItems { get; }

    public bool HasAnyProfile => ProfileItems.Count > 0;

    public bool HasProfileEditor => ProfileEditor != null;

    public string ProfileHeaderText => ProfileEditor?.IsNewDraft == true ? "添加 API 方案" : "编辑 API 方案";

    public bool IsSelectedProfileActive => ProfileEditor != null
        && !ProfileEditor.IsNewDraft
        && string.Equals(ProfileEditor.EditingId, ActiveProfileId, StringComparison.Ordinal);

    public string ActiveProfileDisplayName =>
        ProfileItems.FirstOrDefault(p => string.Equals(p.Id, ActiveProfileId, StringComparison.Ordinal))?.Name
        ?? ProfileItems.FirstOrDefault(p => p.IsActive)?.Name
        ?? "选择 API 方案";

    public string ActiveProfileToolTip => $"当前 API 方案：{ActiveProfileDisplayName}（点击切换，下一轮请求生效）";

    public bool HasCorruptionNotice => !string.IsNullOrEmpty(CorruptionNotice);

    partial void OnCorruptionNoticeChanged(string value)
    {
        OnPropertyChanged(nameof(HasCorruptionNotice));
    }

    partial void OnSelectedProfileItemChanged(ModelProfileListItemViewModel? value)
    {
        if (_suppressSelectionHandler)
        {
            return;
        }

        LoadEditorForItem(value, clearStatus: true);
    }

    partial void OnActiveProfileIdChanged(string? value)
    {
        if (_suppressActiveProfileSync)
        {
            return;
        }

        RefreshActiveMarkers(value);
        _ = PersistActiveProfileChangeAsync(value);
    }

    public string CustomModelUrlHint =>
        "请填写模型仓库根地址（目录形式，示例：https://modelscope.cn/models/Xenova/bge-small-zh-v1.5/resolve/master/），" +
        "程序按 <根地址>/onnx/model.onnx、<根地址>/vocab.txt 等相对路径拼接，请勿填写单个 .onnx 文件链接。" +
        "留空使用内置 ModelScope（首选）/ hf-mirror（备用）源；填写后追加在内置源之后作为额外下载源，仍按内置大小与 SHA-256 严格校验。" +
        "自定义下载源仅在统一设置页提供，首次启动阻塞下载引导页不含此输入框。";

    public string ThresholdRangeHint =>
        "阈值开启时合法范围 -1.0～1.0（余弦相似度，非概率）；关闭后不限制相似度。" +
        "默认值 0.52 为 M3 固定非隐私校准集在真实 BGE 上的工程校准值（16 条正样本 Recall@5 保持 1.0 的最高候选阈值），不是固定不变的产品常数，可按需调整或关闭。";

    public void LoadFromStore()
    {
        var settings = _settingsStore.Current;
        TopKText = settings.TopK.ToString(CultureInfo.InvariantCulture);
        SimilarityThresholdEnabled = settings.SimilarityThresholdEnabled;
        SimilarityThresholdText = settings.SimilarityThreshold.ToString("0.###", CultureInfo.InvariantCulture);
        CustomModelDownloadBaseUrl = settings.CustomModelDownloadBaseUrl;
        ExpansionToolFailureRetryLimitText = settings.ExpansionToolFailureRetryLimit.ToString(CultureInfo.InvariantCulture);
        ExpansionToolMaxStepsText = settings.ExpansionToolMaxSteps.ToString(CultureInfo.InvariantCulture);
        ExpansionTurnOutputTokenBudgetText = settings.ExpansionTurnOutputTokenBudget.ToString(CultureInfo.InvariantCulture);
        ProfilesSummaryText = $"{settings.Profiles.Count} 个方案";
        CorruptionNotice = _settingsStore.IsCorrupted
            ? (_settingsStore.LastLoadError ?? "设置文件已损坏，已保留原文件。")
            : string.Empty;

        SyncProfileItems(settings.Profiles);
        string? activeId = settings.ActiveProfileId;
        _suppressActiveProfileSync = true;
        ActiveProfileId = activeId;
        _suppressActiveProfileSync = false;
        RefreshActiveMarkers(activeId);

        if (SelectedProfileItem == null || !ProfileItems.Any(p => ReferenceEquals(p, SelectedProfileItem)))
        {
            var first = ProfileItems.FirstOrDefault();
            _suppressSelectionHandler = true;
            SelectedProfileItem = first;
            _suppressSelectionHandler = false;
            LoadEditorForItem(first, clearStatus: false);
        }
    }

    public void ReloadProfilesFromStore()
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            ReloadProfilesCore();
        }
        else
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(ReloadProfilesCore);
        }
    }

    private void ReloadProfilesCore()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(ReloadProfilesCoreOnCurrentThread);
            return;
        }

        ReloadProfilesCoreOnCurrentThread();
    }

    private void ReloadProfilesCoreOnCurrentThread()
    {
        AppSettings settings = _settingsStore.Current;
        ProfilesSummaryText = $"{settings.Profiles.Count} 个方案";
        SyncProfileItems(settings.Profiles);
        _suppressActiveProfileSync = true;
        ActiveProfileId = settings.ActiveProfileId;
        _suppressActiveProfileSync = false;
        RefreshActiveMarkers(ActiveProfileId);
    }

    private void SyncProfileItems(IReadOnlyList<ModelProfile> profiles)
    {
        string? selectedId = SelectedProfileItem?.Id;
        _suppressSelectionHandler = true;
        try
        {
            for (int i = ProfileItems.Count - 1; i >= 0; i--)
            {
                if (profiles.All(p => !string.Equals(p.Id, ProfileItems[i].Id, StringComparison.Ordinal)))
                {
                    ProfileItems.RemoveAt(i);
                }
            }

            for (int targetIndex = 0; targetIndex < profiles.Count; targetIndex++)
            {
                ModelProfile profile = profiles[targetIndex];
                ModelProfileListItemViewModel? item = ProfileItems.FirstOrDefault(p => string.Equals(p.Id, profile.Id, StringComparison.Ordinal));
                if (item == null)
                {
                    item = new ModelProfileListItemViewModel { Id = profile.Id };
                    ProfileItems.Insert(Math.Min(targetIndex, ProfileItems.Count), item);
                }
                else
                {
                    int currentIndex = ProfileItems.IndexOf(item);
                    if (currentIndex != targetIndex)
                    {
                        ProfileItems.Move(currentIndex, targetIndex);
                    }
                }

                item.Name = profile.Name;
                item.ProviderType = profile.ProviderType;
                item.ModelName = profile.ModelName;
            }

            if (selectedId != null)
            {
                ModelProfileListItemViewModel? match = ProfileItems.FirstOrDefault(p => string.Equals(p.Id, selectedId, StringComparison.Ordinal));
                if (!ReferenceEquals(match, SelectedProfileItem))
                {
                    SelectedProfileItem = match;
                }
            }
        }
        finally
        {
            _suppressSelectionHandler = false;
        }

        OnPropertyChanged(nameof(ActiveProfileDisplayName));
        OnPropertyChanged(nameof(ActiveProfileToolTip));
        OnPropertyChanged(nameof(HasAnyProfile));
    }

    private void RefreshActiveMarkers(string? activeId)
    {
        foreach (ModelProfileListItemViewModel? item in ProfileItems.ToList())
        {
            if (item != null)
            {
                item.IsActive = string.Equals(item.Id, activeId, StringComparison.Ordinal);
            }
        }

        OnPropertyChanged(nameof(ActiveProfileDisplayName));
        OnPropertyChanged(nameof(ActiveProfileToolTip));
    }

    private void LoadEditorForItem(ModelProfileListItemViewModel? item, bool clearStatus)
    {
        bool hadUnsavedDraft = ProfileEditor?.IsDirty == true
            && (item == null || !string.Equals(ProfileEditor.EditingId, item.Id, StringComparison.Ordinal));
        if (item == null)
        {
            ProfileEditor = null;
        }
        else
        {
            ModelProfile? profile = _settingsStore.Current.Profiles
                .FirstOrDefault(p => string.Equals(p.Id, item.Id, StringComparison.Ordinal));
            ProfileEditor = profile != null
                ? ProfileEditorViewModel.FromProfile(profile, _chatClient)
                : null;
        }

        IsAdvancedExpanded = false;
        OnPropertyChanged(nameof(ProfileHeaderText));
        OnPropertyChanged(nameof(IsSelectedProfileActive));
        if (clearStatus)
        {
            ProfileStatusText = hadUnsavedDraft
                ? "已放弃上一个方案的未保存修改。"
                : string.Empty;
        }
    }

    private async Task PersistActiveProfileChangeAsync(string? value)
    {
        try
        {
            await _profileManager.SetActiveProfileAsync(value);
            RefreshActiveMarkers(value);
            ProfileStatusText = value == null
                ? "已取消当前使用方案。"
                : "已设为当前方案，下一轮请求生效（进行中的请求不受影响）。";
        }
        catch (Exception ex)
        {
            ProfileStatusText = "切换激活档案失败：" + ex.Message;
            _suppressActiveProfileSync = true;
            ActiveProfileId = _settingsStore.Current.ActiveProfileId;
            _suppressActiveProfileSync = false;
            RefreshActiveMarkers(ActiveProfileId);
        }
    }

    public async Task SelectActiveProfileAsync(string? profileId)
    {
        _suppressActiveProfileSync = true;
        ActiveProfileId = profileId;
        _suppressActiveProfileSync = false;
        RefreshActiveMarkers(profileId);
        await PersistActiveProfileChangeAsync(profileId);
    }

    [RelayCommand]
    private void NewProfile(string? providerType = null)
    {
        ModelProfile template = ProfileEditorViewModel.CreateNewProfileTemplate(providerType ?? ProfileProviderTypes.DeepSeek);
        ProfileEditor = ProfileEditorViewModel.FromProfile(template, _chatClient, isNewDraft: true);
        ProfileEditor.IsDirty = true;
        _suppressSelectionHandler = true;
        SelectedProfileItem = null;
        _suppressSelectionHandler = false;
        IsAdvancedExpanded = false;
        SelectedSettingsTabIndex = ProfileSettingsTabIndex;
        ProfileStatusText = "新方案尚未保存；完成配置后点击底部“保存设置”。";
        OnPropertyChanged(nameof(ProfileHeaderText));
        OnPropertyChanged(nameof(IsSelectedProfileActive));
    }

    [RelayCommand]
    private async Task RequestNewProfileAsync(string? providerType)
    {
        if (await ConfirmCurrentDraftAsync().ConfigureAwait(true))
        {
            NewProfile(providerType);
        }
    }

    public async Task RequestSelectProfileAsync(ModelProfileListItemViewModel? item)
    {
        if (_selectionPromptInProgress || ReferenceEquals(SelectedProfileItem, item))
        {
            return;
        }

        _selectionPromptInProgress = true;
        try
        {
            if (!await ConfirmCurrentDraftAsync())
            {
                return;
            }

            _suppressSelectionHandler = true;
            SelectedProfileItem = item;
            _suppressSelectionHandler = false;
            LoadEditorForItem(item, clearStatus: true);
        }
        finally
        {
            _selectionPromptInProgress = false;
        }
    }

    public async Task<bool> ConfirmCurrentDraftAsync()
    {
        if (ProfileEditor?.IsDirty != true)
        {
            return true;
        }

        UnsavedProfileChangesDecision decision = UnsavedChangesPrompt != null
            ? await UnsavedChangesPrompt(ProfileEditor.Name)
            : UnsavedProfileChangesDecision.Discard;
        if (decision == UnsavedProfileChangesDecision.Cancel)
        {
            return false;
        }

        if (decision == UnsavedProfileChangesDecision.Save)
        {
            return await TrySaveCurrentProfileAsync();
        }

        return true;
    }

    [RelayCommand]
    private void CancelProfileEdit()
    {
        ModelProfileListItemViewModel? target = ProfileEditor?.IsNewDraft == true
            ? ProfileItems.FirstOrDefault()
            : ProfileItems.FirstOrDefault(p => p.Id == ProfileEditor?.EditingId) ?? ProfileItems.FirstOrDefault();
        _suppressSelectionHandler = true;
        SelectedProfileItem = target;
        _suppressSelectionHandler = false;
        LoadEditorForItem(target, clearStatus: false);
        ProfileStatusText = "已取消当前方案的未保存修改。";
    }

    [RelayCommand]
    private async Task SaveProfileAsync() => await TrySaveCurrentProfileAsync();

    public async Task<bool> TrySaveCurrentProfileAsync()
    {
        if (ProfileEditor == null)
        {
            ProfileStatusText = "保存失败：请先点击“添加方案”或在列表中选择方案。";
            return false;
        }

        ModelProfile profile = ProfileEditor.ToModelProfile();
        var errors = ModelProfileManager.ValidateForSave(profile);
        if (errors.Count > 0)
        {
            ProfileStatusText = "保存失败：" + string.Join("；", errors);
            SelectedSettingsTabIndex = ProfileSettingsTabIndex;
            return false;
        }

        try
        {
            await _profileManager.SaveProfileAsync(profile);
            ReloadProfilesCoreOnCurrentThread();
            ModelProfileListItemViewModel? item = ProfileItems.FirstOrDefault(p => string.Equals(p.Id, profile.Id, StringComparison.Ordinal));
            _suppressSelectionHandler = true;
            SelectedProfileItem = item;
            _suppressSelectionHandler = false;
            LoadEditorForItem(item, clearStatus: false);
            SelectedSettingsTabIndex = ProfileSettingsTabIndex;
            ProfileStatusText = $"方案“{profile.Name}”已保存到 config/settings.json。";
            CorruptionNotice = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            ProfileStatusText = "保存失败：" + ex.Message;
            return false;
        }
    }

    [RelayCommand]
    private async Task DeleteProfileAsync()
    {
        if (ProfileEditor == null)
        {
            ProfileStatusText = "当前没有可删除的方案。";
            return;
        }

        string id = ProfileEditor.EditingId;
        string name = ProfileEditor.Name;
        bool isActive = IsSelectedProfileActive;
        bool confirmed = DeleteProfilePrompt == null || await DeleteProfilePrompt(name, isActive);
        if (!confirmed)
        {
            return;
        }

        bool exists = _settingsStore.Current.Profiles.Any(p => string.Equals(p.Id, id, StringComparison.Ordinal));
        if (!exists)
        {
            ModelProfileListItemViewModel? fallback = ProfileItems.FirstOrDefault();
            _suppressSelectionHandler = true;
            SelectedProfileItem = fallback;
            _suppressSelectionHandler = false;
            LoadEditorForItem(fallback, clearStatus: false);
            ProfileStatusText = "已丢弃未保存的新方案。";
            return;
        }

        try
        {
            await _profileManager.DeleteProfileAsync(id);
            ReloadProfilesCoreOnCurrentThread();
            ModelProfileListItemViewModel? next = ProfileItems.FirstOrDefault();
            _suppressSelectionHandler = true;
            SelectedProfileItem = next;
            _suppressSelectionHandler = false;
            LoadEditorForItem(next, clearStatus: false);
            SelectedSettingsTabIndex = ProfileSettingsTabIndex;
            string activeName = ActiveProfileId != null
                ? ProfileItems.FirstOrDefault(p => string.Equals(p.Id, ActiveProfileId, StringComparison.Ordinal))?.Name ?? "无"
                : "无";
            ProfileStatusText = $"方案已删除。当前使用方案：{activeName}。";
        }
        catch (Exception ex)
        {
            ProfileStatusText = "删除失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task SetActiveProfileAsync()
    {
        string? id = ProfileEditor?.EditingId ?? SelectedProfileItem?.Id;
        if (id == null || _settingsStore.Current.Profiles.All(p => !string.Equals(p.Id, id, StringComparison.Ordinal)))
        {
            ProfileStatusText = "请先保存该方案，再设为当前使用方案。";
            return;
        }

        await SelectActiveProfileAsync(id);
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        if (ProfileEditor?.IsDirty == true)
        {
            var errors = ModelProfileManager.ValidateForSave(ProfileEditor.ToModelProfile());
            if (errors.Count > 0)
            {
                ProfileStatusText = "保存失败：" + string.Join("；", errors);
                SelectedSettingsTabIndex = ProfileSettingsTabIndex;
                return;
            }
        }

        await SaveCoreAsync(includeCustomModelUrl: true);
        if (SaveStatusText.StartsWith("设置已原子保存", StringComparison.Ordinal) && ProfileEditor?.IsDirty == true)
        {
            await TrySaveCurrentProfileAsync();
        }
    }

    [RelayCommand]
    private async Task SaveRetrievalSettingsAsync()
        => await SaveCoreAsync(includeCustomModelUrl: false).ConfigureAwait(false);

    private async Task SaveCoreAsync(bool includeCustomModelUrl)
    {
        if (_settingsStore.IsCorrupted)
        {
            SaveStatusText = "保存失败：当前配置文件存在损坏或非法值，已保留原文件，禁止用界面值覆盖（避免丢失其中的 API Key 等配置）。请先手动修复或备份删除 config/settings.json 后重启。";
            CorruptionNotice = _settingsStore.LastLoadError ?? SaveStatusText;
            return;
        }

        if (!int.TryParse(TopKText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int topK) || topK < 1)
        {
            SaveStatusText = "保存失败：Top-K 必须是大于等于 1 的正整数。";
            return;
        }

        string customUrl = CustomModelDownloadBaseUrl.Trim();
        if (includeCustomModelUrl && customUrl.Length > 0)
        {
            if (!Uri.TryCreate(customUrl, UriKind.Absolute, out Uri? customUri)
                || (customUri.Scheme != Uri.UriSchemeHttp && customUri.Scheme != Uri.UriSchemeHttps))
            {
                SaveStatusText = "保存失败：自定义模型下载根地址必须是 http:// 或 https:// 开头的有效根地址（例如 https://modelscope.cn/models/Xenova/bge-small-zh-v1.5/resolve/master/）。";
                return;
            }

            if (customUri.AbsolutePath.TrimEnd('/').EndsWith(".onnx", StringComparison.OrdinalIgnoreCase))
            {
                SaveStatusText = "保存失败：请填写模型仓库根地址，不要填写单个 .onnx 文件链接；程序会自动拼接 onnx/model.onnx 等相对路径。";
                return;
            }
        }

        double thresholdToSave = _settingsStore.Current.SimilarityThreshold;
        if (SimilarityThresholdEnabled)
        {
            if (!double.TryParse(SimilarityThresholdText, NumberStyles.Float, CultureInfo.InvariantCulture, out double threshold)
                || double.IsNaN(threshold) || double.IsInfinity(threshold) || threshold < -1.0 || threshold > 1.0)
            {
                SaveStatusText = "保存失败：启用相似度阈值时，阈值必须是 -1.0～1.0 之间的小数。";
                return;
            }

            thresholdToSave = threshold;
        }
        else if (double.TryParse(SimilarityThresholdText, NumberStyles.Float, CultureInfo.InvariantCulture, out double disabledThreshold)
            && !double.IsNaN(disabledThreshold) && disabledThreshold >= -1.0 && disabledThreshold <= 1.0)
        {
            thresholdToSave = disabledThreshold;
        }

        if (!int.TryParse(ExpansionToolFailureRetryLimitText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int retryLimit))
        {
            SaveStatusText = "保存失败：扩写连续失败重试上限必须是整数（0～2）。";
            return;
        }

        if (!int.TryParse(ExpansionToolMaxStepsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxSteps))
        {
            SaveStatusText = "保存失败：扩写单轮工具步数上限必须是整数（1～50）。";
            return;
        }

        if (!int.TryParse(ExpansionTurnOutputTokenBudgetText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tokenBudget))
        {
            SaveStatusText = "保存失败：扩写单轮输出 Token 预算必须是整数（500～200000）。";
            return;
        }

        retryLimit = Math.Clamp(retryLimit, 0, 2);
        maxSteps = Math.Clamp(maxSteps, 1, 50);
        tokenBudget = Math.Clamp(tokenBudget, 500, 200000);

        try
        {
            await _settingsStore.UpdateAsync(s =>
            {
                s.TopK = topK;
                s.SimilarityThresholdEnabled = SimilarityThresholdEnabled;
                s.SimilarityThreshold = thresholdToSave;
                s.ExpansionToolFailureRetryLimit = retryLimit;
                s.ExpansionToolMaxSteps = maxSteps;
                s.ExpansionTurnOutputTokenBudget = tokenBudget;
                if (includeCustomModelUrl)
                {
                    s.CustomModelDownloadBaseUrl = customUrl;
                }

                return s;
            });

            SaveStatusText = "设置已原子保存到 config/settings.json。";
            CorruptionNotice = string.Empty;

            var settings = _settingsStore.Current;
            TopKText = settings.TopK.ToString(CultureInfo.InvariantCulture);
            SimilarityThresholdEnabled = settings.SimilarityThresholdEnabled;
            SimilarityThresholdText = settings.SimilarityThreshold.ToString("0.###", CultureInfo.InvariantCulture);
            CustomModelDownloadBaseUrl = settings.CustomModelDownloadBaseUrl;
            ExpansionToolFailureRetryLimitText = settings.ExpansionToolFailureRetryLimit.ToString(CultureInfo.InvariantCulture);
            ExpansionToolMaxStepsText = settings.ExpansionToolMaxSteps.ToString(CultureInfo.InvariantCulture);
            ExpansionTurnOutputTokenBudgetText = settings.ExpansionTurnOutputTokenBudget.ToString(CultureInfo.InvariantCulture);
            ProfilesSummaryText = $"{settings.Profiles.Count} 个方案";
            SyncProfileItems(settings.Profiles);
            RefreshActiveMarkers(settings.ActiveProfileId);
        }
        catch (Exception ex)
        {
            SaveStatusText = "保存失败：" + ex.Message;
            if (_settingsStore.IsCorrupted)
            {
                CorruptionNotice = _settingsStore.LastLoadError ?? ex.Message;
            }
        }
    }

    [RelayCommand]
    private async Task RecheckModelAsync()
    {
        if (IsModelChecking)
        {
            return;
        }

        IsModelChecking = true;
        ModelCheckStatusText = "正在本地校验模型文件大小与 SHA-256（不联网）…";
        ModelCheckDetailsText = string.Empty;
        HasModelCheckDetails = false;
        try
        {
            Task<ModelIntegrityReport> task = IntegrityCheckerOverride != null
                ? IntegrityCheckerOverride(ModelDirectory, CancellationToken.None)
                : ModelIntegrityChecker.CheckAsync(ModelDirectory, ModelManifest.BgeSmallZhV15, CancellationToken.None);
            ModelIntegrityReport report = await task;

            if (report.IsComplete)
            {
                ModelCheckStatusText = $"本地模型检查通过：{report.Results.Count} 个文件大小与 SHA-256 全部匹配，位于 {ModelDirectory}，未访问网络。";
                ModelCheckDetailsText = string.Join(Environment.NewLine, report.Results.Select(r => $"{r.LocalFileName}：{r.StatusText}"));
            }
            else
            {
                string failed = string.Join("；", report.InvalidFiles.Select(r => $"{r.LocalFileName}（{r.StatusText}）"));
                ModelCheckStatusText = $"本地模型检查未通过：{failed}。请按首次启动引导流程补齐缺失/损坏文件（已正确的文件不会被重下或删除），或手动放入正确文件后再次点击“重新检查”。";
                ModelCheckDetailsText = string.Join(Environment.NewLine, report.Results.Select(r => $"{r.LocalFileName}：{r.StatusText}"))
                    + Environment.NewLine + "说明：本次检查仅做本地只读校验，未删除或修改任何已有文件，未联网下载。";
            }

            HasModelCheckDetails = true;
        }
        catch (Exception ex)
        {
            ModelCheckStatusText = $"模型检查失败：无法读取目录“{ModelDirectory}”或文件（{ex.Message}）。请检查目录权限与文件占用后重试；原文件未被删除或修改。";
            ModelCheckDetailsText = string.Empty;
            HasModelCheckDetails = false;
        }
        finally
        {
            IsModelChecking = false;
        }
    }

    [RelayCommand]
    private void OpenModelDirectory()
    {
        try
        {
            if (OpenDirectoryActionForTests != null)
            {
                OpenDirectoryActionForTests(ModelDirectory);
                return;
            }

            if (!Directory.Exists(ModelDirectory))
            {
                ModelCheckStatusText = $"模型目录尚不存在：{ModelDirectory}。首次启动创建目录或完成下载后会自动出现。";
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + ModelDirectory + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ModelCheckStatusText = $"打开模型目录失败：{ex.Message}。可手动在资源管理器中打开 {ModelDirectory}";
        }
    }
}
