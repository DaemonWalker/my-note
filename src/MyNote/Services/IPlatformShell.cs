using System.Diagnostics;

namespace MyNote.Services;

public interface IPlatformShell
{
    void OpenHttpUrl(string url);
    void OpenDirectory(string directoryPath);
}

public sealed class PlatformShell : IPlatformShell
{
    public void OpenHttpUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            || string.IsNullOrEmpty(uri.Host))
        {
            throw new ArgumentException("仅支持打开 http/https 链接。", nameof(url));
        }

        if (OperatingSystem.IsMacOS())
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "/usr/bin/open",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add(uri.AbsoluteUri);
            Process.Start(startInfo);
            return;
        }

        Process.Start(new ProcessStartInfo(url)
        {
            UseShellExecute = true
        });
    }

    public void OpenDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            throw new DirectoryNotFoundException($"目录不存在或路径为空：{directoryPath}");
        }

        string fullPath = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException($"目录不存在：{fullPath}");
        }

        if (OperatingSystem.IsMacOS())
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "/usr/bin/open",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add(fullPath);
            Process.Start(startInfo);
            return;
        }

        var explorerInfo = new ProcessStartInfo
        {
            FileName = "explorer.exe",
            UseShellExecute = true
        };
        explorerInfo.ArgumentList.Add(fullPath);
        Process.Start(explorerInfo);
    }
}
