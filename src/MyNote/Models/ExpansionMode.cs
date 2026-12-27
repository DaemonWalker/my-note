namespace MyNote.Models;

public static class ExpansionModes
{
    public const string Auto = "auto";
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
        Auto, Concept, Example, Argument, Practice
    };

    public static readonly IReadOnlyList<string> DisplayNames = new[]
    {
        "自动判断", "解释概念", "补充示例", "梳理论证", "实践整理"
    };

    public static string Normalize(string? mode)
    {
        string value = mode?.Trim() ?? string.Empty;
        if (Keys.Contains(value, StringComparer.Ordinal))
        {
            return value;
        }

        return value switch
        {
            LegacyExcerpt => Concept,
            LegacyHypothesis => Argument,
            LegacyProcedure => Practice,
            LegacyInsight => Auto,
            _ => Auto
        };
    }

    public static bool IsLegacy(string? mode)
        => mode is LegacyExcerpt or LegacyInsight or LegacyHypothesis or LegacyProcedure;

    public static int GetIndex(string? mode)
        => Math.Max(0, Keys.ToList().IndexOf(Normalize(mode)));

    public static string FromIndex(int index)
        => index >= 0 && index < Keys.Count ? Keys[index] : Auto;

    public static string GetDisplayName(string? mode)
        => DisplayNames[GetIndex(mode)];

    public static IReadOnlyList<string> GetPromptSuggestions(string? mode)
        => GetPromptSuggestionItems(mode).Select(item => item.Prompt).ToList();

    public static IReadOnlyList<string> GetPromptSuggestionLabels(string? mode)
        => GetPromptSuggestionItems(mode).Select(item => item.Label).ToList();

    public static IReadOnlyList<(string Label, string Prompt)> GetPromptSuggestionItems(string? mode)
        => Normalize(mode) switch
        {
            Concept => new (string, string)[]
            {
                ("概念拆解", "拆解核心概念、定义、组成与关键术语"),
                ("边界对比", "说明适用边界、常见混淆与相邻概念区别"),
                ("检验理解", "用一个反例检验理解并指出容易误用的地方")
            },
            Example => new (string, string)[]
            {
                ("具体正例", "给两个贴近实际场景的具体示例并解释对应关系"),
                ("对照反例", "补充一个反例，说明它在哪一步不成立"),
                ("边界变化", "改变一个关键条件看示例结果如何变化")
            },
            Argument => new (string, string)[]
            {
                ("隐含前提", "找出核心主张背后的隐含前提并标明可信度"),
                ("推理链条", "补全从前提到结论缺失的逻辑推导步骤"),
                ("反方检验", "给出最强反例或失效条件并说明结论边界")
            },
            Practice => new (string, string)[]
            {
                ("步骤拆解", "按执行顺序拆解步骤、输入和预期结果"),
                ("前置与坑", "补齐前置条件、常见误区与失败排查方法"),
                ("验收清单", "整理可观察的验收标准和勾选检查清单")
            },
            _ => new (string, string)[]
            {
                ("核心机制", "解释核心概念、作用机制与适用边界"),
                ("例子反例", "结合正例与反例说明如何应用和区分"),
                ("实践步骤", "整理成可执行步骤、前置条件与验收标准")
            }
        };
}
