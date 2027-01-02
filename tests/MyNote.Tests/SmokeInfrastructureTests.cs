using System.Text;
using System.Text.Json;
using MyNote.Infrastructure;
using Xunit;

namespace MyNote.Tests;

public sealed class SmokeInfrastructureTests
{
    private const UnixFileMode PermissionLow9Mask = (UnixFileMode)0x1FF;

    [Fact]
    public void EnvironmentConstants_ExactSpellingLengthAndCharArrays()
    {
        const string dataDir = SmokeEnvironment.DataDirectory;
        const string scenario = SmokeEnvironment.Scenario;
        const string report = SmokeEnvironment.Report;
        const string llmBaseUrl = SmokeEnvironment.LlmBaseUrl;
        const string llmApiKey = SmokeEnvironment.LlmApiKey;
        const string silentErrors = SmokeEnvironment.SilentErrors;

        string prefix = "MY" + "NOTE_";
        Assert.Equal(7, prefix.Length);
        Assert.Equal(new[] { 'M', 'Y', 'N', 'O', 'T', 'E', '_' }, prefix.ToCharArray());

        Assert.Equal("MY" + "NOTE_" + "DATA_DIR", dataDir);
        Assert.Equal("MY" + "NOTE_" + "SMOKE_SCENARIO", scenario);
        Assert.Equal("MY" + "NOTE_" + "SMOKE_REPORT", report);
        Assert.Equal("MY" + "NOTE_" + "SMOKE_LLM_BASE_URL", llmBaseUrl);
        Assert.Equal("MY" + "NOTE_" + "SMOKE_LLM_API_KEY", llmApiKey);
        Assert.Equal("MY" + "NOTE_" + "SMOKE_SILENT_ERRORS", silentErrors);
        Assert.Equal("MYNOTE_DATA_DIR", dataDir);
        Assert.Equal("MYNOTE_DATA_DIR", AppPaths.DataDirectoryEnvironmentVariable);
        Assert.Equal(AppPaths.DataDirectoryEnvironmentVariable, dataDir);

        Assert.Equal(15, dataDir.Length);
        Assert.Equal(21, scenario.Length);
        Assert.Equal(19, report.Length);
        Assert.Equal(25, llmBaseUrl.Length);
        Assert.Equal(24, llmApiKey.Length);
        Assert.Equal(26, silentErrors.Length);

        foreach ((string expected, string actual) in new[]
        {
            (prefix + "DATA_DIR", dataDir),
            (prefix + "SMOKE_SCENARIO", scenario),
            (prefix + "SMOKE_REPORT", report),
            (prefix + "SMOKE_LLM_BASE_URL", llmBaseUrl),
            (prefix + "SMOKE_LLM_API_KEY", llmApiKey)
        })
        {
            Assert.Equal(expected.ToCharArray(), actual.ToCharArray());
            Assert.Equal(new[] { 'M', 'Y', 'N', 'O', 'T', 'E', '_' }, actual.ToCharArray()[..7]);
        }
    }

    [Fact]
    public void ScenarioEnabled_PureLogicDoesNotRequireProcessEnvMutation()
    {
        Assert.False(SmokeRunner.IsScenarioEnabled(null));
        Assert.False(SmokeRunner.IsScenarioEnabled(string.Empty));
        Assert.False(SmokeRunner.IsScenarioEnabled("   "));
        Assert.False(SmokeRunner.IsScenarioEnabled("\t\r\n"));
        Assert.True(SmokeRunner.IsScenarioEnabled("all"));
        Assert.True(SmokeRunner.IsScenarioEnabled("single-step"));
    }

    [Fact]
    public void IsTruthyScriptResult_HandlesJsonBoolAndStringForms()
    {
        Assert.True(SmokeRunner.IsTruthyScriptResult("true"));
        Assert.True(SmokeRunner.IsTruthyScriptResult("  true \n"));
        Assert.True(SmokeRunner.IsTruthyScriptResult("\"true\""));
        Assert.False(SmokeRunner.IsTruthyScriptResult("false"));
        Assert.False(SmokeRunner.IsTruthyScriptResult("ok"));
        Assert.False(SmokeRunner.IsTruthyScriptResult(null));
        Assert.False(SmokeRunner.IsTruthyScriptResult(string.Empty));
    }

    [Fact]
    public async Task ReportWriter_WritesCamelCaseUtf8NoBom0600AndAtomicallyOverwrites()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "mynote-smoke-report-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            string reportPath = Path.Combine(tempRoot, "smoke-report.json");
            await File.WriteAllTextAsync(reportPath, "stale report content that must be replaced");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(reportPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            }

            var report = new SmokeReport
            {
                Scenario = "all",
                Passed = true,
                Assertions =
                {
                    new SmokeAssertionResult { Name = "first-check", Passed = true },
                    new SmokeAssertionResult { Name = "second-check", Passed = true }
                },
                BaseDirectory = "/tmp/app/",
                RuntimeDirectory = "/tmp/app",
                ProcessPath = "/tmp/app/MyNote",
                LoadedOnnxRuntimePath = "/tmp/app/libonnxruntime.dylib",
                DataRoot = "/tmp/isolated-data",
                PreviewImageLoaded = true,
                PreviewBridgeRoundTrip = true,
                LlmCompleted = true
            };

            await SmokeReportSupport.WriteReportAsync(reportPath, report, "fake-key");

            byte[] firstBytes = await File.ReadAllBytesAsync(reportPath);
            Assert.False(firstBytes.Length >= 3 && firstBytes[0] == 0xEF && firstBytes[1] == 0xBB && firstBytes[2] == 0xBF);
            string firstJson = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(firstBytes);
            using (JsonDocument doc = JsonDocument.Parse(firstJson))
            {
                JsonElement root = doc.RootElement;
                Assert.Equal(JsonValueKind.Object, root.ValueKind);
                string[] names = root.EnumerateObject().Select(p => p.Name).ToArray();
                Assert.Equal(
                    new[]
                    {
                        "scenario", "passed", "assertions", "failures", "baseDirectory", "runtimeDirectory",
                        "processPath", "loadedOnnxRuntimePath", "dataRoot", "previewImageLoaded",
                        "previewBridgeRoundTrip", "llmCompleted"
                    },
                    names);

                Assert.Equal("all", root.GetProperty("scenario").GetString());
                Assert.True(root.GetProperty("passed").GetBoolean());
                Assert.True(root.GetProperty("previewImageLoaded").GetBoolean());
                Assert.True(root.GetProperty("previewBridgeRoundTrip").GetBoolean());
                Assert.True(root.GetProperty("llmCompleted").GetBoolean());
                Assert.Equal("/tmp/app", root.GetProperty("runtimeDirectory").GetString());
                Assert.Equal("/tmp/isolated-data", root.GetProperty("dataRoot").GetString());
                Assert.Equal(JsonValueKind.Array, root.GetProperty("failures").ValueKind);

                JsonElement firstAssertion = root.GetProperty("assertions").EnumerateArray().First();
                string[] assertionNames = firstAssertion.EnumerateObject().Select(p => p.Name).ToArray();
                Assert.Equal(new[] { "name", "passed" }, assertionNames);
            }

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal((UnixFileMode)0x180, File.GetUnixFileMode(reportPath) & PermissionLow9Mask);
            }

            report.Assertions[1].Passed = false;
            report.Failures.Add("boom with fake-key and token 0123456789abcdef0123456789abcdef");
            report.Passed = true;
            await SmokeReportSupport.WriteReportAsync(reportPath, report, "fake-key");

            byte[] secondBytes = await File.ReadAllBytesAsync(reportPath);
            Assert.False(secondBytes.Length >= 3 && secondBytes[0] == 0xEF && secondBytes[1] == 0xBB && secondBytes[2] == 0xBF);
            using (JsonDocument doc = JsonDocument.Parse(Encoding.UTF8.GetString(secondBytes)))
            {
                JsonElement root = doc.RootElement;
                Assert.False(root.GetProperty("passed").GetBoolean());
                string failureText = root.GetProperty("failures").EnumerateArray().Single().GetString() ?? string.Empty;
                Assert.DoesNotContain("fake-key", failureText, StringComparison.Ordinal);
                Assert.DoesNotContain("0123456789abcdef0123456789abcdef", failureText, StringComparison.Ordinal);
                Assert.Equal("second-check", root.GetProperty("assertions")[1].GetProperty("name").GetString());
            }

            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal((UnixFileMode)0x180, File.GetUnixFileMode(reportPath) & PermissionLow9Mask);
            }

            Assert.Empty(Directory.GetFiles(tempRoot, "*.tmp"));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                SmokeReportSupport.WriteReportAsync("relative-smoke-report.json", report));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RedactFailure_RemovesApiKeyTokenUrlHexSrcQueryAndTruncates()
    {
        const string apiKey = "sk-fake-smoke-secret-key-112233445566";
        const string tokenHex = "0123456789abcdef0123456789abcdef";
        const string otherHex = "FEDCBA9876543210FEDCBA9876543210";

        string message = "Authorization: Bearer " + apiKey
            + " request failed http://127.0.0.1:54321/" + tokenHex + "/page?src=2027-01%2Fa.md&token="
            + tokenHex + "&other=" + otherHex + "\n\r" + new string('长', 500)
            + " tailKey=" + apiKey + " tailToken=" + tokenHex;

        string redacted = SmokeReportSupport.RedactFailure(message, apiKey);

        Assert.NotNull(redacted);
        Assert.DoesNotContain(apiKey, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(tokenHex, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(otherHex, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', redacted);
        Assert.DoesNotContain('\r', redacted);
        Assert.True(redacted.Length <= 240, "脱敏后的失败原因长度应 <= 240，实际 " + redacted.Length);
        Assert.Contains("<redacted>", redacted, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(SmokeReportSupport.RedactFailure(null)));
    }
}
