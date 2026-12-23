namespace MyNote.Services;

public enum DirtyTabCloseDecision
{
    SaveAndClose,
    Discard,
    Cancel
}

public interface INoteDialogService
{
    Task<bool> ConfirmDeleteAsync(string noteDisplayName);
    Task<DirtyTabCloseDecision> ShowDirtyTabCloseDialogAsync(string noteTitle);
    Task ShowMessageAsync(string title, string message);
}

public sealed class NullNoteDialogService : INoteDialogService
{
    public static readonly NullNoteDialogService Instance = new();
    public Task<bool> ConfirmDeleteAsync(string noteDisplayName) => Task.FromResult(false);
    public Task<DirtyTabCloseDecision> ShowDirtyTabCloseDialogAsync(string noteTitle) => Task.FromResult(DirtyTabCloseDecision.Cancel);
    public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
}
