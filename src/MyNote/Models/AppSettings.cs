using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyNote.Models;

public sealed class AppSettings
{
    public const double DefaultSimilarityThresholdValue = 0.52;

    [JsonPropertyName("TopK")]
    public int TopK { get; set; } = 5;

    [JsonPropertyName("SimilarityThresholdEnabled")]
    public bool SimilarityThresholdEnabled { get; set; } = true;

    [JsonPropertyName("SimilarityThreshold")]
    public double SimilarityThreshold { get; set; } = DefaultSimilarityThresholdValue;

    [JsonPropertyName("CustomModelDownloadBaseUrl")]
    public string CustomModelDownloadBaseUrl { get; set; } = string.Empty;

    [JsonPropertyName("Profiles")]
    public List<ModelProfile> Profiles { get; set; } = new();

    [JsonPropertyName("ActiveProfileId")]
    public string? ActiveProfileId { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public AppSettings DeepClone()
    {
        string json = JsonSerializer.Serialize(this, SettingsJson.Options);
        return JsonSerializer.Deserialize<AppSettings>(json, SettingsJson.Options) ?? new AppSettings();
    }

    public IEnumerable<string> Validate()
    {
        if (TopK < 1)
        {
            yield return $"TopK={TopK} 必须为正整数（>=1）。";
        }

        if (double.IsNaN(SimilarityThreshold) || double.IsInfinity(SimilarityThreshold)
            || SimilarityThreshold < -1.0 || SimilarityThreshold > 1.0)
        {
            yield return $"SimilarityThreshold={SimilarityThreshold} 超出合法范围（-1.0～1.0）。";
        }

        if (CustomModelDownloadBaseUrl is null)
        {
            yield return "CustomModelDownloadBaseUrl 不能为 null。";
        }

        if (Profiles is null)
        {
            yield return "Profiles 不能为 null。";
        }
    }
}

public static class SettingsJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
