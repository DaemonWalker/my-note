using System.Text.Json;
using System.Text.Json.Nodes;
using MyNote.Models;

namespace MyNote.Services;

public static class ExpansionWorkflowPlanner
{
    public static ExpansionPlan CreateDefaultPlan(ExpansionSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var plan = new ExpansionPlan { Goal = spec.Purpose };
        var contentDependencies = new List<string>();
        if (spec.AllowResearch)
        {
            plan.Tasks.Add(new ExpansionPlanTask
            {
                Id = "task-research",
                Objective = "汇总本地笔记中与扩写目标相关的资料并标出证据边界",
                Kind = "research",
                Role = "researcher",
                Inputs = new List<string> { "local-note-references", spec.Purpose },
                ExpectedOutput = "按来源文件整理的可用事实、观点分歧与未覆盖点",
                CompletionCriteria = new List<string> { "只引用本地检索到的真实笔记片段，不虚构出处" },
                Boundaries = new List<string> { "不联网搜索，不把模型自身推测写成检索证据" },
                MaxRetries = 0
            });
            contentDependencies.Add("task-research");
        }

        var groups = GroupFocuses(spec.ContentFocus);
        int index = 0;
        foreach ((string id, string objective) in groups)
        {
            string taskId = $"task-part-{++index}";
            plan.Tasks.Add(new ExpansionPlanTask
            {
                Id = taskId,
                Objective = objective,
                Dependencies = new List<string>(contentDependencies),
                Inputs = new List<string> { "source-input", "approved-local-references", "expansion-spec" },
                ExpectedOutput = $"围绕“{objective}”的一段可直接进入正文的连贯 Markdown 内容",
                CompletionCriteria = new List<string> { "内容服务于 ExpansionSpec.Purpose", "事实与推测区分，未确认内容明确说明" },
                Boundaries = new List<string> { "不改写无关主题", "不编造来源、版本或数字" },
                MaxRetries = 1,
                Role = "writer",
                Kind = "section",
                ParallelGroup = "content-sections"
            });
        }

        ExpansionPlanRuntime.SanitizeDependencies(plan);
        return plan;
    }

    private static List<(string Key, string Objective)> GroupFocuses(List<string> focuses)
    {
        var groups = new List<(string Key, string Objective)>();
        foreach (string focus in focuses.Distinct(StringComparer.Ordinal))
        {
            string objective = focus switch
            {
                ExpansionFocusKeys.ConceptExplanation => "解释核心概念、关键术语与作用机制",
                ExpansionFocusKeys.ExampleOrCounterexample => "补充贴切正例与必要反例并说明对应关系",
                ExpansionFocusKeys.LogicalDerivation => "补全前提、因果与逻辑推导链条",
                ExpansionFocusKeys.Comparison => "按关键维度做对比并说明取舍条件",
                ExpansionFocusKeys.Boundary => "说明适用条件、边界、限制与失效场景",
                ExpansionFocusKeys.Practice => "整理前置条件、操作步骤、预期现象与验收点",
                ExpansionFocusKeys.Misconception => "指出常见误区、混淆点与纠偏方法",
                ExpansionFocusKeys.FactVerification => "核对可确认事实与待核实陈述并标明不确定性",
                _ => $"围绕扩写目标补充：{focus}"
            };
            groups.Add((focus, objective));
        }
        if (groups.Count == 1)
        {
            groups.Add(("boundary", "补充适用边界、常见误区与检验要点"));
        }
        return groups.Take(5).ToList();
    }

    public static ExpansionPlan? ParsePlanFromModel(string responseText, ExpansionSpec spec)
    {
        JsonNode? root = ExpansionJsonReader.ParseFirst(responseText);
        if (root is not JsonObject obj || ExpansionJsonReader.GetArray(obj, "tasks") is not JsonArray tasks || tasks.Count == 0)
        {
            return null;
        }

        var plan = new ExpansionPlan { Goal = ExpansionJsonReader.GetString(obj, "goal") ?? spec.Purpose };
        var used = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;
        foreach (JsonNode? node in tasks)
        {
            if (node is not JsonObject item) continue;
            string objective = ExpansionJsonReader.GetString(item, "objective") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(objective)) continue;
            string id = ExpansionJsonReader.GetString(item, "id") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(id) || !used.Add(id))
            {
                id = $"task-{++index}";
                while (!used.Add(id)) id = $"task-{++index}";
            }

            var task = new ExpansionPlanTask
            {
                Id = id,
                Objective = objective,
                Dependencies = ExpansionJsonReader.GetStrings(item, "dependencies"),
                Inputs = ExpansionJsonReader.GetStrings(item, "inputs"),
                ExpectedOutput = ExpansionJsonReader.GetString(item, "expectedOutput") ?? objective,
                CompletionCriteria = ExpansionJsonReader.GetStrings(item, "completionCriteria"),
                Boundaries = ExpansionJsonReader.GetStrings(item, "boundaries"),
                MaxRetries = ExpansionJsonReader.GetInt(item, "maxRetries") ?? 1,
                Role = ExpansionJsonReader.GetString(item, "role") ?? "writer",
                Kind = ExpansionJsonReader.GetString(item, "kind") ?? "section",
                ParallelGroup = ExpansionJsonReader.GetString(item, "parallelGroup"),
                Status = ExpansionPlanStatuses.Pending
            };
            if (objective.Contains("研究", StringComparison.Ordinal) || objective.Contains("检索本地", StringComparison.Ordinal))
            {
                task.Kind = "research";
                task.Role = "researcher";
            }
            task.Normalize();
            plan.Tasks.Add(task);
        }

        if (plan.Tasks.Count == 0) return null;
        ExpansionPlanRuntime.SanitizeDependencies(plan);
        return plan.Tasks.Count > 0 ? plan : null;
    }

    public static (ExpansionPlan Plan, ExpansionOutline Outline) ParsePlanAndOutlineFromModel(string responseText, ExpansionSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        JsonNode? root = ExpansionJsonReader.ParseFirst(responseText);
        ExpansionPlan plan = root is JsonObject rootObj
            ? ParsePlanFromModel(rootObj.ToJsonString(), spec) ?? CreateSimplifiedChecklistPlan(spec)
            : CreateSimplifiedChecklistPlan(spec);

        plan.Tasks.RemoveAll(t => t.Kind == "research");
        if (plan.Tasks.Count == 0) plan = CreateSimplifiedChecklistPlan(spec);
        foreach (ExpansionPlanTask task in plan.Tasks)
        {
            task.Dependencies = new List<string>();
            task.ParallelGroup = null;
            task.Status = ExpansionPlanStatuses.Pending;
            task.Normalize();
        }

        ExpansionOutline outline;
        if (root is JsonObject obj && obj["outline"] is JsonObject outlineNode)
        {
            outline = ParseOutlineFromModel(outlineNode.ToJsonString(), plan);
        }
        else
        {
            outline = ParseOutlineFromModel(responseText, plan);
        }
        outline.PlanId = plan.Id;
        outline.Normalize();
        return (plan, outline);
    }

    private static ExpansionPlan CreateSimplifiedChecklistPlan(ExpansionSpec spec)
    {
        var plan = new ExpansionPlan { Goal = spec.Purpose };
        int index = 0;
        foreach (string focus in spec.ContentFocus.Take(6))
        {
            plan.Tasks.Add(new ExpansionPlanTask
            {
                Id = $"c{++index}",
                Objective = $"覆盖扩写重点：{focus}",
                ExpectedOutput = "在完整正文中充分覆盖该要点",
                CompletionCriteria = new List<string> { "正文包含对应要点且表述准确" },
                Status = ExpansionPlanStatuses.Pending
            });
        }
        if (plan.Tasks.Count == 0)
        {
            plan.Tasks.Add(new ExpansionPlanTask { Id = "c1", Objective = "完整覆盖用户扩写目的", Status = ExpansionPlanStatuses.Pending });
        }
        plan.Normalize();
        return plan;
    }

    public static ExpansionOutline ParseOutlineFromModel(string responseText, ExpansionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        JsonNode? root = ExpansionJsonReader.ParseFirst(responseText);
        if (root is not JsonObject obj || ExpansionJsonReader.GetArray(obj, "items") is not JsonArray items)
        {
            return FallbackOutline(plan);
        }

        var outline = new ExpansionOutline
        {
            PlanId = plan.Id,
            Title = ExpansionJsonReader.GetString(obj, "title") ?? string.Empty
        };
        foreach (JsonNode? node in items)
        {
            if (node is not JsonObject item) continue;
            string heading = ExpansionJsonReader.GetString(item, "heading") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(heading)) continue;
            outline.Items.Add(new ExpansionOutlineItem
            {
                Id = ExpansionJsonReader.GetString(item, "id") ?? Guid.NewGuid().ToString("N"),
                Heading = heading,
                Purpose = ExpansionJsonReader.GetString(item, "purpose") ?? string.Empty,
                TaskIds = ExpansionJsonReader.GetStrings(item, "taskIds").Where(id => plan.FindTask(id) != null).ToList(),
                KeyPoints = ExpansionJsonReader.GetStrings(item, "keyPoints"),
                SourceKinds = ExpansionJsonReader.GetStrings(item, "sourceKinds").Select(ContentSourceKinds.Normalize).ToList()
            });
        }

        if (outline.Items.Count == 0) return FallbackOutline(plan);
        outline.Normalize();
        return outline;
    }

    public static ExpansionOutline FallbackOutline(ExpansionPlan plan)
    {
        var outline = new ExpansionOutline { PlanId = plan.Id, Title = plan.Goal.Length <= 40 ? plan.Goal : plan.Goal[..40] };
        return ExpansionPlanRuntime.UpdateOutlineFromPlan(plan, outline);
    }

    public static ExpansionTaskArtifact ParseTaskArtifact(string responseText, IReadOnlyCollection<string>? verifiedNoteNames = null)
    {
        JsonNode? root = ExpansionJsonReader.ParseFirst(responseText);
        if (root is JsonObject obj && ExpansionJsonReader.GetString(obj, "content") is string content && !string.IsNullOrWhiteSpace(content))
        {
            string sourceKind = ContentSourceKinds.Normalize(ExpansionJsonReader.GetString(obj, "sourceKind"));
            var sources = ExpansionJsonReader.GetStrings(obj, "sources");
            if (verifiedNoteNames != null)
            {
                sources = sources.Where(s => verifiedNoteNames.Any(v => s.Contains(v, StringComparison.OrdinalIgnoreCase))).ToList();
            }
            if (sourceKind == ContentSourceKinds.Researched && sources.Count == 0)
            {
                sourceKind = ContentSourceKinds.Inferred;
            }
            return new ExpansionTaskArtifact { Content = content.Trim(), SourceKind = sourceKind, Sources = sources };
        }

        return new ExpansionTaskArtifact
        {
            Content = responseText.Trim(),
            SourceKind = ContentSourceKinds.Inferred,
            Sources = new List<string>()
        };
    }

    public static ExpansionReviewState ParseReviewFromModel(string responseText, int iteration, int maxIterations)
    {
        var review = new ExpansionReviewState { Iteration = iteration, MaxIterations = maxIterations };
        JsonNode? root = ExpansionJsonReader.ParseFirst(responseText);
        if (root is JsonObject obj)
        {
            review.Score = Math.Clamp(ExpansionJsonReader.GetInt(obj, "score") ?? 80, 0, 100);
            if (ExpansionJsonReader.GetBool(obj, "passed") is bool passed) review.Passed = passed;
            if (ExpansionJsonReader.GetArray(obj, "issues") is JsonArray issues)
            {
                foreach (JsonNode? node in issues)
                {
                    if (node is not JsonObject item) continue;
                    string description = ExpansionJsonReader.GetString(item, "description") ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(description)) continue;
                    string taskId = ExpansionJsonReader.GetString(item, "taskId") ?? string.Empty;
                    var taskIds = ExpansionJsonReader.GetStrings(item, "taskIds");
                    if (!string.IsNullOrWhiteSpace(taskId) && !taskIds.Contains(taskId)) taskIds.Add(taskId);

                    string rawSeverity = (ExpansionJsonReader.GetString(item, "severity") ?? "major").ToLowerInvariant();
                    string severity = rawSeverity switch
                    {
                        "blocker" or "critical" or "fatal" or "严重" => ExpansionReviewSeverities.Blocker,
                        "minor" or "low" or "轻微" => ExpansionReviewSeverities.Minor,
                        _ => ExpansionReviewSeverities.Major
                    };
                    string rawAction = (ExpansionJsonReader.GetString(item, "action") ?? "local_revision").ToLowerInvariant();
                    string action = rawAction switch
                    {
                        "replan" or "re_plan" or "重规划" => ExpansionReviewActions.Replan,
                        "none" or "accept" => ExpansionReviewActions.None,
                        _ => ExpansionReviewActions.LocalRevision
                    };
                    review.Issues.Add(new ExpansionReviewIssue
                    {
                        Severity = severity,
                        Dimension = ExpansionJsonReader.GetString(item, "dimension") ?? string.Empty,
                        Description = description,
                        TaskIds = taskIds,
                        SectionId = ExpansionJsonReader.GetString(item, "sectionId"),
                        Action = action
                    });
                }
            }
        }
        return review;
    }
}

internal static class ExpansionJsonReader
{
    public static JsonNode? ParseFirst(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string trimmed = text.Trim();
        try
        {
            if (trimmed.StartsWith('{') || trimmed.StartsWith('[')) return JsonNode.Parse(trimmed);
        }
        catch (JsonException)
        {
        }

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '{' && text[i] != '[') continue;
            char open = text[i];
            char close = open == '{' ? '}' : ']';
            int depth = 0;
            bool inString = false;
            bool escape = false;
            for (int j = i; j < text.Length; j++)
            {
                char ch = text[j];
                if (inString)
                {
                    if (escape) escape = false;
                    else if (ch == '\\') escape = true;
                    else if (ch == '"') inString = false;
                    continue;
                }
                if (ch == '"') { inString = true; continue; }
                if (ch == open) depth++;
                else if (ch == close)
                {
                    depth--;
                    if (depth == 0)
                    {
                        try { return JsonNode.Parse(text.Substring(i, j - i + 1)); }
                        catch (JsonException) { break; }
                    }
                }
            }
        }
        return null;
    }

    public static JsonNode? Get(JsonObject obj, string name)
        => obj.FirstOrDefault(kv => string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    public static string? GetString(JsonObject obj, string name)
    {
        JsonNode? node = Get(obj, name);
        try { return node is JsonValue value && value.TryGetValue<string>(out string? s) ? s : node?.ToString(); }
        catch (InvalidOperationException) { return node?.ToString(); }
    }

    public static JsonArray? GetArray(JsonObject obj, string name) => Get(obj, name) as JsonArray;

    public static int? GetInt(JsonObject obj, string name)
    {
        JsonNode? node = Get(obj, name);
        if (node is JsonValue value && value.TryGetValue<int>(out int i)) return i;
        return int.TryParse(GetString(obj, name), out int parsed) ? parsed : null;
    }

    public static bool? GetBool(JsonObject obj, string name)
    {
        JsonNode? node = Get(obj, name);
        if (node is JsonValue value && value.TryGetValue<bool>(out bool b)) return b;
        string? s = GetString(obj, name);
        if (bool.TryParse(s, out bool parsed)) return parsed;
        return null;
    }

    public static List<string> GetStrings(JsonObject obj, string name)
    {
        JsonNode? node = Get(obj, name);
        if (node is JsonArray arr)
        {
            return arr.Select(n => n?.ToString() ?? string.Empty).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        }
        string? single = GetString(obj, name);
        return string.IsNullOrWhiteSpace(single) ? new List<string>() : new List<string> { single };
    }
}
