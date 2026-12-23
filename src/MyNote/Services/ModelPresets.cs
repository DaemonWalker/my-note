using MyNote.Models;

namespace MyNote.Services;

public static class ModelPresets
{
    public const string CheckedDate = "2026-12-23";

    public static readonly IReadOnlyList<string> DeepSeekSourceUrls = new[]
    {
        "https://api-docs.deepseek.com/quick_start/pricing",
        "https://api-docs.deepseek.com/guides/thinking_mode/",
        "https://api-docs.deepseek.com/updates/"
    };

    public static readonly IReadOnlyList<string> KimiSourceUrls = new[]
    {
        "https://platform.moonshot.cn/docs/api/chat",
        "https://platform.moonshot.cn/docs/api/models-overview",
        "https://platform.moonshot.cn/docs/guide/kimi-k2-6-quickstart"
    };

    public const string DeepSeekBaseUrl = "https://api.deepseek.com/v1";
    public const string KimiBaseUrl = "https://api.moonshot.cn/v1";

    public const string DeepSeekDefaultModel = "deepseek-flash";
    public const string KimiDefaultModel = "kimi-k3.1-pro";

    public static readonly IReadOnlyList<string> DeepSeekModelIds = new[]
    {
        "deepseek-flash",
        "deepseek-v4-pro"
    };

    public static readonly IReadOnlyList<string> KimiModelIds = new[]
    {
        "kimi-k3.1-pro",
        "kimi-k3.1-pro-highspeed",
        "kimi-k3.2-flash",
        "kimi-k3"
    };

    public static readonly IReadOnlyList<string> DeepSeekReasoningEffortValues = new[]
    {
        "low", "high", "max"
    };

    public static readonly IReadOnlyList<string> KimiReasoningEffortValues = new[]
    {
        "low", "high", "max"
    };

    public const string OllamaBaseUrl = "http://localhost:11434/v1";
    public const string LlamaCppBaseUrl = "http://127.0.0.1:8080/v1";
    public const string StrataBaseUrl = "http://127.0.0.1:8080/v1";
    public const string BasaltBaseUrl = "http://127.0.0.1:8080/v1";

    public static readonly IReadOnlyList<(string Name, string BaseUrl)> LocalServiceShortcuts = new[]
    {
        ("Ollama", OllamaBaseUrl),
        ("llama.cpp", LlamaCppBaseUrl),
        ("Strata", StrataBaseUrl),
        ("Basalt", BasaltBaseUrl)
    };

    public static string GetDefaultBaseUrl(string providerType) => ProfileProviderTypes.Normalize(providerType) switch
    {
        ProfileProviderTypes.DeepSeek => DeepSeekBaseUrl,
        ProfileProviderTypes.Kimi => KimiBaseUrl,
        _ => string.Empty
    };

    public static string GetDefaultModelName(string providerType) => ProfileProviderTypes.Normalize(providerType) switch
    {
        ProfileProviderTypes.DeepSeek => DeepSeekDefaultModel,
        ProfileProviderTypes.Kimi => KimiDefaultModel,
        _ => string.Empty
    };

    public static IReadOnlyList<string> GetModelPresets(string providerType) => ProfileProviderTypes.Normalize(providerType) switch
    {
        ProfileProviderTypes.DeepSeek => DeepSeekModelIds,
        ProfileProviderTypes.Kimi => KimiModelIds,
        _ => Array.Empty<string>()
    };

    public static IReadOnlyList<string> GetReasoningEffortPresets(string providerType) => ProfileProviderTypes.Normalize(providerType) switch
    {
        ProfileProviderTypes.DeepSeek => DeepSeekReasoningEffortValues,
        ProfileProviderTypes.Kimi => KimiReasoningEffortValues,
        _ => new[] { "low", "medium", "high", "max" }
    };

    public static List<ProfileParameter> CreateDefaultParameters(string providerType)
    {
        string normalized = ProfileProviderTypes.Normalize(providerType);
        bool isKimi = normalized == ProfileProviderTypes.Kimi;
        return new List<ProfileParameter>
        {
            new() { Name = "temperature", Kind = ProfileParameterKinds.Number, Enabled = false, Value = isKimi ? "1.0" : "1" },
            new() { Name = "top_p", Kind = ProfileParameterKinds.Number, Enabled = false, Value = isKimi ? "0.95" : "0.95" },
            isKimi
                ? new ProfileParameter { Name = "max_completion_tokens", Kind = ProfileParameterKinds.Integer, Enabled = false, Value = "4096" }
                : new ProfileParameter { Name = "max_tokens", Kind = ProfileParameterKinds.Integer, Enabled = false, Value = "4096" },
            new()
            {
                Name = "reasoning_effort",
                Kind = ProfileParameterKinds.String,
                Enabled = false,
                Value = normalized == ProfileProviderTypes.DeepSeek ? "high" : "max"
            }
        };
    }
}
