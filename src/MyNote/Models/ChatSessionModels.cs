using System.Text.Json.Serialization;
using MyNote.Services;

namespace MyNote.Models;

public static class ChatSessionIds
{
    public const string Qa = "qa";
    public const string Expansion = "expansion";
    public const string ExpansionHistoryPrefix = "expansion-history:";
}

public sealed record ChatSessionSummary(
    string SessionId,
    DateTimeOffset UpdatedAt,
    int MessageCount,
    string Preview,
    string? SourceNoteRelativePath);

public static class ChatRoles
{
    public const string User = "user";
    public const string Assistant = "assistant";
    public const string Tool = "tool";
}

public sealed class ReferenceSnapshot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string NoteRelativePath { get; set; } = string.Empty;
    public string NoteTitle { get; set; } = string.Empty;
    public string HeadingPath { get; set; } = string.Empty;
    public int StartOffset { get; set; }
    public int EndOffset { get; set; }
    public string Text { get; set; } = string.Empty;
    public double Score { get; set; }
    public int LineHint { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public List<long> SourceChunkIds { get; set; } = new();

    [JsonIgnore]
    public int Length => Math.Max(0, EndOffset - StartOffset);

    public string NoteFileName
    {
        get
        {
            string normalized = NoteRelativePath.Replace('\\', '/');
            int slash = normalized.LastIndexOf('/');
            return slash >= 0 && slash + 1 < normalized.Length ? normalized[(slash + 1)..] : normalized;
        }
    }

    public static ReferenceSnapshot FromSearchItem(SearchResultItem item)
    {
        return new ReferenceSnapshot
        {
            Id = Guid.NewGuid().ToString("N"),
            NoteRelativePath = item.RelativePath.Replace('\\', '/'),
            NoteTitle = item.NoteTitle,
            HeadingPath = item.HeadingPath ?? string.Empty,
            StartOffset = item.MergedStartOffset,
            EndOffset = item.MergedEndOffset,
            Text = item.Text,
            Score = item.RepresentativeScore,
            LineHint = item.LineHint,
            ContentHash = SafeFileWriter.ComputeSha256Hex(SafeFileWriter.Utf8NoBom.GetBytes(item.Text)),
            SourceChunkIds = item.SourceChunks.Select(c => c.ChunkId).ToList()
        };
    }

    public ReferenceSnapshot Clone()
    {
        return new ReferenceSnapshot
        {
            Id = Id,
            NoteRelativePath = NoteRelativePath,
            NoteTitle = NoteTitle,
            HeadingPath = HeadingPath,
            StartOffset = StartOffset,
            EndOffset = EndOffset,
            Text = Text,
            Score = Score,
            LineHint = LineHint,
            ContentHash = ContentHash,
            SourceChunkIds = new List<long>(SourceChunkIds)
        };
    }
}

public sealed class ChatMessageData
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string SessionId { get; set; } = string.Empty;
    public string Role { get; set; } = ChatRoles.User;
    public string Content { get; set; } = string.Empty;
    public string? QuotedText { get; set; }
    public bool HasSourceSelection { get; set; }
    public string? SourceNoteRelativePath { get; set; }
    public int? SourceStartOffset { get; set; }
    public int? SourceEndOffset { get; set; }
    public string? SourceTextSnapshot { get; set; }
    public long Sequence { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool IsStopped { get; set; }
    public List<ReferenceSnapshot> References { get; set; } = new();
    public List<string> AddedReferenceIds { get; set; } = new();
    public List<ToolCallInfo> ToolCalls { get; set; } = new();
    public string? ToolCallId { get; set; }
    public string? ToolReceiptJson { get; set; }
    public string? ModelContextText { get; set; }

    [JsonIgnore]
    public bool IsUser => Role == ChatRoles.User;

    [JsonIgnore]
    public bool IsAssistant => Role == ChatRoles.Assistant;

    [JsonIgnore]
    public bool IsTool => Role == ChatRoles.Tool;

    public ChatMessageData Clone()
    {
        return new ChatMessageData
        {
            Id = Id,
            SessionId = SessionId,
            Role = Role,
            Content = Content,
            QuotedText = QuotedText,
            HasSourceSelection = HasSourceSelection,
            SourceNoteRelativePath = SourceNoteRelativePath,
            SourceStartOffset = SourceStartOffset,
            SourceEndOffset = SourceEndOffset,
            SourceTextSnapshot = SourceTextSnapshot,
            Sequence = Sequence,
            CreatedAt = CreatedAt,
            IsStopped = IsStopped,
            References = References.Select(r => r.Clone()).ToList(),
            AddedReferenceIds = new List<string>(AddedReferenceIds),
            ToolCalls = ToolCalls.Select(t => t.Clone()).ToList(),
            ToolCallId = ToolCallId,
            ToolReceiptJson = ToolReceiptJson,
            ModelContextText = ModelContextText
        };
    }
}

public sealed class ChatRequestHeaderRecord
{
    public int Index { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string Reason { get; set; } = "initial";
    public string ModelName { get; set; } = string.Empty;
    public string SystemPrompt { get; set; } = string.Empty;
    public string ToolsJson { get; set; } = "[]";
    public long ThroughSequence { get; set; }
    public string? TrailingUserMessage { get; set; }
    public string MessagesSha256 { get; set; } = string.Empty;

    public ChatRequestHeaderRecord Clone() => new()
    {
        Index = Index,
        CreatedAt = CreatedAt,
        Reason = Reason,
        ModelName = ModelName,
        SystemPrompt = SystemPrompt,
        ToolsJson = ToolsJson,
        ThroughSequence = ThroughSequence,
        TrailingUserMessage = TrailingUserMessage,
        MessagesSha256 = MessagesSha256
    };
}

public sealed class ChatSessionData
{
    public string SessionId { get; set; } = string.Empty;
    public List<ChatMessageData> Messages { get; set; } = new();
    public bool ReferenceNotesEnabled { get; set; } = true;
    public string ExpansionMode { get; set; } = ExpansionModes.Auto;
    public ExpansionWorkflowSnapshot ExpansionWorkflow { get; set; } = new();
    public AiReviewState ReviewState { get; set; } = new();
    public List<ChatRequestHeaderRecord> RequestHeaders { get; set; } = new();

    [JsonIgnore]
    public ExpansionSpec? ExpansionSpec
    {
        get => ExpansionWorkflow.Spec;
        set => ExpansionWorkflow.Spec = value;
    }

    [JsonIgnore]
    public string ExecutionMode
    {
        get => ExpansionWorkflow.ExecutionMode;
        set => ExpansionWorkflow.ExecutionMode = value;
    }

    [JsonIgnore]
    public ExpansionPlan? ExpansionPlan
    {
        get => ExpansionWorkflow.Plan;
        set => ExpansionWorkflow.Plan = value;
    }

    [JsonIgnore]
    public ExpansionOutline? ExpansionOutline
    {
        get => ExpansionWorkflow.Outline;
        set => ExpansionWorkflow.Outline = value;
    }

    [JsonIgnore]
    public ExpansionReviewState? ExpansionReview
    {
        get => ExpansionWorkflow.Review;
        set => ExpansionWorkflow.Review = value;
    }

    public string InitialKnowledgeText { get; set; } = string.Empty;
    public string InitialPrompt { get; set; } = string.Empty;
    public string? SourceNoteRelativePath { get; set; }
    public int? SourceStartOffset { get; set; }
    public int? SourceEndOffset { get; set; }
    public string? SourceTextSnapshot { get; set; }
    public List<ReferenceSnapshot> OriginalReferences { get; set; } = new();
    public List<ReferenceSnapshot> AccumulatedReferences { get; set; } = new();

    [JsonIgnore]
    public bool HasSourceSelection => !string.IsNullOrWhiteSpace(SourceNoteRelativePath);

    public string? ResolveSourceNotePath(string notesDirectory)
    {
        if (!HasSourceSelection)
        {
            return null;
        }

        return NotePathUtility.ResolveFromNotesRelativePath(notesDirectory, SourceNoteRelativePath!);
    }

    public void ClearExpansionHistoryAndSource(bool resetReferenceSwitch = true)
    {
        Messages.Clear();
        InitialKnowledgeText = string.Empty;
        InitialPrompt = string.Empty;
        SourceNoteRelativePath = null;
        SourceStartOffset = null;
        SourceEndOffset = null;
        SourceTextSnapshot = null;
        OriginalReferences = new List<ReferenceSnapshot>();
        AccumulatedReferences = new List<ReferenceSnapshot>();
        ExpansionMode = ExpansionModes.Auto;
        ExpansionWorkflow = new ExpansionWorkflowSnapshot();
        ReviewState = new AiReviewState();
        RequestHeaders = new List<ChatRequestHeaderRecord>();
        if (resetReferenceSwitch)
        {
            ReferenceNotesEnabled = true;
        }
    }

    public ChatSessionData Clone()
    {
        return new ChatSessionData
        {
            SessionId = SessionId,
            Messages = Messages.OrderBy(m => m.Sequence).Select(m => m.Clone()).ToList(),
            ReferenceNotesEnabled = ReferenceNotesEnabled,
            ExpansionMode = ExpansionModes.Normalize(ExpansionMode),
            ExpansionWorkflow = (ExpansionWorkflow ?? new ExpansionWorkflowSnapshot()).Clone(),
            ReviewState = (ReviewState ?? new AiReviewState()).Clone(),
            InitialKnowledgeText = InitialKnowledgeText,
            InitialPrompt = InitialPrompt,
            SourceNoteRelativePath = SourceNoteRelativePath,
            SourceStartOffset = SourceStartOffset,
            SourceEndOffset = SourceEndOffset,
            SourceTextSnapshot = SourceTextSnapshot,
            OriginalReferences = OriginalReferences.Select(r => r.Clone()).ToList(),
            AccumulatedReferences = AccumulatedReferences.Select(r => r.Clone()).ToList(),
            RequestHeaders = (RequestHeaders ?? new List<ChatRequestHeaderRecord>()).Select(r => r.Clone()).ToList()
        };
    }
}
