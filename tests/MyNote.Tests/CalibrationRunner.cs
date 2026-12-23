using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.Tests;

public sealed class CalibrationFixtureSpec
{
    public string Description { get; set; } = string.Empty;
    public int TopK { get; set; } = 5;
    public List<double> CandidateThresholds { get; set; } = new();
    public List<CalibrationQuerySpec> Queries { get; set; } = new();
}

public sealed class CalibrationQuerySpec
{
    public string Id { get; set; } = string.Empty;
    public string Query { get; set; } = string.Empty;
    public string? ExpectedRelativePath { get; set; }
    public List<string> ExpectedChunkKeywords { get; set; } = new();
    public bool IsOutOfDomain { get; set; }
}

public sealed class ThresholdMetricRow
{
    [JsonPropertyName("threshold")]
    public double Threshold { get; set; }

    [JsonPropertyName("recallAtK")]
    public double RecallAtK { get; set; }

    [JsonPropertyName("hitQueries")]
    public int HitQueries { get; set; }

    [JsonPropertyName("falsePositiveItemRatio")]
    public double FalsePositiveItemRatio { get; set; }

    [JsonPropertyName("falsePositiveItemsPerQuery")]
    public double FalsePositiveItemsPerQuery { get; set; }

    [JsonPropertyName("outOfDomainFalseRecallRate")]
    public double OutOfDomainFalseRecallRate { get; set; }
}

public sealed class ScoreDistributionSummary
{
    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("min")]
    public double Min { get; set; }

    [JsonPropertyName("p10")]
    public double P10 { get; set; }

    [JsonPropertyName("median")]
    public double Median { get; set; }

    [JsonPropertyName("mean")]
    public double Mean { get; set; }

    [JsonPropertyName("p90")]
    public double P90 { get; set; }

    [JsonPropertyName("max")]
    public double Max { get; set; }

    public static ScoreDistributionSummary Compute(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0)
        {
            return new ScoreDistributionSummary();
        }

        return new ScoreDistributionSummary
        {
            Count = sorted.Length,
            Min = Math.Round(sorted[0], 4),
            P10 = Math.Round(Percentile(sorted, 0.10), 4),
            Median = Math.Round(Percentile(sorted, 0.50), 4),
            Mean = Math.Round(sorted.Average(), 4),
            P90 = Math.Round(Percentile(sorted, 0.90), 4),
            Max = Math.Round(sorted[^1], 4)
        };
    }

    private static double Percentile(double[] sorted, double q)
    {
        double pos = (sorted.Length - 1) * q;
        int lo = (int)Math.Floor(pos);
        int hi = (int)Math.Ceiling(pos);
        if (lo == hi)
        {
            return sorted[lo];
        }

        return sorted[lo] + (sorted[hi] - sorted[lo]) * (pos - lo);
    }
}

public sealed class CalibrationResultRecord
{
    [JsonPropertyName("datasetRelativePath")]
    public string DatasetRelativePath { get; set; } = "tests/MyNote.Tests/Fixtures/retrieval_calibration";

    [JsonPropertyName("topK")]
    public int TopK { get; set; }

    [JsonPropertyName("noteCount")]
    public int NoteCount { get; set; }

    [JsonPropertyName("chunkCount")]
    public int ChunkCount { get; set; }

    [JsonPropertyName("inDomainQueryCount")]
    public int InDomainQueryCount { get; set; }

    [JsonPropertyName("outOfDomainQueryCount")]
    public int OutOfDomainQueryCount { get; set; }

    [JsonPropertyName("selectedThreshold")]
    public double SelectedThreshold { get; set; }

    [JsonPropertyName("selectionRationale")]
    public string SelectionRationale { get; set; } = string.Empty;

    [JsonPropertyName("targetScoreDistribution")]
    public ScoreDistributionSummary TargetScoreDistribution { get; set; } = new();

    [JsonPropertyName("outOfDomainTop1ScoreDistribution")]
    public ScoreDistributionSummary OutOfDomainTop1ScoreDistribution { get; set; } = new();

    [JsonPropertyName("unthresholdedTop5NonTargetScoreDistribution")]
    public ScoreDistributionSummary UnthresholdedTop5NonTargetScoreDistribution { get; set; } = new();

    [JsonPropertyName("unthresholdedTargetRecallAtK")]
    public double UnthresholdedTargetRecallAtK { get; set; }

    [JsonPropertyName("thresholds")]
    public List<ThresholdMetricRow> Thresholds { get; set; } = new();
}

public static class CalibrationRunner
{
    public static string SourceFixtureDirectory =>
        Path.Combine(TestModelPaths.FindRepoRoot(), "tests", "MyNote.Tests", "Fixtures", "retrieval_calibration");

    public static async Task<CalibrationResultRecord> RunAsync(
        ITextEmbedder baseEmbedder,
        BgeTextEncoder encoder,
        double selectedThreshold,
        string rationale,
        CancellationToken cancellationToken = default)
    {
        string fixtureDir = SourceFixtureDirectory;
        string json = await File.ReadAllTextAsync(Path.Combine(fixtureDir, "queries.json"), cancellationToken);
        var spec = JsonSerializer.Deserialize<CalibrationFixtureSpec>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidDataException("queries.json 解析失败。");

        string tempRoot = Path.Combine(Path.GetTempPath(), "mynote-m3-calibration-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(tempRoot);
        paths.EnsureDirectories();
        try
        {
            var noteFiles = Directory.EnumerateFiles(Path.Combine(fixtureDir, "notes"), "*.md", SearchOption.AllDirectories).ToList();
            foreach (string src in noteFiles)
            {
                string relToNotes = Path.GetRelativePath(Path.Combine(fixtureDir, "notes"), src).Replace('\\', '/');
                string dst = NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, relToNotes);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(src, dst, overwrite: true);
            }

            var cachingEmbedder = new CachingQueryEmbedder(baseEmbedder);
            var notifier = new NoteChangeNotifier();
            using var coordinator = new NoteIndexCoordinator(paths, notifier, cachingEmbedder, encoder, NullAppLogger.Instance);
            await coordinator.StartAsync(cancellationToken);
            await coordinator.WaitForIdleAsync(TimeSpan.FromSeconds(120), cancellationToken);

            IndexSnapshot snap = coordinator.CurrentSnapshot;
            var inDomain = spec.Queries.Where(q => !q.IsOutOfDomain).ToList();
            var outOfDomain = spec.Queries.Where(q => q.IsOutOfDomain).ToList();

            foreach (CalibrationQuerySpec q in inDomain)
            {
                var matchingChunks = snap.Chunks
                    .Where(c => snap.TryGetFile(c.FileId, out IndexedFileSnapshot? f) && f != null && f.RelativePath == q.ExpectedRelativePath)
                    .Where(c =>
                    {
                        string body = snap.ExtractOriginalText(c.FileId, c.StartOffset, c.EndOffset) ?? string.Empty;
                        return q.ExpectedChunkKeywords.All(k => body.Contains(k, StringComparison.Ordinal));
                    })
                    .ToList();
                if (matchingChunks.Count != 1)
                {
                    throw new Xunit.Sdk.XunitException($"校准查询 {q.Id} 的目标标注应唯一对应一个片段，实际 {matchingChunks.Count} 个（路径 {q.ExpectedRelativePath}）。");
                }
            }

            var service = new SemanticSearchService(coordinator, cachingEmbedder, paths);
            var targetScores = new List<double>();
            var nonTargetTop5Scores = new List<double>();
            var outOfDomainTop1Scores = new List<double>();
            int unthresholdedTopKHits = 0;

            foreach (CalibrationQuerySpec q in spec.Queries)
            {
                SemanticSearchResult broad = await service.SearchAsync(q.Query, 40, null, cancellationToken: cancellationToken);
                SemanticSearchResult topKNoThreshold = await service.SearchAsync(q.Query, spec.TopK, null, cancellationToken: cancellationToken);

                if (!q.IsOutOfDomain)
                {
                    SearchResultItem? bestTarget = broad.MainResults.FirstOrDefault(r => IsTarget(r, q));
                    if (bestTarget != null)
                    {
                        targetScores.Add(bestTarget.RepresentativeScore);
                    }

                    if (topKNoThreshold.MainResults.Any(r => IsTarget(r, q)))
                    {
                        unthresholdedTopKHits++;
                    }

                    foreach (SearchResultItem item in topKNoThreshold.MainResults.Where(r => !IsTarget(r, q)))
                    {
                        nonTargetTop5Scores.Add(item.RepresentativeScore);
                    }
                }
                else if (topKNoThreshold.MainResults.Count > 0)
                {
                    outOfDomainTop1Scores.Add(topKNoThreshold.MainResults[0].RepresentativeScore);
                }
            }

            var rows = new List<ThresholdMetricRow>();
            foreach (double t in spec.CandidateThresholds)
            {
                int hits = 0;
                int returned = 0;
                int nonTarget = 0;
                int oodNonEmpty = 0;
                foreach (CalibrationQuerySpec q in inDomain)
                {
                    SemanticSearchResult r = await service.SearchAsync(q.Query, spec.TopK, t, cancellationToken: cancellationToken);
                    if (r.MainResults.Any(item => IsTarget(item, q)))
                    {
                        hits++;
                    }

                    returned += r.MainResults.Count;
                    nonTarget += r.MainResults.Count(item => !IsTarget(item, q));
                }

                foreach (CalibrationQuerySpec q in outOfDomain)
                {
                    SemanticSearchResult r = await service.SearchAsync(q.Query, spec.TopK, t, cancellationToken: cancellationToken);
                    if (r.MainResults.Count > 0)
                    {
                        oodNonEmpty++;
                    }
                }

                rows.Add(new ThresholdMetricRow
                {
                    Threshold = t,
                    RecallAtK = Math.Round(hits / (double)inDomain.Count, 4),
                    HitQueries = hits,
                    FalsePositiveItemRatio = Math.Round(nonTarget / (double)Math.Max(1, returned), 4),
                    FalsePositiveItemsPerQuery = Math.Round(nonTarget / (double)inDomain.Count, 4),
                    OutOfDomainFalseRecallRate = Math.Round(oodNonEmpty / (double)outOfDomain.Count, 4)
                });
            }

            return new CalibrationResultRecord
            {
                TopK = spec.TopK,
                NoteCount = noteFiles.Count,
                ChunkCount = snap.Chunks.Count,
                InDomainQueryCount = inDomain.Count,
                OutOfDomainQueryCount = outOfDomain.Count,
                SelectedThreshold = selectedThreshold,
                SelectionRationale = rationale,
                TargetScoreDistribution = ScoreDistributionSummary.Compute(targetScores),
                OutOfDomainTop1ScoreDistribution = ScoreDistributionSummary.Compute(outOfDomainTop1Scores),
                UnthresholdedTop5NonTargetScoreDistribution = ScoreDistributionSummary.Compute(nonTargetTop5Scores),
                UnthresholdedTargetRecallAtK = Math.Round(unthresholdedTopKHits / (double)inDomain.Count, 4),
                Thresholds = rows
            };
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(tempRoot);
        }
    }

    public static async Task SaveRecordAsync(CalibrationResultRecord record)
    {
        string path = Path.Combine(SourceFixtureDirectory, "calibration_result.json");
        string json = JsonSerializer.Serialize(record, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        await File.WriteAllTextAsync(path, json + "\n", new System.Text.UTF8Encoding(false));
    }

    public static async Task<CalibrationResultRecord> LoadRecordAsync()
    {
        string path = Path.Combine(SourceFixtureDirectory, "calibration_result.json");
        string json = await File.ReadAllTextAsync(path);
        return JsonSerializer.Deserialize<CalibrationResultRecord>(json) ?? throw new InvalidDataException("calibration_result.json 解析失败。");
    }

    private static bool IsTarget(SearchResultItem item, CalibrationQuerySpec query)
        => item.RelativePath == query.ExpectedRelativePath
            && query.ExpectedChunkKeywords.All(k => item.Text.Contains(k, StringComparison.Ordinal));

    private sealed class CachingQueryEmbedder : ITextEmbedder
    {
        private readonly ITextEmbedder _inner;
        private readonly ConcurrentDictionary<string, Lazy<Task<float[]>>> _cache = new(StringComparer.Ordinal);

        public CachingQueryEmbedder(ITextEmbedder inner) => _inner = inner;

        public int Dimension => _inner.Dimension;

        public Task<float[]> EmbedQueryAsync(string queryText, CancellationToken cancellationToken = default)
            => _cache.GetOrAdd(queryText, q => new Lazy<Task<float[]>>(() => _inner.EmbedQueryAsync(q, CancellationToken.None))).Value;

        public Task<float[]> EmbedDocumentAsync(string documentEmbeddingInput, CancellationToken cancellationToken = default)
            => _inner.EmbedDocumentAsync(documentEmbeddingInput, cancellationToken);
    }
}
