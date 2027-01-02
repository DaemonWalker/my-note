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
    public const int ExitCodeDataDirectoryLocked = 4;

    [STAThread]
    public static int Main(string[] args)
    {
        var nativeDialog = new Win32NativeErrorDialog(
            suppressOsDialog: Environment.GetEnvironmentVariable("MYNOTE_SMOKE_SILENT_ERRORS") == "1");

        AppPaths paths;
        try
        {
            paths = new AppPaths();
            Directory.CreateDirectory(paths.DataDirectory);
        }
        catch (Exception ex)
        {
            nativeDialog.ShowError(
                "MyNote 数据目录不可用",
                $"程序无法创建数据目录：\n{ex.Message}");
            return StartupInitializer.ExitCodeDataDirectoryUnavailable;
        }

        if (!DataDirectoryLock.TryAcquire(paths.DataDirectory, out DataDirectoryLock? dataLock) || dataLock == null)
        {
            nativeDialog.ShowError(
                "MyNote 已在运行",
                $"MyNote 已在运行或数据目录正被其他进程占用：\n{paths.DataDirectory}\n\n请关闭已运行的 MyNote 后重试。");
            return ExitCodeDataDirectoryLocked;
        }

        using (dataLock)
        {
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
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
        if (OperatingSystem.IsMacOS())
        {
            builder = builder.With(new MacOSPlatformOptions
            {
                DisableDefaultApplicationMenuItems = true
            });
        }

        return builder;
    }

    public static ServiceProvider BuildServiceProvider(AppPaths paths, IAppLogger logger)
    {
        var services = new ServiceCollection();
        services.AddSingleton(paths);
        services.AddSingleton(logger);
        services.AddSingleton<INativeErrorDialog, Win32NativeErrorDialog>();
        services.AddSingleton<IPlatformShell, PlatformShell>();
        services.AddSingleton<ISettingsStore>(sp => new SettingsStore(paths, sp.GetService<IAppLogger>()));
        services.AddSingleton<ModelProfileManager>(sp => new ModelProfileManager(sp.GetRequiredService<ISettingsStore>()));
        services.AddSingleton<IChatClient>(sp => new ChatClient(sp.GetService<IAppLogger>()));
        services.AddSingleton<ChatDatabaseStore>(sp => new ChatDatabaseStore(paths.ChatDatabaseFile, logger));
        services.AddSingleton<IChatDialogService>(sp => new ChatDialogService());
        services.AddSingleton<IClipboardService>(sp => new AvaloniaClipboardService(() =>
            (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.Clipboard));
        services.AddSingleton<ISettingsWindowService>(sp => new SettingsWindowService(() => new SettingsWindow()));
        services.AddSingleton<INoteChangeNotifier, NoteChangeNotifier>();
        services.AddSingleton<NoteFileService>(sp => new NoteFileService(
            paths, sp.GetRequiredService<INoteChangeNotifier>(), logger));
        services.AddSingleton<DraftStore>(sp => new DraftStore(paths, logger));
        services.AddSingleton<INoteDialogService>(sp => new NoteDialogService());
        services.AddSingleton<IMarkdownPreviewHtmlRenderer>(sp => new MarkdownPreviewHtmlRenderer(paths.NotesDirectory));
        services.AddSingleton<IMarkdownPreviewLoopbackServer>(sp => new MarkdownPreviewLoopbackServer(paths, logger));
        services.AddSingleton<IExternalLinkOpener, SystemExternalLinkOpener>();
        services.AddSingleton<WorkspaceViewModel>(sp => new WorkspaceViewModel(
            paths,
            sp.GetRequiredService<NoteFileService>(),
            sp.GetRequiredService<DraftStore>(),
            sp.GetRequiredService<INoteDialogService>(),
            sp.GetService<IClipboardService>(),
            msg => logger.Log(AppLogLevel.Info, msg),
            logger,
            previewHtmlRenderer: sp.GetRequiredService<IMarkdownPreviewHtmlRenderer>(),
            previewLoopbackServer: sp.GetRequiredService<IMarkdownPreviewLoopbackServer>(),
            externalLinkOpener: sp.GetRequiredService<IExternalLinkOpener>()));
        services.AddSingleton<SettingsViewModel>(sp => new SettingsViewModel(
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<ModelProfileManager>(),
            sp.GetRequiredService<IChatClient>(),
            sp.GetRequiredService<AppPaths>(),
            sp.GetRequiredService<IPlatformShell>()));
        services.AddSingleton<IModelDownloadService>(sp => new ModelDownloadService(
            sp.GetRequiredService<ISettingsStore>(), logger, ModelManifest.BgeSmallZhV15));
        services.AddSingleton(sp => new BgeTextEncoder(paths.EmbeddingModelDirectory));
        services.AddSingleton(sp => new BgeEmbeddingService(paths.EmbeddingModelDirectory, logger));
        services.AddSingleton<ITextEmbedder>(sp => new BgeTextEmbedder(sp.GetRequiredService<BgeEmbeddingService>()));
        services.AddSingleton(sp => new SqliteIndexStore(paths.IndexDatabaseFile, logger));
        services.AddSingleton<NoteIndexCoordinator>(sp => new NoteIndexCoordinator(
            paths,
            sp.GetRequiredService<INoteChangeNotifier>(),
            sp.GetRequiredService<ITextEmbedder>(),
            sp.GetRequiredService<BgeTextEncoder>(),
            logger,
            null,
            sp.GetRequiredService<SqliteIndexStore>()));
        services.AddSingleton<IIndexCoordinator>(sp => sp.GetRequiredService<NoteIndexCoordinator>());
        services.AddSingleton<ISemanticSearchService>(sp => new LazySemanticSearchService(() => new SemanticSearchService(
            sp.GetRequiredService<IIndexCoordinator>(),
            () => sp.GetRequiredService<ITextEmbedder>(),
            paths,
            sp.GetRequiredService<ISettingsStore>())));
        services.AddSingleton<IKeywordSearchService>(sp => new KeywordSearchService(paths, logger));
        services.AddSingleton(sp => new SearchViewModel(
            sp.GetRequiredService<WorkspaceViewModel>(),
            sp.GetRequiredService<SettingsViewModel>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IKeywordSearchService>(),
            null,
            () => sp.GetRequiredService<IIndexCoordinator>(),
            logger,
            () => sp.GetRequiredService<ISemanticSearchService>()));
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
                        desktop.TryShutdown(0);
                    }
                });
            }));
        services.AddSingleton<QaChatViewModel>(sp => new QaChatViewModel(
            sp.GetRequiredService<WorkspaceViewModel>(),
            sp.GetRequiredService<ChatDatabaseStore>(),
            sp.GetRequiredService<ISemanticSearchService>(),
            sp.GetRequiredService<IChatClient>(),
            sp.GetRequiredService<ModelProfileManager>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IClipboardService>(),
            logger,
            paths,
            sp.GetRequiredService<IChatDialogService>()));
        services.AddSingleton<ExpansionChatViewModel>(sp => new ExpansionChatViewModel(
            sp.GetRequiredService<WorkspaceViewModel>(),
            sp.GetRequiredService<ChatDatabaseStore>(),
            sp.GetRequiredService<ISemanticSearchService>(),
            sp.GetRequiredService<IChatClient>(),
            sp.GetRequiredService<ModelProfileManager>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IClipboardService>(),
            logger,
            paths,
            sp.GetRequiredService<IChatDialogService>()));
        services.AddSingleton<MainWindowViewModel>(sp => new MainWindowViewModel(
            sp.GetRequiredService<WorkspaceViewModel>(),
            sp.GetRequiredService<SettingsViewModel>(),
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<ISettingsWindowService>(),
            sp.GetRequiredService<IClipboardService>(),
            logger,
            modelSetup: sp.GetRequiredService<ModelDownloadViewModel>(),
            searchPanel: sp.GetRequiredService<SearchViewModel>(),
            qaChat: sp.GetRequiredService<QaChatViewModel>(),
            expansionChat: sp.GetRequiredService<ExpansionChatViewModel>()));
        services.AddTransient<MainWindow>(sp => new MainWindow
        {
            DataContext = sp.GetRequiredService<MainWindowViewModel>()
        });
        services.AddTransient<SettingsWindow>();

        return services.BuildServiceProvider();
    }

    private sealed class LazySemanticSearchService : ISemanticSearchService
    {
        private readonly Lazy<ISemanticSearchService> _inner;

        public LazySemanticSearchService(Func<ISemanticSearchService> factory)
        {
            _inner = new Lazy<ISemanticSearchService>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public Task<MyNote.Models.SemanticSearchResult> SearchAsync(
            string queryText,
            int topK,
            double? thresholdOrNull,
            MyNote.Models.SemanticSearchOptions? options = null,
            CancellationToken cancellationToken = default,
            IProgress<string>? progress = null)
            => _inner.Value.SearchAsync(queryText, topK, thresholdOrNull, options, cancellationToken, progress);
    }
}
