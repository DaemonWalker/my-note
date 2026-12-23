using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MyNote.Services;

namespace MyNote.Views;

public sealed class ChatDialogService : IChatDialogService
{
    private readonly Func<Window?> _ownerProvider;

    public ChatDialogService(Func<Window?>? ownerProvider = null)
    {
        _ownerProvider = ownerProvider ?? (() =>
            (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow);
    }

    public async Task<bool> ConfirmAsync(string title, string message)
    {
        Window? owner = _ownerProvider();
        if (owner == null || !owner.IsVisible)
        {
            return false;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#FAF8F2")),
            Foreground = new SolidColorBrush(Color.Parse("#3E4C52"))
        };

        var panel = new StackPanel { Margin = new Thickness(24, 20), Spacing = 18 };
        panel.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.Parse("#2B373D"))
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10
        };

        var ok = new Button { Content = "确认", Name = "ConfirmChatNewChatButton", MinWidth = 76, Padding = new Thickness(14, 6) };
        ok.Classes.Add("accent");
        ok.Click += (_, _) => { tcs.TrySetResult(true); window.Close(); };
        var cancel = new Button { Content = "取消", Name = "CancelChatNewChatButton", MinWidth = 76, Padding = new Thickness(14, 6) };
        cancel.Click += (_, _) => { tcs.TrySetResult(false); window.Close(); };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        panel.Children.Add(buttons);
        window.Content = panel;
        window.Closed += (_, _) => tcs.TrySetResult(false);

        await window.ShowDialog(owner).ConfigureAwait(false);
        return await tcs.Task.ConfigureAwait(false);
    }
}
