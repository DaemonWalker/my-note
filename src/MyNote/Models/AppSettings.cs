using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyNote.Models;

public sealed class AppSettings
{
    public const double DefaultSimilarityThresholdValue = 0.52;
    public const double DefaultLeftPanelWidth = 320;
    public const double MinLeftPanelWidth = 260;
    public const double MaxLeftPanelWidth = 520;
    public const int DefaultExpansionToolFailureRetryLimit = 2;
    public const int DefaultExpansionToolMaxSteps = 8;
    public const int DefaultExpansionTurnOutputTokenBudget = 8000;

    [JsonPropertyName("LeftPanelWidth")]
    public double LeftPanelWidth { get; set; } = DefaultLeftPanelWidth;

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

    [JsonPropertyName("ExpansionToolFailureRetryLimit")]
    public int ExpansionToolFailureRetryLimit { get; set; } = DefaultExpansionToolFailureRetryLimit;

    [JsonPropertyName("ExpansionToolMaxSteps")]
    public int ExpansionToolMaxSteps { get; set; } = DefaultExpansionToolMaxSteps;

    [JsonPropertyName("ExpansionTurnOutputTokenBudget")]
    public int ExpansionTurnOutputTokenBudget { get; set; } = DefaultExpansionTurnOutputTokenBudget;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    public AppSettings DeepClone()
    {
        string json = JsonSerializer.Serialize(this, SettingsJson.Options);
        return JsonSerializer.Deserialize<AppSettings>(json, SettingsJson.Options) ?? new AppSettings();
    }

    public AppSettings NormalizeExpansionToolSettings()
    {
        ExpansionToolFailureRetryLimit = Math.Clamp(ExpansionToolFailureRetryLimit, 0, 2);
        ExpansionToolMaxSteps = Math.Clamp(ExpansionToolMaxSteps, 1, 50);
        ExpansionTurnOutputTokenBudget = Math.Clamp(ExpansionTurnOutputTokenBudget, 500, 200000);
        return this;
    }

    public IEnumerable<string> Validate()
    {
        if (double.IsNaN(LeftPanelWidth) || double.IsInfinity(LeftPanelWidth)
            || LeftPanelWidth < MinLeftPanelWidth || LeftPanelWidth > MaxLeftPanelWidth)
        {
            yield return $"LeftPanelWidth={LeftPanelWidth} 超出合法范围（{MinLeftPanelWidth}～{MaxLeftPanelWidth}）。";
        }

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
        else
        {
            if (Profiles.Any(p => p is null || string.IsNullOrWhiteSpace(p.Id)))
            {
                yield return "Profiles 中存在空档案或空 Id。";
            }

            if (Profiles.Where(p => p is not null).Select(p => p.Id)
                .GroupBy(id => id, StringComparer.Ordinal)
                .Any(g => g.Count() > 1))
            {
                yield return "Profiles 中存在重复的档案 Id。";
            }
        }

        if (ActiveProfileId != null && Profiles != null
            && Profiles.All(p => p is null || !string.Equals(p.Id, ActiveProfileId, StringComparison.Ordinal)))
        {
            yield return $"ActiveProfileId={ActiveProfileId} 指向不存在的档案。";
        }

        if (ExpansionToolFailureRetryLimit < 0 || ExpansionToolFailureRetryLimit > 2)
        {
            yield return $"ExpansionToolFailureRetryLimit={ExpansionToolFailureRetryLimit} 超出合法范围（0～2）。";
        }

        if (ExpansionToolMaxSteps < 1 || ExpansionToolMaxSteps > 50)
        {
            yield return $"ExpansionToolMaxSteps={ExpansionToolMaxSteps} 超出合法范围（1～50）。";
        }

        if (ExpansionTurnOutputTokenBudget < 500 || ExpansionTurnOutputTokenBudget > 200000)
        {
            yield return $"ExpansionTurnOutputTokenBudget={ExpansionTurnOutputTokenBudget} 超出合法范围（500～200000）。";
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
