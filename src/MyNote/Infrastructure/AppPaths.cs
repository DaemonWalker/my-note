namespace MyNote.Infrastructure;

public sealed class AppPaths
{
    public const string ModelFolderName = "bge-small-zh-v1.5";
    public const string DataDirectoryEnvironmentVariable = "MYNOTE_DATA_DIR";

    public AppPaths()
        : this(
            ResolveProductionRoot(Environment.GetEnvironmentVariable(DataDirectoryEnvironmentVariable)),
            isDefaultProductionRoot: string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DataDirectoryEnvironmentVariable)))
    {
    }

    internal AppPaths(string rootDirectory)
        : this(rootDirectory, isDefaultProductionRoot: false)
    {
    }

    internal AppPaths(string rootDirectory, bool isDefaultProductionRoot)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("根目录不能为空。", nameof(rootDirectory));
        }

        IsDefaultProductionRoot = isDefaultProductionRoot;
        Root = Path.GetFullPath(rootDirectory);
        NotesDirectory = Path.Combine(Root, "notes");
        TrashDirectory = Path.Combine(Root, "trash");
        ModelsDirectory = Path.Combine(Root, "models");
        EmbeddingModelDirectory = Path.Combine(ModelsDirectory, ModelFolderName);
        DataDirectory = Path.Combine(Root, "data");
        ConfigDirectory = Path.Combine(Root, "config");
        LogsDirectory = Path.Combine(Root, "logs");
        SettingsFile = Path.Combine(ConfigDirectory, "settings.json");
        IndexDatabaseFile = Path.Combine(DataDirectory, "index.db");
        ChatDatabaseFile = Path.Combine(DataDirectory, "chat.db");
    }

    public bool IsDefaultProductionRoot { get; }
    public string Root { get; }
    public string NotesDirectory { get; }
    public string TrashDirectory { get; }
    public string ModelsDirectory { get; }
    public string EmbeddingModelDirectory { get; }
    public string DataDirectory { get; }
    public string ConfigDirectory { get; }
    public string LogsDirectory { get; }
    public string SettingsFile { get; }
    public string IndexDatabaseFile { get; }
    public string ChatDatabaseFile { get; }

    public IReadOnlyList<string> AllManagedDirectories =>
    [
        NotesDirectory,
        TrashDirectory,
        ModelsDirectory,
        EmbeddingModelDirectory,
        DataDirectory,
        ConfigDirectory,
        LogsDirectory
    ];

    public static string ResolveProductionRoot(string? overrideDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
        {
            return Path.GetFullPath(overrideDirectory.Trim());
        }

        if (OperatingSystem.IsMacOS())
        {
            return Path.GetFullPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library",
                "Application Support",
                "MyNote"));
        }

        string? exePath = Environment.ProcessPath;
        string? exeDir = string.IsNullOrWhiteSpace(exePath) ? null : Path.GetDirectoryName(exePath);
        return string.IsNullOrWhiteSpace(exeDir) ? AppContext.BaseDirectory : exeDir;
    }

    public void EnsureDirectories()
    {
        foreach (string dir in AllManagedDirectories)
        {
            try
            {
                Directory.CreateDirectory(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                throw new AppPathsException($"无法创建目录“{dir}”：{ex.Message}", ex, dir);
            }

            if (!Directory.Exists(dir))
            {
                throw new AppPathsException($"目录“{dir}”创建后仍不存在（可能被同名文件占用）。", null, dir);
            }

            PosixFilePermissions.SetDirectoryOwnerOnly(dir);
        }

        if (!OperatingSystem.IsWindows() && IsDefaultProductionRoot)
        {
            PosixFilePermissions.SetDirectoryOwnerOnly(Root);
        }
    }

    public void VerifyWritable()
    {
        EnsureDirectories();
        ProbeWritable(Root);
        ProbeWritable(NotesDirectory);
        ProbeWritable(ConfigDirectory);
    }

    public bool IsUnderRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string full = Path.GetFullPath(path);
        string relative = Path.GetRelativePath(Root, full);
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, comparison)
            && !Path.IsPathRooted(relative);
    }

    private static void ProbeWritable(string directory)
    {
        string probeFile = Path.Combine(directory, $".write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(probeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.WriteByte(0);
                fs.Flush(true);
            }

            File.Delete(probeFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            try
            {
                if (File.Exists(probeFile))
                {
                    File.Delete(probeFile);
                }
            }
            catch
            {
            }

            throw new AppPathsException($"目录“{directory}”不可写入：{ex.Message}", ex, directory);
        }
    }
}

public sealed class AppPathsException : Exception
{
    public AppPathsException(string message, Exception? innerException, string? path = null)
        : base(message, innerException)
    {
        Path = path;
    }

    public string? Path { get; }
}
