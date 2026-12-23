using System.Text.Json;
using MyNote.Models;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class RetrievalCalibrationTests : IClassFixture<BgeEmbeddingFixture>
{
    private readonly BgeEmbeddingFixture _fixture;

    public RetrievalCalibrationTests(BgeEmbeddingFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Fixture_HasEnoughNotesAndLabeledQueries_AndStoredResultMatchesAppDefault()
    {
        string dir = CalibrationRunner.SourceFixtureDirectory;
        Assert.True(Directory.Exists(dir), "校准数据目录应存在：" + dir);

        var notes = Directory.EnumerateFiles(Path.Combine(dir, "notes"), "*.md", SearchOption.AllDirectories).ToList();
        Assert.True(notes.Count >= 8, $"校准集至少需要 8 篇不同主题笔记，实际 {notes.Count}");

        string json = await File.ReadAllTextAsync(Path.Combine(dir, "queries.json"));
        var spec = JsonSerializer.Deserialize<CalibrationFixtureSpec>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        })!;
        var labeled = spec.Queries.Where(q => !q.IsOutOfDomain).ToList();
        Assert.True(labeled.Count >= 12, "人工标注自然语言查询至少 12 条");
        Assert.All(labeled, q =>
        {
            Assert.False(string.IsNullOrWhiteSpace(q.ExpectedRelativePath));
            Assert.NotEmpty(q.ExpectedChunkKeywords);
            Assert.True(File.Exists(Path.Combine(dir, "notes", q.ExpectedRelativePath!.Replace('/', Path.DirectorySeparatorChar))));
        });
        Assert.Contains(spec.Queries, q => q.IsOutOfDomain);

        CalibrationResultRecord record = await CalibrationRunner.LoadRecordAsync();
        Assert.Equal(AppSettings.DefaultSimilarityThresholdValue, record.SelectedThreshold, 6);
        Assert.Equal(new AppSettings().SimilarityThreshold, record.SelectedThreshold, 6);
        Assert.True(record.SelectedThreshold >= -1.0 && record.SelectedThreshold <= 1.0);
        Assert.False(string.IsNullOrWhiteSpace(record.SelectionRationale));
        Assert.NotEmpty(record.Thresholds);
    }

    [Fact]
    [Trait("Category", "RequiresModel")]
    public async Task LiveRealBgeCalibrationScan_ReproducesRecordedMetrics_AndMatchesChosenDefault()
    {
        AppSettings settings = new();
        double selected = settings.SimilarityThreshold;

        // 若通过环境变量显式要求刷新校准记录，则重新生成并落盘 JSON
        bool writeRecord = string.Equals(Environment.GetEnvironmentVariable("MYNOTE_WRITE_CALIBRATION"), "1", StringComparison.Ordinal);

        string rationale = writeRecord
            ? Environment.GetEnvironmentVariable("MYNOTE_CALIBRATION_RATIONALE") ?? "见 calibration_result.json 与 docs/V1_ACCEPTANCE_REPORT.md"
            : (await CalibrationRunner.LoadRecordAsync()).SelectionRationale;
        if (writeRecord)
        {
            string? selectedEnv = Environment.GetEnvironmentVariable("MYNOTE_CALIBRATION_SELECTED");
            if (!string.IsNullOrWhiteSpace(selectedEnv) && double.TryParse(selectedEnv, System.Globalization.CultureInfo.InvariantCulture, out double parsed))
            {
                selected = parsed;
            }
        }

        CalibrationResultRecord live = await CalibrationRunner.RunAsync(
            new BgeTextEmbedder(_fixture.Embedder), _fixture.Encoder, selected, rationale);

        foreach (ThresholdMetricRow row in live.Thresholds)
        {
            Console.WriteLine($"[M3-CALIB] threshold={row.Threshold:0.00} recall@K={row.RecallAtK:0.0000} hitQueries={row.HitQueries}/{live.InDomainQueryCount} fpItemRatio={row.FalsePositiveItemRatio:0.0000} fpPerQuery={row.FalsePositiveItemsPerQuery:0.00} oodFalseRecall={row.OutOfDomainFalseRecallRate:0.0000}");
        }

        Console.WriteLine($"[M3-CALIB] target score dist min={live.TargetScoreDistribution.Min} median={live.TargetScoreDistribution.Median} mean={live.TargetScoreDistribution.Mean} p10={live.TargetScoreDistribution.P10} max={live.TargetScoreDistribution.Max}");
        Console.WriteLine($"[M3-CALIB] ood top1 dist min={live.OutOfDomainTop1ScoreDistribution.Min} median={live.OutOfDomainTop1ScoreDistribution.Median} max={live.OutOfDomainTop1ScoreDistribution.Max}");

        if (writeRecord)
        {
            await CalibrationRunner.SaveRecordAsync(live);
            return;
        }

        CalibrationResultRecord recorded = await CalibrationRunner.LoadRecordAsync();
        Assert.Equal(recorded.ChunkCount, live.ChunkCount);
        Assert.Equal(recorded.NoteCount, live.NoteCount);
        Assert.Equal(selected, recorded.SelectedThreshold, 6);
        Assert.Equal(recorded.Thresholds.Count, live.Thresholds.Count);
        for (int i = 0; i < live.Thresholds.Count; i++)
        {
            Assert.Equal(recorded.Thresholds[i].Threshold, live.Thresholds[i].Threshold, 6);
            Assert.Equal(recorded.Thresholds[i].RecallAtK, live.Thresholds[i].RecallAtK, 3);
            Assert.Equal(recorded.Thresholds[i].FalsePositiveItemRatio, live.Thresholds[i].FalsePositiveItemRatio, 2);
            Assert.Equal(recorded.Thresholds[i].OutOfDomainFalseRecallRate, live.Thresholds[i].OutOfDomainFalseRecallRate, 3);
        }

        // 选定默认阈值的召回不得显著低于扫描最优召回，且工程默认值落在合法余弦范围
        double bestRecall = live.Thresholds.Max(r => r.RecallAtK);
        ThresholdMetricRow chosenRow = live.Thresholds.OrderBy(r => Math.Abs(r.Threshold - selected)).First();
        Assert.True(chosenRow.RecallAtK >= bestRecall - 0.125, $"选定默认阈值 {selected} 的 Recall 过低：{chosenRow.RecallAtK} vs best {bestRecall}");
        Assert.True(selected >= -1.0 && selected <= 1.0);
    }
}
