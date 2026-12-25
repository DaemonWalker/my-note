using System.Text;
using System.Text.Json;
using MyNote.Models;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "mynote-settings-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private string NewSettingsFile(string caseName) => Path.Combine(_tempRoot, caseName, "config", "settings.json");

    [Fact]
    public async Task Defaults_WhenMissing_MatchSpecifiedValues()
    {
        var store = new SettingsStore(NewSettingsFile("defaults"));
        AppSettings loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(320, loaded.LeftPanelWidth);
        Assert.Equal(5, loaded.TopK);
        Assert.True(loaded.SimilarityThresholdEnabled);
        Assert.Equal(AppSettings.DefaultSimilarityThresholdValue, loaded.SimilarityThreshold);
        Assert.Equal(string.Empty, loaded.CustomModelDownloadBaseUrl);
        Assert.Empty(loaded.Profiles);
        Assert.Null(loaded.ActiveProfileId);
        Assert.False(store.IsCorrupted);
    }

    [Fact]
    public async Task AtomicWrite_RoundTrip_PreservesUnknownFields_AndCleansTempFiles()
    {
        string file = NewSettingsFile("roundtrip");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string initialJson = """
            {
              "TopK": 7,
              "SimilarityThresholdEnabled": false,
              "SimilarityThreshold": 0.62,
              "CustomModelDownloadBaseUrl": "https://mirror.example.com/models/",
              "Profiles": [
                { "Id": "p1", "Name": "测试档案", "Provider": "自定义", "BaseUrl": "http://localhost:11434/v1", "ApiKey": "sk-local-key", "ModelName": "qwen3", "CustomProfileField": 99 }
              ],
              "ActiveProfileId": "p1",
              "UnknownFutureSection": { "keep": [1, 2, 3] }
            }
            """;
        await File.WriteAllTextAsync(file, initialJson, new UTF8Encoding(false));

        var store = new SettingsStore(file);
        await store.LoadAsync(TestContext.Current.CancellationToken);
        await store.UpdateAsync(s =>
        {
            s.TopK = 12;
            s.Profiles[0].Name = "改名后的档案";
            return s;
        });

        AppSettings reloaded = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(12, reloaded.TopK);
        Assert.False(reloaded.SimilarityThresholdEnabled);
        Assert.Equal(0.62, reloaded.SimilarityThreshold, 6);
        Assert.Equal("https://mirror.example.com/models/", reloaded.CustomModelDownloadBaseUrl);
        Assert.Equal("p1", reloaded.ActiveProfileId);
        Assert.Single(reloaded.Profiles);
        Assert.Equal("改名后的档案", reloaded.Profiles[0].Name);
        Assert.Equal("sk-local-key", reloaded.Profiles[0].ApiKey);
        Assert.NotNull(reloaded.ExtensionData);
        Assert.True(reloaded.ExtensionData!.ContainsKey("UnknownFutureSection"));
        Assert.True(reloaded.Profiles[0].ExtensionData!.ContainsKey("CustomProfileField"));

        string persisted = await File.ReadAllTextAsync(file, Encoding.UTF8);
        using var doc = JsonDocument.Parse(persisted);
        Assert.True(doc.RootElement.TryGetProperty("UnknownFutureSection", out _));
        Assert.True(doc.RootElement.GetProperty("Profiles")[0].TryGetProperty("CustomProfileField", out _));

        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
    }

    [Fact]
    public async Task ConcurrentUpdates_DoNotLoseFieldsOrIncrements()
    {
        string file = NewSettingsFile("concurrent");
        var store = new SettingsStore(file);
        await store.LoadAsync(TestContext.Current.CancellationToken);

        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(async () =>
        {
            await store.UpdateAsync(s =>
            {
                s.TopK += 1;
                if (i % 4 == 0)
                {
                    s.CustomModelDownloadBaseUrl = $"https://mirror-{i}.example.com/";
                }
                s.ExtensionData ??= new Dictionary<string, JsonElement>();
                return s;
            });
        })));

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            await store.UpdateAsync(s =>
            {
                s.Profiles.Add(new ModelProfile { Id = $"prof-{i}", Name = $"档案{i}" });
                return s;
            });
        })));

        AppSettings fresh = await new SettingsStore(file).LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(5 + 40, fresh.TopK);
        Assert.Equal(20, fresh.Profiles.Count);
        Assert.Equal(20, fresh.Profiles.Select(p => p.Id).Distinct().Count());
    }

    [Theory]
    [InlineData("{ this is broken json with \"ApiKey\": \"sk-should-not-be-lost\" ")]
    [InlineData("{\"TopK\": 0, \"Profiles\": []}")]
    [InlineData("{\"TopK\": 5, \"SimilarityThreshold\": 2.5, \"Profiles\": []}")]
    [InlineData("{\"TopK\": 5, \"CustomModelDownloadBaseUrl\": null, \"Profiles\": []}")]
    [InlineData("{\"LeftPanelWidth\": 100, \"Profiles\": []}")]
    [InlineData("{\"LeftPanelWidth\": 600, \"Profiles\": []}")]
    public async Task CorruptOrInvalidSettings_BackupAndOriginalPreserved_RefuseToOverwriteApiKeys(string badJson)
    {
        string file = NewSettingsFile(Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        byte[] originalBytes = Encoding.UTF8.GetBytes(badJson);
        await File.WriteAllBytesAsync(file, originalBytes);

        var store = new SettingsStore(file);
        AppSettings loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.True(store.IsCorrupted);
        Assert.False(string.IsNullOrWhiteSpace(store.LastLoadError));
        Assert.NotNull(store.LastBackupFile);
        Assert.True(File.Exists(store.LastBackupFile!));
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(store.LastBackupFile!));

        await Assert.ThrowsAsync<SettingsStoreException>(() => store.UpdateAsync(s =>
        {
            s.CustomModelDownloadBaseUrl = "https://should-never-be-written.example.com";
            return s;
        }, TestContext.Current.CancellationToken));

        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(file));
        Assert.Equal(5, loaded.TopK);
    }

    [Fact]
    public async Task WriteFailure_DoesNotChangeCurrentEffectiveValue_OrFileOrLeaveTempFiles()
    {
        string file = NewSettingsFile("write-fail");
        var store = new SettingsStore(file);
        await store.UpdateAsync(s =>
        {
            s.TopK = 9;
            s.CustomModelDownloadBaseUrl = "https://original.example.com/";
            return s;
        });

        byte[] beforeBytes = await File.ReadAllBytesAsync(file);
        store.BeforeCommitForTests = (_, _) => throw new IOException("模拟磁盘写入失败");

        await Assert.ThrowsAsync<SettingsStoreException>(() => store.UpdateAsync(s =>
        {
            s.TopK = 88;
            return s;
        }, TestContext.Current.CancellationToken));

        Assert.Equal(9, store.Current.TopK);
        Assert.Equal("https://original.example.com/", store.Current.CustomModelDownloadBaseUrl);
        Assert.Equal(beforeBytes, await File.ReadAllBytesAsync(file));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));

        store.BeforeCommitForTests = null;
        await Assert.ThrowsAsync<SettingsStoreException>(() => store.UpdateAsync(s =>
        {
            s.SimilarityThreshold = 99;
            return s;
        }, TestContext.Current.CancellationToken));
        Assert.Equal(9, store.Current.TopK);
    }
}
