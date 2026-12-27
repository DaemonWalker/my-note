using System.Text.Json.Serialization;

namespace MyNote.Models;

public static class ExpansionExecutionModes
{
    public const string Lightweight = "lightweight";
    public const string SimplifiedFull = "simplified-full";
    public const string Full = "full";
}

public static class ExpansionSpecSources
{
    public const string Explicit = "explicit";
    public const string Inferred = "inferred";
    public const string Confirmed = "confirmed";
}

public static class ContentSourceKinds
{
    public const string Original = "original";
    public const string Researched = "researched";
    public const string Inferred = "inferred";
    public const string Illustrative = "illustrative";
    public const string Unverified = "unverified";

    public static readonly IReadOnlyList<string> All = new[]
    {
        Original, Researched, Inferred, Illustrative, Unverified
    };

    public static string Normalize(string? value)
        => value != null && All.Contains(value, StringComparer.Ordinal) ? value : Inferred;
}

public static class ExpansionFocusKeys
{
    public const string ConceptExplanation = "concept_explanation";
    public const string ExampleOrCounterexample = "example_or_counterexample";
    public const string LogicalDerivation = "logical_derivation";
    public const string Comparison = "comparison";
    public const string Boundary = "boundary";
    public const string Practice = "practice";
    public const string Misconception = "misconception";
    public const string FactVerification = "fact_verification";
}

public static class ExpansionPlanStatuses
{
    public const string Pending = "pending";
    public const string Ready = "ready";
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
}

public static class ExpansionReviewSeverities
{
    public const string Blocker = "blocker";
    public const string Major = "major";
    public const string Minor = "minor";
}

public static class ExpansionReviewActions
{
    public const string LocalRevision = "local_revision";
    public const string Replan = "replan";
    public const string None = "none";
}

public sealed class ExpansionSpec
{
    [JsonPropertyName("purpose")]
    public string Purpose { get; set; } = string.Empty;

    [JsonPropertyName("contentFocus")]
    public List<string> ContentFocus { get; set; } = new();

    [JsonPropertyName("audience")]
    public string Audience { get; set; } = string.Empty;

    [JsonPropertyName("depth")]
    public string Depth { get; set; } = "standard";

    [JsonPropertyName("outputForm")]
    public string OutputForm { get; set; } = "clean_markdown";

    [JsonPropertyName("allowResearch")]
    public bool AllowResearch { get; set; } = true;

    [JsonPropertyName("source")]
    public string Source { get; set; } = ExpansionSpecSources.Inferred;

    [JsonPropertyName("assumptions")]
    public List<string> Assumptions { get; set; } = new();

    public void Normalize()
    {
        Purpose ??= string.Empty;
        ContentFocus = (ContentFocus ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
        if (ContentFocus.Count == 0)
        {
            ContentFocus.Add(ExpansionFocusKeys.ConceptExplanation);
        }
        Audience = string.IsNullOrWhiteSpace(Audience) ? "对主题有基础兴趣的读者" : Audience;
        Depth = string.IsNullOrWhiteSpace(Depth) ? "standard" : Depth;
        OutputForm = string.IsNullOrWhiteSpace(OutputForm) ? "clean_markdown" : OutputForm;
        Source = Source is ExpansionSpecSources.Explicit or ExpansionSpecSources.Inferred or ExpansionSpecSources.Confirmed
            ? Source : ExpansionSpecSources.Inferred;
        Assumptions = (Assumptions ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
    }

    public ExpansionSpec Clone()
    {
        var copy = new ExpansionSpec
        {
            Purpose = Purpose,
            ContentFocus = new List<string>(ContentFocus ?? new List<string>()),
            Audience = Audience,
            Depth = Depth,
            OutputForm = OutputForm,
            AllowResearch = AllowResearch,
            Source = Source,
            Assumptions = new List<string>(Assumptions ?? new List<string>())
        };
        copy.Normalize();
        return copy;
    }
}

public sealed class ExpansionTaskArtifact
{
    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;

    [JsonPropertyName("sourceKind")]
    public string SourceKind { get; set; } = ContentSourceKinds.Inferred;

    [JsonPropertyName("sources")]
    public List<string> Sources { get; set; } = new();

    [JsonPropertyName("revision")]
    public int Revision { get; set; } = 1;

    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ExpansionTaskArtifact Clone() => new()
    {
        Content = Content,
        SourceKind = SourceKind,
        Sources = new List<string>(Sources ?? new List<string>()),
        Revision = Revision,
        UpdatedAt = UpdatedAt
    };
}

public sealed class ExpansionPlanTask
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("objective")]
    public string Objective { get; set; } = string.Empty;

    [JsonPropertyName("dependencies")]
    public List<string> Dependencies { get; set; } = new();

    [JsonPropertyName("inputs")]
    public List<string> Inputs { get; set; } = new();

    [JsonPropertyName("expectedOutput")]
    public string ExpectedOutput { get; set; } = string.Empty;

    [JsonPropertyName("completionCriteria")]
    public List<string> CompletionCriteria { get; set; } = new();

    [JsonPropertyName("boundaries")]
    public List<string> Boundaries { get; set; } = new();

    [JsonPropertyName("status")]
    public string Status { get; set; } = ExpansionPlanStatuses.Pending;

    [JsonPropertyName("maxRetries")]
    public int MaxRetries { get; set; } = 1;

    [JsonPropertyName("retryCount")]
    public int RetryCount { get; set; }

    [JsonPropertyName("revisionCount")]
    public int RevisionCount { get; set; }

    [JsonPropertyName("role")]
    public string Role { get; set; } = "writer";

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "section";

    [JsonPropertyName("parallelGroup")]
    public string? ParallelGroup { get; set; }

    [JsonPropertyName("failureReason")]
    public string? FailureReason { get; set; }

    [JsonPropertyName("artifact")]
    public ExpansionTaskArtifact? Artifact { get; set; }

    public void Normalize()
    {
        Id ??= string.Empty;
        Objective ??= string.Empty;
        Dependencies = (Dependencies ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x) && x != Id).Distinct(StringComparer.Ordinal).ToList();
        Inputs = (Inputs ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        ExpectedOutput ??= Objective;
        if (string.IsNullOrWhiteSpace(ExpectedOutput)) ExpectedOutput = "完成该任务目标的可检查正文";
        CompletionCriteria = (CompletionCriteria ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        if (CompletionCriteria.Count == 0) CompletionCriteria.Add("产出非空且符合 expectedOutput");
        Boundaries = (Boundaries ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        MaxRetries = Math.Clamp(MaxRetries, 0, 3);
        RetryCount = Math.Max(0, RetryCount);
        Status = Status is ExpansionPlanStatuses.Pending or ExpansionPlanStatuses.Ready or ExpansionPlanStatuses.Running
            or ExpansionPlanStatuses.Completed or ExpansionPlanStatuses.Failed or ExpansionPlanStatuses.Skipped
            ? Status : ExpansionPlanStatuses.Pending;
        Role = string.IsNullOrWhiteSpace(Role) ? "writer" : Role;
        Kind = string.IsNullOrWhiteSpace(Kind) ? "section" : Kind;
    }

    public ExpansionPlanTask Clone() => new()
    {
        Id = Id,
        Objective = Objective,
        Dependencies = new List<string>(Dependencies ?? new List<string>()),
        Inputs = new List<string>(Inputs ?? new List<string>()),
        ExpectedOutput = ExpectedOutput,
        CompletionCriteria = new List<string>(CompletionCriteria ?? new List<string>()),
        Boundaries = new List<string>(Boundaries ?? new List<string>()),
        Status = Status,
        MaxRetries = MaxRetries,
        RetryCount = RetryCount,
        RevisionCount = RevisionCount,
        Role = Role,
        Kind = Kind,
        ParallelGroup = ParallelGroup,
        FailureReason = FailureReason,
        Artifact = Artifact?.Clone()
    };
}

public sealed class ExpansionPlan
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("goal")]
    public string Goal { get; set; } = string.Empty;

    [JsonPropertyName("tasks")]
    public List<ExpansionPlanTask> Tasks { get; set; } = new();

    [JsonPropertyName("revision")]
    public int Revision { get; set; } = 1;

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonPropertyName("changeLog")]
    public List<string> ChangeLog { get; set; } = new();

    public ExpansionPlanTask? FindTask(string? id)
        => id == null ? null : Tasks.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));

    public void Normalize()
    {
        Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N") : Id;
        Goal ??= string.Empty;
        Tasks ??= new List<ExpansionPlanTask>();
        foreach (ExpansionPlanTask task in Tasks) task.Normalize();
        ChangeLog ??= new List<string>();
    }

    public ExpansionPlan Clone() => new()
    {
        Id = Id,
        Goal = Goal,
        Tasks = (Tasks ?? new List<ExpansionPlanTask>()).Select(t => t.Clone()).ToList(),
        Revision = Revision,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
        ChangeLog = new List<string>(ChangeLog ?? new List<string>())
    };
}

public sealed class ExpansionOutlineItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("heading")]
    public string Heading { get; set; } = string.Empty;

    [JsonPropertyName("purpose")]
    public string Purpose { get; set; } = string.Empty;

    [JsonPropertyName("taskIds")]
    public List<string> TaskIds { get; set; } = new();

    [JsonPropertyName("keyPoints")]
    public List<string> KeyPoints { get; set; } = new();

    [JsonPropertyName("sourceKinds")]
    public List<string> SourceKinds { get; set; } = new();

    public ExpansionOutlineItem Clone() => new()
    {
        Id = Id,
        Heading = Heading,
        Purpose = Purpose,
        TaskIds = new List<string>(TaskIds ?? new List<string>()),
        KeyPoints = new List<string>(KeyPoints ?? new List<string>()),
        SourceKinds = new List<string>(SourceKinds ?? new List<string>())
    };
}

public sealed class ExpansionOutline
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("planId")]
    public string? PlanId { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("items")]
    public List<ExpansionOutlineItem> Items { get; set; } = new();

    [JsonPropertyName("revision")]
    public int Revision { get; set; } = 1;

    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public void Normalize()
    {
        Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N") : Id;
        Title ??= string.Empty;
        Items ??= new List<ExpansionOutlineItem>();
        foreach (ExpansionOutlineItem item in Items)
        {
            item.TaskIds ??= new List<string>();
            item.KeyPoints ??= new List<string>();
            item.SourceKinds = (item.SourceKinds ?? new List<string>()).Select(ContentSourceKinds.Normalize).Distinct().ToList();
        }
    }

    public ExpansionOutline Clone() => new()
    {
        Id = Id,
        PlanId = PlanId,
        Title = Title,
        Items = (Items ?? new List<ExpansionOutlineItem>()).Select(i => i.Clone()).ToList(),
        Revision = Revision,
        UpdatedAt = UpdatedAt
    };
}

public sealed class ExpansionReviewIssue
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("severity")]
    public string Severity { get; set; } = ExpansionReviewSeverities.Major;

    [JsonPropertyName("dimension")]
    public string Dimension { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("taskIds")]
    public List<string> TaskIds { get; set; } = new();

    [JsonPropertyName("sectionId")]
    public string? SectionId { get; set; }

    [JsonPropertyName("action")]
    public string Action { get; set; } = ExpansionReviewActions.LocalRevision;

    public void Normalize()
    {
        Severity = Severity is ExpansionReviewSeverities.Blocker or ExpansionReviewSeverities.Major or ExpansionReviewSeverities.Minor
            ? Severity : ExpansionReviewSeverities.Major;
        Action = Action is ExpansionReviewActions.LocalRevision or ExpansionReviewActions.Replan or ExpansionReviewActions.None
            ? Action : ExpansionReviewActions.LocalRevision;
        TaskIds = (TaskIds ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();
    }

    public ExpansionReviewIssue Clone() => new()
    {
        Id = Id,
        Severity = Severity,
        Dimension = Dimension,
        Description = Description,
        TaskIds = new List<string>(TaskIds ?? new List<string>()),
        SectionId = SectionId,
        Action = Action
    };
}

public sealed class ExpansionReviewState
{
    [JsonPropertyName("iteration")]
    public int Iteration { get; set; }

    [JsonPropertyName("maxIterations")]
    public int MaxIterations { get; set; } = 2;

    [JsonPropertyName("passed")]
    public bool Passed { get; set; }

    [JsonPropertyName("score")]
    public int Score { get; set; }

    [JsonPropertyName("issues")]
    public List<ExpansionReviewIssue> Issues { get; set; } = new();

    [JsonPropertyName("unresolvedIssues")]
    public List<string> UnresolvedIssues { get; set; } = new();

    [JsonPropertyName("actionTaken")]
    public string ActionTaken { get; set; } = string.Empty;

    public void Normalize()
    {
        Iteration = Math.Max(0, Iteration);
        MaxIterations = Math.Clamp(MaxIterations, 1, 3);
        Score = Math.Clamp(Score, 0, 100);
        Issues ??= new List<ExpansionReviewIssue>();
        foreach (ExpansionReviewIssue issue in Issues) issue.Normalize();
        UnresolvedIssues ??= new List<string>();
        ActionTaken ??= string.Empty;
    }

    public ExpansionReviewState Clone() => new()
    {
        Iteration = Iteration,
        MaxIterations = MaxIterations,
        Passed = Passed,
        Score = Score,
        Issues = (Issues ?? new List<ExpansionReviewIssue>()).Select(i => i.Clone()).ToList(),
        UnresolvedIssues = new List<string>(UnresolvedIssues ?? new List<string>()),
        ActionTaken = ActionTaken
    };
}

public sealed class ExpansionResearchNote
{
    [JsonPropertyName("query")]
    public string Query { get; set; } = string.Empty;

    [JsonPropertyName("noteFileName")]
    public string NoteFileName { get; set; } = string.Empty;

    [JsonPropertyName("noteRelativePath")]
    public string NoteRelativePath { get; set; } = string.Empty;

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    [JsonPropertyName("sourceKind")]
    public string SourceKind { get; set; } = ContentSourceKinds.Researched;

    public ExpansionResearchNote Clone() => new()
    {
        Query = Query,
        NoteFileName = NoteFileName,
        NoteRelativePath = NoteRelativePath,
        Text = Text,
        SourceKind = SourceKind
    };
}

public sealed class ExpansionSourceRecord
{
    [JsonPropertyName("sourceKind")]
    public string SourceKind { get; set; } = ContentSourceKinds.Inferred;

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = string.Empty;

    [JsonPropertyName("taskId")]
    public string? TaskId { get; set; }

    [JsonPropertyName("noteFileName")]
    public string? NoteFileName { get; set; }

    public ExpansionSourceRecord Clone() => new()
    {
        SourceKind = SourceKind,
        Summary = Summary,
        TaskId = TaskId,
        NoteFileName = NoteFileName
    };
}

public sealed class ExpansionWorkflowSnapshot
{
    [JsonPropertyName("spec")]
    public ExpansionSpec? Spec { get; set; }

    [JsonPropertyName("executionMode")]
    public string ExecutionMode { get; set; } = ExpansionExecutionModes.Lightweight;

    [JsonPropertyName("plan")]
    public ExpansionPlan? Plan { get; set; }

    [JsonPropertyName("outline")]
    public ExpansionOutline? Outline { get; set; }

    [JsonPropertyName("review")]
    public ExpansionReviewState? Review { get; set; }

    [JsonPropertyName("currentDraft")]
    public string CurrentDraft { get; set; } = string.Empty;

    [JsonPropertyName("bestDraft")]
    public string BestDraft { get; set; } = string.Empty;

    [JsonPropertyName("bestScore")]
    public int BestScore { get; set; }

    [JsonPropertyName("bestUnresolvedIssues")]
    public List<string> BestUnresolvedIssues { get; set; } = new();

    [JsonPropertyName("activeStage")]
    public string ActiveStage { get; set; } = string.Empty;

    [JsonPropertyName("researchNotes")]
    public List<ExpansionResearchNote> ResearchNotes { get; set; } = new();

    [JsonPropertyName("sourceRecords")]
    public List<ExpansionSourceRecord> SourceRecords { get; set; } = new();

    public void Normalize()
    {
        Spec?.Normalize();
        ExecutionMode = ExecutionMode is ExpansionExecutionModes.Full or ExpansionExecutionModes.SimplifiedFull
            ? ExecutionMode : ExpansionExecutionModes.Lightweight;
        Plan?.Normalize();
        Outline?.Normalize();
        Review?.Normalize();
        CurrentDraft ??= string.Empty;
        BestDraft ??= string.Empty;
        ActiveStage ??= string.Empty;
        BestUnresolvedIssues ??= new List<string>();
        ResearchNotes ??= new List<ExpansionResearchNote>();
        SourceRecords ??= new List<ExpansionSourceRecord>();
    }

    public ExpansionWorkflowSnapshot Clone() => new()
    {
        Spec = Spec?.Clone(),
        ExecutionMode = ExecutionMode,
        Plan = Plan?.Clone(),
        Outline = Outline?.Clone(),
        Review = Review?.Clone(),
        CurrentDraft = CurrentDraft,
        BestDraft = BestDraft,
        BestScore = BestScore,
        BestUnresolvedIssues = new List<string>(BestUnresolvedIssues ?? new List<string>()),
        ActiveStage = ActiveStage,
        ResearchNotes = (ResearchNotes ?? new List<ExpansionResearchNote>()).Select(r => r.Clone()).ToList(),
        SourceRecords = (SourceRecords ?? new List<ExpansionSourceRecord>()).Select(s => s.Clone()).ToList()
    };
}
