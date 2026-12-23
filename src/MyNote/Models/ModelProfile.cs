using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyNote.Models;

public sealed class ModelProfile
{
    [JsonPropertyName("Id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("Name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("Provider")]
    public string Provider { get; set; } = "自定义";

    [JsonPropertyName("BaseUrl")]
    public string BaseUrl { get; set; } = string.Empty;

    [JsonPropertyName("ApiKey")]
    public string ApiKey { get; set; } = string.Empty;

    [JsonPropertyName("ModelName")]
    public string ModelName { get; set; } = string.Empty;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}
