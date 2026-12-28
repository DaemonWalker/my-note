using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyNote.Models;

public static class ReviewIssueStatuses
{
    public const string Pending = "pending";
    public const string Negotiating = "negotiating";
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string Skipped = "skipped";

    public static bool IsUnresolved(string? status)
        => status is Pending or Negotiating;

    public static bool IsTerminal(string? status)
        => status is Accepted or Rejected or Skipped;
}

public static class ReviewViewKinds
{
    public const string Chat = "chat";
    public const string Summary = "summary";
    public const string Detail = "detail";
}

public sealed class ReviewIssueVersion
{
    public int VersionNumber { get; set; } = 1;
    public int Round { get; set; } = 1;
    public string ToolCallId { get; set; } = string.Empty;
    public string Category { get; set; } = "logic";
    public string Severity { get; set; } = "medium";
    public string Certainty { get; set; } = "needs_verification";
    public string? Section { get; set; }
    public string Quote { get; set; } = string.Empty;
    public string Problem { get; set; } = string.Empty;
    public string Suggestion { get; set; } = string.Empty;
    public string UserFeedback { get; set; } = string.Empty;
    public string? Decision { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ReviewIssueVersion Clone() => (ReviewIssueVersion)MemberwiseClone();
}

public sealed class ReviewIssueHistoryEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = string.Empty;
    public int Round { get; set; }
    public int VersionNumber { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ReviewIssueHistoryEntry Clone() => (ReviewIssueHistoryEntry)MemberwiseClone();
}

public sealed class ReviewIssueRecord
{
    public string Id { get; set; } = string.Empty;
    public string Status { get; set; } = ReviewIssueStatuses.Pending;
    public string OriginalQuote { get; set; } = string.Empty;
    public string PendingFeedback { get; set; } = string.Empty;
    public string DetailDraft { get; set; } = string.Empty;
    public List<ReviewIssueVersion> Versions { get; set; } = new();
    public List<ReviewIssueHistoryEntry> History { get; set; } = new();

    [JsonIgnore]
    public ReviewIssueVersion CurrentVersion
        => Versions.Count > 0 ? Versions[^1] : new ReviewIssueVersion();

    public ReviewIssueRecord Clone() => new()
    {
        Id = Id,
        Status = Status,
        OriginalQuote = OriginalQuote,
        PendingFeedback = PendingFeedback,
        DetailDraft = DetailDraft,
        Versions = Versions.Select(v => v.Clone()).ToList(),
        History = History.Select(h => h.Clone()).ToList()
    };
}

public sealed class ReviewRoundRecord
{
    public int Round { get; set; }
    public string ToolCallId { get; set; } = string.Empty;
    public string AssistantMessageId { get; set; } = string.Empty;
    public List<string> IssueIds { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ReviewRoundRecord Clone() => new()
    {
        Round = Round,
        ToolCallId = ToolCallId,
        AssistantMessageId = AssistantMessageId,
        IssueIds = new List<string>(IssueIds),
        CreatedAt = CreatedAt
    };
}

public sealed class AiReviewState
{
    private static readonly JsonSerializerOptions CloneJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public bool IsActive { get; set; }
    public bool IsEnded { get; set; }
    public int CurrentRound { get; set; }
    public string CurrentView { get; set; } = ReviewViewKinds.Chat;
    public string? SelectedIssueId { get; set; }
    public string InputDraft { get; set; } = string.Empty;
    public string DetailDraft { get; set; } = string.Empty;
    public string LastApplySummary { get; set; } = string.Empty;
    public int ApplyCount { get; set; }
    public List<ReviewIssueRecord> Issues { get; set; } = new();
    public List<ReviewRoundRecord> Rounds { get; set; } = new();

    public void Normalize()
    {
        Issues ??= new List<ReviewIssueRecord>();
        Rounds ??= new List<ReviewRoundRecord>();
        InputDraft ??= string.Empty;
        DetailDraft ??= string.Empty;
        LastApplySummary ??= string.Empty;
        CurrentView = CurrentView switch
        {
            ReviewViewKinds.Summary => ReviewViewKinds.Summary,
            ReviewViewKinds.Detail => ReviewViewKinds.Detail,
            _ => ReviewViewKinds.Chat
        };
        if (!string.IsNullOrEmpty(DetailDraft))
        {
            ReviewIssueRecord? legacyTarget = Issues.FirstOrDefault(i => i.Id == SelectedIssueId);
            if (legacyTarget != null && string.IsNullOrEmpty(legacyTarget.DetailDraft))
            {
                legacyTarget.DetailDraft = DetailDraft;
            }
            DetailDraft = string.Empty;
        }

        foreach (ReviewIssueRecord issue in Issues)
        {
            issue.PendingFeedback ??= string.Empty;
            issue.DetailDraft ??= string.Empty;
            issue.Versions ??= new List<ReviewIssueVersion>();
            issue.History ??= new List<ReviewIssueHistoryEntry>();
            if (!ReviewIssueStatuses.IsTerminal(issue.Status) && !ReviewIssueStatuses.IsUnresolved(issue.Status))
            {
                issue.Status = ReviewIssueStatuses.Pending;
            }
        }
    }

    public AiReviewState Clone()
    {
        string json = JsonSerializer.Serialize(this, CloneJsonOptions);
        AiReviewState copy = JsonSerializer.Deserialize<AiReviewState>(json, CloneJsonOptions) ?? new AiReviewState();
        copy.Normalize();
        return copy;
    }
}
