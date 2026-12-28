namespace MyNote.Models;

public static class ExpansionModes
{
    public const string Auto = "auto";
    public const string Review = "review";
    public const string AiReview = Review;

    public const string Concept = "concept";
    public const string Example = "example";
    public const string Argument = "argument";
    public const string Practice = "practice";

    public const string LegacyExcerpt = "excerpt";
    public const string LegacyInsight = "insight";
    public const string LegacyHypothesis = "hypothesis";
    public const string LegacyProcedure = "procedure";

    public static readonly IReadOnlyList<string> Keys = new[]
    {
        Auto, Review
    };

    public static readonly IReadOnlyList<string> DisplayNames = new[]
    {
        "AI 扩写", "AI 审计"
    };

    public static string Normalize(string? mode)
    {
        string value = mode?.Trim() ?? string.Empty;
        return value switch
        {
            Review => Review,
            Auto => Auto,
            _ => Auto
        };
    }

    public static bool IsLegacy(string? mode)
        => mode is LegacyExcerpt or LegacyInsight or LegacyHypothesis or LegacyProcedure
            or Concept or Example or Argument or Practice;

    public static int GetIndex(string? mode)
        => Math.Max(0, Keys.ToList().IndexOf(Normalize(mode)));

    public static string FromIndex(int index)
        => index >= 0 && index < Keys.Count ? Keys[index] : Auto;

    public static string GetDisplayName(string? mode)
        => DisplayNames[GetIndex(mode)];

    public static bool IsReview(string? mode) => Normalize(mode) == Review;

    public static IReadOnlyList<string> GetPromptSuggestions(string? mode)
        => GetPromptSuggestionItems(mode).Select(item => item.Prompt).ToList();

    public static IReadOnlyList<string> GetPromptSuggestionLabels(string? mode)
        => GetPromptSuggestionItems(mode).Select(item => item.Label).ToList();

    public static IReadOnlyList<(string Label, string Prompt)> GetPromptSuggestionItems(string? mode)
        => Normalize(mode) == Review
            ? new (string, string)[]
            {
                ("检查逻辑", "重点检查前后矛盾、推理跳跃、因果混淆与结论超出前提的问题"),
                ("核对事实", "标出事实风险与待核实说法，区分明确问题与待核实项，不虚构来源"),
                ("检查结构", "检查重复冗余、标题与正文不匹配、内容归属错位与章节顺序粒度")
            }
            : new (string, string)[]
            {
                ("核心机制", "解释核心概念、作用机制与适用边界"),
                ("例子反例", "结合正例与反例说明如何应用和区分"),
                ("实践步骤", "整理成可执行步骤、前置条件与验收标准")
            };
}
