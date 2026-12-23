namespace MyNote.Models;

public sealed record NoteInfo(
    string FilePath,
    string RelativePath,
    string FileName,
    string Title,
    string Month,
    DateTimeOffset LastWriteTimeUtc,
    long Length);

public sealed record NoteMonthGroupData(
    string Month,
    IReadOnlyList<NoteInfo> Notes);

public sealed class NoteSavedEventArgs : EventArgs
{
    public required string NotePath { get; init; }
    public required string RelativePath { get; init; }
    public required long SaveSequence { get; init; }
    public required DateTimeOffset SavedAtUtc { get; init; }
}

public sealed class NoteRenamedEventArgs : EventArgs
{
    public required string OldPath { get; init; }
    public required string NewPath { get; init; }
    public required string OldRelativePath { get; init; }
    public required string NewRelativePath { get; init; }
    public required DateTimeOffset ChangedAtUtc { get; init; }
}

public sealed class NoteDeletedEventArgs : EventArgs
{
    public required string NotePath { get; init; }
    public required string RelativePath { get; init; }
    public required string TrashPath { get; init; }
    public required DateTimeOffset DeletedAtUtc { get; init; }
}
