using System.Globalization;
using System.Text;
using Microsoft.ML.Tokenizers;

namespace MyNote.Services;

internal sealed class HfBertNormalizer : Normalizer
{
    private readonly bool _cleanText;
    private readonly bool _handleChineseChars;
    private readonly bool _stripAccents;
    private readonly bool _lowercase;

    public HfBertNormalizer(bool cleanText, bool handleChineseChars, bool stripAccents, bool lowercase)
    {
        _cleanText = cleanText;
        _handleChineseChars = handleChineseChars;
        _stripAccents = stripAccents;
        _lowercase = lowercase;
    }

    public override string Normalize(string original) => Normalize((ReadOnlySpan<char>)original);

    public override string Normalize(ReadOnlySpan<char> original)
    {
        if (original.IsEmpty)
        {
            return string.Empty;
        }

        string source = original.ToString();
        var buffer = new StringBuilder(original.Length + 32);
        for (int i = 0; i < original.Length; i++)
        {
            char c = original[i];
            int codePoint = c;
            int charCount = 1;
            if (char.IsHighSurrogate(c) && i + 1 < original.Length && char.IsLowSurrogate(original[i + 1]))
            {
                codePoint = char.ConvertToUtf32(c, original[i + 1]);
                charCount = 2;
            }

            if (char.IsSurrogate(c) && charCount == 1)
            {
                i += charCount - 1;
                continue;
            }

            if (_cleanText)
            {
                bool isTabLfCr = codePoint is 0x09 or 0x0A or 0x0D;
                UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(source, i);
                bool isOther = category is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse;

                if (codePoint == 0 || codePoint == 0xFFFD || (isOther && !isTabLfCr))
                {
                    i += charCount - 1;
                    continue;
                }

                bool isWhite = isTabLfCr || char.IsWhiteSpace(c);
                if (isWhite)
                {
                    buffer.Append(' ');
                    i += charCount - 1;
                    continue;
                }
            }

            if (_handleChineseChars && IsHfChineseChar(codePoint))
            {
                buffer.Append(' ');
                buffer.Append(c);
                if (charCount == 2)
                {
                    buffer.Append(original[i + 1]);
                }

                buffer.Append(' ');
                i += charCount - 1;
                continue;
            }

            buffer.Append(c);
            if (charCount == 2)
            {
                buffer.Append(original[i + 1]);
            }

            i += charCount - 1;
        }

        string result = buffer.ToString();
        if (_stripAccents)
        {
            string formD = result.Normalize(NormalizationForm.FormD);
            var stripped = new StringBuilder(formD.Length);
            foreach (char ch in formD)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch.ToString(), 0) != UnicodeCategory.NonSpacingMark)
                {
                    stripped.Append(ch);
                }
            }

            result = stripped.ToString();
        }

        if (_lowercase)
        {
            result = result.ToLowerInvariant();
        }

        return result;
    }

    private static bool IsHfChineseChar(int codePoint)
    {
        return (codePoint >= 0x4E00 && codePoint <= 0x9FFF)
            || (codePoint >= 0x3400 && codePoint <= 0x4DBF)
            || (codePoint >= 0x20000 && codePoint <= 0x2A6DF)
            || (codePoint >= 0x2A700 && codePoint <= 0x2B73F)
            || (codePoint >= 0x2B740 && codePoint <= 0x2B81F)
            || (codePoint >= 0x2B920 && codePoint <= 0x2CEAF)
            || (codePoint >= 0xF900 && codePoint <= 0xFAFF)
            || (codePoint >= 0x2F800 && codePoint <= 0x2FA1F);
    }
}

internal sealed class HfBertPreTokenizer : PreTokenizer
{
    public override IEnumerable<(int Offset, int Length)> PreTokenize(string text)
        => ComputeSpans(text ?? string.Empty);

    public override IEnumerable<(int Offset, int Length)> PreTokenize(ReadOnlySpan<char> text)
        => ComputeSpans(text.ToString());

    private static List<(int Offset, int Length)> ComputeSpans(string text)
    {
        var spans = new List<(int Offset, int Length)>();
        int i = 0;

        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text, i))
            {
                i += CharWidth(text, i);
                continue;
            }

            int cp = CodePointAt(text, i, out int width);
            if (IsBertPunctuation(cp, text, i))
            {
                spans.Add((i, width));
                i += width;
                continue;
            }

            int start = i;
            i += width;
            while (i < text.Length && !char.IsWhiteSpace(text, i))
            {
                int innerCp = CodePointAt(text, i, out int innerWidth);
                if (IsBertPunctuation(innerCp, text, i))
                {
                    break;
                }

                i += innerWidth;
            }

            spans.Add((start, i - start));
        }

        return spans;
    }

    private static int CharWidth(string text, int index)
    {
        char c = text[index];
        return char.IsHighSurrogate(c) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;
    }

    private static int CodePointAt(string text, int index, out int width)
    {
        width = CharWidth(text, index);
        return width == 2 ? char.ConvertToUtf32(text[index], text[index + 1]) : text[index];
    }

    private static bool IsBertPunctuation(int codePoint, string text, int index)
    {
        if (codePoint < 128)
        {
            char c = (char)codePoint;
            return (c >= '!' && c <= '/') || (c >= ':' && c <= '@') || (c >= '[' && c <= '`') || (c >= '{' && c <= '~');
        }

        UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(text, index);
        return category is UnicodeCategory.ConnectorPunctuation
            or UnicodeCategory.DashPunctuation
            or UnicodeCategory.OpenPunctuation
            or UnicodeCategory.ClosePunctuation
            or UnicodeCategory.InitialQuotePunctuation
            or UnicodeCategory.FinalQuotePunctuation
            or UnicodeCategory.OtherPunctuation;
    }
}
