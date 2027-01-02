using MyNote.Services;
using MyNote.ViewModels;

namespace MyNote.Views;

public sealed class SettingsWindowService : ISettingsWindowService
{
    private readonly Func<SettingsWindow> _windowFactory;
    private SettingsWindow? _instance;

    public SettingsWindowService(Func<SettingsWindow> windowFactory)
    {
        _windowFactory = windowFactory;
    }

    internal SettingsWindow? CurrentInstance => _instance;

    public void ShowOrFocus(SettingsViewModel viewModel)
    {
        if (_instance != null && _instance.IsVisible)
        {
            if (_instance.WindowState == Avalonia.Controls.WindowState.Minimized)
            {
                _instance.WindowState = Avalonia.Controls.WindowState.Normal;
            }

            _instance.Activate();
            return;
        }

        if (_instance != null)
        {
            _instance.Show();
            _instance.Activate();
            return;
        }

        var window = _windowFactory();
        window.DataContext = viewModel;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_instance, window))
            {
                _instance = null;
            }
        };

        _instance = window;
        window.Show();
        window.Activate();
    }
}
