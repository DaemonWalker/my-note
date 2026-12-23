using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsStore _settingsStore;
    private readonly ModelProfileManager _profileManager;
    private readonly IChatClient _chatClient;
    private bool _suppressActiveProfileSync;
    private bool _suppressSelectionHandler;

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

    [ObservableProperty]
    private string _topKText = "5";

    [ObservableProperty]
    private bool _similarityThresholdEnabled = true;

    [ObservableProperty]
    private string _similarityThresholdText = Models.AppSettings.DefaultSimilarityThresholdValue.ToString("0.###", CultureInfo.InvariantCulture);

    [ObservableProperty]
    private string _customModelDownloadBaseUrl = string.Empty;

    [ObservableProperty]
    private string _saveStatusText = string.Empty;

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
    private string _profilesSummaryText = "当前已保存档案数：0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProfileEditor))]
    private ProfileEditorViewModel? _profileEditor;

    [ObservableProperty]
    private ModelProfileListItemViewModel? _selectedProfileItem;

    [ObservableProperty]
    private string? _activeProfileId;

    [ObservableProperty]
    private string _profileStatusText = string.Empty;

    public ObservableCollection<ModelProfileListItemViewModel> ProfileItems { get; }

    public bool HasProfileEditor => ProfileEditor != null;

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
        ProfilesSummaryText = $"当前已保存档案数：{settings.Profiles.Count}";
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
        AppSettings settings = _settingsStore.Current;
        ProfilesSummaryText = $"当前已保存档案数：{settings.Profiles.Count}";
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
        }

        if (selectedId != null)
        {
            ModelProfileListItemViewModel? match = ProfileItems.FirstOrDefault(p => string.Equals(p.Id, selectedId, StringComparison.Ordinal));
            if (!ReferenceEquals(match, SelectedProfileItem))
            {
                SelectedProfileItem = match;
            }
        }

        _suppressSelectionHandler = false;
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

        if (clearStatus)
        {
            ProfileStatusText = hadUnsavedDraft
                ? "已切换所选档案；上一档案未保存的修改未写入（仍可通过保存档案写入后生效）。"
                : string.Empty;
        }
    }

    private async Task PersistActiveProfileChangeAsync(string? value)
    {
        try
        {
            await _profileManager.SetActiveProfileAsync(value).ConfigureAwait(false);
            RefreshActiveMarkers(value);
            ProfileStatusText = value == null
                ? "已取消当前激活档案。"
                : "当前激活档案已切换（下一轮请求立即生效，进行中的请求不受影响）。";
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
        await PersistActiveProfileChangeAsync(profileId).ConfigureAwait(false);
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
        ProfileStatusText = "正在编辑未保存的新档案，点击“保存档案”后写入 config/settings.json。";
    }

    [RelayCommand]
    private async Task SaveProfileAsync()
    {
        if (ProfileEditor == null)
        {
            ProfileStatusText = "保存失败：请先点击“新建档案”或在列表中选择档案。";
            return;
        }

        ModelProfile profile = ProfileEditor.ToModelProfile();
        var errors = ModelProfileManager.ValidateForSave(profile);
        if (errors.Count > 0)
        {
            ProfileStatusText = "保存失败：" + string.Join("；", errors);
            return;
        }

        try
        {
            await _profileManager.SaveProfileAsync(profile).ConfigureAwait(false);
            ProfileEditor.IsDirty = false;
            ProfileEditor.IsNewDraft = false;
            ReloadProfilesCore();

            ModelProfileListItemViewModel? item = ProfileItems.FirstOrDefault(p => string.Equals(p.Id, profile.Id, StringComparison.Ordinal));
            _suppressSelectionHandler = true;
            SelectedProfileItem = item;
            _suppressSelectionHandler = false;
            LoadEditorForItem(item, clearStatus: false);
            ProfileStatusText = $"档案“{profile.Name}”已保存到 config/settings.json。";
            CorruptionNotice = string.Empty;
        }
        catch (Exception ex)
        {
            ProfileStatusText = "保存失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task DeleteProfileAsync()
    {
        if (ProfileEditor == null)
        {
            ProfileStatusText = "当前没有可删除的档案。";
            return;
        }

        string id = ProfileEditor.EditingId;
        bool exists = _settingsStore.Current.Profiles.Any(p => string.Equals(p.Id, id, StringComparison.Ordinal));
        if (!exists)
        {
            ProfileEditor = null;
            ProfileStatusText = "已丢弃未保存的新档案草稿。";
            return;
        }

        try
        {
            await _profileManager.DeleteProfileAsync(id).ConfigureAwait(false);
            ReloadProfilesCore();
            var next = ProfileItems.FirstOrDefault();
            _suppressSelectionHandler = true;
            SelectedProfileItem = next;
            _suppressSelectionHandler = false;
            LoadEditorForItem(next, clearStatus: false);
            ProfileStatusText = $"档案已删除。当前激活档案：{(ActiveProfileId != null ? ProfileItems.FirstOrDefault(p => p.Id == ActiveProfileId)?.Name : "无")}。";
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
            ProfileStatusText = "请先保存该档案，再设为当前激活档案。";
            return;
        }

        await SelectActiveProfileAsync(id).ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
        => await SaveCoreAsync(includeCustomModelUrl: true).ConfigureAwait(false);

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

        try
        {
            await _settingsStore.UpdateAsync(s =>
            {
                s.TopK = topK;
                s.SimilarityThresholdEnabled = SimilarityThresholdEnabled;
                s.SimilarityThreshold = thresholdToSave;
                if (includeCustomModelUrl)
                {
                    s.CustomModelDownloadBaseUrl = customUrl;
                }

                return s;
            }).ConfigureAwait(false);

            SaveStatusText = "设置已原子保存到 config/settings.json。";
            CorruptionNotice = string.Empty;

            var settings = _settingsStore.Current;
            TopKText = settings.TopK.ToString(CultureInfo.InvariantCulture);
            SimilarityThresholdEnabled = settings.SimilarityThresholdEnabled;
            SimilarityThresholdText = settings.SimilarityThreshold.ToString("0.###", CultureInfo.InvariantCulture);
            CustomModelDownloadBaseUrl = settings.CustomModelDownloadBaseUrl;
            ProfilesSummaryText = $"当前已保存档案数：{settings.Profiles.Count}";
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
