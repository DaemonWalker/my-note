using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MyNote.Models;

namespace MyNote.Services;

public sealed record ExpansionClarificationOption(string Id, string Label, string Description, bool Recommended);

public sealed record ExpansionClarificationQuestion(
    string Id,
    string Question,
    IReadOnlyList<ExpansionClarificationOption> Options);

public sealed class ExpansionIntentAnalysis
{
    public required ExpansionSpec Spec { get; init; }
    public string ExecutionMode { get; init; } = ExpansionExecutionModes.Lightweight;
    public int ComplexityScore { get; init; }
    public List<ExpansionClarificationQuestion> MaterialAmbiguities { get; init; } = new();
}

public static class ExpansionIntentAnalyzer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly (string Focus, string[] Terms)[] FocusRules =
    {
        (ExpansionFocusKeys.ConceptExplanation, new[] { "概念", "是什么", "原理", "机制", "解释", "含义" }),
        (ExpansionFocusKeys.ExampleOrCounterexample, new[] { "示例", "例子", "举例", "反例", "实例", "例证" }),
        (ExpansionFocusKeys.LogicalDerivation, new[] { "逻辑", "推导", "论证", "推理", "因果", "证明", "论据" }),
        (ExpansionFocusKeys.Comparison, new[] { "对比", "比较", "区别", "异同", "优劣", "取舍" }),
        (ExpansionFocusKeys.Boundary, new[] { "边界", "适用条件", "限制", "失效", "适用范围", "前提" }),
        (ExpansionFocusKeys.Practice, new[] { "实践", "步骤", "操作", "sop", "流程", "落地", "清单", "指南" }),
        (ExpansionFocusKeys.Misconception, new[] { "误区", "常见坑", "常见错误", "误解", "踩坑", "避坑" }),
        (ExpansionFocusKeys.FactVerification, new[] { "核验", "核实", "查证", "事实", "真伪", "出处", "版本" })
    };

    public static ExpansionIntentAnalysis Analyze(
        string? sourceText,
        string? promptText,
        string? expansionMode = null,
        bool referenceNotesEnabled = true,
        ExpansionSpec? existingSpec = null,
        bool isFollowUp = false,
        string? routingSourceMaterial = null)
    {
        string mode = ExpansionModes.Normalize(expansionMode);
        string material = sourceText ?? string.Empty;
        string instruction = promptText?.Trim() ?? string.Empty;
        string signalText = instruction.Length > 0 ? instruction + "\n" + material : material;
        ExpansionSpec spec = existingSpec?.Clone() ?? new ExpansionSpec();
        bool followUpMerge = isFollowUp && existingSpec != null;

        string purpose = InferPurpose(mode, material, instruction, followUpMerge ? spec.Purpose : null);
        var focuses = followUpMerge ? new List<string>(spec.ContentFocus) : new List<string>();
        bool explicitFocus = false;
        foreach ((string focus, string[] terms) in FocusRules)
        {
            if (terms.Any(term => signalText.Contains(term, StringComparison.OrdinalIgnoreCase)))
            {
                AddFocus(focuses, focus);
                if (instruction.Length > 0) explicitFocus = true;
            }
        }
        AddDirectionFocus(mode, focuses);
        if (focuses.Count == 0) focuses.Add(ExpansionFocusKeys.ConceptExplanation);
        bool hasFocusSignal = explicitFocus || mode != ExpansionModes.Auto;

        string? audience = ExtractAudience(instruction.Length > 0 ? instruction : material);
        bool explicitAudience = audience != null;
        audience ??= followUpMerge && !string.IsNullOrWhiteSpace(spec.Audience) ? spec.Audience : DefaultAudience(material, instruction);

        string? depth = ExtractDepth(instruction.Length > 0 ? instruction : material);
        bool explicitDepth = depth != null;
        depth ??= followUpMerge ? spec.Depth : "standard";

        string? outputForm = ExtractOutputForm(instruction.Length > 0 ? instruction : material);
        bool explicitForm = outputForm != null;
        outputForm ??= followUpMerge ? spec.OutputForm : DefaultOutputForm(focuses);

        bool explicitNoResearch = Regex.IsMatch(signalText, "不要检索|不用参考|不要参考|仅凭原文|只根据原文|别查资料");
        bool allowResearch = referenceNotesEnabled && !explicitNoResearch;

        var assumptions = new List<string>();
        if (!hasFocusSignal)
        {
            assumptions.Add("未指定具体展开角度，按输入内容与通用技术笔记目标推断 contentFocus，可组合补充示例、推导或边界。");
        }
        if (!explicitAudience && audience.StartsWith("对主题", StringComparison.Ordinal))
        {
            assumptions.Add("未明确读者受众，暂按对主题有基础兴趣的读者处理，保留必要术语解释。");
        }
        if (!explicitDepth)
        {
            assumptions.Add(depth == "standard" ? "未指定篇幅或深度指标，按知识完整性选择标准深度，不以字数为目标。" : "沿用上一轮深度偏好。");
        }
        if (!explicitForm)
        {
            assumptions.Add("未指定输出形式，采用干净的 Markdown 正文，按内容组织自然段或小节。");
        }
        if (explicitNoResearch)
        {
            assumptions.Add("用户要求仅凭原文或不要参考资料，本次不开展额外本地研究，也不注入本地参考。");
        }

        bool explicitSignal = !string.IsNullOrWhiteSpace(instruction) && HasPurposeOrConstraintCue(instruction)
            || mode != ExpansionModes.Auto
            || explicitFocus || explicitAudience || explicitDepth || explicitForm;
        spec.Purpose = purpose;
        spec.ContentFocus = focuses.Take(8).ToList();
        spec.Audience = audience;
        spec.Depth = depth;
        spec.OutputForm = outputForm;
        spec.AllowResearch = allowResearch;
        spec.Source = followUpMerge && spec.Source == ExpansionSpecSources.Confirmed
            ? ExpansionSpecSources.Confirmed
            : explicitSignal ? ExpansionSpecSources.Explicit : ExpansionSpecSources.Inferred;
        spec.Assumptions = followUpMerge
            ? spec.Assumptions.Concat(assumptions).Distinct(StringComparer.Ordinal).ToList()
            : assumptions;
        spec.Normalize();

        int complexity = ComputeComplexityScore(material, signalText, spec);
        int sourceLength = (routingSourceMaterial ?? material).Length;
        string executionMode = RouteExecutionMode(instruction, complexity, sourceLength);
        List<ExpansionClarificationQuestion> ambiguities = FindMaterialAmbiguities(signalText);

        return new ExpansionIntentAnalysis
        {
            Spec = spec,
            ExecutionMode = executionMode,
            ComplexityScore = complexity,
            MaterialAmbiguities = ambiguities
        };
    }

    private static string InferPurpose(string mode, string material, string instruction, string? previousPurpose)
    {
        if (!string.IsNullOrWhiteSpace(instruction) && HasPurposeOrConstraintCue(instruction))
        {
            string compact = Regex.Replace(instruction, @"\s+", " ").Trim();
            return compact.Length <= 180 ? compact : compact[..180];
        }
        if (!string.IsNullOrWhiteSpace(previousPurpose)) return previousPurpose;

        string fallback = mode switch
        {
            ExpansionModes.Concept => "解释输入中的核心概念、作用机制与适用边界，使读者形成准确可迁移的理解",
            ExpansionModes.Example => "通过具体正例与反例阐明输入内容如何应用、何时失效",
            ExpansionModes.Argument => "梳理输入内容的主张、前提与推理链条，检验论证有效性",
            ExpansionModes.Practice => "把输入内容整理为具备前置条件、操作步骤、预期现象与验收标准的实践说明",
            _ => "围绕用户目的补足理解输入内容所需的关键知识、逻辑与适用边界"
        };
        if (string.IsNullOrWhiteSpace(instruction) && material.Length > 0)
        {
            return fallback;
        }
        return fallback;
    }

    private static void AddDirectionFocus(string mode, List<string> focuses)
    {
        switch (mode)
        {
            case ExpansionModes.Concept:
                AddFocus(focuses, ExpansionFocusKeys.ConceptExplanation);
                AddFocus(focuses, ExpansionFocusKeys.Boundary);
                break;
            case ExpansionModes.Example:
                AddFocus(focuses, ExpansionFocusKeys.ExampleOrCounterexample);
                break;
            case ExpansionModes.Argument:
                AddFocus(focuses, ExpansionFocusKeys.LogicalDerivation);
                AddFocus(focuses, ExpansionFocusKeys.Boundary);
                break;
            case ExpansionModes.Practice:
                AddFocus(focuses, ExpansionFocusKeys.Practice);
                AddFocus(focuses, ExpansionFocusKeys.Boundary);
                break;
        }
    }

    private static void AddFocus(List<string> focuses, string focus)
    {
        if (!focuses.Contains(focus, StringComparer.Ordinal)) focuses.Add(focus);
    }

    private static bool HasPurposeOrConstraintCue(string text)
        => Regex.IsMatch(text, "请|扩写|解释|补充|梳理|整理|核验|核实|对比|举例|推导|面向|深度|重点|目的|用于|改成|写成", RegexOptions.IgnoreCase);

    private static string? ExtractAudience(string text)
    {
        Match prefixMatch = Regex.Match(text, "面向|受众|读者");
        string candidateScope = prefixMatch.Success ? text[prefixMatch.Index..] : text;
        foreach (string candidate in new[] { "零基础读者", "初学者", "新手", "领域专家", "专家", "开发者", "工程师", "学生", "管理者", "非技术读者" })
        {
            if (candidateScope.Contains(candidate, StringComparison.Ordinal)) return candidate;
        }

        Match match = Regex.Match(text, @"面向([^，。；;,\n]{1,24}?)(?=(解释|讲清|讲|说明|介绍|补充|梳理|整理|做|写|$))");
        if (match.Success) return match.Groups[1].Value.Trim();
        match = Regex.Match(text, @"给([^，。；;,\n]{1,16})(?:看|讲|解释)");
        if (match.Success) return match.Groups[1].Value.Trim();
        return null;
    }

    private static string DefaultAudience(string material, string instruction)
    {
        if (material.Contains("代码") || material.Contains("API") || material.Contains("编译") || instruction.Contains("技术"))
        {
            return "具备基础技术背景的开发者或工程学习者";
        }
        return "对主题有基础兴趣的读者";
    }

    private static string? ExtractDepth(string text)
    {
        if (Regex.IsMatch(text, "深入|详细|全面|系统|透彻|研究生|源码级")) return "deep";
        if (Regex.IsMatch(text, "简要|简短|简明|一句话|几句话|快速了解|概览")) return "concise";
        if (Regex.IsMatch(text, "标准深度|适中")) return "standard";
        return null;
    }

    private static string? ExtractOutputForm(string text)
    {
        if (Regex.IsMatch(text, "表格|对照表")) return "comparison_table";
        if (Regex.IsMatch(text, "checklist|检查清单|勾选清单", RegexOptions.IgnoreCase)) return "checklist";
        if (Regex.IsMatch(text, "SOP|操作手册|步骤清单", RegexOptions.IgnoreCase)) return "procedure_guide";
        if (Regex.IsMatch(text, "问答|FAQ|一问一答", RegexOptions.IgnoreCase)) return "qa";
        if (Regex.IsMatch(text, "论文式|论证报告")) return "analytical_essay";
        if (Regex.IsMatch(text, "自然段|连续文章|不要标题|纯段落")) return "prose";
        return null;
    }

    private static string DefaultOutputForm(List<string> focuses)
        => focuses.Contains(ExpansionFocusKeys.Comparison) ? "comparison_table_with_notes" : "clean_markdown";

    public static int ComputeComplexityScore(string material, string signalText, ExpansionSpec spec)
    {
        int score = 0;
        if (material.Length > 1200) score += 2;
        else if (material.Length > 500) score += 1;

        if (spec.ContentFocus.Count >= 4) score += 2;
        else if (spec.ContentFocus.Count >= 3) score += 1;

        int deepSignals = Regex.Matches(signalText, "全面|系统梳理|深入推导|多角度|跨主题|完整方案|综合|复杂|多步骤|层层递进").Count;
        if (deepSignals >= 2) score += 2;
        else if (deepSignals == 1) score += 1;

        int numberedItems = Regex.Matches(signalText, @"(?:^|\n)\s*[1-9][、.）)]").Count;
        if (numberedItems >= 3) score += 2;
        if (Regex.IsMatch(signalText, "首先.{1,80}其次.{1,80}(?:再次|最后)", RegexOptions.Singleline)) score += 2;

        if (spec.ContentFocus.Contains(ExpansionFocusKeys.FactVerification)
            && spec.ContentFocus.Contains(ExpansionFocusKeys.Comparison)) score += 1;
        return score;
    }

    public const int SimplifiedFullMaxSourceLength = 2000;

    public static string RouteExecutionMode(
        string instruction,
        int complexityScore,
        int sourceContentLength = 0,
        string? longOutputContext = null)
    {
        string text = instruction ?? string.Empty;
        string longOutputText = string.IsNullOrWhiteSpace(longOutputContext) ? text : text + "\n" + longOutputContext;
        if (RequiresPerTaskOrLongForm(text, longOutputText))
        {
            return ExpansionExecutionModes.Full;
        }
        if (Regex.IsMatch(text, "简化完整流程|简化完整模式|简化工作流", RegexOptions.IgnoreCase))
        {
            return ExpansionExecutionModes.SimplifiedFull;
        }
        if (Regex.IsMatch(text, "轻量模式|直接扩写|直接写|不要计划|无需计划", RegexOptions.IgnoreCase))
        {
            return ExpansionExecutionModes.Lightweight;
        }
        if (Regex.IsMatch(text, @"完整流程|完整工作流|用\s*Plan|先制定计划|规划后扩写|动态规划", RegexOptions.IgnoreCase)
            || complexityScore >= 4)
        {
            return sourceContentLength <= SimplifiedFullMaxSourceLength
                ? ExpansionExecutionModes.SimplifiedFull
                : ExpansionExecutionModes.Full;
        }
        return ExpansionExecutionModes.Lightweight;
    }

    public static bool RequiresPerTaskOrLongForm(string instruction, string? longOutputContext = null)
    {
        string text = instruction ?? string.Empty;
        if (Regex.IsMatch(text, "逐任务完整流程|逐任务执行|逐任务扩写", RegexOptions.IgnoreCase))
        {
            return true;
        }

        string outputText = string.IsNullOrWhiteSpace(longOutputContext) ? text : longOutputContext;
        return Regex.IsMatch(outputText, @"万字|[一二两三四五六七八九十百]+\s*万字|\d+\s*万字|逐章长文|逐章扩写|逐章撰写|长篇(?:正文|文章|报告|教程|扩写)", RegexOptions.IgnoreCase);
    }

    public static List<ExpansionClarificationQuestion> FindMaterialAmbiguities(string text)
    {
        var result = new List<ExpansionClarificationQuestion>();
        bool beginnerExpertChoice = Regex.IsMatch(text, "(?:面向|给|受众|读者).{0,20}(初学者|新手|零基础).{0,8}(还是|或者).{0,8}(专家|进阶|有经验)")
            || Regex.IsMatch(text, "(受众|读者对象).{0,8}(不确定|未定|不知道)");
        if (beginnerExpertChoice)
        {
            result.Add(new ExpansionClarificationQuestion(
                "exp_audience",
                "两种受众理解会明显改变术语深度与例子选择，这次优先服务哪类读者？",
                new[]
                {
                    new ExpansionClarificationOption("beginner", "初学者", "少预设背景，先补概念与直观例子", true),
                    new ExpansionClarificationOption("experienced", "有经验读者", "压缩基础铺垫，突出机制与边界", false),
                    new ExpansionClarificationOption("layered", "分层兼容", "先给直觉主线，再给进阶细节", false)
                }));
        }

        bool formatChoice = Regex.IsMatch(text, "(?:写成|输出为|做成).{0,16}(教程|文章|指南).{0,8}(还是|或者).{0,8}(表格|清单)")
            || Regex.IsMatch(text, "(输出格式|呈现形式).{0,8}(不确定|未定|不知道)");
        if (formatChoice)
        {
            result.Add(new ExpansionClarificationQuestion(
                "exp_outputForm",
                "不同输出形式会改变正文组织方式，期望哪种呈现形式？",
                new[]
                {
                    new ExpansionClarificationOption("clean_markdown", "结构化正文", "按逻辑小节组织的干净 Markdown", true),
                    new ExpansionClarificationOption("comparison_table", "对照表格", "用表格突出维度与差异", false),
                    new ExpansionClarificationOption("procedure_guide", "操作步骤", "按步骤、条件与验收点组织", false)
                }));
        }

        bool exampleConflict = Regex.IsMatch(text, "(不要|不用|别|不需要).{0,4}(例子|示例)")
            && Regex.IsMatch(text, "(补充|加|多给|举).{0,4}(例子|示例)");
        if (exampleConflict)
        {
            result.Add(new ExpansionClarificationQuestion(
                "exp_examplePolicy",
                "要求里同时出现“不要示例”和“补充示例”，两者冲突，按哪一种执行？",
                new[]
                {
                    new ExpansionClarificationOption("include_examples", "保留示例", "用少量贴切示例辅助理解", true),
                    new ExpansionClarificationOption("no_examples", "不写示例", "只用概念、推导和边界说明", false)
                }));
        }

        if (Regex.IsMatch(text, "(目的|目标|重点).{0,8}(冲突|矛盾|不确定|不清楚)|不知道.{0,8}(目的|方向)"))
        {
            result.Add(new ExpansionClarificationQuestion(
                "exp_purpose",
                "不同扩写目的会导致完全不同的内容取舍，这次最优先达成什么目的？",
                new[]
                {
                    new ExpansionClarificationOption("understand", "理解原理", "优先概念、机制、逻辑与边界", true),
                    new ExpansionClarificationOption("apply", "指导实践", "优先步骤、示例与验收标准", false),
                    new ExpansionClarificationOption("evaluate", "评估判断", "优先假设、证据与反例核验", false)
                }));
        }

        return result.Take(4).ToList();
    }

    public static string BuildAskUserArguments(IEnumerable<ExpansionClarificationQuestion> questions)
        => JsonSerializer.Serialize(new
        {
            questions = questions.Take(4).Select(q => new
            {
                id = q.Id,
                question = q.Question,
                selectionMode = "single",
                options = q.Options.Take(4).Select(o => new
                {
                    id = o.Id,
                    label = o.Label,
                    description = o.Description,
                    recommended = o.Recommended
                }).ToList(),
                allowCustomInput = true
            }).ToList()
        }, JsonOptions);

    public static void ApplyClarificationAnswers(
        ExpansionSpec spec,
        IReadOnlyList<ToolCallInfo> calls,
        IReadOnlyList<ChatMessageData> followingToolMessages)
    {
        var results = followingToolMessages
            .Where(m => m.ToolCallId != null)
            .GroupBy(m => m.ToolCallId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Content, StringComparer.Ordinal);

        bool answeredAny = false;
        foreach (ToolCallInfo call in calls)
        {
            if (!results.TryGetValue(call.Id, out string? json)) continue;
            try
            {
                if (JsonNode.Parse(json)?["answers"] is not JsonArray answers) continue;
                foreach (JsonNode? node in answers)
                {
                    string id = node?["id"]?.GetValue<string>() ?? string.Empty;
                    string selected = node?["selectedIds"]?.AsArray().FirstOrDefault()?.GetValue<string>() ?? string.Empty;
                    string custom = node?["customText"]?.GetValue<string>() ?? string.Empty;
                    string value = !string.IsNullOrWhiteSpace(custom) ? custom.Trim() : selected;
                    if (value.Length == 0) continue;
                    answeredAny = true;

                    if (id == "exp_audience" || id.Contains("audience", StringComparison.OrdinalIgnoreCase))
                    {
                        spec.Audience = value switch
                        {
                            "beginner" => "初学者",
                            "experienced" => "有经验读者",
                            "layered" => "分层读者（先直觉后进阶）",
                            _ => value
                        };
                    }
                    else if (id == "exp_outputForm" || id.Contains("format", StringComparison.OrdinalIgnoreCase))
                    {
                        spec.OutputForm = value is "clean_markdown" or "comparison_table" or "procedure_guide" ? value : value;
                    }
                    else if (id == "exp_examplePolicy")
                    {
                        spec.ContentFocus.Remove(ExpansionFocusKeys.ExampleOrCounterexample);
                        if (value == "include_examples") spec.ContentFocus.Add(ExpansionFocusKeys.ExampleOrCounterexample);
                    }
                    else if (id == "exp_purpose")
                    {
                        spec.Purpose = value switch
                        {
                            "understand" => "理解核心原理、逻辑与适用边界",
                            "apply" => "指导实际应用，补齐步骤、示例与验收标准",
                            "evaluate" => "评估主张可靠性，分析证据、假设与反例",
                            _ => value
                        };
                    }
                    else
                    {
                        spec.Assumptions.Add($"用户补充说明：{value}");
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
            }
        }

        if (answeredAny)
        {
            spec.Source = ExpansionSpecSources.Confirmed;
            spec.Assumptions.Add("已就影响结果的歧义通过原生提问卡确认，按用户答复执行。");
            spec.Normalize();
        }
    }

    public static string? SummarizeAnsweredClarificationForPrompt(ChatSessionData session)
    {
        var assistant = session.Messages
            .Where(m => m.IsAssistant && m.ToolCalls.Any(t => t.Function.Name == ExpansionToolSchemas.AskUserToolName))
            .OrderByDescending(m => m.Sequence)
            .FirstOrDefault();
        if (assistant == null) return null;
        int index = session.Messages.IndexOf(assistant);
        var results = new List<string>();
        for (int i = index + 1; i < session.Messages.Count && session.Messages[i].IsTool; i++)
        {
            string content = session.Messages[i].Content;
            if (!content.Contains("user_replied_directly", StringComparison.Ordinal)) results.Add(content);
        }
        return results.Count == 0 ? null : string.Join("\n", results);
    }
}
