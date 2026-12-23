namespace MyNote.Models;

public sealed class WorkspaceDraftState
{
    public int SchemaVersion { get; set; } = 1;
    public long Generation { get; set; }
    public string? ActiveNoteRelativePath { get; set; }
    public string? SelectedMonth { get; set; }
    public List<WorkspaceDraftEntry> Tabs { get; set; } = new();

    public WorkspaceDraftState DeepClone() => new()
    {
        SchemaVersion = SchemaVersion,
        Generation = Generation,
        ActiveNoteRelativePath = ActiveNoteRelativePath,
        SelectedMonth = SelectedMonth,
        Tabs = Tabs.Select(t => t.DeepClone()).ToList()
    };
}

public sealed class WorkspaceDraftEntry
{
    public string RelativePath { get; set; } = string.Empty;
    public bool IsDirty { get; set; }
    public string? DraftContent { get; set; }
    public string? BaselineSha256 { get; set; }
    public DateTimeOffset? BaselineLastWriteTimeUtc { get; set; }
    public long Generation { get; set; }

    public WorkspaceDraftEntry DeepClone() => (WorkspaceDraftEntry)MemberwiseClone();
}
