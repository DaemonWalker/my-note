using System.Text.Json;

namespace MyNote.Services;

public sealed class MarkdownPreviewLinkEventArgs : EventArgs
{
    public required string Href { get; init; }
    public string? Label { get; init; }
    public string? TabId { get; init; }
}

public sealed class MarkdownPreviewShortcutEventArgs : EventArgs
{
    public required string Action { get; init; }
}

public sealed class MarkdownPreviewCopyCodeEventArgs : EventArgs
{
    public required string Code { get; init; }
}

public sealed class MarkdownPreviewScrollEventArgs : EventArgs
{
    public double ScrollTop { get; init; }
    public string? TabId { get; init; }
}

public interface IMarkdownPreviewPresenter : IDisposable
{
    bool IsReady { get; }
    string? CurrentTabId { get; }
    long CurrentHtmlVersion { get; }

    Task<bool> EnsurePageLoadedAsync(Uri pageUri, CancellationToken cancellationToken = default);

    Task<bool> UpdateBodyAsync(
        string html,
        double scrollTop,
        string tabId,
        long htmlVersion,
        string imageVersion,
        CancellationToken cancellationToken = default);

    Task<bool> RefreshImagesAsync(string imageVersion, CancellationToken cancellationToken = default);

    Task<double?> GetScrollTopAsync(CancellationToken cancellationToken = default);

    void FocusPreview();

    bool TryCopySelection();

    event EventHandler<MarkdownPreviewLinkEventArgs>? LinkClicked;
    event EventHandler<MarkdownPreviewShortcutEventArgs>? ShortcutRequested;
    event EventHandler<MarkdownPreviewCopyCodeEventArgs>? CopyCodeRequested;
    event EventHandler<MarkdownPreviewScrollEventArgs>? ScrollChanged;
}

public sealed record MarkdownPreviewBridgeMessage(
    string Type,
    string? Href = null,
    string? Label = null,
    string? Code = null,
    string? Action = null,
    double ScrollTop = 0,
    string? TabId = null);

public static class MarkdownPreviewBridgeMessageParser
{
    public const int MaxEnvelopeLength = 1_048_576;
    public const int MaxCodeLength = 200_000;
    public const int MaxHrefLength = 8_192;

    public static bool TryParse(string? body, out MarkdownPreviewBridgeMessage? message)
    {
        message = null;
        if (string.IsNullOrEmpty(body) || body.Length > MaxEnvelopeLength) return false;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("type", out JsonElement typeEl) || typeEl.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            string? type = typeEl.GetString();
            switch (type)
            {
                case "openLink":
                {
                    string href = root.TryGetProperty("href", out JsonElement hrefEl) && hrefEl.ValueKind == JsonValueKind.String
                        ? hrefEl.GetString() ?? string.Empty : string.Empty;
                    if (href.Length > MaxHrefLength) return false;
                    string? label = root.TryGetProperty("label", out JsonElement labelEl) && labelEl.ValueKind == JsonValueKind.String
                        ? labelEl.GetString() : null;
                    if (label != null && label.Length > 512) label = label[..80];
                    message = new MarkdownPreviewBridgeMessage("openLink", Href: href, Label: label);
                    return true;
                }
                case "copyCode":
                {
                    if (!root.TryGetProperty("code", out JsonElement codeEl) || codeEl.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }

                    string code = codeEl.GetString() ?? string.Empty;
                    if (code.Length > MaxCodeLength) return false;
                    message = new MarkdownPreviewBridgeMessage("copyCode", Code: code);
                    return true;
                }
                case "shortcut":
                {
                    if (!root.TryGetProperty("action", out JsonElement actionEl) || actionEl.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }

                    string? action = actionEl.GetString();
                    if (action is not ("togglePreview" or "save" or "toggleLeftPanel")) return false;
                    message = new MarkdownPreviewBridgeMessage("shortcut", Action: action);
                    return true;
                }
                case "scroll":
                {
                    if (!root.TryGetProperty("scrollTop", out JsonElement scrollEl)
                        || scrollEl.ValueKind != JsonValueKind.Number
                        || !scrollEl.TryGetDouble(out double top)
                        || !double.IsFinite(top))
                    {
                        return false;
                    }

                    string? tabId = root.TryGetProperty("tabId", out JsonElement tabEl) && tabEl.ValueKind == JsonValueKind.String
                        ? tabEl.GetString() : null;
                    message = new MarkdownPreviewBridgeMessage("scroll", ScrollTop: Math.Max(0, top), TabId: tabId);
                    return true;
                }
                default:
                    return false;
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public sealed class MarkdownPreviewShortcutFilter
{
    private readonly object _sync = new();
    private readonly Func<long> _tickProvider;
    private readonly long _windowTicks;
    private string? _lastAction;
    private long _lastTicks = long.MinValue / 2;

    public MarkdownPreviewShortcutFilter(TimeSpan? window = null, Func<long>? tickProvider = null)
    {
        _windowTicks = (long)(window ?? TimeSpan.FromMilliseconds(200)).TotalMilliseconds;
        _tickProvider = tickProvider ?? (() => Environment.TickCount64);
    }

    public bool ShouldDispatch(string action)
    {
        long now = _tickProvider();
        lock (_sync)
        {
            if (string.Equals(_lastAction, action, StringComparison.Ordinal) && now - _lastTicks < _windowTicks)
            {
                return false;
            }

            _lastAction = action;
            _lastTicks = now;
            return true;
        }
    }
}
