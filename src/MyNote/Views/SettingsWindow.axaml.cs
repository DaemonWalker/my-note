using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MyNote.ViewModels;

namespace MyNote.Views;

public partial class SettingsWindow : Window
{
    private SettingsViewModel? _viewModel;
    private bool _syncingProfileSelection;
    private bool _allowClose;
    private bool _closePromptInProgress;
    private bool _isApiKeyVisible;
    private bool _isClosed;

    internal Func<string, Task<UnsavedProfileChangesDecision>>? UnsavedChangesPromptOverride { get; set; }

    internal Func<string, bool, Task<bool>>? DeleteProfilePromptOverride { get; set; }

    internal bool HasUnsavedProfileChanges => DataContext is SettingsViewModel vm && vm.ProfileEditor?.IsDirty == true;

    public SettingsWindow()
    {
        InitializeComponent();
        ProfileListBox.SelectionChanged += OnProfileListSelectionChanged;
        if (OperatingSystem.IsMacOS())
        {
            WindowDecorations = WindowDecorations.Full;
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = 36;
            SettingsTitleBarBrandPanel.Margin = new Thickness(76, 0, 0, 0);
            SettingsTitleBarMinimizeButton.IsVisible = false;
            SettingsTitleBarCloseButton.IsVisible = false;
        }
    }

    internal void FocusForUnresolvedChanges()
    {
        if (_isClosed)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (!IsVisible)
        {
            Show();
        }

        Activate();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        AttachViewModel(DataContext as SettingsViewModel);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        AttachViewModel(null);
        base.OnClosed(e);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_allowClose && DataContext is SettingsViewModel vm && vm.ProfileEditor?.IsDirty == true)
        {
            e.Cancel = true;
            if (!_closePromptInProgress)
            {
                _ = ResolveClosePromptAsync(vm);
            }
            return;
        }

        base.OnClosing(e);
    }

    private void AttachViewModel(SettingsViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel))
        {
            return;
        }

        if (_viewModel != null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.ProfileItems.CollectionChanged -= OnProfileItemsChanged;
            _viewModel.UnsavedChangesPrompt = null;
            _viewModel.DeleteProfilePrompt = null;
        }

        _viewModel = viewModel;
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.ProfileItems.CollectionChanged += OnProfileItemsChanged;
            _viewModel.UnsavedChangesPrompt = PromptUnsavedChangesAsync;
            _viewModel.DeleteProfilePrompt = PromptDeleteProfileAsync;
        }

        _isApiKeyVisible = false;
        ApiKeyBox.PasswordChar = '●';
        ApiKeyVisibilityButton.Content = "显示";
        SyncProfileSelection();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SelectedProfileItem))
        {
            SyncProfileSelection();
        }
    }

    private void OnProfileItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => Dispatcher.UIThread.Post(SyncProfileSelection);

    private void SyncProfileSelection()
    {
        if (_viewModel == null)
        {
            return;
        }

        _syncingProfileSelection = true;
        try
        {
            ProfileListBox.SelectedItem = _viewModel.SelectedProfileItem;
        }
        finally
        {
            _syncingProfileSelection = false;
        }
    }

    private void OnProfileListSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingProfileSelection || _viewModel == null)
        {
            return;
        }

        if (ProfileListBox.SelectedItem is not ModelProfileListItemViewModel target)
        {
            SyncProfileSelection();
            return;
        }

        if (ReferenceEquals(target, _viewModel.SelectedProfileItem))
        {
            return;
        }

        SyncProfileSelection();
        _ = _viewModel.RequestSelectProfileAsync(target);
    }

    private void OnApiKeyVisibilityButtonClick(object? sender, RoutedEventArgs e)
    {
        _isApiKeyVisible = !_isApiKeyVisible;
        ApiKeyBox.PasswordChar = _isApiKeyVisible ? '\0' : '●';
        ApiKeyVisibilityButton.Content = _isApiKeyVisible ? "隐藏" : "显示";
    }

    private Task<UnsavedProfileChangesDecision> PromptUnsavedChangesAsync(string profileName)
    {
        if (UnsavedChangesPromptOverride != null)
        {
            return UnsavedChangesPromptOverride(profileName);
        }

        string displayName = string.IsNullOrWhiteSpace(profileName) ? "当前方案" : profileName;
        return ShowButtonsDialogAsync(
            "方案有未保存的修改",
            $"API 方案“{displayName}”有未保存的修改。切换前是否保存？",
            new (string, string, UnsavedProfileChangesDecision, bool)[]
            {
                ("保存修改", "SaveProfileChangesButton", UnsavedProfileChangesDecision.Save, true),
                ("放弃修改", "DiscardProfileChangesButton", UnsavedProfileChangesDecision.Discard, false),
                ("取消", "CancelProfileChangesButton", UnsavedProfileChangesDecision.Cancel, false)
            },
            UnsavedProfileChangesDecision.Cancel);
    }

    private Task<bool> PromptDeleteProfileAsync(string profileName, bool isActive)
    {
        if (DeleteProfilePromptOverride != null)
        {
            return DeleteProfilePromptOverride(profileName, isActive);
        }

        string activeHint = isActive
            ? "它是当前使用方案；删除后将自动切换到剩余方案中的第一个（没有剩余方案则为空）。"
            : string.Empty;
        return ShowButtonsDialogAsync(
            "删除 API 方案",
            $"确定删除 API 方案“{profileName}”吗？{activeHint}\n未保存的修改也会一并丢弃。",
            new (string, string, bool, bool)[]
            {
                ("确认删除", "ConfirmDeleteProfileButton", true, true),
                ("取消", "CancelDeleteProfileButton", false, false)
            },
            false);
    }

    private async Task ResolveClosePromptAsync(SettingsViewModel vm)
    {
        _closePromptInProgress = true;
        try
        {
            UnsavedProfileChangesDecision decision = await PromptUnsavedChangesAsync(vm.ProfileEditor?.Name ?? "当前方案");
            if (decision == UnsavedProfileChangesDecision.Save)
            {
                if (!await vm.TrySaveCurrentProfileAsync())
                {
                    return;
                }
            }
            else if (decision == UnsavedProfileChangesDecision.Cancel)
            {
                return;
            }

            _allowClose = true;
            Close();
        }
        finally
        {
            _closePromptInProgress = false;
        }
    }

    private async Task<T> ShowButtonsDialogAsync<T>(
        string title,
        string message,
        IReadOnlyList<(string Content, string Name, T Result, bool IsPrimary)> buttons,
        T defaultResult)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new Window
        {
            Title = title,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#FAF8F2")),
            Foreground = new SolidColorBrush(Color.Parse("#3E4C52"))
        };

        var panel = new StackPanel
        {
            Margin = new Thickness(24, 22, 24, 20),
            Spacing = 20
        };
        panel.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.Parse("#2B373D"))
        });

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };
        foreach (var (content, name, result, isPrimary) in buttons)
        {
            var button = new Button
            {
                Content = content,
                Name = name,
                Padding = new Thickness(14, 6, 14, 6),
                MinWidth = 82
            };
            if (isPrimary)
            {
                button.Classes.Add("accent");
            }

            button.Click += (_, _) =>
            {
                tcs.TrySetResult(result);
                dialog.Close();
            };
            buttonPanel.Children.Add(button);
        }

        panel.Children.Add(buttonPanel);
        dialog.Content = panel;
        dialog.Closed += (_, _) => tcs.TrySetResult(defaultResult);
        await dialog.ShowDialog(this);
        return await tcs.Task;
    }

    private void OnTitleBarMinimizeButtonClick(object? sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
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
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }

        if (e.ClickCount == 1)
        {
            BeginMoveDrag(e);
        }
    }
}
