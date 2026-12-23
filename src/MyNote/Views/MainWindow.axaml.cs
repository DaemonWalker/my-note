using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using MyNote.Infrastructure;
using MyNote.Services;
using MyNote.ViewModels;
using System.ComponentModel;

namespace MyNote.Views;

public partial class MainWindow : Window
{
    private readonly Dictionary<TextEditor, EditorTabViewModel> _editorBindings = new();
    private bool _closingInProgress;
    private bool _allowCloseAfterDraftWrite;
    private MainWindowViewModel? _observedViewModel;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnWindowKeyDownTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
        Closing += OnMainWindowClosing;
        PropertyChanged += OnWindowPropertyChanged;
        UpdateTitleBarMaximizeIcon();
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty)
        {
            UpdateTitleBarMaximizeIcon();
        }
    }

    private void UpdateTitleBarMaximizeIcon()
    {
        bool maximized = WindowState == WindowState.Maximized;
        MaximizeIcon.IsVisible = !maximized;
        RestoreIcon.IsVisible = maximized;
        string label = maximized ? "还原" : "最大化";
        ToolTip.SetTip(TitleBarMaximizeButton, label);
        AutomationProperties.SetName(TitleBarMaximizeButton, label);
    }

    private void ToggleMaximizeWindow()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnTitleBarMinimizeButtonClick(object? sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void OnTitleBarMaximizeButtonClick(object? sender, RoutedEventArgs e)
    {
        ToggleMaximizeWindow();
    }

    private void OnTitleBarCloseButtonClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (e.Source is Visual source
            && (source is Button || source.GetVisualAncestors().OfType<Button>().Any()))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            e.Handled = true;
            ToggleMaximizeWindow();
            return;
        }

        if (e.ClickCount == 1)
        {
            BeginMoveDrag(e);
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_observedViewModel != null)
        {
            _observedViewModel.Settings.PropertyChanged -= OnSettingsPropertyChangedForProfileCombo;
        }

        _observedViewModel = DataContext as MainWindowViewModel;
        if (_observedViewModel != null)
        {
            _observedViewModel.Settings.PropertyChanged += OnSettingsPropertyChangedForProfileCombo;
            SyncActiveProfileComboSelection(_observedViewModel);
        }
    }

    private void OnSettingsPropertyChangedForProfileCombo(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SettingsViewModel.ActiveProfileId) or nameof(SettingsViewModel.ProfileItems)
            && DataContext is MainWindowViewModel vm)
        {
            Dispatcher.UIThread.Post(() => SyncActiveProfileComboSelection(vm), DispatcherPriority.Background);
        }
    }

    private void SyncActiveProfileComboSelection(MainWindowViewModel vm)
    {
        ModelProfileListItemViewModel? target = vm.Settings.ProfileItems
            .FirstOrDefault(p => string.Equals(p.Id, vm.Settings.ActiveProfileId, StringComparison.Ordinal));
        if (!ReferenceEquals(ActiveProfileComboBox.SelectedItem, target))
        {
            ActiveProfileComboBox.SelectedItem = target;
        }
    }

    private async void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if (_allowCloseAfterDraftWrite)
        {
            return;
        }

        vm.ModelSetup?.CancelActiveDownload();
        e.Cancel = true;
        if (_closingInProgress)
        {
            return;
        }

        _closingInProgress = true;
        try
        {
            await vm.ShutdownChatAsync().ConfigureAwait(false);
            if (vm.Workspace.IsDraftCacheEnabled)
            {
                await vm.Workspace.PersistOnExitAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            (App.Services?.GetService(typeof(IAppLogger)) as IAppLogger)
                ?.Log(AppLogLevel.Error, "退出时写入草稿/会话缓存失败", ex);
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
            MarkdownHighlighting.Apply(editor);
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

    private void OnActiveProfileComboBoxSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm
            && ActiveProfileComboBox.SelectedItem is ModelProfileListItemViewModel item
            && !string.Equals(item.Id, vm.Settings.ActiveProfileId, StringComparison.Ordinal))
        {
            _ = vm.Settings.SelectActiveProfileAsync(item.Id);
        }
    }

    private void OnNewNoteNameBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainWindowViewModel vm
            && vm.Workspace.Notes.CreateNewNoteCommand.CanExecute(null))
        {
            e.Handled = true;
            vm.Workspace.Notes.CreateNewNoteCommand.Execute(null);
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
        else if (e.Key == Key.B && (e.KeyModifiers & KeyModifiers.Control) != 0
            && (e.KeyModifiers & (KeyModifiers.Alt | KeyModifiers.Shift)) == 0)
        {
            e.Handled = true;
            if (DataContext is MainWindowViewModel vm && vm.ToggleLeftPanelCommand.CanExecute(null))
            {
                vm.ToggleLeftPanelCommand.Execute(null);
            }
        }
    }
}
