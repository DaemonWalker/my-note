using System.Text;

namespace MyNote.Infrastructure;

public static class NotePathPolicy
{
    public static string NormalizeFileName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Normalize(NormalizationForm.FormC);
    }

    public static string NormalizeRelativePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string normalized = path.Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.Normalize(NormalizationForm.FormC);
    }

    public static string ComputePathKey(string relativePath)
        => NormalizeRelativePath(relativePath).ToUpperInvariant();

    public static bool IsUnderDirectory(string rootDirectory, string candidateFullPath, bool allowEqual = true)
    {
        try
        {
            string rootFull = Path.GetFullPath(rootDirectory);
            string candidateFull = Path.GetFullPath(candidateFullPath);
            string relative = Path.GetRelativePath(rootFull, candidateFull);
            if (string.Equals(relative, ".", StringComparison.Ordinal))
            {
                return allowEqual;
            }

            return !string.Equals(relative, "..", StringComparison.Ordinal)
                && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal)
                && !Path.IsPathRooted(relative);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return false;
        }
    }

    public static bool HasReparsePointOrLink(string path)
    {
        try
        {
            bool fileExists = File.Exists(path);
            bool directoryExists = Directory.Exists(path);
            if (!fileExists && !directoryExists)
            {
                return new FileInfo(path).LinkTarget != null || new DirectoryInfo(path).LinkTarget != null;
            }

            FileSystemInfo info = directoryExists && !fileExists
                ? new DirectoryInfo(path)
                : new FileInfo(path);
            if (info.LinkTarget != null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }

            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool IsSymbolicLink(FileSystemInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        try
        {
            if (info.LinkTarget != null)
            {
                return true;
            }

            bool exists = info is DirectoryInfo ? Directory.Exists(info.FullName) : File.Exists(info.FullName);
            return exists && (info.Attributes & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException
            or UnauthorizedAccessException)
        {
            try
            {
                return info.LinkTarget != null;
            }
            catch
            {
                return false;
            }
        }
    }

    public static bool HasLinkSegments(string rootDirectory, string fullPath)
    {
        if (!IsUnderDirectory(rootDirectory, fullPath, allowEqual: true))
        {
            return true;
        }

        try
        {
            string rootFull = Path.GetFullPath(rootDirectory);
            string targetFull = Path.GetFullPath(fullPath);
            if (HasReparsePointOrLink(rootFull))
            {
                return true;
            }

            string relative = Path.GetRelativePath(rootFull, targetFull);
            if (relative == ".")
            {
                return false;
            }

            string current = rootFull;
            foreach (string segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (segment.Length == 0) continue;
                current = Path.Combine(current, segment);
                if (HasReparsePointOrLink(current))
                {
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return true;
        }
    }

    public static void EnsureNoSymlinkSegments(string rootDirectory, string fullPath)
    {
        if (!IsUnderDirectory(rootDirectory, fullPath, allowEqual: true))
        {
            throw new InvalidOperationException("路径超出允许访问的目录边界。");
        }

        if (HasLinkSegments(rootDirectory, fullPath))
        {
            throw new InvalidOperationException("不支持符号链接（Symbolic Link）或目录联接点路径，请使用普通文件或目录。");
        }
    }
}
