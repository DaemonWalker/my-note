using MyNote.Models;

namespace MyNote.Services;

public static class ExpansionPlanRuntime
{
    public static void RefreshReadiness(ExpansionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        plan.Normalize();
        foreach (ExpansionPlanTask task in plan.Tasks)
        {
            if (task.Status is ExpansionPlanStatuses.Completed or ExpansionPlanStatuses.Failed or ExpansionPlanStatuses.Running or ExpansionPlanStatuses.Skipped)
            {
                continue;
            }

            bool depsDone = task.Dependencies.All(dep => plan.FindTask(dep)?.Status == ExpansionPlanStatuses.Completed);
            task.Status = depsDone ? ExpansionPlanStatuses.Ready : ExpansionPlanStatuses.Pending;
        }
    }

    public static void RecoverInterruptedTasks(ExpansionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        foreach (ExpansionPlanTask task in plan.Tasks.Where(t => t.Status == ExpansionPlanStatuses.Running))
        {
            task.Status = ExpansionPlanStatuses.Pending;
            task.FailureReason = "上次进程结束时尚未完成，已恢复为可调度状态。";
        }
        RefreshReadiness(plan);
    }

    public static List<ExpansionPlanTask> GetReadyTasks(ExpansionPlan plan)
    {
        RefreshReadiness(plan);
        return plan.Tasks.Where(t => t.Status == ExpansionPlanStatuses.Ready).ToList();
    }

    public static List<List<ExpansionPlanTask>> GetParallelWaves(ExpansionPlan plan, bool onlyIncomplete = true)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var simulation = plan.Clone();
        RefreshReadiness(simulation);
        var waves = new List<List<ExpansionPlanTask>>();
        while (true)
        {
            RefreshReadiness(simulation);
            List<ExpansionPlanTask> ready = simulation.Tasks
                .Where(t => t.Status == ExpansionPlanStatuses.Ready
                    && (!onlyIncomplete || t.Status != ExpansionPlanStatuses.Completed))
                .ToList();
            if (ready.Count == 0)
            {
                break;
            }

            waves.Add(ready.Select(t => plan.FindTask(t.Id) ?? t.Clone()).ToList());
            foreach (ExpansionPlanTask task in ready)
            {
                simulation.FindTask(task.Id)!.Status = ExpansionPlanStatuses.Completed;
            }
        }

        return waves;
    }

    public static bool TryMarkRunning(ExpansionPlan plan, string taskId)
    {
        ExpansionPlanTask? task = plan.FindTask(taskId);
        if (task == null || task.Status != ExpansionPlanStatuses.Ready)
        {
            return false;
        }
        if (task.Dependencies.Any(dep => plan.FindTask(dep)?.Status != ExpansionPlanStatuses.Completed))
        {
            return false;
        }

        task.Status = ExpansionPlanStatuses.Running;
        task.FailureReason = null;
        plan.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }

    public static void MarkCompleted(ExpansionPlan plan, string taskId, ExpansionTaskArtifact artifact)
    {
        ExpansionPlanTask task = plan.FindTask(taskId)
            ?? throw new ArgumentException($"Plan 中不存在任务 {taskId}。", nameof(taskId));
        artifact.Content ??= string.Empty;
        artifact.SourceKind = ContentSourceKinds.Normalize(artifact.SourceKind);
        artifact.UpdatedAt = DateTimeOffset.UtcNow;
        if (artifact.Revision < 1) artifact.Revision = 1;
        if (task.Artifact != null && artifact.Revision <= task.Artifact.Revision)
        {
            artifact.Revision = task.Artifact.Revision + 1;
        }
        task.Artifact = artifact;
        task.Status = ExpansionPlanStatuses.Completed;
        task.FailureReason = null;
        plan.UpdatedAt = DateTimeOffset.UtcNow;
        RefreshReadiness(plan);
    }

    public static bool RecordFailure(ExpansionPlan plan, string taskId, string reason)
    {
        ExpansionPlanTask task = plan.FindTask(taskId)
            ?? throw new ArgumentException($"Plan 中不存在任务 {taskId}。", nameof(taskId));
        task.RetryCount++;
        task.FailureReason = string.IsNullOrWhiteSpace(reason) ? "任务执行失败" : reason;
        bool canRetry = task.RetryCount <= task.MaxRetries;
        task.Status = canRetry ? ExpansionPlanStatuses.Ready : ExpansionPlanStatuses.Failed;
        plan.UpdatedAt = DateTimeOffset.UtcNow;
        if (canRetry) RefreshReadiness(plan);
        return canRetry;
    }

    public static HashSet<string> ResetForLocalRevision(ExpansionPlan plan, IEnumerable<string> targetTaskIds)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var affected = new HashSet<string>(targetTaskIds.Where(id => plan.FindTask(id) != null), StringComparer.Ordinal);
        bool added = true;
        while (added)
        {
            added = false;
            foreach (ExpansionPlanTask candidate in plan.Tasks)
            {
                if (!affected.Contains(candidate.Id) && candidate.Dependencies.Any(affected.Contains))
                {
                    affected.Add(candidate.Id);
                    added = true;
                }
            }
        }

        foreach (ExpansionPlanTask task in plan.Tasks.Where(t => affected.Contains(t.Id)))
        {
            if (task.Status == ExpansionPlanStatuses.Skipped) continue;
            task.Status = ExpansionPlanStatuses.Pending;
            task.RevisionCount++;
            task.FailureReason = null;
        }
        plan.UpdatedAt = DateTimeOffset.UtcNow;
        RefreshReadiness(plan);
        return affected;
    }

    public static bool AddTasks(ExpansionPlan plan, IEnumerable<ExpansionPlanTask> additions)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(additions);
        var list = additions.ToList();
        if (list.Count == 0) return false;
        var existing = plan.Tasks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        foreach (ExpansionPlanTask task in list)
        {
            task.Normalize();
            if (string.IsNullOrWhiteSpace(task.Id) || !existing.Add(task.Id)) return false;
            task.Status = ExpansionPlanStatuses.Pending;
        }

        ExpansionPlan candidate = plan.Clone();
        candidate.Tasks.AddRange(list.Select(t => t.Clone()));
        if (!Validate(candidate, out _)) return false;

        plan.Tasks.AddRange(list.Select(t => t.Clone()));
        plan.Revision++;
        plan.ChangeLog.Add($"动态新增任务：{string.Join(", ", list.Select(t => t.Id))}");
        plan.UpdatedAt = DateTimeOffset.UtcNow;
        RefreshReadiness(plan);
        return true;
    }

    public static bool AdjustTasks(ExpansionPlan plan, IReadOnlyList<ExpansionPlanTask> replacements)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(replacements);
        if (replacements.Count == 0) return false;
        var ids = replacements.Select(r => r.Id).ToList();
        if (ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count)
        {
            return false;
        }
        if (ids.Any(id => plan.FindTask(id) == null)) return false;

        ExpansionPlan candidate = plan.Clone();
        foreach (ExpansionPlanTask replacement in replacements)
        {
            ExpansionPlanTask target = candidate.FindTask(replacement.Id)!;
            int index = candidate.Tasks.IndexOf(target);
            ExpansionPlanTask copy = replacement.Clone();
            copy.Normalize();
            copy.Status = ExpansionPlanStatuses.Pending;
            copy.Artifact = target.Artifact?.Clone();
            copy.RevisionCount = target.RevisionCount + 1;
            candidate.Tasks[index] = copy;
        }

        var replacedIds = ids.ToHashSet(StringComparer.Ordinal);
        var dependents = candidate.Tasks
            .Where(t => !replacedIds.Contains(t.Id) && t.Dependencies.Any(replacedIds.Contains))
            .Select(t => t.Id)
            .ToList();
        ResetForLocalRevision(candidate, replacedIds);

        if (!Validate(candidate, out _)) return false;

        foreach (ExpansionPlanTask replacement in replacements)
        {
            ExpansionPlanTask current = plan.FindTask(replacement.Id)!;
            int index = plan.Tasks.IndexOf(current);
            ExpansionPlanTask next = replacement.Clone();
            next.Normalize();
            next.Artifact = current.Artifact?.Clone();
            next.RevisionCount = current.RevisionCount + 1;
            next.RetryCount = 0;
            next.Status = ExpansionPlanStatuses.Pending;
            plan.Tasks[index] = next;
        }
        ResetForLocalRevision(plan, ids.Concat(dependents));
        plan.Revision++;
        plan.ChangeLog.Add($"局部调整任务：{string.Join(", ", ids)}；保留其他已完成任务产物");
        plan.UpdatedAt = DateTimeOffset.UtcNow;
        RefreshReadiness(plan);
        return true;
    }

    public static bool Validate(ExpansionPlan plan, out List<string> errors)
    {
        errors = new List<string>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (ExpansionPlanTask task in plan.Tasks)
        {
            if (string.IsNullOrWhiteSpace(task.Id)) errors.Add("任务 id 不能为空。");
            else if (!ids.Add(task.Id)) errors.Add($"任务 id 重复：{task.Id}");
            if (string.IsNullOrWhiteSpace(task.Objective)) errors.Add($"任务 {task.Id} 缺少 objective。");
            foreach (string dep in task.Dependencies)
            {
                if (string.Equals(dep, task.Id, StringComparison.Ordinal)) errors.Add($"任务 {task.Id} 不能依赖自身。");
            }
        }

        foreach (ExpansionPlanTask task in plan.Tasks)
        {
            foreach (string dep in task.Dependencies)
            {
                if (!ids.Contains(dep)) errors.Add($"任务 {task.Id} 依赖不存在的任务 {dep}。");
            }
        }
        if (errors.Count > 0) return false;

        var indegree = plan.Tasks.ToDictionary(t => t.Id, t => t.Dependencies.Distinct(StringComparer.Ordinal).Count(), StringComparer.Ordinal);
        var queue = new Queue<string>(indegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        int visited = 0;
        while (queue.Count > 0)
        {
            string current = queue.Dequeue();
            visited++;
            foreach (ExpansionPlanTask downstream in plan.Tasks.Where(t => t.Dependencies.Contains(current, StringComparer.Ordinal)))
            {
                indegree[downstream.Id]--;
                if (indegree[downstream.Id] == 0) queue.Enqueue(downstream.Id);
            }
        }
        if (visited != plan.Tasks.Count) errors.Add("Plan 依赖关系存在环。");
        return errors.Count == 0;
    }

    public static void SanitizeDependencies(ExpansionPlan plan)
    {
        plan.Normalize();
        var ids = plan.Tasks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        foreach (ExpansionPlanTask task in plan.Tasks)
        {
            task.Dependencies = task.Dependencies.Where(d => ids.Contains(d) && d != task.Id).ToList();
        }

        for (int guard = 0; guard < 1000 && !Validate(plan, out _); guard++)
        {
            List<string>? cycle = FindCycle(plan);
            if (cycle is not { Count: >= 3 }) break;
            string fromId = cycle[^2];
            string toId = cycle[^1];
            plan.FindTask(fromId)?.Dependencies.Remove(toId);
        }
        RefreshReadiness(plan);
    }

    private static List<string>? FindCycle(ExpansionPlan plan)
    {
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new List<string>();
        List<string>? found = null;

        bool Visit(string id)
        {
            visiting.Add(id);
            stack.Add(id);
            foreach (string dep in plan.FindTask(id)?.Dependencies ?? new List<string>())
            {
                if (visiting.Contains(dep))
                {
                    found = stack.Skip(stack.FindIndex(x => x == dep)).ToList();
                    found.Add(dep);
                    return true;
                }
                if (!visited.Contains(dep) && Visit(dep)) return true;
            }
            stack.RemoveAt(stack.Count - 1);
            visiting.Remove(id);
            visited.Add(id);
            return false;
        }

        foreach (string id in plan.Tasks.Select(t => t.Id).ToList())
        {
            if (visited.Contains(id)) continue;
            if (Visit(id)) return found;
        }
        return null;
    }

    public static ExpansionOutline UpdateOutlineFromPlan(ExpansionPlan plan, ExpansionOutline? existing = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var outline = existing?.Clone() ?? new ExpansionOutline
        {
            PlanId = plan.Id,
            Title = plan.Goal.Length <= 40 ? plan.Goal : plan.Goal[..40]
        };
        outline.PlanId = plan.Id;
        var remaining = new List<ExpansionOutlineItem>();
        foreach (ExpansionOutlineItem oldItem in outline.Items)
        {
            var validTaskIds = oldItem.TaskIds.Where(id => plan.FindTask(id) != null).Distinct(StringComparer.Ordinal).ToList();
            if (validTaskIds.Count == 0) continue;
            oldItem.TaskIds = validTaskIds;
            foreach (string taskId in validTaskIds)
            {
                ExpansionPlanTask? task = plan.FindTask(taskId);
                if (task?.Artifact != null)
                {
                    string kind = task.Artifact.SourceKind;
                    if (!oldItem.SourceKinds.Contains(kind)) oldItem.SourceKinds.Add(kind);
                }
            }
            remaining.Add(oldItem);
        }

        var mapped = remaining.SelectMany(i => i.TaskIds).ToHashSet(StringComparer.Ordinal);
        foreach (ExpansionPlanTask task in plan.Tasks)
        {
            if (task.Kind is "analysis" or "research" or "synthesis" or "review" || mapped.Contains(task.Id)) continue;
            remaining.Add(new ExpansionOutlineItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Heading = task.Objective.Length <= 28 ? task.Objective : task.Objective[..28],
                Purpose = task.ExpectedOutput,
                TaskIds = new List<string> { task.Id },
                KeyPoints = task.CompletionCriteria.ToList(),
                SourceKinds = task.Artifact != null ? new List<string> { task.Artifact.SourceKind } : new List<string>()
            });
        }
        outline.Items = remaining;
        outline.Revision++;
        outline.UpdatedAt = DateTimeOffset.UtcNow;
        outline.Normalize();
        return outline;
    }

    public static void ReplaceOutline(ExpansionOutline target, ExpansionOutline replacement)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(replacement);
        target.Title = replacement.Title;
        target.Items = replacement.Items.Select(i => i.Clone()).ToList();
        target.PlanId = replacement.PlanId ?? target.PlanId;
        target.Revision++;
        target.UpdatedAt = DateTimeOffset.UtcNow;
        target.Normalize();
    }
}
