using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using MyNote.Infrastructure;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;

namespace MyNote;

public partial class App : Application
{
    private bool _macShutdownSubscribed;
    private bool _macMenuMounted;
    private bool _macExitInProgress;
    private bool _macExitPrepared;
    private Window? _aboutWindow;
    private IActivatableLifetime? _macActivatableLifetime;

    public static IServiceProvider? Services { get; set; }

    internal bool IsMacExitInProgress => _macExitInProgress;
    internal bool IsMacExitPrepared => _macExitPrepared;

    internal Func<SettingsWindow?>? MacSettingsOverrideForTests { get; set; }
    internal Func<Task>? MacPersistOverrideForTests { get; set; }
    internal Action? MacForceShutdownOverrideForTests { get; set; }
    internal Action<SettingsWindow>? MacFocusSettingsOverrideForTests { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        if (OperatingSystem.IsMacOS() && !_macMenuMounted)
        {
            _macMenuMounted = true;
            NativeMenu.SetMenu(this, BuildMacApplicationMenu(
                ShowMacAboutWindow,
                OpenSettingsFromMacMenu,
                HideMainWindowFromMacMenu,
                RequestMacQuit));
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        try
        {
            IServiceProvider services = Services ?? Program.BuildServiceProvider(
                new AppPaths(), NullAppLogger.Instance);

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.ShutdownMode = OperatingSystem.IsMacOS()
                    ? ShutdownMode.OnExplicitShutdown
                    : ShutdownMode.OnMainWindowClose;
                ConfigureMacLifecycleIfNeeded(desktop);
                var mainWindow = services.GetRequiredService<MainWindow>();
                desktop.MainWindow = mainWindow;

                if (mainWindow.DataContext is MainWindowViewModel vm)
                {
                    if (SmokeRunner.IsEnabled)
                    {
                        SmokeRunner.Schedule(mainWindow, services, desktop);
                    }
                    else
                    {
                        Dispatcher.UIThread.Post(async () =>
                        {
                            try
                            {
                                await vm.InitializeAsync();
                            }
                            catch (Exception ex)
                            {
                                services.GetService<IAppLogger>()?.Log(AppLogLevel.Error, "初始化设置失败", ex);
                            }
                        }, DispatcherPriority.Background);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Services?.GetService<IAppLogger>()?.Log(AppLogLevel.Fatal, "主窗口初始化失败", ex);
            throw;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void ConfigureMacLifecycleIfNeeded(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        if (!_macShutdownSubscribed)
        {
            desktop.ShutdownRequested += OnMacShutdownRequested;
            _macShutdownSubscribed = true;
        }

        if (_macActivatableLifetime == null
            && TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
        {
            _macActivatableLifetime = activatable;
            activatable.Activated += OnMacActivatableLifetimeActivated;
        }
    }

    private void OnMacActivatableLifetimeActivated(object? sender, ActivatedEventArgs e)
    {
        if (e.Kind == ActivationKind.Reopen
            && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            RestoreMainWindowAfterDockReopen(desktop);
        }
    }

    internal static void RestoreMainWindowAfterDockReopen(IClassicDesktopStyleApplicationLifetime desktop)
        => RestoreHiddenWindow(desktop?.MainWindow);

    internal static void RestoreHiddenWindow(Window? window)
    {
        if (window == null)
        {
            return;
        }

        if (!window.IsVisible)
        {
            window.Show();
        }

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
    }

    private void OnMacShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (_macExitPrepared)
        {
            return;
        }

        e.Cancel = true;
        if (_macExitInProgress)
        {
            return;
        }

        if ((sender as IClassicDesktopStyleApplicationLifetime
            ?? ApplicationLifetime as IClassicDesktopStyleApplicationLifetime) is { } desktop)
        {
            _macExitInProgress = true;
            _ = CompleteMacQuitAsync(desktop);
        }
        else
        {
            e.Cancel = false;
        }
    }

    public void RequestMacQuit()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.TryShutdown(0);
        }
    }

    internal static bool ShouldCancelMacQuitForSettings(SettingsWindow? settingsWindow)
        => settingsWindow?.HasUnsavedProfileChanges == true;

    internal void ResetMacQuitStateForTests()
    {
        _macExitInProgress = false;
        _macExitPrepared = false;
    }

    internal async Task CompleteMacQuitAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            SettingsWindow? dirtySettings = ResolveDirtyMacSettingsWindow(desktop);
            if (dirtySettings != null)
            {
                CancelMacQuitForUnsavedSettings(dirtySettings);
                return;
            }

            if (MacPersistOverrideForTests != null)
            {
                await MacPersistOverrideForTests().ConfigureAwait(true);
            }
            else if (desktop.MainWindow is MainWindow mainWindow)
            {
                await mainWindow.PersistForExitAsync().ConfigureAwait(true);
            }

            dirtySettings = ResolveDirtyMacSettingsWindow(desktop);
            if (dirtySettings != null)
            {
                CancelMacQuitForUnsavedSettings(dirtySettings);
                return;
            }

            if (desktop.MainWindow is MainWindow windowToShutdown)
            {
                windowToShutdown.PrepareForImmediateShutdown();
            }

            _macExitPrepared = true;
            if (MacForceShutdownOverrideForTests != null)
            {
                MacForceShutdownOverrideForTests();
                _macExitInProgress = false;
            }
            else
            {
                desktop.Shutdown(0);
            }
        }
        catch (Exception ex)
        {
            _macExitInProgress = false;
            _macExitPrepared = false;
            Services?.GetService<IAppLogger>()?.Log(AppLogLevel.Error, "macOS 退出收尾失败", ex);
        }
    }

    private SettingsWindow? ResolveDirtyMacSettingsWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (MacSettingsOverrideForTests != null)
        {
            SettingsWindow? testWindow = MacSettingsOverrideForTests();
            return ShouldCancelMacQuitForSettings(testWindow) ? testWindow : null;
        }

        SettingsWindow? current = (Services?.GetService(typeof(ISettingsWindowService)) as SettingsWindowService)
            ?.CurrentInstance;
        if (ShouldCancelMacQuitForSettings(current))
        {
            return current;
        }

        return desktop.Windows.OfType<SettingsWindow>().FirstOrDefault(ShouldCancelMacQuitForSettings);
    }

    private void CancelMacQuitForUnsavedSettings(SettingsWindow settingsWindow)
    {
        _macExitInProgress = false;
        Services?.GetService<IAppLogger>()?.Log(AppLogLevel.Info, "退出因设置未保存修改而取消");

        if (MacFocusSettingsOverrideForTests != null)
        {
            MacFocusSettingsOverrideForTests(settingsWindow);
        }
        else
        {
            settingsWindow.FocusForUnresolvedChanges();
        }
    }

    internal static NativeMenu BuildMacApplicationMenu(
        Action onAbout,
        Action onSettings,
        Action onHide,
        Action onQuit)
    {
        var aboutItem = new NativeMenuItem("关于 MyNote");
        aboutItem.Click += (_, _) => onAbout();

        var settingsItem = new NativeMenuItem("设置…")
        {
            Gesture = new KeyGesture(Key.OemComma, KeyModifiers.Meta)
        };
        settingsItem.Click += (_, _) => onSettings();

        var hideItem = new NativeMenuItem("隐藏 MyNote")
        {
            Gesture = new KeyGesture(Key.H, KeyModifiers.Meta)
        };
        hideItem.Click += (_, _) => onHide();

        var quitItem = new NativeMenuItem("退出 MyNote")
        {
            Gesture = new KeyGesture(Key.Q, KeyModifiers.Meta)
        };
        quitItem.Click += (_, _) => onQuit();

        var menu = new NativeMenu();
        menu.Items.Add(aboutItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(settingsItem);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(hideItem);
        menu.Items.Add(quitItem);
        return menu;
    }

    private IClassicDesktopStyleApplicationLifetime? GetDesktopLifetime()
        => ApplicationLifetime as IClassicDesktopStyleApplicationLifetime
            ?? Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

    private void OpenSettingsFromMacMenu()
    {
        MainWindowViewModel? vm = GetDesktopLifetime()?.MainWindow?.DataContext as MainWindowViewModel;
        if (vm != null && vm.OpenSettingsCommand.CanExecute(null))
        {
            vm.OpenSettingsCommand.Execute(null);
        }
    }

    private void HideMainWindowFromMacMenu()
    {
        if (GetDesktopLifetime()?.MainWindow is MainWindow mainWindow)
        {
            mainWindow.HideMainWindowForMacLifecycle();
        }
        else
        {
            GetDesktopLifetime()?.MainWindow?.Hide();
        }
    }

    private void ShowMacAboutWindow()
    {
        if (_aboutWindow is { IsVisible: true } openAbout)
        {
            openAbout.Activate();
            return;
        }

        string version = typeof(App).Assembly.GetName().Version?.ToString() ?? "1.0.0";
        var window = new Window
        {
            Title = "关于 MyNote",
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Background = new SolidColorBrush(Color.Parse("#FAF8F2")),
            Foreground = new SolidColorBrush(Color.Parse("#3E4C52"))
        };

        var closeButton = new Button
        {
            Content = "关闭",
            HorizontalAlignment = HorizontalAlignment.Right,
            MinWidth = 80,
            Padding = new Thickness(14, 6, 14, 6)
        };
        closeButton.Click += (_, _) => window.Close();

        var panel = new StackPanel
        {
            Margin = new Thickness(24, 22, 24, 20),
            Spacing = 12
        };
        panel.Children.Add(new TextBlock
        {
            Text = "MyNote",
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#2B373D"))
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"版本 {version}",
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.Parse("#4C5B62"))
        });
        panel.Children.Add(new TextBlock
        {
            Text = "平台：macOS · 本地优先 Markdown 笔记与 AI 辅助工具",
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#4C5B62"))
        });
        panel.Children.Add(closeButton);
        window.Content = panel;

        _aboutWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_aboutWindow, window))
            {
                _aboutWindow = null;
            }
        };
        window.Show();
        window.Activate();
    }
}
