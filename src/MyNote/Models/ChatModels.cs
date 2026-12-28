using System.Text.Json.Serialization;

namespace MyNote.Models;

public sealed class ToolCallFunction
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("arguments")]
    public string Arguments { get; set; } = string.Empty;

    public ToolCallFunction Clone() => new() { Name = Name, Arguments = Arguments };
}

public sealed class ToolCallInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = "function";

    [JsonPropertyName("function")]
    public ToolCallFunction Function { get; set; } = new();

    public ToolCallInfo Clone() => new() { Id = Id, Type = Type, Function = Function.Clone() };
}

public sealed record ChatMessage(
    string Role,
    string Content,
    IReadOnlyList<ToolCallInfo>? ToolCalls = null,
    string? ToolCallId = null);

public sealed record ChatToolDefinition(string Name, string Description, string ParametersSchemaJson)
{
    public System.Text.Json.Nodes.JsonObject ToToolNode()
    {
        return new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "function",
            ["function"] = new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = Name,
                ["description"] = Description,
                ["parameters"] = System.Text.Json.Nodes.JsonNode.Parse(ParametersSchemaJson)
            }
        };
    }
}

public enum ChatCompletionState
{
    Completed,
    UserCancelled
}

public sealed class ChatResult
{
    public string Content { get; init; } = string.Empty;
    public ChatCompletionState CompletionState { get; init; } = ChatCompletionState.Completed;
    public bool IsCompleted => CompletionState == ChatCompletionState.Completed;
    public bool IsStream { get; init; }
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    public int? CacheHitTokens { get; init; }
    public int? CacheMissTokens { get; init; }
    public int? ReasoningTokens { get; init; }
    public string? FinishReason { get; init; }
    public List<ToolCallInfo> ToolCalls { get; init; } = new();
}

public enum ChatErrorKind
{
    ConfigError,
    Timeout,
    HttpError,
    ContextLengthExceeded,
    ProtocolError,
    UserCancelled
}

public sealed class ChatClientException : Exception
{
    public ChatClientException(
        ChatErrorKind kind,
        string message,
        int? statusCode = null,
        string? serverCode = null,
        string? serverMessage = null,
        string? partialContent = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        StatusCode = statusCode;
        ServerCode = serverCode;
        ServerMessage = serverMessage;
        PartialContent = partialContent;
    }

    public ChatErrorKind Kind { get; }
    public int? StatusCode { get; }
    public string? ServerCode { get; }
    public string? ServerMessage { get; }
    public string? PartialContent { get; internal set; }
    public bool? EffectiveStream { get; internal set; }
    public bool IsToolArgumentOverflow { get; internal set; }
}

public sealed class ConnectionTestResult
{
    public bool Success { get; init; }
    public bool WasCancelled { get; init; }
    public string Message { get; init; } = string.Empty;
    public bool UsedStream { get; init; }
    public int? PromptTokens { get; init; }
    public int? StatusCode { get; init; }
}
