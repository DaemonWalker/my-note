using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using MyNote.Infrastructure;
using MyNote.Models;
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
        LeftPanelSplitter.DragCompleted += async (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                double width = ShellColumnsGrid.ColumnDefinitions[1].Width.Value;
                vm.SetLeftPanelWidth(width);
                await vm.SaveLeftPanelWidthAsync().ConfigureAwait(false);
            }
        };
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
            && (source is Button or ComboBox
                || source.GetVisualAncestors().Any(a => a is Button or ComboBox)))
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
            _observedViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
        }

        _observedViewModel = DataContext as MainWindowViewModel;
        if (_observedViewModel != null)
        {
            _observedViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
            ApplyLeftPanelWidth(_observedViewModel);
        }
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.LeftPanelWidth)
            or nameof(MainWindowViewModel.IsLeftPanelCollapsed)
            && sender is MainWindowViewModel vm)
        {
            ApplyLeftPanelWidth(vm);
        }
    }

    private void ApplyLeftPanelWidth(MainWindowViewModel vm)
    {
        ColumnDefinition column = ShellColumnsGrid.ColumnDefinitions[1];
        if (vm.IsLeftPanelCollapsed)
        {
            column.MinWidth = 0;
            column.Width = new GridLength(0);
        }
        else
        {
            column.MinWidth = AppSettings.MinLeftPanelWidth;
            column.MaxWidth = AppSettings.MaxLeftPanelWidth;
            column.Width = new GridLength(vm.LeftPanelWidth);
        }
    }

    private async void OnLeftPanelSplitterDoubleTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        if (DataContext is MainWindowViewModel vm)
        {
            await vm.ResetLeftPanelWidthAsync().ConfigureAwait(false);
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
                    int safeStart = editor.Document != null ? Math.Clamp(start, 0, editor.Document.TextLength) : 0;
                    int safeLength = editor.Document != null ? Math.Clamp(length, 0, editor.Document.TextLength - safeStart) : 0;
                    editor.Select(safeStart, safeLength);
                    if (editor.Document != null)
                    {
                        var loc = editor.Document.GetLocation(safeStart);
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

    private void OnActiveProfileMenuButtonClick(object? sender, RoutedEventArgs e)
    {
        if (ActiveProfileMenuButton.Flyout is Flyout flyout && !flyout.IsOpen)
        {
            flyout.ShowAt(ActiveProfileMenuButton);
        }
    }

    private async void OnProfileFlyoutItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id } && DataContext is MainWindowViewModel vm)
        {
            if (ActiveProfileMenuButton.Flyout is Flyout flyout)
            {
                flyout.Hide();
            }

            if (!string.Equals(id, vm.Settings.ActiveProfileId, StringComparison.Ordinal))
            {
                await vm.Settings.SelectActiveProfileAsync(id);
            }
        }
    }

    private void OnManageApiProfilesClick(object? sender, RoutedEventArgs e)
    {
        if (ActiveProfileMenuButton.Flyout is Flyout flyout)
        {
            flyout.Hide();
        }

        if (DataContext is MainWindowViewModel vm)
        {
            vm.OpenApiSettingsCommand.Execute(null);
        }
    }

    private void OnBeginNewNoteButtonClick(object? sender, RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(() => NewNoteNameBox.Focus(NavigationMethod.Unspecified, KeyModifiers.None),
            DispatcherPriority.Input);
    }

    private void OnNewNoteNameBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            vm.Workspace.Notes.CancelNewNoteCommand.Execute(null);
        }
        else if (e.Key == Key.Enter && vm.Workspace.Notes.CreateNewNoteCommand.CanExecute(null))
        {
            e.Handled = true;
            vm.Workspace.Notes.CreateNewNoteCommand.Execute(null);
        }
    }

    private void OnBeginNoteRenameClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm
            && sender is MenuItem { DataContext: NoteListItemViewModel item })
        {
            vm.Workspace.Notes.BeginRename(item);
        }
    }

    private async void OnDeleteNoteClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm
            && sender is MenuItem { DataContext: NoteListItemViewModel item })
        {
            vm.Workspace.Notes.SelectItem(item);
            await vm.Workspace.Notes.DeleteSelectedNoteAsync();
        }
    }

    private async void OnRenameNoteButtonClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm
            && sender is Control { DataContext: NoteListItemViewModel item })
        {
            await vm.Workspace.Notes.RenameItemAsync(item);
        }
    }

    private void OnCancelNoteRenameClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.Workspace.Notes.CancelRename();
        }
    }

    private async void OnRenameNoteNameBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            vm.Workspace.Notes.CancelRename();
        }
        else if (e.Key == Key.Enter && sender is Control { DataContext: NoteListItemViewModel item })
        {
            e.Handled = true;
            await vm.Workspace.Notes.RenameItemAsync(item);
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
