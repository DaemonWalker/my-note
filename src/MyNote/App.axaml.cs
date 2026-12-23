using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using MyNote.Infrastructure;
using MyNote.ViewModels;
using MyNote.Views;

namespace MyNote;

public partial class App : Application
{
    public static IServiceProvider? Services { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        try
        {
            IServiceProvider services = Services ?? Program.BuildServiceProvider(
                new AppPaths(), NullAppLogger.Instance);

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                var mainWindow = services.GetRequiredService<MainWindow>();
                desktop.MainWindow = mainWindow;

                if (mainWindow.DataContext is MainWindowViewModel vm)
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
        catch (Exception ex)
        {
            Services?.GetService<IAppLogger>()?.Log(AppLogLevel.Fatal, "主窗口初始化失败", ex);
            throw;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
