using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsStore _settingsStore;

    public SettingsViewModel(ISettingsStore settingsStore)
    {
        _settingsStore = settingsStore;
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

    public bool HasCorruptionNotice => !string.IsNullOrEmpty(CorruptionNotice);

    partial void OnCorruptionNoticeChanged(string value)
    {
        OnPropertyChanged(nameof(HasCorruptionNotice));
    }

    public string CustomModelUrlHint => "留空时使用内置 ModelScope（首选）/ hf-mirror（备用）源；自定义根地址仅在本设置页配置，供模型下载使用。";

    public string ArchivePlaceholderText => "模型档案设置（DeepSeek / Kimi / 自定义厂商、BaseUrl、API Key、高级参数）将在 M4 填充到本统一容器。";

    public string ThresholdRangeHint => "阈值开启时合法范围 -1.0～1.0（余弦相似度，非概率）；关闭后不限制相似度。";

    public void LoadFromStore()
    {
        var settings = _settingsStore.Current;
        TopKText = settings.TopK.ToString(CultureInfo.InvariantCulture);
        SimilarityThresholdEnabled = settings.SimilarityThresholdEnabled;
        SimilarityThresholdText = settings.SimilarityThreshold.ToString("0.###", CultureInfo.InvariantCulture);
        CustomModelDownloadBaseUrl = settings.CustomModelDownloadBaseUrl;
        ProfilesSummaryText = $"当前已保存档案数：{settings.Profiles.Count}（M4 接入编辑）";
        CorruptionNotice = _settingsStore.IsCorrupted
            ? (_settingsStore.LastLoadError ?? "设置文件已损坏，已保留原文件。")
            : string.Empty;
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
            LoadFromStore();
        }
        catch (Exception ex)
        {
            SaveStatusText = "保存失败：" + ex.Message;
        }
    }
}
