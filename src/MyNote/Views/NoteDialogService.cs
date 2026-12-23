using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MyNote.Services;

namespace MyNote.Views;

public sealed class NoteDialogService : INoteDialogService
{
    private readonly Func<Window?> _ownerProvider;

    public NoteDialogService(Func<Window?>? ownerProvider = null)
    {
        _ownerProvider = ownerProvider ?? (() =>
            (Avalonia.Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow);
    }

    public Task<bool> ConfirmDeleteAsync(string noteDisplayName)
    {
        Window? owner = _ownerProvider();
        if (owner == null || !owner.IsVisible)
        {
            return Task.FromResult(false);
        }

        return ShowButtonsDialogAsync<bool>(
            owner,
            "删除确认",
            $"确定要删除笔记“{noteDisplayName}”吗？\n文件将移入应用 trash 目录；若该笔记正在编辑，未保存的草稿也会被丢弃。",
            new (string Content, string? Name, bool Result, bool IsPrimary)[]
            {
                ("移入 trash", "ConfirmDeleteButton", true, true),
                ("取消", "CancelDeleteButton", false, false)
            },
            defaultResult: false);
    }

    public Task<DirtyTabCloseDecision> ShowDirtyTabCloseDialogAsync(string noteTitle)
    {
        Window? owner = _ownerProvider();
        if (owner == null || !owner.IsVisible)
        {
            return Task.FromResult(DirtyTabCloseDecision.Cancel);
        }

        return ShowButtonsDialogAsync(
            owner,
            "关闭未保存笔记",
            $"笔记“{noteTitle}”有未保存的修改。请选择关闭方式：",
            new (string Content, string? Name, DirtyTabCloseDecision Result, bool IsPrimary)[]
            {
                ("保存并关闭", "SaveAndCloseButton", DirtyTabCloseDecision.SaveAndClose, true),
                ("不保存关闭", "DiscardCloseButton", DirtyTabCloseDecision.Discard, false),
                ("取消", "CancelCloseButton", DirtyTabCloseDecision.Cancel, false)
            },
            defaultResult: DirtyTabCloseDecision.Cancel);
    }

    public Task ShowMessageAsync(string title, string message)
    {
        Window? owner = _ownerProvider();
        if (owner == null || !owner.IsVisible)
        {
            return Task.CompletedTask;
        }

        return ShowButtonsDialogAsync<bool>(
            owner,
            string.IsNullOrWhiteSpace(title) ? "提示" : title,
            message,
            new (string Content, string? Name, bool Result, bool IsPrimary)[]
            {
                ("确定", "OkButton", true, true)
            },
            defaultResult: true);
    }

    private static async Task<TResult> ShowButtonsDialogAsync<TResult>(
        Window owner,
        string title,
        string message,
        IReadOnlyList<(string Content, string? Name, TResult Result, bool IsPrimary)> buttons,
        TResult defaultResult)
    {
        var tcs = new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#FDF6E3")),
            Foreground = new SolidColorBrush(Color.Parse("#657B83"))
        };

        var panel = new StackPanel
        {
            Margin = new Thickness(20, 18, 20, 18),
            Spacing = 18
        };
        panel.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.Parse("#586E75"))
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
                MinWidth = 76
            };
            if (isPrimary)
            {
                button.Classes.Add("accent");
            }

            button.Click += (_, _) =>
            {
                tcs.TrySetResult(result);
                window.Close();
            };
            buttonPanel.Children.Add(button);
        }

        panel.Children.Add(buttonPanel);
        window.Content = panel;
        window.Closed += (_, _) => tcs.TrySetResult(defaultResult);

        await window.ShowDialog(owner).ConfigureAwait(false);
        return await tcs.Task.ConfigureAwait(false);
    }
}
