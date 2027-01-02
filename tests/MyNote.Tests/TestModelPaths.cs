using System.Security.Cryptography;

namespace MyNote.Tests;

public static class TestModelPaths
{
    public static string FindRepoRoot([System.Runtime.CompilerServices.CallerFilePath] string sourceFilePath = "")
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (TryFindRepoRootUpwards(start, out string? found))
            {
                return found!;
            }
        }

        string? overrideRoot = Environment.GetEnvironmentVariable("MYNOTE_TEST_REPO_ROOT");
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            return Path.GetFullPath(overrideRoot.Trim());
        }

        if (!string.IsNullOrEmpty(sourceFilePath))
        {
            string? sourceDir = Path.GetDirectoryName(sourceFilePath);
            if (sourceDir != null)
            {
                if (TryFindRepoRootUpwards(sourceDir, out string? found))
                {
                    return found!;
                }

                string fallback = Path.GetFullPath(Path.Combine(sourceDir, "..", ".."));
                if (File.Exists(Path.Combine(fallback, "MyNote.sln")))
                {
                    return fallback;
                }
            }
        }

        throw new DirectoryNotFoundException("向上未找到 MyNote.sln 所在仓库根目录，也未设置 MYNOTE_TEST_REPO_ROOT。");
    }

    private static bool TryFindRepoRootUpwards(string startDirectory, out string? repoRoot)
    {
        DirectoryInfo? dir = new(startDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MyNote.sln")))
            {
                repoRoot = dir.FullName;
                return true;
            }

            dir = dir.Parent;
        }

        repoRoot = null;
        return false;
    }

    public static string ResolveModelDirectory()
    {
        string? overrideDir = Environment.GetEnvironmentVariable("MYNOTE_TEST_MODEL_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            return Path.GetFullPath(overrideDir);
        }

        return Path.Combine(FindRepoRoot(), "models", "bge-small-zh-v1.5");
    }

    public static string ResolveFixturePath(string fileName)
    {
        string local = Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName);
        if (File.Exists(local))
        {
            return local;
        }

        return Path.Combine(FindRepoRoot(), "tests", "MyNote.Tests", "Fixtures", fileName);
    }

    public static string ComputeSha256Hex(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static void CreateCaseTempDir(string prefix, out string path)
    {
        path = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
    }

    public static void SafeDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
