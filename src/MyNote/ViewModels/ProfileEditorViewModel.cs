using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class ProfileParameterEditViewModel : ObservableObject
{
    private readonly Action<ProfileParameterEditViewModel>? _onRemove;

    public ProfileParameterEditViewModel(Action<ProfileParameterEditViewModel>? onRemove = null)
    {
        _onRemove = onRemove;
    }

    [RelayCommand]
    private void Remove() => _onRemove?.Invoke(this);

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _kind = ProfileParameterKinds.String;

    [ObservableProperty]
    private bool _enabled;

    [ObservableProperty]
    private string _value = string.Empty;

    public static IReadOnlyList<string> KindOptions { get; } = new[]
    {
        ProfileParameterKinds.Number,
        ProfileParameterKinds.Integer,
        ProfileParameterKinds.String
    };
}

public partial class ProfileCustomHeaderEditViewModel : ObservableObject
{
    private readonly Action<ProfileCustomHeaderEditViewModel>? _onRemove;

    public ProfileCustomHeaderEditViewModel(Action<ProfileCustomHeaderEditViewModel>? onRemove = null)
    {
        _onRemove = onRemove;
    }

    [RelayCommand]
    private void Remove() => _onRemove?.Invoke(this);

    [ObservableProperty]
    private string _key = string.Empty;

    [ObservableProperty]
    private string _value = string.Empty;
}

public partial class ModelProfileListItemViewModel : ObservableObject
{
    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProviderDisplayName))]
    private string _providerType = ProfileProviderTypes.Custom;

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModelDisplayName))]
    private string _modelName = string.Empty;

    public required string Id { get; init; }

    public string ProviderDisplayName => ProfileProviderTypes.ToDisplayName(ProviderType);

    public string ModelDisplayName => string.IsNullOrWhiteSpace(ModelName) ? "未设置模型 ID" : ModelName;
}

public partial class ProfileEditorViewModel : ObservableObject
{
    private readonly IChatClient _chatClient;
    private bool _loading;
    private CancellationTokenSource? _testCts;

    public ProfileEditorViewModel(IChatClient chatClient)
    {
        _chatClient = chatClient;
    }

    [ObservableProperty]
    private string _editingId = Guid.NewGuid().ToString("N");

    [ObservableProperty]
    private bool _isNewDraft;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProviderDisplayName))]
    private string _providerType = ProfileProviderTypes.Custom;

    [ObservableProperty]
    private string _baseUrl = string.Empty;

    [ObservableProperty]
    private string _apiKey = string.Empty;

    [ObservableProperty]
    private string _modelName = string.Empty;

    [ObservableProperty]
    private string _idleTimeoutSecondsText = "60";

    [ObservableProperty]
    private bool _streamEnabled = true;

    [ObservableProperty]
    private string _proxyUrl = string.Empty;

    [ObservableProperty]
    private string _extraJson = string.Empty;

    [ObservableProperty]
    private ObservableCollection<ProfileParameterEditViewModel> _parameters = new();

    [ObservableProperty]
    private ObservableCollection<ProfileCustomHeaderEditViewModel> _customHeaders = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTestConnection))]
    private bool _isTestingConnection;

    [ObservableProperty]
    private string _connectionTestResultText = string.Empty;

    [ObservableProperty]
    private bool _isDirty;

    public bool HasUnsavedChanges => IsDirty;

    public bool CanTestConnection => !IsTestingConnection;

    public bool IsCustomProvider => ProviderType == ProfileProviderTypes.Custom;

    public string ProviderDisplayName => ProfileProviderTypes.ToDisplayName(ProviderType);

    public string AdvancedSummary
    {
        get
        {
            string streamText = StreamEnabled ? "流式输出" : "非流式输出";
            int customCount = Parameters.Count(p => p.Enabled) + CustomHeaders.Count;
            string customText = customCount > 0 ? $" · {customCount} 项自定义" : string.Empty;
            return $"{streamText} · 空闲超时 {IdleTimeoutSecondsText} 秒{customText}";
        }
    }

    public int ProviderTypeIndex
    {
        get => ProviderType switch
        {
            ProfileProviderTypes.DeepSeek => 0,
            ProfileProviderTypes.Kimi => 1,
            _ => 2
        };
        set
        {
            string type = value switch
            {
                0 => ProfileProviderTypes.DeepSeek,
                1 => ProfileProviderTypes.Kimi,
                _ => ProfileProviderTypes.Custom
            };
            ProviderType = type;
        }
    }

    public string UrlPreview => ModelProfileUrl.BuildChatCompletionsUrl(BaseUrl);

    public bool IsUrlValid => ModelProfileUrl.TryBuildChatCompletionsUrl(BaseUrl, out _, out _);

    public string UrlValidationText => ModelProfileUrl.TryBuildChatCompletionsUrl(BaseUrl, out _, out string? error)
        ? "URL 校验通过（不自动补 /v1）"
        : error!;

    public IReadOnlyList<string> ModelPresetItems => ModelPresets.GetModelPresets(ProviderType);

    public IReadOnlyList<string> ReasoningEffortPresetItems => ModelPresets.GetReasoningEffortPresets(ProviderType);

    public string PresetSourceHint => ProviderType switch
    {
        ProfileProviderTypes.DeepSeek =>
            $"预设核对日期：{ModelPresets.CheckedDate}；来源：{string.Join(" ，", ModelPresets.DeepSeekSourceUrls)}（思考参数：reasoning_effort=low/high/max，默认 high；思考开关可通过 ExtraJson 填 {{\"thinking\":{{\"type\":\"disabled\"}}}}）",
        ProfileProviderTypes.Kimi =>
            $"预设核对日期：{ModelPresets.CheckedDate}；来源：{string.Join(" ，", ModelPresets.KimiSourceUrls)}（K3 系列不支持 thinking 参数，reasoning_effort=low/high/max 默认 max；temperature 固定 1.0、top_p 固定 0.95）",
        _ => "自定义类型：可手输任意 BaseUrl、ModelName 和参数；仅勾选启用的参数会发送。"
    };

    partial void OnBaseUrlChanged(string value)
    {
        OnPropertyChanged(nameof(UrlPreview));
        OnPropertyChanged(nameof(IsUrlValid));
        OnPropertyChanged(nameof(UrlValidationText));
        MarkDirty();
    }

    partial void OnProviderTypeChanged(string value)
    {
        OnPropertyChanged(nameof(IsCustomProvider));
        OnPropertyChanged(nameof(ProviderTypeIndex));
        OnPropertyChanged(nameof(ModelPresetItems));
        OnPropertyChanged(nameof(ReasoningEffortPresetItems));
        OnPropertyChanged(nameof(PresetSourceHint));

        if (!_loading)
        {
            string presetBaseUrl = ModelPresets.GetDefaultBaseUrl(value);
            if (!string.IsNullOrEmpty(presetBaseUrl))
            {
                BaseUrl = presetBaseUrl;
                ModelName = ModelPresets.GetDefaultModelName(value);
            }
            else if (BaseUrl == ModelPresets.DeepSeekBaseUrl || BaseUrl == ModelPresets.KimiBaseUrl)
            {
                BaseUrl = string.Empty;
            }

            Parameters.Clear();
            foreach (ProfileParameter parameter in ModelPresets.CreateDefaultParameters(value))
            {
                var item = new ProfileParameterEditViewModel(RemoveParameter) { Name = parameter.Name, Kind = parameter.Kind, Enabled = parameter.Enabled, Value = parameter.Value };
                AttachDirtyToParameter(item);
                Parameters.Add(item);
            }
        }

        MarkDirty();
    }

    partial void OnIsDirtyChanged(bool value) => OnPropertyChanged(nameof(HasUnsavedChanges));

    partial void OnNameChanged(string value) => MarkDirty();
    partial void OnApiKeyChanged(string value) => MarkDirty();
    partial void OnModelNameChanged(string value) => MarkDirty();
    partial void OnIdleTimeoutSecondsTextChanged(string value)
    {
        OnPropertyChanged(nameof(AdvancedSummary));
        MarkDirty();
    }

    partial void OnStreamEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(AdvancedSummary));
        MarkDirty();
    }
    partial void OnProxyUrlChanged(string value) => MarkDirty();
    partial void OnExtraJsonChanged(string value) => MarkDirty();

    public static ProfileEditorViewModel FromProfile(ModelProfile profile, IChatClient chatClient, bool isNewDraft = false)
    {
        var vm = new ProfileEditorViewModel(chatClient)
        {
            _loading = true,
            EditingId = profile.Id,
            IsNewDraft = isNewDraft,
            Name = profile.Name,
            ProviderType = ProfileProviderTypes.Normalize(profile.ProviderType, profile.Provider),
            BaseUrl = profile.BaseUrl,
            ApiKey = profile.ApiKey,
            ModelName = profile.ModelName,
            IdleTimeoutSecondsText = profile.IdleTimeoutSeconds.ToString(CultureInfo.InvariantCulture),
            StreamEnabled = profile.StreamEnabled,
            ProxyUrl = profile.ProxyUrl ?? string.Empty,
            ExtraJson = profile.ExtraJson ?? string.Empty,
        };
        foreach (ProfileParameter p in profile.EnabledParameters ?? new List<ProfileParameter>())
        {
            vm.Parameters.Add(new ProfileParameterEditViewModel(vm.RemoveParameter) { Name = p.Name, Kind = p.Kind, Enabled = p.Enabled, Value = p.Value });
        }

        foreach (ProfileCustomHeader h in profile.CustomHeaders ?? new List<ProfileCustomHeader>())
        {
            vm.CustomHeaders.Add(new ProfileCustomHeaderEditViewModel(vm.RemoveHeader) { Key = h.Key, Value = h.Value });
        }
        vm._loading = false;
        vm.IsDirty = false;
        vm.AttachDirtyTracking();
        return vm;
    }

    public static ModelProfile CreateNewProfileTemplate(string providerType)
    {
        string normalized = ProfileProviderTypes.Normalize(providerType);
        var profile = new ModelProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = "新方案",
            BaseUrl = ModelPresets.GetDefaultBaseUrl(normalized),
            ModelName = ModelPresets.GetDefaultModelName(normalized),
            IdleTimeoutSeconds = 60,
            StreamEnabled = true,
            ProxyUrl = string.Empty,
            ExtraJson = string.Empty,
            EnabledParameters = ModelPresets.CreateDefaultParameters(normalized)
        };
        profile.SetProviderType(normalized);
        return profile;
    }

    public ModelProfile ToModelProfile()
    {
        int timeoutSeconds = int.TryParse(IdleTimeoutSecondsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : -1;

        var profile = new ModelProfile
        {
            Id = string.IsNullOrWhiteSpace(EditingId) ? Guid.NewGuid().ToString("N") : EditingId,
            Name = Name ?? string.Empty,
            BaseUrl = BaseUrl ?? string.Empty,
            ApiKey = ApiKey ?? string.Empty,
            ModelName = ModelName ?? string.Empty,
            IdleTimeoutSeconds = timeoutSeconds,
            StreamEnabled = StreamEnabled,
            ProxyUrl = ProxyUrl ?? string.Empty,
            ExtraJson = ExtraJson ?? string.Empty,
            EnabledParameters = Parameters.Select(p => new ProfileParameter
            {
                Name = p.Name ?? string.Empty,
                Kind = p.Kind ?? ProfileParameterKinds.String,
                Enabled = p.Enabled,
                Value = p.Value ?? string.Empty
            }).ToList(),
            CustomHeaders = CustomHeaders
                .Where(h => !string.IsNullOrWhiteSpace(h.Key) || !string.IsNullOrWhiteSpace(h.Value))
                .Select(h => new ProfileCustomHeader
                {
                    Key = h.Key ?? string.Empty,
                    Value = h.Value ?? string.Empty
                }).ToList()
        };
        profile.SetProviderType(ProviderType);
        return profile;
    }

    [RelayCommand]
    private void ApplyLocalBaseUrl(string baseUrl)
    {
        BaseUrl = baseUrl;
    }

    [RelayCommand]
    private void AddParameter()
    {
        var item = new ProfileParameterEditViewModel(RemoveParameter)
        {
            Name = string.Empty,
            Kind = ProfileParameterKinds.Number,
            Enabled = false,
            Value = "0"
        };
        Parameters.Add(item);
        AttachDirtyToParameter(item);
        MarkDirty();
    }

    private void RemoveParameter(ProfileParameterEditViewModel item)
    {
        Parameters.Remove(item);
        MarkDirty();
    }

    [RelayCommand]
    private void AddHeader()
    {
        var item = new ProfileCustomHeaderEditViewModel(RemoveHeader);
        CustomHeaders.Add(item);
        AttachDirtyToHeader(item);
        MarkDirty();
    }

    private void RemoveHeader(ProfileCustomHeaderEditViewModel item)
    {
        CustomHeaders.Remove(item);
        MarkDirty();
    }

    [RelayCommand(CanExecute = nameof(CanTestConnection))]
    private async Task TestConnectionAsync()
    {
        if (IsTestingConnection)
        {
            return;
        }

        IsTestingConnection = true;
        ConnectionTestResultText = "正在通过档案配置发送最小 Chat Completions 请求（ping）…";
        _testCts = new CancellationTokenSource();
        try
        {
            ModelProfile draft = ToModelProfile();
            ConnectionTestResult result = await _chatClient.TestConnectionAsync(draft, _testCts.Token).ConfigureAwait(false);
            ConnectionTestResultText = SanitizeDraft(result.Message, draft);
        }
        catch (Exception ex)
        {
            ConnectionTestResultText = SanitizeDraft("测试连接异常：" + ex.Message, ToModelProfile());
        }
        finally
        {
            IsTestingConnection = false;
            _testCts?.Dispose();
            _testCts = null;
        }
    }

    [RelayCommand]
    private void CancelTestConnection()
    {
        _testCts?.Cancel();
    }

    private void AttachDirtyTracking()
    {
        foreach (ProfileParameterEditViewModel p in Parameters)
        {
            AttachDirtyToParameter(p);
        }

        foreach (ProfileCustomHeaderEditViewModel h in CustomHeaders)
        {
            AttachDirtyToHeader(h);
        }

        Parameters.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(AdvancedSummary));
            MarkDirty();
        };
        CustomHeaders.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(AdvancedSummary));
            MarkDirty();
        };
    }

    private void AttachDirtyToParameter(ProfileParameterEditViewModel item)
        => item.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(AdvancedSummary));
            MarkDirty();
        };

    private void AttachDirtyToHeader(ProfileCustomHeaderEditViewModel item)
        => item.PropertyChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(AdvancedSummary));
            MarkDirty();
        };

    private void MarkDirty()
    {
        if (!_loading)
        {
            IsDirty = true;
        }
    }

    private static string SanitizeDraft(string text, ModelProfile draft)
    {
        string result = LogSanitizer.Redact(text);
        string key = (draft.ApiKey ?? string.Empty).Trim();
        if (key.Length >= 3)
        {
            result = result.Replace(key, "***REDACTED***", StringComparison.Ordinal);
        }

        return result;
    }
}
