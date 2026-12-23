using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyNote.Models;

namespace MyNote.Services;

public static class ModelProfileParameterCodec
{
    public static bool TryBuildJsonNode(ProfileParameter parameter, out JsonNode? node, out string? error)
    {
        node = null;
        string name = (parameter.Name ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            error = "已勾选参数中存在空参数名。";
            return false;
        }

        string kind = (parameter.Kind ?? string.Empty).Trim().ToLowerInvariant();
        string value = parameter.Value ?? string.Empty;

        bool isTemperatureOrTopP = name.Equals("temperature", StringComparison.OrdinalIgnoreCase)
            || name.Equals("top_p", StringComparison.OrdinalIgnoreCase);
        bool isMaxTokens = name.Equals("max_tokens", StringComparison.OrdinalIgnoreCase)
            || name.Equals("max_completion_tokens", StringComparison.OrdinalIgnoreCase);

        if (isTemperatureOrTopP)
        {
            if (kind != ProfileParameterKinds.Number)
            {
                error = $"参数 {name} 必须是 JSON 数值（number），当前类型为 {kind}，不能把数字序列化成字符串。";
                return false;
            }

            if (!TryParseFiniteDouble(value, out double number))
            {
                error = $"参数 {name} 的值“{value}”不是合法数值（JSON number）。";
                return false;
            }

            node = JsonValue.Create(number);
            error = null;
            return true;
        }

        if (isMaxTokens)
        {
            if (kind is not (ProfileParameterKinds.Integer or ProfileParameterKinds.Number))
            {
                error = $"参数 {name} 必须是正整数 JSON number，当前类型为 {kind}。";
                return false;
            }

            if (!long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long positive) || positive <= 0)
            {
                error = $"参数 {name} 的值“{value}”不是正整数（必须 > 0）。";
                return false;
            }

            node = JsonValue.Create(positive);
            error = null;
            return true;
        }

        switch (kind)
        {
            case ProfileParameterKinds.Number:
                if (!TryParseFiniteDouble(value, out double d))
                {
                    error = $"参数 {name} 的值“{value}”不是合法数值（number）。";
                    return false;
                }

                node = JsonValue.Create(d);
                error = null;
                return true;
            case ProfileParameterKinds.Integer:
                if (!long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                {
                    error = $"参数 {name} 的值“{value}”不是合法整数（integer）。";
                    return false;
                }

                node = JsonValue.Create(l);
                error = null;
                return true;
            case ProfileParameterKinds.String:
                node = JsonValue.Create(value);
                error = null;
                return true;
            default:
                error = $"参数 {name} 的类型“{parameter.Kind}”不合法（支持 number / integer / string）。";
                return false;
        }
    }

    public static bool TryValidateProxyUrl(string? proxyUrl, out string? error, out Uri? proxyUri)
    {
        proxyUri = null;
        error = null;
        if (string.IsNullOrWhiteSpace(proxyUrl))
        {
            return true;
        }

        if (!Uri.TryCreate(proxyUrl.Trim(), UriKind.Absolute, out proxyUri)
            || string.IsNullOrWhiteSpace(proxyUri.Host)
            || (proxyUri.Scheme != Uri.UriSchemeHttp
                && proxyUri.Scheme != Uri.UriSchemeHttps
                && proxyUri.Scheme != "socks5"))
        {
            error = $"HTTP 代理地址“{proxyUrl}”不合法，必须是 http://、https:// 或 socks5:// 开头的代理 URL（如 http://127.0.0.1:7890）。";
            proxyUri = null;
            return false;
        }

        return true;
    }

    public static bool IsValidHeaderName(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        string trimmed = key.Trim();
        const string separators = "()<>@,;:\\\"/[]?={} \t";
        foreach (char ch in trimmed)
        {
            if (ch <= 32 || ch >= 127 || separators.Contains(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParseFiniteDouble(string value, out double result)
    {
        return double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result)
            && !double.IsNaN(result) && !double.IsInfinity(result);
    }
}

public sealed class ModelProfileManager
{
    private readonly ISettingsStore _settingsStore;

    public ModelProfileManager(ISettingsStore settingsStore)
    {
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
    }

    public event EventHandler? Changed;

    public IReadOnlyList<ModelProfile> GetProfiles()
        => _settingsStore.Current.Profiles.Select(p => p.DeepClone()).ToList();

    public ModelProfile? GetActiveProfile()
    {
        AppSettings current = _settingsStore.Current;
        if (string.IsNullOrEmpty(current.ActiveProfileId))
        {
            return null;
        }

        return current.Profiles.FirstOrDefault(p => string.Equals(p.Id, current.ActiveProfileId, StringComparison.Ordinal))
            ?.DeepClone();
    }

    public static IReadOnlyList<string> ValidateForSave(ModelProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(profile.Id))
        {
            errors.Add("档案 Id 不能为空。");
        }

        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            errors.Add("档案名称不能为空。");
        }

        if (!ModelProfileUrl.TryBuildChatCompletionsUrl(profile.BaseUrl, out _, out string? urlError))
        {
            errors.Add(urlError!);
        }

        if (string.IsNullOrWhiteSpace(profile.ModelName))
        {
            errors.Add("ModelName 不能为空。");
        }

        if (profile.IdleTimeoutSeconds < 1)
        {
            errors.Add("超时时间（无响应/空闲超时秒数）必须是 >=1 的正整数。");
        }

        if (!ModelProfileParameterCodec.TryValidateProxyUrl(profile.ProxyUrl, out string? proxyError, out _))
        {
            errors.Add(proxyError!);
        }

        if (!string.IsNullOrWhiteSpace(profile.ExtraJson))
        {
            try
            {
                if (JsonNode.Parse(profile.ExtraJson) is not JsonObject)
                {
                    errors.Add("自定义额外 JSON（ExtraJson）必须是 JSON 对象（顶层为 { ... }）。");
                }
            }
            catch (JsonException ex)
            {
                errors.Add("自定义额外 JSON（ExtraJson）不是合法 JSON：" + ex.Message);
            }
        }

        foreach (ProfileCustomHeader header in profile.CustomHeaders ?? new List<ProfileCustomHeader>())
        {
            if (!ModelProfileParameterCodec.IsValidHeaderName(header.Key))
            {
                errors.Add($"自定义请求头名称“{header.Key}”不合法或为空。");
            }
        }

        foreach (ProfileParameter parameter in profile.EnabledParameters ?? new List<ProfileParameter>())
        {
            if (parameter.Enabled && !ModelProfileParameterCodec.TryBuildJsonNode(parameter, out _, out string? paramError))
            {
                errors.Add(paramError!);
            }
        }

        return errors;
    }

    public async Task SaveProfileAsync(ModelProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ModelProfile normalized = profile.DeepClone();
        normalized.SetProviderType(normalized.ProviderType);
        IReadOnlyList<string> errors = ValidateForSave(normalized);
        if (errors.Count > 0)
        {
            throw new SettingsStoreException(string.Join("；", errors));
        }

        await _settingsStore.UpdateAsync(s =>
        {
            ModelProfile? existing = s.Profiles.FirstOrDefault(p => string.Equals(p.Id, normalized.Id, StringComparison.Ordinal));
            if (existing != null)
            {
                int index = s.Profiles.IndexOf(existing);
                normalized.ExtensionData ??= existing.ExtensionData;
                s.Profiles[index] = normalized;
            }
            else
            {
                s.Profiles.Add(normalized);
            }

            if (string.IsNullOrEmpty(s.ActiveProfileId) && s.Profiles.Count == 1)
            {
                s.ActiveProfileId = normalized.Id;
            }

            return s;
        }, cancellationToken).ConfigureAwait(false);

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task DeleteProfileAsync(string profileId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        await _settingsStore.UpdateAsync(s =>
        {
            s.Profiles.RemoveAll(p => string.Equals(p.Id, profileId, StringComparison.Ordinal));
            EnsureValidActiveProfileId(s);
            return s;
        }, cancellationToken).ConfigureAwait(false);

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task SetActiveProfileAsync(string? profileId, CancellationToken cancellationToken = default)
    {
        if (profileId != null)
        {
            string? id = profileId;
            await _settingsStore.UpdateAsync(s =>
            {
                if (s.Profiles.All(p => !string.Equals(p.Id, id, StringComparison.Ordinal)))
                {
                    throw new SettingsStoreException($"要激活的档案 ID“{id}”不存在，未修改当前激活档案。");
                }

                s.ActiveProfileId = id;
                return s;
            }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _settingsStore.UpdateAsync(s =>
            {
                s.ActiveProfileId = null;
                return s;
            }, cancellationToken).ConfigureAwait(false);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal static void EnsureValidActiveProfileId(AppSettings settings)
    {
        if (settings.ActiveProfileId != null
            && settings.Profiles.Any(p => string.Equals(p.Id, settings.ActiveProfileId, StringComparison.Ordinal)))
        {
            return;
        }

        settings.ActiveProfileId = settings.Profiles
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ThenBy(p => p.Id, StringComparer.Ordinal)
            .Select(p => p.Id)
            .FirstOrDefault();
    }
}
