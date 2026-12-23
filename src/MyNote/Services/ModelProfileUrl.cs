namespace MyNote.Services;

public static class ModelProfileUrl
{
    public static string BuildChatCompletionsUrl(string? baseUrl)
    {
        string trimmed = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        return trimmed.EndsWith("/chat/completions", StringComparison.Ordinal)
            ? trimmed
            : trimmed + "/chat/completions";
    }

    public static bool TryBuildChatCompletionsUrl(string? baseUrl, out string url, out string? error)
    {
        url = BuildChatCompletionsUrl(baseUrl);
        string raw = (baseUrl ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            error = "BaseUrl 不能为空。";
            return false;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            error = $"BaseUrl 不是合法的 http/https 服务地址：“{raw}”（请勿在 BaseUrl 中填写查询参数或 # 片段）。";
            return false;
        }

        error = null;
        return true;
    }
}
