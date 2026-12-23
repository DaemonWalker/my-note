using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using AvaloniaEdit;
using MyNote.ViewModels;

namespace MyNote.Views;

public partial class MainWindow : Window
{
    private readonly Dictionary<TextEditor, EditorTabViewModel> _editorBindings = new();

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnWindowKeyDownTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
        Closing += (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                vm.ModelSetup?.CancelActiveDownload();
            }
        };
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
        }

        if (editor.DataContext is EditorTabViewModel tab)
        {
            _editorBindings[editor] = tab;
            editor.GotFocus += OnBoundEditorGotFocus;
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
                () => editor.TextArea.Focus(NavigationMethod.Unspecified, KeyModifiers.None));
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
