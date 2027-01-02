using System.Runtime.InteropServices;

namespace MyNote.Infrastructure;

public sealed record StartupEnvironmentResult(
    bool Success,
    int ExitCode,
    AppPaths Paths,
    IAppLogger? Logger,
    string? ErrorMessage)
{
    public void DisposeLogger()
    {
        (Logger as IDisposable)?.Dispose();
    }
}

public static class StartupInitializer
{
    public const int ExitCodeDataDirectoryUnavailable = 2;
    public const int ExitCodeLogUnavailable = 3;

    public static StartupEnvironmentResult Initialize(
        AppPaths paths,
        INativeErrorDialog nativeDialog,
        Func<string, FileLogger>? loggerFactory = null)
    {
        FileLogger? logger = null;
        try
        {
            logger = loggerFactory != null ? loggerFactory(paths.LogsDirectory) : new FileLogger(paths.LogsDirectory);
            string runtimeInfo =
                $"应用启动：框架={RuntimeInformation.FrameworkDescription}，CLR版本={Environment.Version}，" +
                $"运行时标识={RuntimeInformation.RuntimeIdentifier}，系统={RuntimeInformation.OSDescription}，" +
                $"进程架构={RuntimeInformation.ProcessArchitecture}，Root={paths.Root}，ProcessPath={Environment.ProcessPath}";
            logger.Log(AppLogLevel.Info, runtimeInfo);
            if (!logger.IsHealthy)
            {
                throw new IOException($"日志目录“{paths.LogsDirectory}”无法写入日志文件（可能被目录权限拒绝）。");
            }
        }
        catch (Exception ex)
        {
            logger?.DisposeLoggerIfPossible();
            nativeDialog.ShowError(
                "MyNote 日志目录不可写",
                $"程序无法写入日志目录：\n{paths.LogsDirectory}\n\n原因：{ex.Message}\n\n" +
                "为保证运行与异常记录可用，程序将退出。请检查该目录权限或将 MyNote 移动到可写位置后重试。");
            return new StartupEnvironmentResult(false, ExitCodeLogUnavailable, paths, null, ex.Message);
        }

        try
        {
            paths.VerifyWritable();
        }
        catch (Exception ex) when (ex is AppPathsException or IOException or UnauthorizedAccessException)
        {
            string detail = ex.Message;
            logger.Log(AppLogLevel.Error, "数据目录初始化/可写检查失败：" + detail, ex);
            logger.DisposeLoggerIfPossible();
            string locationHint = OperatingSystem.IsMacOS()
                ? "MyNote 的默认数据目录位于用户 Library/Application Support/MyNote（也可通过环境变量指定数据目录）。\n" +
                  "请确保该数据目录位于当前用户有写入权限的位置，并检查目录权限后重新启动。"
                : "MyNote 的全部笔记、配置与日志都保存在程序所在目录下。\n" +
                  "请将整个 MyNote 文件夹移动到当前用户有写入权限的位置（例如桌面或文档目录，不要放在 Program Files 等受保护目录中），然后重新启动。";
            nativeDialog.ShowError(
                "MyNote 数据目录不可用",
                $"程序无法创建或写入数据目录：\n{paths.Root}\n\n原因：{detail}\n\n" + locationHint);
            return new StartupEnvironmentResult(false, ExitCodeDataDirectoryUnavailable, paths, null, detail);
        }

        return new StartupEnvironmentResult(true, 0, paths, logger, null);
    }

    public static void RegisterUnhandledExceptionHandlers(IAppLogger logger)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            Exception? ex = args.ExceptionObject as Exception;
            logger.Log(AppLogLevel.Fatal, $"未处理异常（IsTerminating={args.IsTerminating}）", ex);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            logger.Log(AppLogLevel.Error, "未观察到的后台任务异常", args.Exception);
            args.SetObserved();
        };
    }

    private static void DisposeLoggerIfPossible(this FileLogger logger)
    {
        try
        {
            logger.Dispose();
        }
        catch
        {
        }
    }
}
