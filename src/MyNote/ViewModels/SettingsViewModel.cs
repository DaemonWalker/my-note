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
        IChatClient? chatClient = null)
    {
        _settingsStore = settingsStore;
        _profileManager = profileManager ?? new ModelProfileManager(settingsStore);
        _chatClient = chatClient ?? new ChatClient();
        ProfileItems = new ObservableCollection<ModelProfileListItemViewModel>();
        _profileManager.Changed += (_, _) => ReloadProfilesFromStore();
        LoadFromStore();
    }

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

    public string CustomModelUrlHint => "留空时使用内置 ModelScope（首选）/ hf-mirror（备用）源；自定义根地址仅在本设置页配置，供模型下载使用。";

    public string ThresholdRangeHint => "阈值开启时合法范围 -1.0～1.0（余弦相似度，非概率）；关闭后不限制相似度。";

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
        if (!int.TryParse(TopKText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int topK) || topK < 1)
        {
            SaveStatusText = "保存失败：Top-K 必须是大于等于 1 的正整数。";
            return;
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
            string customUrl = CustomModelDownloadBaseUrl.Trim();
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
        }
    }
}
