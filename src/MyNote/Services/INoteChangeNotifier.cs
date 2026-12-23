using MyNote.Models;

namespace MyNote.Services;

public interface INoteChangeNotifier
{
    event EventHandler<NoteSavedEventArgs>? NoteSaved;
    event EventHandler<NoteRenamedEventArgs>? NoteRenamed;
    event EventHandler<NoteDeletedEventArgs>? NoteDeleted;

    long CurrentSaveSequence { get; }
    void PublishSaved(string notePath, string relativePath);
    void PublishRenamed(string oldPath, string newPath, string oldRelativePath, string newRelativePath);
    void PublishDeleted(string notePath, string relativePath, string trashPath);
}

public sealed class NoteChangeNotifier : INoteChangeNotifier
{
    private long _saveSequence;

    public event EventHandler<NoteSavedEventArgs>? NoteSaved;
    public event EventHandler<NoteRenamedEventArgs>? NoteRenamed;
    public event EventHandler<NoteDeletedEventArgs>? NoteDeleted;

    public long CurrentSaveSequence => Interlocked.Read(ref _saveSequence);

    public void PublishSaved(string notePath, string relativePath)
    {
        long sequence = Interlocked.Increment(ref _saveSequence);
        NoteSaved?.Invoke(this, new NoteSavedEventArgs
        {
            NotePath = Path.GetFullPath(notePath),
            RelativePath = relativePath,
            SaveSequence = sequence,
            SavedAtUtc = DateTimeOffset.UtcNow
        });
    }

    public void PublishRenamed(string oldPath, string newPath, string oldRelativePath, string newRelativePath)
    {
        NoteRenamed?.Invoke(this, new NoteRenamedEventArgs
        {
            OldPath = Path.GetFullPath(oldPath),
            NewPath = Path.GetFullPath(newPath),
            OldRelativePath = oldRelativePath,
            NewRelativePath = newRelativePath,
            ChangedAtUtc = DateTimeOffset.UtcNow
        });
    }

    public void PublishDeleted(string notePath, string relativePath, string trashPath)
    {
        NoteDeleted?.Invoke(this, new NoteDeletedEventArgs
        {
            NotePath = Path.GetFullPath(notePath),
            RelativePath = relativePath,
            TrashPath = Path.GetFullPath(trashPath),
            DeletedAtUtc = DateTimeOffset.UtcNow
        });
    }
}
