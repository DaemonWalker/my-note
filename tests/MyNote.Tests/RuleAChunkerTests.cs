using System.Security.Cryptography;
using System.Text;
using MyNote.Models;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class ChunkerEncoderFixture
{
    public BgeTextEncoder Encoder { get; } = new(TestModelPaths.ResolveModelDirectory());
    public RuleAChunker Chunker { get; }

    public ChunkerEncoderFixture()
    {
        Chunker = new RuleAChunker(Encoder);
    }

    public string Cjk(int count)
    {
        foreach (char c in "的文中一汉字学测")
        {
            string candidate = new(c, count);
            if (Encoder.CountTokens(candidate) == count)
            {
                return candidate;
            }
        }

        throw new InvalidOperationException("未找到单 Token 中文字符。");
    }
}

[Trait("Category", "RequiresModel")]
public sealed class RuleAChunkerTests : IClassFixture<ChunkerEncoderFixture>
{
    private readonly ChunkerEncoderFixture _fixture;

    public RuleAChunkerTests(ChunkerEncoderFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public void NoTitle_OnlyHeading_EmptyAndWhitespace_ProduceExpectedResults()
    {
        RuleAChunker chunker = _fixture.Chunker;

        Assert.Empty(chunker.Chunk("空", ""));
        Assert.Empty(chunker.Chunk("空白", "   \r\n\n \t\n"));
        Assert.Empty(chunker.Chunk("只有标题", "# 标题一\n\n## 标题二\n"));

        var chunks = chunker.Chunk("笔记标题", "第一段没有标题。\n第二行同段。");
        Assert.Single(chunks);
        Assert.Equal("", chunks[0].HeadingPath);
        Assert.Equal("笔记标题", chunks[0].EmbeddingPrefix);
        Assert.Equal($"笔记标题\n{chunks[0].Text}", chunks[0].EmbeddingInput);
        AssertExactOffsets("第一段没有标题。\n第二行同段。", chunks);
    }

    [Fact]
    public void HeadingHierarchy_SiblingReplace_AndLevelJumpBack_Work()
    {
        const string md =
            "开头正文\n# 第一章\n正文A\n## 基本概念\n正文B\n### 细节\n正文C\n## 应用\n正文D\n# 第二章\n正文E\n### 跨级小节\n正文F";
        var chunks = _fixture.Chunker.Chunk("我的笔记", md);

        string[] expectedPaths = ["", "第一章", "第一章 > 基本概念", "第一章 > 基本概念 > 细节", "第一章 > 应用", "第二章", "第二章 > 跨级小节"];
        Assert.Equal(7, chunks.Count);
        Assert.Equal(expectedPaths, chunks.Select(c => c.HeadingPath).ToArray());
        Assert.DoesNotContain("我的笔记", string.Join("|", chunks.Select(c => c.HeadingPath)));
        AssertExactOffsets(md, chunks);
    }

    [Fact]
    public void HeadingAdjacentWithoutBlankLines_IsStrippedFromBodyAndOffsets()
    {
        const string md = "正文第一段没有空行\n# 标题甲\n正文第二段紧挨标题\n## 标题乙\n正文第三段";
        var chunks = _fixture.Chunker.Chunk("相邻标题笔记", md);

        Assert.Equal(3, chunks.Count);
        Assert.Equal("正文第一段没有空行", chunks[0].Text);
        Assert.Equal("正文第二段紧挨标题", chunks[1].Text);
        Assert.Equal("正文第三段", chunks[2].Text);
        Assert.Equal(["", "标题甲", "标题甲 > 标题乙"], chunks.Select(c => c.HeadingPath).ToArray());
        Assert.DoesNotContain("标题甲", chunks[1].Text);
        AssertExactOffsets(md, chunks);
    }

    [Fact]
    public void CodeFence_HashLinesInsideFence_DoNotChangeHeadingPath()
    {
        const string md = "# 代码章节\n\n````csharp\n# 这不是 Markdown 标题\n### 代码井号\nint x = 1;\n````\n\n围栏外正文\n\n~~~\n# 波浪围栏内也不算\n~~~\n\n## 真二级\n小节正文";
        var chunks = _fixture.Chunker.Chunk("围栏测试", md);

        Assert.Equal(2, chunks.Count);
        Assert.Equal("代码章节", chunks[0].HeadingPath);
        Assert.Equal("代码章节 > 真二级", chunks[1].HeadingPath);
        Assert.Contains("# 这不是 Markdown 标题", chunks[0].Text);
        Assert.Contains("### 代码井号", chunks[0].Text);
        Assert.Contains("围栏外正文", chunks[0].Text);
        Assert.Contains("# 波浪围栏内也不算", chunks[0].Text);
        Assert.Equal("小节正文", chunks[1].Text);
        AssertExactOffsets(md, chunks);
    }

    [Fact]
    public void ShortParagraphs_MergeUntil80_RejectMergeAbove350_StopExactlyAt80()
    {
        RuleAChunker chunker = _fixture.Chunker;

        string p1 = _fixture.Cjk(30);
        string p2 = _fixture.Cjk(30);
        string p3 = _fixture.Cjk(30);
        string doc1 = $"{p1}\n\n{p2}\n\n{p3}";
        var merged = chunker.Chunk("合并", doc1);
        Assert.Single(merged);
        Assert.Equal(doc1, merged[0].Text);
        Assert.True(_fixture.Encoder.CountTokens(merged[0].Text) >= 80);

        string a = _fixture.Cjk(60);
        string b = _fixture.Cjk(300);
        var rejected = chunker.Chunk("拒绝合并", $"{a}\n\n{b}");
        Assert.Equal(2, rejected.Count);
        Assert.Equal(a, rejected[0].Text);
        Assert.Equal(b, rejected[1].Text);
        AssertExactOffsets($"{a}\n\n{b}", rejected);

        string x = _fixture.Cjk(40);
        string y = _fixture.Cjk(40);
        string z = _fixture.Cjk(100);
        var exact80 = chunker.Chunk("刚好80", $"{x}\n\n{y}\n\n{z}");
        Assert.Equal(2, exact80.Count);
        Assert.Equal(80, _fixture.Encoder.CountTokens(exact80[0].Text));
        Assert.Equal($"{x}\n\n{y}", exact80[0].Text);
    }

    [Fact]
    public void AdjacentSections_EvenBothShort_NeverMerge()
    {
        const string md = "# 第一节\n短段一。\n\n# 第二节\n短段二。";
        var chunks = _fixture.Chunker.Chunk("小节独立", md);
        Assert.Equal(2, chunks.Count);
        Assert.Equal("第一节", chunks[0].HeadingPath);
        Assert.Equal("第二节", chunks[1].HeadingPath);
        Assert.Equal("短段一。", chunks[0].Text);
        Assert.Equal("短段二。", chunks[1].Text);
        AssertExactOffsets(md, chunks);
    }

    [Fact]
    public void OverlongWithPunctuationAndLists_SplitsAtNaturalBoundaries_ZeroOverlap()
    {
        string unit = _fixture.Cjk(28) + "。";
        string longSentences = string.Join("", Enumerable.Repeat(unit, 30));
        var sentenceChunks = _fixture.Chunker.Chunk("长句", longSentences);

        Assert.True(sentenceChunks.Count >= 2);
        foreach (NoteChunk c in sentenceChunks)
        {
            Assert.True(_fixture.Encoder.CountTokens(c.Text) <= 450);
            Assert.EndsWith("。", c.Text);
        }

        Assert.Equal(longSentences, string.Concat(sentenceChunks.Select(c => c.Text)));
        AssertExactOffsets(longSentences, sentenceChunks);
        AssertNoOverlap(sentenceChunks);

        string listItem = "- " + _fixture.Cjk(60) + "\n";
        string listDoc = string.Join("", Enumerable.Repeat(listItem, 20)).TrimEnd('\n');
        var listChunks = _fixture.Chunker.Chunk("列表", listDoc);
        Assert.True(listChunks.Count >= 2);
        Assert.All(listChunks, c => Assert.True(_fixture.Encoder.CountTokens(c.Text) <= 450));
        Assert.Equal(StripWhitespace(listDoc), StripWhitespace(string.Concat(listChunks.Select(c => c.Text))));
        AssertExactOffsets(listDoc, listChunks);
        AssertNoOverlap(listChunks);
    }

    [Fact]
    public void OverlongWithoutPunctuation_Uses450TokenHardCutWithCharsConsumed()
    {
        string hardText = _fixture.Cjk(1300);
        var chunks = _fixture.Chunker.Chunk("硬截断", hardText);

        Assert.Equal(3, chunks.Count);
        Assert.Equal(450, _fixture.Encoder.CountTokens(chunks[0].Text));
        Assert.Equal(450, _fixture.Encoder.CountTokens(chunks[1].Text));
        Assert.Equal(400, _fixture.Encoder.CountTokens(chunks[2].Text));
        Assert.Equal(hardText, string.Concat(chunks.Select(c => c.Text)));
        AssertExactOffsets(hardText, chunks);
        AssertNoOverlap(chunks);
    }

    [Fact]
    public void Prefix50Body450AndTotal512_AreAllWithinLimits_AfterReencoding()
    {
        string longTitle = _fixture.Cjk(120);
        string h1 = _fixture.Cjk(80);
        string h2 = _fixture.Cjk(80);
        string body = _fixture.Cjk(440);
        string md = $"# {h1}\n\n## {h2}\n\n{body}";

        var chunks = _fixture.Chunker.Chunk(longTitle, md);
        NoteChunk chunk = Assert.Single(chunks);

        Assert.Equal($"{h1} > {h2}", chunk.HeadingPath);
        Assert.True(_fixture.Encoder.CountTokens(chunk.EmbeddingPrefix) <= 50);
        int prefixLengthInInput = chunk.EmbeddingInput.Length - chunk.Text.Length - 1;
        string recoveredPrefix = chunk.EmbeddingInput.Substring(0, prefixLengthInInput);
        Assert.Equal(chunk.EmbeddingPrefix, recoveredPrefix);
        Assert.True(_fixture.Encoder.CountTokens(recoveredPrefix) <= 50,
            "重新编码 EmbeddingInput 中截取出的前缀必须 <=50 Token");
        Assert.True(_fixture.Encoder.CountTokens(chunk.Text) <= 450);
        Assert.True(_fixture.Encoder.CountTokens(chunk.EmbeddingInput) <= 510);

        BgeModelInput modelInput = _fixture.Chunker.BuildChunkModelInput(chunk);
        Assert.True(modelInput.Length <= 512);
        Assert.Equal((long)_fixture.Encoder.ClsTokenId, modelInput.InputIds[0]);
        Assert.Equal((long)_fixture.Encoder.SepTokenId, modelInput.InputIds[^1]);
        Assert.All(modelInput.AttentionMask, m => Assert.Equal(1L, m));
        Assert.All(modelInput.TokenTypeIds, t => Assert.Equal(0L, t));
        AssertExactOffsets(md, chunks);
    }

    [Fact]
    public void MixedChineseEnglishCodeAndCombiningChars_ExactTokenCounts()
    {
        string mixed = string.Join(" ", Enumerable.Repeat(
            "BertTokenizer HTTPAPI 混排 List<string> x = arr.Where(i => i > 0) ?? null；组合 e\u0301 与 Café 😀。", 60));
        var chunks = _fixture.Chunker.Chunk("混排代码", mixed);

        Assert.True(chunks.Count >= 2);
        Assert.All(chunks, c =>
        {
            Assert.True(_fixture.Encoder.CountTokens(c.Text) <= 450);
            Assert.Equal(c.Text, mixed.Substring(c.StartOffset, c.EndOffset - c.StartOffset));
        });
        AssertNoOverlap(chunks);
        Assert.Equal(
            StripWhitespace(mixed),
            StripWhitespace(string.Concat(chunks.Select(c => c.Text))));
    }

    [Fact]
    public void HashDependsOnlyOnOriginalText_NotTitleHeadingOrPrefix()
    {
        string body = _fixture.Cjk(25) + "正文原文保持一致。";
        var c1 = Assert.Single(_fixture.Chunker.Chunk("文件名甲", $"# 标题A\n\n{body}"));
        var c2 = Assert.Single(_fixture.Chunker.Chunk("文件名乙", $"# 标题B\n\n{body}"));

        Assert.Equal(body, c1.Text);
        Assert.Equal(c1.Text, c2.Text);
        Assert.Equal(c1.ContentHash, c2.ContentHash);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body))).ToLowerInvariant(),
            c1.ContentHash);
        Assert.NotEqual(c1.EmbeddingInput, c2.EmbeddingInput);
        Assert.NotEqual(c1.HeadingPath, c2.HeadingPath);

        string groupDoc = $"{_fixture.Cjk(20)}\n\n{_fixture.Cjk(20)}";
        var merged = Assert.Single(_fixture.Chunker.Chunk("组哈希", groupDoc));
        Assert.Equal(groupDoc, merged.Text);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(groupDoc))).ToLowerInvariant(),
            merged.ContentHash);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void CrlfAndLf_PreserveExactSubstringsAndOffsets(string newline)
    {
        string md = string.Join(newline,
        [
            "# 第一章", "第一段无空行测试", "", "## 二级标题", "第二段第一行", "第二段第二行",
            "```", "# 围栏注释", "```", "# 末尾标题", "末尾正文"
        ]);

        var chunks = _fixture.Chunker.Chunk("换行测试", md);
        Assert.Equal(3, chunks.Count);
        AssertExactOffsets(md, chunks);
        AssertNoOverlap(chunks);
        Assert.Equal("第一段无空行测试", chunks[0].Text);
        Assert.Equal("第一章", chunks[0].HeadingPath);
        Assert.Equal("第一章 > 二级标题", chunks[1].HeadingPath);
        Assert.Contains("第二段第一行", chunks[1].Text);
        Assert.Contains("# 围栏注释", chunks[1].Text);
        Assert.DoesNotContain("## 二级标题", chunks[1].Text);
        Assert.Equal("末尾正文", chunks[2].Text);
        Assert.Equal("末尾标题", chunks[2].HeadingPath);
    }

    private static void AssertExactOffsets(string document, IReadOnlyList<NoteChunk> chunks)
    {
        foreach (NoteChunk chunk in chunks)
        {
            Assert.True(chunk.StartOffset >= 0 && chunk.EndOffset <= document.Length && chunk.StartOffset < chunk.EndOffset);
            Assert.Equal(chunk.Text, document.Substring(chunk.StartOffset, chunk.EndOffset - chunk.StartOffset));
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chunk.Text))).ToLowerInvariant(),
                chunk.ContentHash);
            Assert.False(string.IsNullOrWhiteSpace(chunk.Text));
        }
    }

    private static void AssertNoOverlap(IReadOnlyList<NoteChunk> chunks)
    {
        for (int i = 1; i < chunks.Count; i++)
        {
            Assert.True(chunks[i - 1].EndOffset <= chunks[i].StartOffset,
                $"片段 {i - 1} 结束偏移 {chunks[i - 1].EndOffset} 大于片段 {i} 起始偏移 {chunks[i].StartOffset}，存在重叠。");
        }
    }

    private static string StripWhitespace(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));
}
