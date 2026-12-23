using System.Text;
using MyNote.Infrastructure;
using Xunit;

namespace MyNote.Tests;

public sealed class AppPathsAndLoggingTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "mynote-path-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void AppPaths_AllPaths_UseExpectedLayout_UnderRoot_WithWindowsCaseInsensitiveComparison()
    {
        var paths = new AppPaths(_tempRoot);

        Assert.Equal(Path.GetFullPath(_tempRoot), paths.Root);
        Assert.Equal(Path.Combine(paths.Root, "notes"), paths.NotesDirectory);
        Assert.Equal(Path.Combine(paths.Root, "trash"), paths.TrashDirectory);
        Assert.Equal(Path.Combine(paths.Root, "models"), paths.ModelsDirectory);
        Assert.Equal(Path.Combine(paths.Root, "models", "bge-small-zh-v1.5"), paths.EmbeddingModelDirectory);
        Assert.Equal(Path.Combine(paths.Root, "data"), paths.DataDirectory);
        Assert.Equal(Path.Combine(paths.Root, "config"), paths.ConfigDirectory);
        Assert.Equal(Path.Combine(paths.Root, "logs"), paths.LogsDirectory);
        Assert.Equal(Path.Combine(paths.ConfigDirectory, "settings.json"), paths.SettingsFile);
        Assert.Equal(Path.Combine(paths.DataDirectory, "index.db"), paths.IndexDatabaseFile);

        Assert.True(paths.IsUnderRoot(paths.SettingsFile));
        Assert.True(paths.IsUnderRoot(Path.Combine(paths.Root.ToUpperInvariant(), "Notes", "2026-12", "a.md")));
        string sibling = paths.Root.TrimEnd(Path.DirectorySeparatorChar) + "-sibling";
        Assert.False(paths.IsUnderRoot(Path.Combine(sibling, "a.md")));
        Assert.False(paths.IsUnderRoot(string.Empty));
    }

    [Fact]
    public void AppPaths_ProductionConstructor_UsesExeDirectory()
    {
        var productionPaths = new AppPaths();
        string expectedExeDir = Path.GetFullPath(Path.GetDirectoryName(Environment.ProcessPath)!);
        string fallbackBaseDir = Path.GetFullPath(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        string actualRoot = Path.GetFullPath(productionPaths.Root).TrimEnd(Path.DirectorySeparatorChar);

        Assert.True(actualRoot == expectedExeDir.TrimEnd(Path.DirectorySeparatorChar)
            || actualRoot == fallbackBaseDir);
        Assert.Equal(Path.Combine(productionPaths.Root, "models", "bge-small-zh-v1.5"), productionPaths.EmbeddingModelDirectory);
    }

    [Fact]
    public void EnsureDirectories_CreatesSixSubdirsAndModelSubdir_Idempotently()
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, "case1"));
        paths.EnsureDirectories();
        paths.EnsureDirectories();

        foreach (string dir in new[]
                 {
                     paths.NotesDirectory, paths.TrashDirectory, paths.ModelsDirectory,
                     paths.EmbeddingModelDirectory, paths.DataDirectory, paths.ConfigDirectory, paths.LogsDirectory
                 })
        {
            Assert.True(Directory.Exists(dir), $"目录应已创建：{dir}");
            Assert.True(paths.IsUnderRoot(dir));
        }

        paths.VerifyWritable();
    }

    [Fact]
    public void VerifyWritable_WhenDirectoryBlockedByFile_ThrowsChineseAppPathsException()
    {
        string root = Path.Combine(_tempRoot, "blocked-notes");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "notes"), "占用目录名的文件");

        var paths = new AppPaths(root);
        AppPathsException ex = Assert.Throws<AppPathsException>(() => paths.VerifyWritable());
        Assert.Contains("无法创建目录", ex.Message);
        Assert.Contains(paths.NotesDirectory, ex.Message);
        Assert.True(File.Exists(Path.Combine(root, "notes")));
    }

    [Fact]
    public void StartupInitializer_WhenDataDirectoryUnavailable_ShowsNativeChineseDialog_AndControlledExit()
    {
        string root = Path.Combine(_tempRoot, "startup-data-fail");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "config"), "同名文件占用");

        var dialog = new RecordingNativeDialog();
        var paths = new AppPaths(root);
        StartupEnvironmentResult result = StartupInitializer.Initialize(paths, dialog);

        Assert.False(result.Success);
        Assert.Equal(StartupInitializer.ExitCodeDataDirectoryUnavailable, result.ExitCode);
        Assert.Null(result.Logger);
        Assert.Equal(1, dialog.CallCount);
        Assert.Contains("数据目录", dialog.LastTitle);
        Assert.Matches("[\\u4e00-\\u9fa5]", dialog.LastMessage);
        Assert.Contains(root, dialog.LastMessage);
        Assert.Contains("写入权限", dialog.LastMessage);
        string logFile = Directory.GetFiles(paths.LogsDirectory, "mynote-*.log").Single();
        Assert.Contains("数据目录初始化/可写检查失败", File.ReadAllText(logFile));
    }

    [Fact]
    public void StartupInitializer_WhenLogsDirectoryUnavailable_ShowsLogSpecificDialog_AndControlledExit()
    {
        string root = Path.Combine(_tempRoot, "startup-log-fail");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "logs"), "同名文件占用日志目录");

        var dialog = new RecordingNativeDialog();
        var paths = new AppPaths(root);
        StartupEnvironmentResult result = StartupInitializer.Initialize(paths, dialog);

        Assert.False(result.Success);
        Assert.Equal(StartupInitializer.ExitCodeLogUnavailable, result.ExitCode);
        Assert.Null(result.Logger);
        Assert.Equal(1, dialog.CallCount);
        Assert.Contains("日志", dialog.LastTitle);
        Assert.Contains(paths.LogsDirectory, dialog.LastMessage);
        Assert.Contains("退出", dialog.LastMessage);
    }

    [Fact]
    public void StartupInitializer_WhenHealthy_CreatesLoggerAndWritesRuntimeInfo()
    {
        string root = Path.Combine(_tempRoot, "startup-ok");
        var dialog = new RecordingNativeDialog();
        var paths = new AppPaths(root);
        StartupEnvironmentResult result = StartupInitializer.Initialize(paths, dialog);

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(0, dialog.CallCount);
        Assert.NotNull(result.Logger);

        result.Logger!.Log(AppLogLevel.Info, "测试写入正常日志");
        result.DisposeLogger();

        string[] files = Directory.GetFiles(paths.LogsDirectory, "mynote-*.log");
        Assert.Single(files);
        string content = File.ReadAllText(files[0]);
        Assert.Contains("应用启动", content);
        Assert.Contains("测试写入正常日志", content);
    }

    [Fact]
    public async Task FileLogger_ConcurrentWrites_AreCompleteAndSanitized()
    {
        string logDir = Path.Combine(_tempRoot, "concurrent-logs");
        using var logger = new FileLogger(logDir);

        const int threads = 8;
        const int perThread = 100;
        await Task.WhenAll(Enumerable.Range(0, threads).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < perThread; i++)
            {
                logger.Log(AppLogLevel.Info, $"thread={t} index={i} Authorization: Bearer sk-secret-{t}-{i} ApiKey=abcdef{t}");
            }
        })));

        logger.Log(AppLogLevel.Info, "Header check Authorization: Bearer super-secret-token-value");

        string file = Directory.GetFiles(logDir, "mynote-*.log").Single();
        string contentText;
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs, Encoding.UTF8))
        {
            contentText = sr.ReadToEnd();
        }
        string[] lines = contentText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        // 1 init line + threads * perThread + 1 final line
        Assert.Equal(threads * perThread + 2, lines.Length);

        string all = string.Join("\n", lines);
        Assert.DoesNotContain("sk-secret-", all);
        Assert.DoesNotContain("super-secret-token-value", all);
        Assert.DoesNotContain("abcdef0", all);
        Assert.Contains("***REDACTED***", all);
        foreach (int t in Enumerable.Range(0, threads))
        {
            for (int i = 0; i < perThread; i++)
            {
                Assert.Contains($"thread={t} index={i}", all);
            }
        }
    }

    private sealed class RecordingNativeDialog : INativeErrorDialog
    {
        public int CallCount { get; private set; }
        public string LastTitle { get; private set; } = string.Empty;
        public string LastMessage { get; private set; } = string.Empty;

        public void ShowError(string title, string message)
        {
            CallCount++;
            LastTitle = title;
            LastMessage = message;
        }
    }
}
