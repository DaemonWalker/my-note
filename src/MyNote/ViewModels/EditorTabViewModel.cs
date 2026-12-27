using System.Text;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class EditorTabViewModel : ViewModelBase
{
    private bool _suppressDirty;
    private Action<int, int>? _selectAndFocusInView;
    private Action? _focusEditorInView;
    private Func<(int Start, int Length)>? _readSelectionInView;
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public EditorTabViewModel(
        string baseTitle,
        string initialText,
        string? filePath = null,
        string? relativePath = null,
        string? baselineSha256 = null)
    {
        BaseTitle = baseTitle;
        FilePath = filePath != null ? Path.GetFullPath(filePath) : null;
        RelativePath = relativePath;
        BaselineSha256 = baselineSha256;
        Document = new TextDocument();

        _suppressDirty = true;
        try
        {
            Document.Text = initialText;
            Document.UndoStack.MarkAsOriginalFile();
        }
        finally
        {
            _suppressDirty = false;
        }

        Document.TextChanged += OnDocumentTextChanged;
    }

    public string Id { get; } = Guid.NewGuid().ToString("N");

    [ObservableProperty]
    private string _baseTitle = string.Empty;

    [ObservableProperty]
    private string? _filePath;

    public string? RelativePath { get; set; }

    public string? BaselineSha256 { get; set; }

    public DateTimeOffset? BaselineLastWriteTimeUtc { get; set; }

    public TextDocument Document { get; }

    public string Title => IsDirty ? BaseTitle + "*" : BaseTitle;

    [ObservableProperty]
    private bool _isDirty;

    [ObservableProperty]
    private bool _isActiveTab;

    [ObservableProperty]
    private bool _isPreviewMode;

    public bool IsEditorContentVisible => IsActiveTab && !IsPreviewMode;

    public bool IsPreviewContentVisible => IsActiveTab && IsPreviewMode;

    public string? LastRenderedSourceText { get; internal set; }

    public string? CachedBodyHtml { get; internal set; }

    public long GeneratedHtmlVersion { get; internal set; }

    public double PreviewScrollTop { get; set; }

    public string LastRenderedImageFingerprint { get; internal set; } = "0";

    internal bool PreviewDirty { get; set; }

    internal bool PreviewCheckQueued { get; set; }

    internal SemaphoreSlim PreviewRenderGate { get; } = new(1, 1);

    [ObservableProperty]
    private int _selectionStart;

    [ObservableProperty]
    private int _selectionLength;

    [ObservableProperty]
    private string _selectionSnapshotText = string.Empty;

    public int SaveCount { get; private set; }

    public string? LastSavedFilePath { get; private set; }

    public event Action<EditorTabViewModel>? FocusedByUser;

    public Action<EditorTabViewModel>? OnActivateRequested { get; set; }

    public Func<EditorTabViewModel, Task>? OnCloseRequested { get; set; }

    internal SemaphoreSlim SaveGate => _saveGate;

    [RelayCommand]
    private void ActivateTab()
    {
        OnActivateRequested?.Invoke(this);
    }

    [RelayCommand]
    private async Task CloseTabAsync()
    {
        if (OnCloseRequested != null)
        {
            await OnCloseRequested(this);
        }
    }

    public string GetText() => Document.Text;

    public string ReadOriginalSnapshot(int offset, int length)
    {
        int safeOffset = Math.Clamp(offset, 0, Document.TextLength);
        int safeLength = Math.Clamp(length, 0, Document.TextLength - safeOffset);
        ITextSource snapshot = Document.CreateSnapshot(safeOffset, safeLength);
        return snapshot.Text;
    }

    public void SyncSelection(int selectionStart, int selectionLength)
    {
        SelectionStart = Math.Clamp(selectionStart, 0, Document.TextLength);
        SelectionLength = Math.Clamp(selectionLength, 0, Document.TextLength - SelectionStart);
    }

    public void SyncSelectionFromView()
    {
        if (_readSelectionInView != null)
        {
            var (start, length) = _readSelectionInView();
            SyncSelection(start, length);
        }
    }

    public void AttachViewHandlers(
        Action<int, int> selectAndFocus,
        Action focusEditor,
        Func<(int Start, int Length)>? readSelection = null)
    {
        _selectAndFocusInView = selectAndFocus;
        _focusEditorInView = focusEditor;
        _readSelectionInView = readSelection;
        if (SelectionLength > 0)
        {
            _selectAndFocusInView?.Invoke(SelectionStart, SelectionLength);
        }
    }

    public void DetachViewHandlers()
    {
        _selectAndFocusInView = null;
        _focusEditorInView = null;
        _readSelectionInView = null;
    }

    public void FocusEditor()
    {
        _focusEditorInView?.Invoke();
    }

    public void NotifyEditorFocused()
    {
        FocusedByUser?.Invoke(this);
    }

    public void SelectRangeAndFocus(int start, int length)
    {
        int safeStart = Math.Clamp(start, 0, Document.TextLength);
        int safeLength = Math.Clamp(length, 0, Document.TextLength - safeStart);
        SyncSelection(safeStart, safeLength);
        _selectAndFocusInView?.Invoke(safeStart, safeLength);
        _focusEditorInView?.Invoke();
    }

    public void WrapSelection(string prefix, string suffix)
    {
        int start = SelectionStart;
        int length = SelectionLength;
        string selected = length > 0 ? Document.GetText(start, length) : string.Empty;
        string replacement = prefix + selected + suffix;

        Document.UndoStack.StartUndoGroup();
        try
        {
            Document.Replace(start, length, replacement);
        }
        finally
        {
            Document.UndoStack.EndUndoGroup();
        }

        SelectRangeAndFocus(start + prefix.Length, selected.Length);
    }

    public void ReplaceSelectionInSingleUndo(string newText)
    {
        int start = SelectionStart;
        int length = SelectionLength;
        Document.UndoStack.StartUndoGroup();
        try
        {
            Document.Replace(start, length, newText);
        }
        finally
        {
            Document.UndoStack.EndUndoGroup();
        }

        SyncSelection(start + newText.Length, 0);
        SelectRangeAndFocus(start + newText.Length, 0);
    }

    public bool UndoOnce()
    {
        if (!Document.UndoStack.CanUndo)
        {
            return false;
        }

        Document.UndoStack.Undo();
        IsDirty = !Document.UndoStack.IsOriginalFile;
        return true;
    }

    public void LoadSavedBaseline(string text)
    {
        _suppressDirty = true;
        try
        {
            Document.Text = text;
            Document.UndoStack.MarkAsOriginalFile();
            IsDirty = false;
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    public void RestoreDraftBaseline(string draftText, string? baselineSha256)
    {
        _suppressDirty = true;
        try
        {
            Document.Text = draftText;
            Document.UndoStack.MarkAsOriginalFile();
            BaselineSha256 = baselineSha256;
            IsDirty = true;
        }
        finally
        {
            _suppressDirty = false;
        }
    }

    public async Task<bool> SaveAsync(CancellationToken cancellationToken = default)
    {
        string content = await RunOnUiThreadAsync(() => Document.Text).ConfigureAwait(false);
        string targetPath = FilePath ?? throw new InvalidOperationException("当前 Tab 未绑定保存路径。");
        byte[] writtenBytes = await SafeFileWriter.WriteUtf8NoBomAtomicAsync(targetPath, content, cancellationToken).ConfigureAwait(false);
        string newHash = SafeFileWriter.ComputeSha256Hex(writtenBytes);
        DateTimeOffset lastWriteUtc = new(File.GetLastWriteTimeUtc(targetPath), TimeSpan.Zero);

        await RunOnUiThreadAsync(() =>
        {
            if (string.Equals(Document.Text, content, StringComparison.Ordinal))
            {
                Document.UndoStack.MarkAsOriginalFile();
                IsDirty = false;
            }

            BaselineSha256 = newHash;
            BaselineLastWriteTimeUtc = lastWriteUtc;
            SaveCount++;
            LastSavedFilePath = targetPath;
            return true;
        }).ConfigureAwait(false);

        return true;
    }

    public void MarkSavedBaseline(string content)
    {
        if (string.Equals(Document.Text, content, StringComparison.Ordinal))
        {
            Document.UndoStack.MarkAsOriginalFile();
            IsDirty = false;
        }

        BaselineSha256 = SafeFileWriter.ComputeSha256Hex(SafeFileWriter.Utf8NoBom.GetBytes(content));
        if (FilePath != null && File.Exists(FilePath))
        {
            BaselineLastWriteTimeUtc = new DateTimeOffset(File.GetLastWriteTimeUtc(FilePath), TimeSpan.Zero);
            LastSavedFilePath = FilePath;
        }

        SaveCount++;
    }

    private static Task<T> RunOnUiThreadAsync<T>(Func<T> action)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            return Task.FromResult(action());
        }

        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    partial void OnBaseTitleChanged(string value)
    {
        OnPropertyChanged(nameof(Title));
    }

    partial void OnIsDirtyChanged(bool value)
    {
        OnPropertyChanged(nameof(Title));
    }

    partial void OnIsPreviewModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEditorContentVisible));
        OnPropertyChanged(nameof(IsPreviewContentVisible));
    }

    partial void OnIsActiveTabChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEditorContentVisible));
        OnPropertyChanged(nameof(IsPreviewContentVisible));
    }

    private void OnDocumentTextChanged(object? sender, EventArgs e)
    {
        if (!_suppressDirty)
        {
            IsDirty = true;
        }
    }

    internal void DetachDocumentEvents()
    {
        Document.TextChanged -= OnDocumentTextChanged;
    }
}
