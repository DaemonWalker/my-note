using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyNote.Models;

public static class ProfileProviderTypes
{
    public const string DeepSeek = "DeepSeek";
    public const string Kimi = "Kimi";
    public const string Custom = "Custom";

    public static readonly IReadOnlyList<string> All = new[] { DeepSeek, Kimi, Custom };

    public static string Normalize(string? providerType, string? legacyProvider = null)
    {
        if (string.Equals(providerType, DeepSeek, StringComparison.OrdinalIgnoreCase))
        {
            return DeepSeek;
        }

        if (string.Equals(providerType, Kimi, StringComparison.OrdinalIgnoreCase))
        {
            return Kimi;
        }

        if (string.Equals(providerType, Custom, StringComparison.OrdinalIgnoreCase))
        {
            return Custom;
        }

        if (string.Equals(legacyProvider, DeepSeek, StringComparison.OrdinalIgnoreCase))
        {
            return DeepSeek;
        }

        if (!string.IsNullOrEmpty(legacyProvider)
            && (legacyProvider.Contains("Kimi", StringComparison.OrdinalIgnoreCase)
                || legacyProvider.Contains("月之暗面", StringComparison.Ordinal)))
        {
            return Kimi;
        }

        return Custom;
    }

    public static string ToDisplayName(string? providerType) => Normalize(providerType) switch
    {
        DeepSeek => "DeepSeek",
        Kimi => "月之暗面（Kimi）",
        _ => "自定义"
    };
}

public static class ProfileParameterKinds
{
    public const string Number = "number";
    public const string Integer = "integer";
    public const string String = "string";

    public static bool IsValid(string? kind) => kind is Number or Integer or String;
}

public sealed class ProfileParameter
{
    [JsonPropertyName("Name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("Kind")]
    public string Kind { get; set; } = ProfileParameterKinds.String;

    [JsonPropertyName("Enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("Value")]
    public string Value { get; set; } = string.Empty;

    public ProfileParameter Clone() => new()
    {
        Name = Name,
        Kind = Kind,
        Enabled = Enabled,
        Value = Value
    };
}

public sealed class ProfileCustomHeader
{
    [JsonPropertyName("Key")]
    public string Key { get; set; } = string.Empty;

    [JsonPropertyName("Value")]
    public string Value { get; set; } = string.Empty;

    public ProfileCustomHeader Clone() => new() { Key = Key, Value = Value };
}

public sealed class ModelProfile : IJsonOnDeserialized
{
    [JsonPropertyName("Id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("Name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("Provider")]
    public string Provider { get; set; } = "自定义";

    private string _providerType = ProfileProviderTypes.Custom;
    private bool _providerTypeExplicitlySet;

    [JsonPropertyName("ProviderType")]
    public string ProviderType
    {
        get => _providerType;
        set
        {
            _providerType = value;
            _providerTypeExplicitlySet = true;
        }
    }

    [JsonPropertyName("BaseUrl")]
    public string BaseUrl { get; set; } = string.Empty;

    [JsonPropertyName("ApiKey")]
    public string ApiKey { get; set; } = string.Empty;

    [JsonPropertyName("ModelName")]
    public string ModelName { get; set; } = string.Empty;

    [JsonPropertyName("IdleTimeoutSeconds")]
    public int IdleTimeoutSeconds { get; set; } = 60;

    [JsonPropertyName("StreamEnabled")]
    public bool StreamEnabled { get; set; } = true;

    [JsonPropertyName("ProxyUrl")]
    public string ProxyUrl { get; set; } = string.Empty;

    [JsonPropertyName("EnabledParameters")]
    public List<ProfileParameter> EnabledParameters { get; set; } = new();

    [JsonPropertyName("CustomHeaders")]
    public List<ProfileCustomHeader> CustomHeaders { get; set; } = new();

    [JsonPropertyName("ExtraJson")]
    public string ExtraJson { get; set; } = string.Empty;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public void SetProviderType(string? providerType)
    {
        string normalized = ProfileProviderTypes.Normalize(providerType);
        ProviderType = normalized;
        Provider = ProfileProviderTypes.ToDisplayName(normalized);
    }

    public void OnDeserialized()
    {
        string normalized = _providerTypeExplicitlySet
            ? ProfileProviderTypes.Normalize(ProviderType)
            : ProfileProviderTypes.Normalize(null, Provider);
        SetProviderType(normalized);
    }

    public ModelProfile DeepClone()
    {
        string json = JsonSerializer.Serialize(this, SettingsJson.Options);
        return JsonSerializer.Deserialize<ModelProfile>(json, SettingsJson.Options) ?? new ModelProfile();
    }
}
