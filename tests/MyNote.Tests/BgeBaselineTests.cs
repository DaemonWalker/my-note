using System.Text.Json;
using System.Text.Json.Serialization;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class BgeEmbeddingFixture : IDisposable
{
    public string ModelDirectory { get; } = TestModelPaths.ResolveModelDirectory();
    public BgeTextEncoder Encoder { get; }
    public BgeEmbeddingService Embedder { get; }

    public BgeEmbeddingFixture()
    {
        ModelIntegrityReport report = ModelIntegrityChecker.CheckAsync(ModelDirectory, ModelManifest.BgeSmallZhV15)
            .GetAwaiter().GetResult();
        Assert.True(report.IsComplete, $"开发基准模型不完整（路径 {ModelDirectory}）：" +
            string.Join("；", report.InvalidFiles.Select(f => $"{f.LocalFileName}={f.StatusText}")));

        Encoder = new BgeTextEncoder(ModelDirectory);
        Embedder = new BgeEmbeddingService(ModelDirectory, encoder: Encoder);
    }

    public void Dispose() => Embedder.Dispose();
}

[Trait("Category", "RequiresModel")]
public sealed class BgeBaselineTests : IClassFixture<BgeEmbeddingFixture>
{
    private readonly BgeEmbeddingFixture _fixture;
    private readonly ITestOutputHelper _output;

    public BgeBaselineTests(BgeEmbeddingFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    [Fact]
    public void TokenizerAndOnnxConfig_MatchBaselineSummaryAndPinnedHashes()
    {
        BaselineDocument doc = LoadBaseline();
        BgeTextEncoder encoder = _fixture.Encoder;

        Assert.False(doc.TokenizerConfig.DoLowerCase);
        Assert.False(encoder.LowerCaseBeforeTokenization);
        Assert.True(encoder.ApplyBasicTokenization);
        Assert.True(encoder.IndividuallyTokenizeCjk);
        Assert.Null(doc.TokenizerConfig.StripAccentsConfig);
        Assert.False(doc.TokenizerConfig.EffectiveStripAccents);
        Assert.False(encoder.EffectiveStripAccents);
        Assert.False(encoder.RemoveNonSpacingMarks);
        Assert.Equal(101, encoder.ClsTokenId);
        Assert.Equal(102, encoder.SepTokenId);
        Assert.Equal(100, encoder.UnkTokenId);
        Assert.Equal(0, encoder.PadTokenId);
        Assert.Equal(512, doc.MaxLength);
        Assert.Equal("right", doc.TruncationDirection);
        Assert.Equal("69a0b846f4f116b5e6aabf9546ea6754d02264f3211a13a1bd69b31b8040749a", doc.ModelSha256);

        Assert.True(_fixture.Embedder.HasTokenTypeIds);
        Assert.Equal(512, _fixture.Embedder.HiddenSize);

        string? loadedNative = OnnxRuntimeNativeLoader.LoadedOnnxRuntimePath;
        Assert.NotNull(loadedNative);
        Assert.False(loadedNative!.StartsWith(Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase),
            $"不得使用 System32 旧版 onnxruntime.dll：{loadedNative}");
        _output.WriteLine($"Loaded ORT native: {loadedNative}");

        string fixturePath = TestModelPaths.ResolveFixturePath("bge_baseline.json");
        Assert.True(File.Exists(fixturePath));
    }

    [Fact]
    public void Baseline_AllCases_TokenIdsIdentical_AndCosineAbove999()
    {
        BaselineDocument doc = LoadBaseline();
        Assert.Equal(20, doc.BaseSentenceCount);
        Assert.Equal(40, doc.RegularCaseCount);
        Assert.Equal(6, doc.TruncationCaseCount);
        Assert.Equal(46, doc.CaseCount);
        Assert.Equal(46, doc.Cases.Count);

        var failures = new List<string>();
        double minCosine = double.MaxValue;
        string minCaseId = string.Empty;

        foreach (BaselineCase item in doc.Cases)
        {
            BgeModelInput input = item.IsQuery
                ? _fixture.Encoder.EncodeQuery(item.Text)
                : _fixture.Encoder.EncodeDocument(item.Text);
            BgeModelInput viaInputText = _fixture.Encoder.BuildFinalInput(item.InputText);

            var expectedIds = item.InputIds.Select(x => (long)x).ToArray();
            var expectedMask = item.AttentionMask.Select(x => (long)x).ToArray();
            var expectedType = item.TokenTypeIds.Select(x => (long)x).ToArray();

            if (!input.InputIds.SequenceEqual(expectedIds))
            {
                failures.Add($"[{item.Id}] input_ids 不一致：C# 长度 {input.Length}，Python 长度 {expectedIds.Length}");
            }

            if (!viaInputText.InputIds.SequenceEqual(expectedIds))
            {
                failures.Add($"[{item.Id}] 通过 inputText 编码与 Python input_ids 不一致");
            }

            if (!input.AttentionMask.SequenceEqual(expectedMask) || !input.TokenTypeIds.SequenceEqual(expectedType))
            {
                failures.Add($"[{item.Id}] attention_mask 或 token_type_ids 不一致");
            }

            if (!item.IsTruncationCase && input.Length >= 512)
            {
                failures.Add($"[{item.Id}] 常规用例总长 {input.Length} 未 <512");
            }

            if (item.IsTruncationCase && (item.ContentTokenCount <= 510 || input.Length != 512))
            {
                failures.Add($"[{item.Id}] 截断用例长度异常：正文 Token={item.ContentTokenCount}，最终={input.Length}");
            }

            float[] vector = item.IsQuery
                ? _fixture.Embedder.EncodeQuery(item.Text)
                : _fixture.Embedder.EncodeDocument(item.Text);
            double cosine = Cosine(vector, item.Vector);
            if (cosine < minCosine)
            {
                minCosine = cosine;
                minCaseId = item.Id;
            }

            if (cosine <= 0.999 || double.IsNaN(cosine))
            {
                string snippet = item.Text.Length > 40 ? item.Text[..40] : item.Text;
                failures.Add($"[{item.Id}] 余弦相似度 {cosine:F8} <= 0.999，句子={snippet}");
            }
        }

        string summary = $"[M1-BASELINE] 用例数={doc.Cases.Count}（常规 {doc.RegularCaseCount} + 截断 {doc.TruncationCaseCount}），" +
                         $"最小余弦={minCosine:R}（用例 {minCaseId}），Token ID 不一致或向量失败项={failures.Count}";
        _output.WriteLine(summary);
        Console.WriteLine(summary);

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.True(minCosine > 0.999);
    }

    [Fact]
    public void QueryPrefixBehavior_AndNoModelCopiedIntoBin_AreVerified()
    {
        const string text = "WAL 模式如何提升读写并发？";
        BgeModelInput query = _fixture.Encoder.EncodeQuery(text);
        BgeModelInput doc = _fixture.Encoder.EncodeDocument(text);

        Assert.NotEqual(doc.InputIds, query.InputIds);
        int prefixCount = _fixture.Encoder.CountTokens(BgeTextEncoder.QueryInstructionPrefix);
        Assert.Equal(doc.Length + prefixCount, query.Length);
        Assert.Equal((long)_fixture.Encoder.ClsTokenId, query.InputIds[0]);
        Assert.Equal((long)_fixture.Encoder.SepTokenId, query.InputIds[^1]);
        Assert.Equal((long)_fixture.Encoder.ClsTokenId, doc.InputIds[0]);
        Assert.Equal((long)_fixture.Encoder.SepTokenId, doc.InputIds[^1]);

        float[] qv1 = _fixture.Embedder.EncodeQuery(text);
        float[] qv2 = _fixture.Embedder.EncodeQuery(text);
        Assert.NotSame(qv1, qv2);
        Assert.True(Cosine(qv1, qv2) > 0.999999);

        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "model.onnx")),
            "禁止把 model.onnx 复制进测试 bin 输出目录");
    }

    [Fact]
    public void TruncateToTokenCount_ReturnsOriginalSliceWithinTokenBudget()
    {
        string sample = string.Concat(Enumerable.Repeat("SQLite 的 WAL 模式与 BertTokenizer 中文编码测试。", 50));
        string prefix = _fixture.Encoder.TruncateToTokenCount(sample, 50, out int charsConsumed);
        Assert.True(charsConsumed > 0);
        Assert.True(charsConsumed <= sample.Length);
        Assert.Equal(prefix, sample[..charsConsumed]);
        Assert.True(_fixture.Encoder.CountTokens(prefix) <= 50);
        Assert.True(_fixture.Encoder.CountTokens(prefix) >= 40);

        string prefix50 = _fixture.Encoder.TruncateToTokenCount(sample, 50, out _);
        Assert.True(_fixture.Encoder.CountTokens(prefix50 + "\n正文内容") >= _fixture.Encoder.CountTokens(prefix50));
    }

    private static BaselineDocument LoadBaseline()
    {
        string path = TestModelPaths.ResolveFixturePath("bge_baseline.json");
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return JsonSerializer.Deserialize<BaselineDocument>(File.ReadAllBytes(path), options)
            ?? throw new InvalidDataException("基准 JSON 反序列化为空。");
    }

    private static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length)
        {
            return 0;
        }

        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            na += (double)a[i] * a[i];
            nb += (double)b[i] * b[i];
        }

        return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    private sealed class BaselineDocument
    {
        public string ModelSha256 { get; set; } = string.Empty;
        public int MaxLength { get; set; }
        public string TruncationDirection { get; set; } = string.Empty;
        public BaselineTokenizerConfig TokenizerConfig { get; set; } = new();
        public int BaseSentenceCount { get; set; }
        public int RegularCaseCount { get; set; }
        public int TruncationCaseCount { get; set; }
        public int CaseCount { get; set; }
        public List<BaselineCase> Cases { get; set; } = new();
    }

    private sealed class BaselineTokenizerConfig
    {
        public bool DoLowerCase { get; set; }
        public object? StripAccentsConfig { get; set; }
        public bool EffectiveStripAccents { get; set; }
    }

    private sealed class BaselineCase
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public string InputText { get; set; } = string.Empty;
        public bool IsQuery { get; set; }
        public bool IsTruncationCase { get; set; }
        public int ContentTokenCount { get; set; }
        public List<int> InputIds { get; set; } = new();
        public List<int> AttentionMask { get; set; } = new();
        public List<int> TokenTypeIds { get; set; } = new();
        public float[] Vector { get; set; } = Array.Empty<float>();
    }
}
