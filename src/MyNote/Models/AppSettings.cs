using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyNote.Models;

public sealed class AppSettings
{
    [JsonPropertyName("TopK")]
    public int TopK { get; set; } = 5;

    [JsonPropertyName("SimilarityThresholdEnabled")]
    public bool SimilarityThresholdEnabled { get; set; } = true;

    [JsonPropertyName("SimilarityThreshold")]
    public double SimilarityThreshold { get; set; } = 0.5;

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
        if (TopK < 1 || TopK > 100)
        {
            yield return $"TopK={TopK} 超出合法范围（1～100）。";
        }

        if (double.IsNaN(SimilarityThreshold) || double.IsInfinity(SimilarityThreshold)
            || SimilarityThreshold < 0 || SimilarityThreshold > 1)
        {
            yield return $"SimilarityThreshold={SimilarityThreshold} 超出合法范围（0～1）。";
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
