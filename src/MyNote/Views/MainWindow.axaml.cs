using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AvaloniaEdit;
using MyNote.Infrastructure;
using MyNote.Services;
using MyNote.ViewModels;

namespace MyNote.Views;

public partial class MainWindow : Window
{
    private readonly Dictionary<TextEditor, EditorTabViewModel> _editorBindings = new();
    private bool _closingInProgress;
    private bool _allowCloseAfterDraftWrite;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnWindowKeyDownTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
        Closing += OnMainWindowClosing;
    }

    private async void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        vm.ModelSetup?.CancelActiveDownload();
        if (!vm.Workspace.IsDraftCacheEnabled || _allowCloseAfterDraftWrite)
        {
            return;
        }

        e.Cancel = true;
        if (_closingInProgress)
        {
            return;
        }

        _closingInProgress = true;
        try
        {
            await vm.Workspace.PersistOnExitAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (App.Services?.GetService(typeof(IAppLogger)) as IAppLogger)
                ?.Log(AppLogLevel.Error, "退出时写入草稿缓存失败", ex);
        }
        finally
        {
            _allowCloseAfterDraftWrite = true;
            _closingInProgress = false;
            Dispatcher.UIThread.Post(() => Close(), DispatcherPriority.Normal);
        }
    }

    private void OnHeadingMenuItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string tag } && DataContext is MainWindowViewModel vm)
        {
            int level = int.TryParse(tag, out int parsed) ? parsed : 1;
            vm.Workspace.ApplyFormatting(MarkdownFormatKind.Heading, level);
        }
    }

    private void OnEditorDataContextChanged(object? sender, EventArgs e)
    {
        if (sender is not TextEditor editor)
        {
            return;
        }

        if (_editorBindings.Remove(editor, out EditorTabViewModel? oldTab))
        {
            oldTab.DetachViewHandlers();
            editor.GotFocus -= OnBoundEditorGotFocus;
            editor.TextArea.SelectionChanged -= OnEditorTextAreaSelectionChanged;
        }

        if (editor.DataContext is EditorTabViewModel tab)
        {
            _editorBindings[editor] = tab;
            editor.GotFocus += OnBoundEditorGotFocus;
            editor.TextArea.SelectionChanged += OnEditorTextAreaSelectionChanged;
            editor.TextArea.SelectionBrush = new Avalonia.Media.SolidColorBrush(
                Avalonia.Media.Color.Parse("#DDD6C1"));
            tab.AttachViewHandlers(
                (start, length) =>
                {
                    editor.Select(start, length);
                    if (editor.Document != null)
                    {
                        var loc = editor.Document.GetLocation(start);
                        editor.ScrollTo(loc.Line, loc.Column);
                    }

                    editor.TextArea.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
                },
                () => editor.TextArea.Focus(NavigationMethod.Unspecified, KeyModifiers.None),
                () => (editor.SelectionStart, editor.SelectionLength));
        }
    }

    private void OnEditorTextAreaSelectionChanged(object? sender, EventArgs e)
    {
        if (sender is AvaloniaEdit.Editing.TextArea area)
        {
            foreach (var pair in _editorBindings)
            {
                if (ReferenceEquals(pair.Key.TextArea, area))
                {
                    pair.Value.SyncSelection(pair.Key.SelectionStart, pair.Key.SelectionLength);
                    break;
                }
            }
        }
    }

    private void OnBoundEditorGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (sender is TextEditor editor && _editorBindings.TryGetValue(editor, out EditorTabViewModel? tab))
        {
            tab.NotifyEditorFocused();
        }
    }

    private void OnEditorDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is TextEditor editor && _editorBindings.Remove(editor, out EditorTabViewModel? tab))
        {
            tab.DetachViewHandlers();
            editor.GotFocus -= OnBoundEditorGotFocus;
            editor.TextArea.SelectionChanged -= OnEditorTextAreaSelectionChanged;
        }
    }

    private void OnNotesSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if (!vm.SearchPanel.IsSearching)
        {
            e.Handled = true;
            _ = vm.SearchPanel.SearchCommand.ExecuteAsync(null);
        }
    }

    private void OnWindowKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && (e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            e.Handled = true;
            if (DataContext is MainWindowViewModel vm)
            {
                _ = vm.Workspace.SaveActiveTabAsync();
            }
        }
    }
}
