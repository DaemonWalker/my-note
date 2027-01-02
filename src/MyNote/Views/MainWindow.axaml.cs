using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using System.ComponentModel;
using System.Windows.Input;

namespace MyNote.Views;

internal enum MacCloseBehavior
{
    PersistAndClose,
    HideAndKeepRunning,
    AllowImmediateClose
}

public partial class MainWindow : Window
{
    private readonly Dictionary<TextEditor, EditorTabViewModel> _editorBindings = new();
    private readonly object _draftPersistenceSync = new();
    private Task? _draftPersistenceTask;
    private bool _closingInProgress;
    private bool _allowCloseAfterDraftWrite;
    private bool _forceExitAfterPersisted;
    private MainWindowViewModel? _observedViewModel;
    private WorkspaceViewModel? _previewWorkspace;
    private IMarkdownPreviewPresenter? _boundPreviewPresenter;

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
        Closed += OnMainWindowClosed;
        if (OperatingSystem.IsMacOS())
        {
            WindowDecorations = WindowDecorations.Full;
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = 36;
            TitleBarBrandPanel.Margin = new Thickness(76, 0, 0, 0);
            TitleBarMinimizeButton.IsVisible = false;
            TitleBarMaximizeButton.IsVisible = false;
            TitleBarCloseButton.IsVisible = false;
        }

        ApplyShortcutHintText();
        ConfigurePreviewPresenter();
        UpdateTitleBarMaximizeIcon();
    }

    private void ApplyShortcutHintText()
    {
        ToolTip.SetTip(ExpandLeftPanelButton, $"展开侧边栏 ({ShortcutText.Sidebar})");
        ToolTip.SetTip(CollapseLeftPanelButton, $"收起侧边栏 ({ShortcutText.Sidebar})");
        ToolTip.SetTip(ToggleLeftPanelButton, $"显示/隐藏侧边栏 ({ShortcutText.Sidebar})");
        ToolTip.SetTip(SaveActiveButton, $"保存当前笔记 ({ShortcutText.Save})");
        EmptyEditorPlaceholder.Text =
            $"尚未打开笔记\n\n在左侧输入文件名新建笔记，或点击已有笔记开始写作。\n正文通过 {ShortcutText.Save} 手动保存。";
    }

    internal TextBlock EmptyStateHintText => EmptyEditorPlaceholder;

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        UnwirePreviewPresenter();
        MarkdownPreviewPresenter.Dispose();
    }

    internal void ConfigurePreviewPresenter(IMarkdownPreviewPresenter? presenterOverride = null)
    {
        UnwirePreviewPresenter();
        _previewWorkspace = (DataContext as MainWindowViewModel)?.Workspace;
        IMarkdownPreviewPresenter active = presenterOverride ?? MarkdownPreviewPresenter;
        _boundPreviewPresenter = active;
        active.LinkClicked += OnPreviewLinkClicked;
        active.ShortcutRequested += OnPreviewShortcutRequested;
        active.CopyCodeRequested += OnPreviewCopyCodeRequested;
        active.ScrollChanged += OnPreviewScrollChanged;
        if (ReferenceEquals(active, MarkdownPreviewPresenter))
        {
            MarkdownPreviewPresenter.ReturnToEditRequested += OnPreviewReturnToEditRequested;
        }

        if (_previewWorkspace != null)
        {
            _previewWorkspace.PreviewPresenter = active;
            _previewWorkspace.PreviewToggleLeftPanelRequested += OnPreviewToggleLeftPanelRequested;
        }
    }

    private void UnwirePreviewPresenter()
    {
        if (_boundPreviewPresenter != null)
        {
            _boundPreviewPresenter.LinkClicked -= OnPreviewLinkClicked;
            _boundPreviewPresenter.ShortcutRequested -= OnPreviewShortcutRequested;
            _boundPreviewPresenter.CopyCodeRequested -= OnPreviewCopyCodeRequested;
            _boundPreviewPresenter.ScrollChanged -= OnPreviewScrollChanged;
            if (ReferenceEquals(_boundPreviewPresenter, MarkdownPreviewPresenter))
            {
                MarkdownPreviewPresenter.ReturnToEditRequested -= OnPreviewReturnToEditRequested;
            }

            _boundPreviewPresenter = null;
        }

        if (_previewWorkspace != null)
        {
            _previewWorkspace.PreviewToggleLeftPanelRequested -= OnPreviewToggleLeftPanelRequested;
            if (_previewWorkspace.PreviewPresenter == MarkdownPreviewPresenter)
            {
                _previewWorkspace.PreviewPresenter = null;
            }

            _previewWorkspace = null;
        }
    }

    private void OnPreviewLinkClicked(object? sender, MarkdownPreviewLinkEventArgs e)
    {
        if (_previewWorkspace != null) _ = _previewWorkspace.HandlePreviewLinkAsync(e.Href, e.Label, e.TabId);
    }

    private void OnPreviewShortcutRequested(object? sender, MarkdownPreviewShortcutEventArgs e)
    {
        if (_previewWorkspace != null) _ = _previewWorkspace.HandlePreviewShortcutAsync(e.Action);
    }

    private void OnPreviewCopyCodeRequested(object? sender, MarkdownPreviewCopyCodeEventArgs e)
    {
        if (_previewWorkspace != null) _ = _previewWorkspace.HandlePreviewCopyCodeAsync(e.Code);
    }

    private void OnPreviewScrollChanged(object? sender, MarkdownPreviewScrollEventArgs e)
    {
        _previewWorkspace?.HandlePreviewScroll(e.TabId, e.ScrollTop);
    }

    private void OnPreviewReturnToEditRequested(object? sender, EventArgs e)
    {
        if (_previewWorkspace?.SelectedTab is { } tab)
        {
            _ = _previewWorkspace.SetPreviewModeAsync(tab, false);
        }
    }

    private void OnPreviewToggleLeftPanelRequested()
    {
        if (DataContext is MainWindowViewModel vm && vm.ToggleLeftPanelCommand.CanExecute(null))
        {
            vm.ToggleLeftPanelCommand.Execute(null);
        }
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

        ConfigurePreviewPresenter();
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

    internal static MacCloseBehavior EvaluateCloseBehavior(
        bool isMacOs,
        WindowCloseReason reason,
        bool isProgrammaticClose,
        bool forceExitInProgress)
    {
        if (!isMacOs)
        {
            return MacCloseBehavior.PersistAndClose;
        }

        if (forceExitInProgress
            || reason == WindowCloseReason.ApplicationShutdown
            || reason == WindowCloseReason.OSShutdown)
        {
            return MacCloseBehavior.AllowImmediateClose;
        }

        if (!isProgrammaticClose && reason == WindowCloseReason.WindowClosing)
        {
            return MacCloseBehavior.HideAndKeepRunning;
        }

        return MacCloseBehavior.PersistAndClose;
    }

    internal void PrepareForImmediateShutdown()
    {
        _forceExitAfterPersisted = true;
        _allowCloseAfterDraftWrite = true;
    }

    internal void HideMainWindowForMacLifecycle()
    {
        Hide();
        if (App.Services?.GetService(typeof(ISettingsWindowService)) is SettingsWindowService settingsService
            && settingsService.CurrentInstance is { IsVisible: true } settingsWindow)
        {
            settingsWindow.Hide();
        }
    }

    internal Task PersistForExitAsync()
    {
        return DataContext is MainWindowViewModel vm
            ? EnsureDraftsPersistedAsync(vm)
            : Task.CompletedTask;
    }

    private Task EnsureDraftsPersistedAsync(MainWindowViewModel vm)
    {
        lock (_draftPersistenceSync)
        {
            return _draftPersistenceTask ??= PersistDraftsCoreAsync(vm);
        }
    }

    private async Task PersistDraftsCoreAsync(MainWindowViewModel vm)
    {
        try
        {
            vm.ModelSetup?.CancelActiveDownload();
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
    }

    private async void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowCloseAfterDraftWrite || _forceExitAfterPersisted || DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        MacCloseBehavior behavior = EvaluateCloseBehavior(
            OperatingSystem.IsMacOS(), e.CloseReason, e.IsProgrammatic, _forceExitAfterPersisted);
        if (behavior == MacCloseBehavior.AllowImmediateClose)
        {
            return;
        }

        if (behavior == MacCloseBehavior.HideAndKeepRunning)
        {
            e.Cancel = true;
            HideMainWindowForMacLifecycle();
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
            await EnsureDraftsPersistedAsync(vm).ConfigureAwait(false);
        }
        finally
        {
            _allowCloseAfterDraftWrite = true;
            _closingInProgress = false;
            Dispatcher.UIThread.Post(() => Close(), DispatcherPriority.Normal);
        }
    }

    private TextEditor? ResolveMenuTargetEditor(object? sender)
    {
        ContextMenu? menu = null;
        for (StyledElement? current = sender as StyledElement; current != null; current = current.Parent)
        {
            if (current is ContextMenu found)
            {
                menu = found;
                break;
            }
        }
        if (menu == null) return null;

        if (menu.PlacementTarget is TextEditor directEditor) return directEditor;
        if (menu.PlacementTarget is AvaloniaEdit.Editing.TextArea area)
        {
            TextEditor? fromArea = area.GetVisualAncestors().OfType<TextEditor>().FirstOrDefault();
            if (fromArea != null) return fromArea;
            foreach (TextEditor candidate in _editorBindings.Keys)
            {
                if (ReferenceEquals(candidate.TextArea, area)) return candidate;
            }
        }

        if (menu.DataContext is EditorTabViewModel dataTab)
        {
            foreach (var pair in _editorBindings)
            {
                if (ReferenceEquals(pair.Value, dataTab)) return pair.Key;
            }
        }
        return null;
    }

    private void OnEditorEditMenuItemClick(object? sender, RoutedEventArgs e)
    {
        TextEditor? editor = ResolveMenuTargetEditor(sender);
        if (editor == null) return;

        editor.TextArea.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
        switch ((sender as MenuItem)?.Tag as string)
        {
            case "cut":
                if (editor.SelectionLength > 0) editor.Cut();
                break;
            case "copy":
                if (editor.SelectionLength > 0) editor.Copy();
                break;
            case "paste":
                editor.Paste();
                break;
            case "select_all":
                editor.SelectAll();
                break;
            case "undo":
                if (editor.Document.UndoStack.CanUndo) editor.Document.UndoStack.Undo();
                break;
            case "redo":
                RedoEditorUndoStack(editor);
                break;
        }
    }

    private async void OnEditorAiExpandMenuItemClick(object? sender, RoutedEventArgs e)
        => await RunEditorAiMenuAsync(sender, ExpansionModes.Auto);

    private async void OnEditorAiReviewMenuItemClick(object? sender, RoutedEventArgs e)
        => await RunEditorAiMenuAsync(sender, ExpansionModes.Review);

    private async Task RunEditorAiMenuAsync(object? sender, string mode)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        TextEditor? editor = ResolveMenuTargetEditor(sender);
        EditorTabViewModel? tab = editor?.DataContext as EditorTabViewModel ?? vm.Workspace.GetActiveEditorTab();
        await vm.StartEditorAiAssistAsync(mode, tab);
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

        for (int i = editor.KeyBindings.Count - 1; i >= 0; i--)
        {
            if (editor.KeyBindings[i].Command is PlainTextPasteKeyCommand or MacEditorRedoKeyCommand)
            {
                editor.KeyBindings.RemoveAt(i);
            }
        }

        if (OperatingSystem.IsMacOS())
        {
            editor.FontFamily = new FontFamily("Menlo, PingFang SC");
            editor.KeyBindings.Add(new KeyBinding
            {
                Gesture = new KeyGesture(Key.V, KeyModifiers.Meta | KeyModifiers.Shift),
                Command = new PlainTextPasteKeyCommand(() => PastePlainTextIntoEditorAsync(editor))
            });
            editor.KeyBindings.Add(new KeyBinding
            {
                Gesture = new KeyGesture(Key.V, KeyModifiers.Meta | KeyModifiers.Shift | KeyModifiers.Alt),
                Command = new PlainTextPasteKeyCommand(() => PastePlainTextIntoEditorAsync(editor))
            });
            editor.KeyBindings.Add(new KeyBinding
            {
                Gesture = new KeyGesture(Key.Z, KeyModifiers.Meta | KeyModifiers.Shift),
                Command = new MacEditorRedoKeyCommand(() => RedoEditorUndoStack(editor))
            });
        }
        else
        {
            editor.KeyBindings.Add(new KeyBinding
            {
                Gesture = new KeyGesture(Key.V, KeyModifiers.Control | KeyModifiers.Shift),
                Command = new PlainTextPasteKeyCommand(() => PastePlainTextIntoEditorAsync(editor))
            });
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
        if (e.Key == Key.ImeProcessed) return;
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
        if (e.Key == Key.ImeProcessed) return;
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
        if (e.Key == Key.ImeProcessed) return;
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

    internal async Task PastePlainTextIntoEditorAsync(TextEditor editor)
    {
        IClipboard? clipboard = TopLevel.GetTopLevel(editor)?.Clipboard;
        if (clipboard == null || editor.Document == null) return;

        IAsyncDataTransfer? data = await clipboard.TryGetDataAsync();
        string? text = data == null ? null : await data.TryGetTextAsync();
        if (string.IsNullOrEmpty(text)) return;

        int start = Math.Clamp(editor.SelectionStart, 0, editor.Document.TextLength);
        int length = Math.Clamp(editor.SelectionLength, 0, editor.Document.TextLength - start);
        editor.Document.UndoStack.StartUndoGroup();
        try
        {
            editor.Document.Replace(start, length, text);
        }
        finally
        {
            editor.Document.UndoStack.EndUndoGroup();
        }

        editor.Select(Math.Min(start + text.Length, editor.Document.TextLength), 0);
        editor.TextArea.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
    }

    private sealed class PlainTextPasteKeyCommand : ICommand
    {
        private readonly Func<Task> _execute;

        public PlainTextPasteKeyCommand(Func<Task> execute)
        {
            _execute = execute;
        }

        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _ = _execute();

        public Task ExecuteAsync() => _execute();
    }

    private static void RedoEditorUndoStack(TextEditor editor)
    {
        editor.TextArea.Focus(NavigationMethod.Unspecified, KeyModifiers.None);
        if (editor.Document != null && editor.Document.UndoStack.CanRedo)
        {
            editor.Document.UndoStack.Redo();
        }
    }

    private sealed class MacEditorRedoKeyCommand : ICommand
    {
        private readonly Action _execute;

        public MacEditorRedoKeyCommand(Action execute)
        {
            _execute = execute;
        }

        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _execute();
    }

    private static bool IsPreviewWebViewKeySource(object? source)
    {
        if (source is NativeWebView or global::MyNote.Views.MarkdownPreviewPresenter) return true;
        return source is Avalonia.Visual visual
            && visual.GetVisualAncestors().Any(a => a is NativeWebView or global::MyNote.Views.MarkdownPreviewPresenter);
    }

    private void OnWindowKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.ImeProcessed) return;

        if (IsPreviewWebViewKeySource(e.Source))
        {
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            if ((e.KeyModifiers & KeyModifiers.Meta) != 0
                && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift)) == 0)
            {
                if (e.Key == Key.E)
                {
                    e.Handled = true;
                    if (DataContext is MainWindowViewModel vm)
                    {
                        _ = vm.Workspace.TogglePreviewModeAsync();
                    }
                }
                else if (e.Key == Key.S)
                {
                    e.Handled = true;
                    if (DataContext is MainWindowViewModel vm)
                    {
                        _ = vm.Workspace.SaveActiveTabAsync();
                    }
                }
                else if (e.Key == Key.B)
                {
                    e.Handled = true;
                    if (DataContext is MainWindowViewModel vm && vm.ToggleLeftPanelCommand.CanExecute(null))
                    {
                        vm.ToggleLeftPanelCommand.Execute(null);
                    }
                }
                else if (e.Key == Key.OemComma || string.Equals(e.KeySymbol, ",", StringComparison.Ordinal))
                {
                    e.Handled = true;
                    if (DataContext is MainWindowViewModel vm && vm.OpenSettingsCommand.CanExecute(null))
                    {
                        vm.OpenSettingsCommand.Execute(null);
                    }
                }
                else if (e.Key == Key.W)
                {
                    e.Handled = true;
                    HideMainWindowForMacLifecycle();
                }
            }

            return;
        }

        if (e.Key == Key.E && (e.KeyModifiers & KeyModifiers.Control) != 0
            && (e.KeyModifiers & (KeyModifiers.Alt | KeyModifiers.Shift)) == 0)
        {
            e.Handled = true;
            if (DataContext is MainWindowViewModel vm)
            {
                _ = vm.Workspace.TogglePreviewModeAsync();
            }
        }
        else if (e.Key == Key.S && (e.KeyModifiers & KeyModifiers.Control) != 0)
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
