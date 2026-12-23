using System.Text;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MyNote.ViewModels;

public partial class EditorTabViewModel : ViewModelBase
{
    private bool _suppressDirty;
    private Action<int, int>? _selectAndFocusInView;
    private Action? _focusEditorInView;

    public EditorTabViewModel(
        string baseTitle,
        string initialText,
        string? filePath = null)
    {
        BaseTitle = baseTitle;
        FilePath = filePath;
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

    public string BaseTitle { get; }

    public string? FilePath { get; set; }

    public TextDocument Document { get; }

    public string Title => IsDirty ? BaseTitle + "*" : BaseTitle;

    [ObservableProperty]
    private bool _isDirty;

    [ObservableProperty]
    private bool _isActiveTab;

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

    [RelayCommand]
    private void ActivateTab()
    {
        OnActivateRequested?.Invoke(this);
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

    public void AttachViewHandlers(Action<int, int> selectAndFocus, Action focusEditor)
    {
        _selectAndFocusInView = selectAndFocus;
        _focusEditorInView = focusEditor;
    }

    public void DetachViewHandlers()
    {
        _selectAndFocusInView = null;
        _focusEditorInView = null;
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
        _focusEditorInView?.Invoke();
    }

    public bool UndoOnce()
    {
        if (!Document.UndoStack.CanUndo)
        {
            return false;
        }

        Document.UndoStack.Undo();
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

    public async Task<bool> SaveAsync(CancellationToken cancellationToken = default)
    {
        string content = await RunOnUiThreadAsync(() => Document.Text);
        string targetPath = FilePath ?? throw new InvalidOperationException("当前冒烟 Tab 未绑定保存路径。");

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        string tempFile = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tempFile, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(tempFile, targetPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch
            {
            }
        }

        await RunOnUiThreadAsync(() =>
        {
            Document.UndoStack.MarkAsOriginalFile();
            IsDirty = false;
            SaveCount++;
            LastSavedFilePath = targetPath;
            return true;
        });

        return true;
    }

    private static Task<T> RunOnUiThreadAsync<T>(Func<T> action)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            return Task.FromResult(action());
        }

        return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    partial void OnIsDirtyChanged(bool value)
    {
        OnPropertyChanged(nameof(Title));
    }

    private void OnDocumentTextChanged(object? sender, EventArgs e)
    {
        if (!_suppressDirty)
        {
            IsDirty = true;
        }
    }
}
