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
    private string _similarityThresholdText = "0.5";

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

    public string CustomModelUrlHint => "留空时使用内置 ModelScope（首选）/ hf-mirror（备用）源；自定义根地址仅在本设置页配置，供 M1 下载使用。";

    public string ArchivePlaceholderText => "模型档案设置（DeepSeek / Kimi / 自定义厂商、BaseUrl、API Key、高级参数）将在 M4 填充到本统一容器。";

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
    {
        if (!int.TryParse(TopKText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int topK) || topK < 1 || topK > 100)
        {
            SaveStatusText = "保存失败：Top-K 必须是 1～100 之间的整数。";
            return;
        }

        if (!double.TryParse(SimilarityThresholdText, NumberStyles.Float, CultureInfo.InvariantCulture, out double threshold)
            || double.IsNaN(threshold) || threshold < 0 || threshold > 1)
        {
            SaveStatusText = "保存失败：相似度阈值必须是 0～1 之间的小数。";
            return;
        }

        try
        {
            string customUrl = CustomModelDownloadBaseUrl.Trim();
            await _settingsStore.UpdateAsync(s =>
            {
                s.TopK = topK;
                s.SimilarityThresholdEnabled = SimilarityThresholdEnabled;
                s.SimilarityThreshold = threshold;
                s.CustomModelDownloadBaseUrl = customUrl;
                return s;
            });
            SaveStatusText = "设置已原子保存到 config/settings.json。";
            CorruptionNotice = string.Empty;
        }
        catch (Exception ex)
        {
            SaveStatusText = "保存失败：" + ex.Message;
        }
    }
}
