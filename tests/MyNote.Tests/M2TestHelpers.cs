using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;

namespace MyNote.Tests;

public sealed class FakeNoteDialogService : INoteDialogService
{
    private readonly object _gate = new();

    public List<string> MessageTitles { get; } = new();
    public List<string> MessageTexts { get; } = new();
    public int ConfirmDeleteCalls { get; private set; }
    public int DirtyCloseDialogCalls { get; private set; }
    public Queue<bool> DeleteAnswers { get; } = new();
    public Queue<DirtyTabCloseDecision> DirtyCloseAnswers { get; } = new();

    public bool DefaultConfirmDelete { get; set; }
    public DirtyTabCloseDecision DefaultDirtyClose { get; set; } = DirtyTabCloseDecision.Cancel;

    public Task<bool> ConfirmDeleteAsync(string noteDisplayName)
    {
        lock (_gate)
        {
            ConfirmDeleteCalls++;
            return Task.FromResult(DeleteAnswers.Count > 0 ? DeleteAnswers.Dequeue() : DefaultConfirmDelete);
        }
    }

    public Task<DirtyTabCloseDecision> ShowDirtyTabCloseDialogAsync(string noteTitle)
    {
        lock (_gate)
        {
            DirtyCloseDialogCalls++;
            return Task.FromResult(DirtyCloseAnswers.Count > 0 ? DirtyCloseAnswers.Dequeue() : DefaultDirtyClose);
        }
    }

    public Task ShowMessageAsync(string title, string message)
    {
        lock (_gate)
        {
            MessageTitles.Add(title);
            MessageTexts.Add(message);
        }

        return Task.CompletedTask;
    }
}

public sealed class WorkspaceTestContext : IDisposable
{
    public required AppPaths Paths { get; init; }
    public required NoteChangeNotifier Notifier { get; init; }
    public required NoteFileService NoteFiles { get; init; }
    public required DraftStore DraftStore { get; init; }
    public required FakeNoteDialogService Dialogs { get; init; }
    public required WorkspaceViewModel Workspace { get; init; }
    public List<NoteSavedEventArgs> SavedEvents { get; } = new();
    public List<NoteRenamedEventArgs> RenamedEvents { get; } = new();
    public List<NoteDeletedEventArgs> DeletedEvents { get; } = new();

    public static WorkspaceTestContext Create(
        TimeSpan? debounceDelay = null,
        IMarkdownPreviewHtmlRenderer? previewRenderer = null,
        IMarkdownPreviewLoopbackServer? previewLoopbackServer = null,
        IClipboardService? clipboardService = null,
        IExternalLinkOpener? externalLinkOpener = null,
        Action<string>? statusReporter = null)
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-m2-test");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var draftStore = new DraftStore(paths, NullAppLogger.Instance);
        var dialogs = new FakeNoteDialogService();
        var workspace = new WorkspaceViewModel(
            paths, noteFiles, draftStore, dialogs, clipboardService, statusReporter, NullAppLogger.Instance, debounceDelay, null,
            previewRenderer, previewLoopbackServer, externalLinkOpener);
        var ctx = new WorkspaceTestContext
        {
            Paths = paths,
            Notifier = notifier,
            NoteFiles = noteFiles,
            DraftStore = draftStore,
            Dialogs = dialogs,
            Workspace = workspace
        };
        notifier.NoteSaved += (_, e) => { lock (ctx.SavedEvents) { ctx.SavedEvents.Add(e); } };
        notifier.NoteRenamed += (_, e) => { lock (ctx.RenamedEvents) { ctx.RenamedEvents.Add(e); } };
        notifier.NoteDeleted += (_, e) => { lock (ctx.DeletedEvents) { ctx.DeletedEvents.Add(e); } };
        return ctx;
    }

    public async Task<WorkspaceViewModel> CreateRestartedWorkspaceAsync(TimeSpan? debounceDelay = null)
    {
        await Task.CompletedTask;
        var store = new DraftStore(Paths, NullAppLogger.Instance);
        var files = new NoteFileService(Paths, Notifier, NullAppLogger.Instance);
        var workspace = new WorkspaceViewModel(
            Paths, files, store, Dialogs, null, null, NullAppLogger.Instance, debounceDelay, null);
        await workspace.InitializeWorkspaceAsync();
        return workspace;
    }

    public void Dispose()
    {
        Workspace.Dispose();
    }

    public static void CleanupRoot(AppPaths paths) => TestModelPaths.SafeDeleteDir(paths.Root);
}
