using System.Text.RegularExpressions;
using MyNote.Models;

namespace MyNote.Services;

public static class ExpansionReviewer
{
    public static readonly IReadOnlyList<string> Dimensions = new[]
    {
        "意图符合", "原意", "准确", "完整", "逻辑", "重复", "范围", "术语", "来源", "口吻"
    };

    private static readonly Regex MetaNarrationRegex = new(
        "原笔记(?:认为|指出|提到|写到|提出|中说|里)|原文(?:认为|指出|提到|写到|里说)|作者(?:提到|认为|指出)|本文将扩写|改写后(?:的)?(?:正文|版本|文本|内容)|参考[^，。\\n]{0,10}笔记可知|根据参考(?:资料|笔记|文献)",
        RegexOptions.Compiled);

    public static ExpansionReviewState Review(
        ExpansionSpec spec,
        string draft,
        ExpansionPlan? plan = null,
        ExpansionOutline? outline = null,
        ExpansionReviewState? modelReview = null,
        int iteration = 1,
        int maxIterations = 2)
    {
        var result = modelReview?.Clone() ?? new ExpansionReviewState { Score = 90 };
        result.Iteration = iteration;
        result.MaxIterations = Math.Clamp(maxIterations, 1, 3);
        result.Issues ??= new List<ExpansionReviewIssue>();

        if (string.IsNullOrWhiteSpace(draft))
        {
            result.Issues.Add(new ExpansionReviewIssue
            {
                Severity = ExpansionReviewSeverities.Blocker,
                Dimension = "完整",
                Description = "草稿为空，无法交付扩写结果。",
                Action = ExpansionReviewActions.Replan
            });
        }

        if (Regex.IsMatch(draft, "已联网|联网搜索|搜索了互联网|网络检索显示|通过网页查询"))
        {
            result.Issues.Add(new ExpansionReviewIssue
            {
                Severity = ExpansionReviewSeverities.Blocker,
                Dimension = "准确",
                Description = "正文声称已联网或网络检索，但本工具只允许本地笔记检索。",
                Action = ExpansionReviewActions.LocalRevision
            });
        }

        if (draft.Length > 0 && spec.AllowResearch == false && draft.Contains("本地检索证明", StringComparison.Ordinal))
        {
            result.Issues.Add(new ExpansionReviewIssue
            {
                Severity = ExpansionReviewSeverities.Major,
                Dimension = "意图符合",
                Description = "用户不允许研究，但正文把结论归因于额外研究。",
                Action = ExpansionReviewActions.LocalRevision
            });
        }

        if (draft.Length > 0)
        {
            CheckTone(draft, spec, result);
        }

        if (plan != null && draft.Length > 0)
        {
            CheckFocusCoverage(spec, draft, plan, result);
            CheckRepetition(draft, result);
            ResolveTaskTargets(result, plan, outline);
        }

        result.Issues = result.Issues
            .GroupBy(i => $"{i.Severity}|{i.Dimension}|{i.Description}", StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        foreach (ExpansionReviewIssue issue in result.Issues) issue.Normalize();

        result.Score = ComputeScore(result.Issues);
        result.Passed = !result.Issues.Any(i => i.Severity is ExpansionReviewSeverities.Blocker or ExpansionReviewSeverities.Major);
        result.Normalize();
        return result;
    }

    public static int ComputeScore(IEnumerable<ExpansionReviewIssue> issues)
    {
        int score = 100;
        foreach (ExpansionReviewIssue issue in issues)
        {
            score -= issue.Severity switch
            {
                ExpansionReviewSeverities.Blocker => 40,
                ExpansionReviewSeverities.Major => 15,
                _ => 3
            };
        }
        return Math.Clamp(score, 0, 100);
    }

    public static bool ShouldUpgradeLightweight(ExpansionSpec spec, string sourceText, string draft)
    {
        if (string.IsNullOrWhiteSpace(draft)) return true;
        if (sourceText.Length >= 1200 && draft.Length < Math.Min(240, sourceText.Length / 12)) return true;

        MatchCollection matches = Regex.Matches(sourceText, @"(?:^|\n)\s*([1-9])[、.）)]\s*([^\n]{2,40})");
        if (matches.Count < 3) return false;
        int covered = matches.Cast<Match>().Count(m =>
        {
            string phrase = m.Groups[2].Value.Trim();
            string probe = phrase.Length >= 4 ? phrase[..4] : phrase;
            return draft.Contains(probe, StringComparison.Ordinal);
        });
        return covered < Math.Max(2, (int)Math.Ceiling(matches.Count * 0.6));
    }

    private static void CheckTone(string draft, ExpansionSpec spec, ExpansionReviewState result)
    {
        if (spec.Purpose.Contains("点评", StringComparison.Ordinal)
            || spec.Purpose.Contains("版本比较", StringComparison.Ordinal)
            || spec.Purpose.Contains("改写说明", StringComparison.Ordinal))
        {
            return;
        }

        List<string> hits = MetaNarrationRegex.Matches(draft)
            .Select(m => m.Value)
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToList();
        if (hits.Count == 0) return;

        result.Issues.Add(new ExpansionReviewIssue
        {
            Severity = ExpansionReviewSeverities.Major,
            Dimension = "口吻",
            Description = "正文出现元叙述或改写报告口吻（如 " + string.Join("、", hits) + "），应改为直接陈述知识的笔记正文口吻。",
            Action = ExpansionReviewActions.LocalRevision
        });
    }

    private static void CheckFocusCoverage(ExpansionSpec spec, string draft, ExpansionPlan plan, ExpansionReviewState result)
    {
        bool sectionExists = plan.Tasks.Any(t => t.Kind is not ("research" or "analysis" or "review" or "synthesis"));
        if (!sectionExists || draft.Length < 30) return;

        void RequireFocus(string focus, string pattern, string dimension, string description)
        {
            if (!spec.ContentFocus.Contains(focus, StringComparer.Ordinal) || Regex.IsMatch(draft, pattern)) return;
            var targetIds = plan.Tasks
                .Where(t => t.Kind == "section" && (t.Objective + t.ExpectedOutput).Length > 0)
                .Select(t => t.Id)
                .Take(2)
                .ToList();
            result.Issues.Add(new ExpansionReviewIssue
            {
                Severity = ExpansionReviewSeverities.Major,
                Dimension = dimension,
                Description = description,
                TaskIds = targetIds,
                Action = ExpansionReviewActions.LocalRevision
            });
        }

        RequireFocus(ExpansionFocusKeys.ExampleOrCounterexample, "示例|例子|比如|例如|反例|```", "完整", "Spec 要求示例或反例，但草稿缺少可辨认的例证内容。");
        RequireFocus(ExpansionFocusKeys.Boundary, "边界|适用|条件|限制|前提|失效", "范围", "Spec 要求边界或前提，但草稿未明确说明适用边界与限制。");
        RequireFocus(ExpansionFocusKeys.Practice, "步骤|前置|操作|验收|实践", "完整", "Spec 要求实践整理，但草稿缺少步骤、前置条件或验收信息。");
    }

    private static void CheckRepetition(string draft, ExpansionReviewState result)
    {
        var paragraphs = draft.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p.Length >= 60)
            .GroupBy(p => p, StringComparer.Ordinal)
            .Where(g => g.Count() >= 2)
            .ToList();
        if (paragraphs.Count > 0)
        {
            result.Issues.Add(new ExpansionReviewIssue
            {
                Severity = ExpansionReviewSeverities.Minor,
                Dimension = "重复",
                Description = "正文中存在完全重复的长段落，建议合并并保留信息密度。",
                Action = ExpansionReviewActions.LocalRevision
            });
        }
    }

    private static void ResolveTaskTargets(ExpansionReviewState review, ExpansionPlan plan, ExpansionOutline? outline)
    {
        foreach (ExpansionReviewIssue issue in review.Issues)
        {
            issue.TaskIds = issue.TaskIds.Where(id => plan.FindTask(id) != null).ToList();
            if (issue.TaskIds.Count == 0 && !string.IsNullOrWhiteSpace(issue.SectionId) && outline != null)
            {
                ExpansionOutlineItem? section = outline.Items.FirstOrDefault(i =>
                    string.Equals(i.Id, issue.SectionId, StringComparison.Ordinal) || string.Equals(i.Heading, issue.SectionId, StringComparison.Ordinal));
                if (section != null) issue.TaskIds = section.TaskIds.Where(id => plan.FindTask(id) != null).ToList();
            }
        }
    }
}
