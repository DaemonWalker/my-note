namespace MyNote.Models;

public static class ExpansionModes
{
    public const string Auto = "auto";
    public const string Excerpt = "excerpt";
    public const string Insight = "insight";
    public const string Hypothesis = "hypothesis";
    public const string Procedure = "procedure";

    public static readonly IReadOnlyList<string> Keys = new[]
    {
        Auto, Excerpt, Insight, Hypothesis, Procedure
    };

    public static readonly IReadOnlyList<string> DisplayNames = new[]
    {
        "自动判断", "摘录消化", "感悟深化", "假设验证", "步骤固化"
    };

    public static string Normalize(string? mode)
        => !string.IsNullOrEmpty(mode) && Keys.Contains(mode, StringComparer.Ordinal) ? mode : Auto;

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
            Excerpt => new (string, string)[]
            {
                ("概念边界", "讲清核心概念和适用边界"),
                ("举例理解", "举两个具体例子帮助理解"),
                ("关联笔记", "找找和我已有笔记的关联或冲突")
            },
            Insight => new (string, string)[]
            {
                ("写深感悟", "用我自己的语气往下写，别总结升华"),
                ("找反例", "帮我找找这个想法在什么情况下不成立"),
                ("对照笔记", "联系我的旧笔记看看哪里呼应、哪里矛盾")
            },
            Hypothesis => new (string, string)[]
            {
                ("拆假设", "找出最脆弱的隐含假设"),
                ("最小验证", "设计一个一周内能完成的最小验证实验"),
                ("找反例", "找找这个方法在什么条件下会失效")
            },
            Procedure => new (string, string)[]
            {
                ("补坑验收", "补全每步的预期现象和常见坑"),
                ("整理SOP", "整理成带前置条件和验收点的 SOP"),
                ("列清单", "生成一份可勾选的 Checklist")
            },
            _ => new (string, string)[]
            {
                ("核心边界", "解释核心概念、适用边界并举例"),
                ("语气续写", "用我的语气往下写，别总结升华"),
                ("假设验证", "拆解隐含假设并设计最小验证实验")
            }
        };
}
