using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using MyNote.Infrastructure;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;

namespace MyNote;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var paths = new AppPaths();
        var nativeDialog = new Win32NativeErrorDialog();
        StartupEnvironmentResult startup = StartupInitializer.Initialize(paths, nativeDialog);

        if (!startup.Success || startup.Logger == null)
        {
            startup.DisposeLogger();
            return startup.ExitCode;
        }

        IAppLogger logger = startup.Logger;
        StartupInitializer.RegisterUnhandledExceptionHandlers(logger);

        try
        {
            using ServiceProvider services = BuildServiceProvider(paths, logger);
            App.Services = services;
            int exitCode = BuildAvaloniaApp()
                .StartWithClassicDesktopLifetime(args);
            logger.Log(AppLogLevel.Info, $"应用正常退出，退出码={exitCode}");
            return exitCode;
        }
        catch (Exception ex)
        {
            logger.Log(AppLogLevel.Fatal, "应用启动或运行发生未处理异常", ex);
            nativeDialog.ShowError(
                "MyNote 运行异常",
                $"程序发生未处理错误，已尝试写入日志：\n{paths.LogsDirectory}\n\n{ex.Message}");
            return 1;
        }
        finally
        {
            (logger as IDisposable)?.Dispose();
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    public static ServiceProvider BuildServiceProvider(AppPaths paths, IAppLogger logger)
    {
        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddSingleton(logger);
        services.AddSingleton<INativeErrorDialog, Win32NativeErrorDialog>();
        services.AddSingleton<ISettingsStore>(sp => new SettingsStore(paths, sp.GetService<IAppLogger>()));
        services.AddSingleton<IClipboardService>(sp => new AvaloniaClipboardService(() =>
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.Clipboard));
        services.AddSingleton<ISettingsWindowService>(sp => new SettingsWindowService(() => new SettingsWindow()));
        services.AddSingleton<INoteChangeNotifier, NoteChangeNotifier>();
        services.AddSingleton<NoteFileService>(sp => new NoteFileService(
            paths, sp.GetRequiredService<INoteChangeNotifier>(), logger));
        services.AddSingleton<DraftStore>(sp => new DraftStore(paths, logger));
        services.AddSingleton<INoteDialogService>(sp => new NoteDialogService());
        services.AddSingleton<WorkspaceViewModel>(sp => new WorkspaceViewModel(
            paths,
            sp.GetRequiredService<NoteFileService>(),
            sp.GetRequiredService<DraftStore>(),
            sp.GetRequiredService<INoteDialogService>(),
            sp.GetService<IClipboardService>(),
            msg => logger.Log(AppLogLevel.Info, msg),
            logger));
        services.AddSingleton<SettingsViewModel>(sp => new SettingsViewModel(sp.GetRequiredService<ISettingsStore>()));
        services.AddSingleton<IModelDownloadService>(sp => new ModelDownloadService(
            sp.GetRequiredService<ISettingsStore>(), logger, ModelManifest.BgeSmallZhV15));
        services.AddSingleton<ModelDownloadViewModel>(sp => new ModelDownloadViewModel(
            sp.GetRequiredService<IModelDownloadService>(),
            paths.EmbeddingModelDirectory,
            logger,
            autoStartDownload: true,
            exitApplication: () =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                    {
                        desktop.Shutdown(0);
                    }
                });
            }));
        services.AddSingleton<MainWindowViewModel>(sp => new MainWindowViewModel(
            sp.GetRequiredService<WorkspaceViewModel>(),
            sp.GetRequiredService<SettingsViewModel>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<ISettingsWindowService>(),
            sp.GetRequiredService<IClipboardService>(),
            logger,
            modelSetup: sp.GetRequiredService<ModelDownloadViewModel>()));
        services.AddTransient<MainWindow>(sp => new MainWindow
        {
            DataContext = sp.GetRequiredService<MainWindowViewModel>()
        });
        services.AddTransient<SettingsWindow>();

        return services.BuildServiceProvider();
    }
}
