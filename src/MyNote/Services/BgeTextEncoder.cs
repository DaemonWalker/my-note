using System.Text.Json;
using Microsoft.ML.Tokenizers;

namespace MyNote.Services;

public sealed record BgeModelInput(
    long[] InputIds,
    long[] AttentionMask,
    long[] TokenTypeIds)
{
    public int Length => InputIds.Length;
}

public sealed class BgeTextEncoder
{
    public const string QueryInstructionPrefix = "为这个句子生成表示以用于检索相关文章：";
    public const int MaxSequenceLength = 512;

    private readonly BertTokenizer _tokenizer;

    public BgeTextEncoder(string modelDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        string vocabPath = Path.Combine(modelDirectory, "vocab.txt");
        string tokenizerConfigPath = Path.Combine(modelDirectory, "tokenizer_config.json");
        if (!File.Exists(vocabPath))
        {
            throw new FileNotFoundException($"未找到 BGE 词表文件：{vocabPath}");
        }

        if (!File.Exists(tokenizerConfigPath))
        {
            throw new FileNotFoundException($"未找到 tokenizer_config.json：{tokenizerConfigPath}");
        }

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(tokenizerConfigPath));
        JsonElement root = doc.RootElement;

        bool doLowerCase = ReadBool(root, "do_lower_case", false);
        bool doBasicTokenize = ReadBool(root, "do_basic_tokenize", true);
        bool tokenizeChineseChars = ReadBool(root, "tokenize_chinese_chars", true);
        bool cleanText = ReadBool(root, "clean_text", true);
        string clsToken = ReadTokenString(root, "cls_token", "[CLS]");
        string sepToken = ReadTokenString(root, "sep_token", "[SEP]");
        string unkToken = ReadTokenString(root, "unk_token", "[UNK]");
        string padToken = ReadTokenString(root, "pad_token", "[PAD]");
        string maskToken = ReadTokenString(root, "mask_token", "[MASK]");
        bool stripAccents = root.TryGetProperty("strip_accents", out JsonElement stripElement)
            && stripElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? stripElement.GetBoolean()
                : doLowerCase;

        var options = new BertOptions
        {
            LowerCaseBeforeTokenization = doLowerCase,
            ApplyBasicTokenization = doBasicTokenize,
            IndividuallyTokenizeCjk = tokenizeChineseChars,
            RemoveNonSpacingMarks = stripAccents,
            SplitOnSpecialTokens = true,
            ClassificationToken = clsToken,
            SeparatorToken = sepToken,
            UnknownToken = unkToken,
            PaddingToken = padToken,
            MaskingToken = maskToken,
            ContinuingSubwordPrefix = "##",
            MaxInputCharsPerWord = 100,
            Normalizer = new HfBertNormalizer(cleanText, tokenizeChineseChars, stripAccents, doLowerCase),
            PreTokenizer = doBasicTokenize ? new HfBertPreTokenizer() : null
        };

        _tokenizer = BertTokenizer.Create(vocabPath, options);

        if (_tokenizer.LowerCaseBeforeTokenization != doLowerCase
            || _tokenizer.ApplyBasicTokenization != doBasicTokenize
            || _tokenizer.IndividuallyTokenizeCjk != tokenizeChineseChars
            || _tokenizer.RemoveNonSpacingMarks != stripAccents
            || _tokenizer.ClassificationToken != clsToken
            || _tokenizer.SeparatorToken != sepToken
            || _tokenizer.UnknownToken != unkToken
            || _tokenizer.PaddingToken != padToken)
        {
            throw new InvalidDataException("BertTokenizer 初始化后的选项与 tokenizer_config.json 核对不一致。");
        }

        var vocabIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        int lineNo = 0;
        foreach (string line in File.ReadLines(vocabPath, System.Text.Encoding.UTF8))
        {
            if (!vocabIndex.ContainsKey(line))
            {
                vocabIndex[line] = lineNo;
            }

            lineNo++;
        }

        ClsTokenId = _tokenizer.ClassificationTokenId;
        SepTokenId = _tokenizer.SeparatorTokenId;
        UnkTokenId = _tokenizer.UnknownTokenId;
        PadTokenId = _tokenizer.PaddingTokenId;

        if (ClsTokenId != vocabIndex[clsToken] || SepTokenId != vocabIndex[sepToken]
            || UnkTokenId != vocabIndex[unkToken] || PadTokenId != vocabIndex[padToken])
        {
            throw new InvalidDataException("BertTokenizer 特殊 Token ID 与 vocab.txt 行号不一致。");
        }

        LowerCaseBeforeTokenization = _tokenizer.LowerCaseBeforeTokenization;
        ApplyBasicTokenization = _tokenizer.ApplyBasicTokenization;
        IndividuallyTokenizeCjk = _tokenizer.IndividuallyTokenizeCjk;
        RemoveNonSpacingMarks = _tokenizer.RemoveNonSpacingMarks;
        EffectiveStripAccents = stripAccents;
    }

    public int ClsTokenId { get; }
    public int SepTokenId { get; }
    public int UnkTokenId { get; }
    public int PadTokenId { get; }
    public bool LowerCaseBeforeTokenization { get; }
    public bool ApplyBasicTokenization { get; }
    public bool IndividuallyTokenizeCjk { get; }
    public bool RemoveNonSpacingMarks { get; }
    public bool EffectiveStripAccents { get; }

    public IReadOnlyList<int> EncodeContentIds(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return _tokenizer.EncodeToIds(
            text,
            addSpecialTokens: false,
            considerPreTokenization: true,
            considerNormalization: true).ToArray();
    }

    public int CountTokens(string text) => EncodeContentIds(text).Count;

    public BgeModelInput BuildFinalInput(string text, int maxSequenceLength = MaxSequenceLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (maxSequenceLength < 3)
        {
            throw new ArgumentOutOfRangeException(nameof(maxSequenceLength), "最大长度至少为 3。");
        }

        IReadOnlyList<int> contentIds = EncodeContentIds(text);
        int take = Math.Min(contentIds.Count, maxSequenceLength - 2);
        int total = take + 2;

        var inputIds = new long[total];
        var attentionMask = new long[total];
        var tokenTypeIds = new long[total];
        inputIds[0] = ClsTokenId;
        for (int i = 0; i < take; i++)
        {
            inputIds[i + 1] = contentIds[i];
        }

        inputIds[total - 1] = SepTokenId;
        Array.Fill(attentionMask, 1L);
        return new BgeModelInput(inputIds, attentionMask, tokenTypeIds);
    }

    public BgeModelInput EncodeDocument(string text)
        => BuildFinalInput(text, MaxSequenceLength);

    public BgeModelInput EncodeQuery(string text)
        => BuildFinalInput(QueryInstructionPrefix + text, MaxSequenceLength);

    public string TruncateToTokenCount(string text, int maxTokens, out int charsConsumed)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrEmpty(text) || maxTokens <= 0)
        {
            charsConsumed = 0;
            return string.Empty;
        }

        IReadOnlyList<int> initialIds = _tokenizer.EncodeToIds(
            text,
            maxTokenCount: maxTokens,
            addSpecialTokens: false,
            normalizedText: out _,
            charsConsumed: out int normalizedCharsConsumed,
            considerPreTokenization: true,
            considerNormalization: true);
        _ = initialIds;

        bool Fits(int length)
        {
            if (length <= 0)
            {
                return true;
            }

            int end = length;
            if (end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
            {
                end--;
            }

            return CountTokens(text[..end]) <= maxTokens;
        }

        int upper = Math.Min(text.Length, Math.Max(1, normalizedCharsConsumed));
        int lo = 0;
        int hi = upper;

        if (Fits(hi))
        {
            lo = hi;
            while (lo < text.Length)
            {
                int next = Math.Min(text.Length, lo + Math.Max(32, upper));
                if (!Fits(next))
                {
                    hi = next;
                    break;
                }

                lo = next;
                hi = next;
            }
        }

        while (lo < hi)
        {
            int mid = lo + (hi - lo + 1) / 2;
            if (Fits(mid))
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        int best = lo;
        while (best < text.Length && Fits(best + 1))
        {
            best++;
        }

        int adjusted = best;
        if (adjusted > 0 && adjusted < text.Length && char.IsHighSurrogate(text[adjusted - 1]) && char.IsLowSurrogate(text[adjusted]))
        {
            adjusted--;
        }

        if (adjusted > 0 && CountTokens(text[..adjusted]) <= maxTokens)
        {
            charsConsumed = adjusted;
            return text[..adjusted];
        }

        for (int probe = 1; probe <= Math.Min(text.Length, normalizedCharsConsumed + 64); probe++)
        {
            if (CountTokens(text[..probe]) >= 1 && CountTokens(text[..probe]) <= maxTokens)
            {
                charsConsumed = probe;
                return text[..probe];
            }
        }

        throw new InvalidOperationException($"无法按 {maxTokens} Token 从原字符串切出非空前缀（charsConsumed=0），已终止以防死循环。");
    }

    private static bool ReadBool(JsonElement root, string name, bool fallback)
    {
        return root.TryGetProperty(name, out JsonElement el)
            && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : fallback;
    }

    private static string ReadTokenString(JsonElement root, string name, string fallback)
    {
        if (!root.TryGetProperty(name, out JsonElement el))
        {
            return fallback;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            return el.GetString() ?? fallback;
        }

        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("content", out JsonElement content)
            && content.ValueKind == JsonValueKind.String)
        {
            return content.GetString() ?? fallback;
        }

        return fallback;
    }
}
