using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MyNote.Infrastructure;

public static class SmokeEnvironment
{
    private const string EnvPrefix = "MY" + "NOTE_";

    public const string DataDirectory = EnvPrefix + "DATA_DIR";
    public const string Scenario = EnvPrefix + "SMOKE_SCENARIO";
    public const string Report = EnvPrefix + "SMOKE_REPORT";
    public const string LlmBaseUrl = EnvPrefix + "SMOKE_LLM_BASE_URL";
    public const string LlmApiKey = EnvPrefix + "SMOKE_LLM_API_KEY";
    public const string SilentErrors = EnvPrefix + "SMOKE_SILENT_ERRORS";
}

public sealed class SmokeAssertionResult
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("passed")]
    public bool Passed { get; set; }
}

public sealed class SmokeReport
{
    [JsonPropertyName("scenario")]
    public string Scenario { get; set; } = string.Empty;

    [JsonPropertyName("passed")]
    public bool Passed { get; set; }

    [JsonPropertyName("assertions")]
    public List<SmokeAssertionResult> Assertions { get; set; } = new();

    [JsonPropertyName("failures")]
    public List<string> Failures { get; set; } = new();

    [JsonPropertyName("baseDirectory")]
    public string BaseDirectory { get; set; } = string.Empty;

    [JsonPropertyName("runtimeDirectory")]
    public string RuntimeDirectory { get; set; } = string.Empty;

    [JsonPropertyName("processPath")]
    public string ProcessPath { get; set; } = string.Empty;

    [JsonPropertyName("loadedOnnxRuntimePath")]
    public string LoadedOnnxRuntimePath { get; set; } = string.Empty;

    [JsonPropertyName("dataRoot")]
    public string DataRoot { get; set; } = string.Empty;

    [JsonPropertyName("previewImageLoaded")]
    public bool PreviewImageLoaded { get; set; }

    [JsonPropertyName("previewBridgeRoundTrip")]
    public bool PreviewBridgeRoundTrip { get; set; }

    [JsonPropertyName("llmCompleted")]
    public bool LlmCompleted { get; set; }
}

internal static class SmokeReportSupport
{
    internal static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly Regex LoopbackTokenUrlRegex = new(
        @"http://127\.0\.0\.1:(\d+)/[0-9a-fA-F]{8,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LongHexTokenRegex = new(
        @"[0-9a-fA-F]{32,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SrcQueryRegex = new(
        @"([?&]src=)[^&\s""'\]\}]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static string RedactFailure(string? text, string? secretToRedact = null)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "未提供失败详情";
        }

        string result = text.Replace("\r", " ").Replace("\n", " ");
        if (!string.IsNullOrEmpty(secretToRedact))
        {
            result = result.Replace(secretToRedact, "***", StringComparison.Ordinal);
        }

        result = LoopbackTokenUrlRegex.Replace(result, "http://127.0.0.1:$1/<redacted>");
        result = SrcQueryRegex.Replace(result, "$1<redacted>");
        result = LongHexTokenRegex.Replace(result, "<redacted>");
        result = LogSanitizer.Redact(result);

        if (result.Length > 240)
        {
            result = result[..240];
        }

        return result;
    }

    internal static bool IsValidAbsoluteReportPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return Path.IsPathFullyQualified(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static async Task WriteReportAsync(
        string reportPath,
        SmokeReport report,
        string? secretToRedact = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!IsValidAbsoluteReportPath(reportPath))
        {
            throw new ArgumentException("报告路径必须是绝对路径。", nameof(reportPath));
        }

        report.Failures = report.Failures
            .Select(f => RedactFailure(f, secretToRedact))
            .ToList();
        report.Passed = report.Assertions.Count > 0
            && report.Assertions.All(a => a.Passed)
            && report.Failures.Count == 0;

        byte[] utf8NoBom = JsonSerializer.SerializeToUtf8Bytes(report, SerializerOptions);
        string directory = Path.GetDirectoryName(reportPath)
            ?? throw new ArgumentException("报告路径必须包含目录。", nameof(reportPath));
        Directory.CreateDirectory(directory);

        string tempPath = Path.Combine(directory, $".{Path.GetFileName(reportPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var fs = new FileStream(tempPath, options))
            {
                await fs.WriteAsync(utf8NoBom, cancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                fs.Flush(true);
            }

            File.Move(tempPath, reportPath, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(reportPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
        }
    }
}
