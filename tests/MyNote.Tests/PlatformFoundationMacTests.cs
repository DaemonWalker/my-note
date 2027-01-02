using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class PlatformFoundationMacTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(), "mynote-platform-foundation-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void AppPaths_ResolveProductionRoot_DefaultMacAndOverride_AreCorrectPureFunctions()
    {
        string? originalOverride = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvironmentVariable);
        string root = AppPaths.ResolveProductionRoot(null);

        if (OperatingSystem.IsMacOS())
        {
            string expected = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Application Support", "MyNote");
            Assert.Equal(expected, root);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(root));
        }

        string overrideDir = Path.Combine(_tempRoot, "override");
        Assert.Equal(Path.GetFullPath(overrideDir), AppPaths.ResolveProductionRoot("  " + overrideDir + "  "));
        Assert.Equal(root, AppPaths.ResolveProductionRoot("   "));
        Assert.False(Directory.Exists(_tempRoot));
        Assert.Equal(originalOverride, Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvironmentVariable));
    }

    [Fact]
    public void AppPaths_OverrideRoot_KeepsExistingRootMode_ButManagedSubdirectoriesAre0700()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string root = Path.Combine(_tempRoot, "override-root");
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        var paths = new AppPaths(root);
        Assert.False(paths.IsDefaultProductionRoot);
        paths.EnsureDirectories();

        Assert.Equal((UnixFileMode)0x1ED, File.GetUnixFileMode(root) & (UnixFileMode)0x1FF);
        foreach (string dir in paths.AllManagedDirectories)
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(dir) & (UnixFileMode)0x1FF);
            Assert.True(paths.IsUnderRoot(dir));
        }

        Assert.False(paths.IsUnderRoot(Path.Combine(root + "-sibling", "note.md")));
        Assert.False(paths.IsUnderRoot(string.Empty));
    }

    [Fact]
    public void AppPaths_DefaultProductionRoot_SetsRootOwnerOnlyWithoutOverride()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string root = Path.Combine(_tempRoot, "default-root");
        var paths = new AppPaths(root, isDefaultProductionRoot: true);
        paths.EnsureDirectories();
        Assert.True(paths.IsDefaultProductionRoot);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(root) & (UnixFileMode)0x1FF);
    }

    [Fact]
    public void DataDirectoryLock_ExclusiveWithinProcess_ReleaseReacquires_AndKeepsLockFile()
    {
        string dataDir = Path.Combine(_tempRoot, "data");
        Assert.True(DataDirectoryLock.TryAcquire(dataDir, out DataDirectoryLock? first));
        Assert.NotNull(first);

        Assert.False(DataDirectoryLock.TryAcquire(dataDir, out DataDirectoryLock? second));
        Assert.Null(second);

        string lockFile = Path.Combine(dataDir, "mynote.lock");
        Assert.True(File.Exists(lockFile));

        first!.Dispose();
        Assert.True(File.Exists(lockFile));
        Assert.True(DataDirectoryLock.TryAcquire(dataDir, out DataDirectoryLock? third));
        third!.Dispose();
        Assert.True(File.Exists(lockFile));
    }

    [Fact]
    public async Task SettingsStore_AtomicSavesLoadAndCorruptBackups_AllUse0600()
    {
        string configDir = Path.Combine(_tempRoot, "config");
        Directory.CreateDirectory(configDir);
        string settingsFile = Path.Combine(configDir, "settings.json");
        await File.WriteAllTextAsync(settingsFile, "{}");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(settingsFile, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        using (var store = new SettingsStore(settingsFile))
        {
            await store.LoadAsync(TestContext.Current.CancellationToken);
            if (!OperatingSystem.IsWindows())
            {
                Assert0600(settingsFile);
            }

            await store.UpdateAsync(s => new AppSettings { TopK = s.TopK + 1 }, TestContext.Current.CancellationToken);
            await store.UpdateAsync(s => new AppSettings { TopK = s.TopK + 1 }, TestContext.Current.CancellationToken);
            Assert.Equal(7, store.Current.TopK);
            if (!OperatingSystem.IsWindows())
            {
                Assert0600(settingsFile);
            }
        }

        await File.WriteAllTextAsync(settingsFile, "{ broken json");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(settingsFile, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        using (var corruptStore = new SettingsStore(settingsFile))
        {
            await corruptStore.LoadAsync(TestContext.Current.CancellationToken);
            Assert.True(corruptStore.IsCorrupted);
            Assert.False(string.IsNullOrWhiteSpace(corruptStore.LastBackupFile));
            Assert.True(File.Exists(corruptStore.LastBackupFile));
            if (!OperatingSystem.IsWindows())
            {
                Assert0600(settingsFile);
                Assert0600(corruptStore.LastBackupFile!);
            }
        }
    }

    [Fact]
    public async Task FileDraftAndDatabaseOutputs_UseOwnerOnlyPermissions()
    {
        string filePath = Path.Combine(_tempRoot, "notes", "safe.txt");
        await SafeFileWriter.WriteUtf8NoBomAtomicAsync(filePath, "内容");

        var draftStore = new DraftStore(Path.Combine(_tempRoot, "data", DraftStore.DefaultFileName));
        await draftStore.WriteAsync(new WorkspaceDraftState(), TestContext.Current.CancellationToken);
        draftStore.Dispose();

        string dbPath = Path.Combine(_tempRoot, "db", "chat.db");
        using (var chatDb = new ChatDatabaseStore(dbPath))
        {
            await chatDb.InitializeAsync(TestContext.Current.CancellationToken);
        }

        string logDir = Path.Combine(_tempRoot, "logs");
        using (var logger = new FileLogger(logDir))
        {
            logger.Log(AppLogLevel.Info, "权限测试");
        }

        if (!OperatingSystem.IsWindows())
        {
            Assert0600(filePath);
            Assert0600(draftStore.FilePath);
            Assert0600(dbPath);
            string logFile = Directory.EnumerateFiles(logDir, "mynote-*.log").Single();
            Assert0600(logFile);
        }
    }

    [Fact]
    public void MacAlertProcessStartInfo_PassesMaliciousTextOnlyAsArguments()
    {
        string maliciousTitle = "\" ); do shell script \"touch /tmp/pwned\"\n--end";
        string maliciousBody = "正文 $(id)\nend run\n\" & quit";
        var psi = Win32NativeErrorDialog.BuildMacAlertProcessStartInfo(maliciousTitle, maliciousBody);

        Assert.Equal("/usr/bin/osascript", psi.FileName);
        Assert.False(psi.UseShellExecute);
        Assert.True(psi.RedirectStandardError);
        Assert.True(psi.CreateNoWindow);
        Assert.Equal(5, psi.ArgumentList.Count);
        Assert.Equal("-e", psi.ArgumentList[0]);
        Assert.Equal(
            "on run argv\ndisplay alert (item 1 of argv) message (item 2 of argv) as critical\nend run",
            psi.ArgumentList[1]);
        Assert.Equal("--", psi.ArgumentList[2]);
        Assert.Equal(maliciousTitle, psi.ArgumentList[3]);
        Assert.Equal(maliciousBody, psi.ArgumentList[4]);
        Assert.DoesNotContain(maliciousTitle, psi.ArgumentList[1]);
        Assert.DoesNotContain(maliciousBody, psi.ArgumentList[1]);

        new Win32NativeErrorDialog(suppressOsDialog: true)
            .ShowError("单元测试标题", "suppressOsDialog 分支只写 stderr，不弹窗");
    }

    [Fact]
    public void PlatformShell_AndExternalLinkOpener_RejectNonHttpUrlsAndDelegate()
    {
        var shell = new PlatformShell();
        Assert.Throws<ArgumentException>(() => shell.OpenHttpUrl("file:///tmp/secret.txt"));
        Assert.Throws<ArgumentException>(() => shell.OpenHttpUrl("ftp://example.com/a"));
        Assert.Throws<ArgumentException>(() => shell.OpenHttpUrl("javascript:alert(1)"));
        Assert.Throws<ArgumentException>(() => shell.OpenHttpUrl("not-a-url"));
        Assert.Throws<DirectoryNotFoundException>(() => shell.OpenDirectory(Path.Combine(_tempRoot, "missing")));

        var fake = new FakePlatformShell();
        var opener = new SystemExternalLinkOpener(fake);
        opener.OpenUrl("https://example.com/docs");
        Assert.Equal("https://example.com/docs", fake.LastUrl);
    }

    [Fact]
    public void OnnxRuntimeNativeLoader_OnMacLoadsBundledDylib()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "libonnxruntime.dylib"),
            Path.Combine(AppContext.BaseDirectory, "runtimes", "osx-arm64", "native", "libonnxruntime.dylib")
        ];
        Assert.Contains(candidates, File.Exists);

        OnnxRuntimeNativeLoader.EnsureLoaded();
        Assert.False(string.IsNullOrWhiteSpace(OnnxRuntimeNativeLoader.LoadedOnnxRuntimePath));
        Assert.Equal(Path.GetFullPath(OnnxRuntimeNativeLoader.LoadedOnnxRuntimePath!), OnnxRuntimeNativeLoader.LoadedOnnxRuntimePath);
        Assert.True(File.Exists(OnnxRuntimeNativeLoader.LoadedOnnxRuntimePath));
        Assert.EndsWith("libonnxruntime.dylib", OnnxRuntimeNativeLoader.LoadedOnnxRuntimePath!);
    }

    private static void Assert0600(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite,
            File.GetUnixFileMode(path) & (UnixFileMode)0x1FF);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempRoot))
        {
            return;
        }

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(_tempRoot, "*", SearchOption.AllDirectories))
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(dir, (UnixFileMode)0x1FF);
                }
            }

            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    private sealed class FakePlatformShell : IPlatformShell
    {
        public string? LastUrl { get; private set; }

        public void OpenHttpUrl(string url) => LastUrl = url;

        public void OpenDirectory(string directoryPath) { }
    }
}
