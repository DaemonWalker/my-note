using System.Runtime.InteropServices;
using Avalonia.Input;

namespace MyNote.Tests;

internal static class TestPlatform
{
    public static bool IsWindows => OperatingSystem.IsWindows();
    public static bool IsMacOs => OperatingSystem.IsMacOS();

    public static KeyModifiers PrimaryModifier => IsWindows ? KeyModifiers.Control : KeyModifiers.Meta;
    public static RawInputModifiers PrimaryRawModifier => IsWindows ? RawInputModifiers.Control : RawInputModifiers.Meta;

    public static bool CanSimulateSaveFailure => IsWindows || GetEffectiveUserId() != 0;

    public static void CreateHardLinkOrThrow(string dst, string src)
    {
        if (IsWindows)
        {
            if (!CreateHardLink(dst, src, IntPtr.Zero))
            {
                int error = Marshal.GetLastPInvokeError();
                throw new IOException($"创建硬链接失败 (Win32={error})：{dst} <- {src}");
            }

            return;
        }

        if (link(src, dst) != 0)
        {
            int error = Marshal.GetLastPInvokeError();
            throw new IOException($"创建硬链接失败 (errno={error})：{dst} <- {src}");
        }
    }

    public static uint GetEffectiveUserId()
    {
        if (IsWindows)
        {
            return 0;
        }

        return geteuid();
    }

    public static IDisposable AcquireSaveFailureScope(string targetFilePath)
    {
        if (OperatingSystem.IsWindows())
        {
            return new FileStream(targetFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        string directory = Path.GetDirectoryName(targetFilePath)
            ?? throw new ArgumentException("目标文件路径必须包含目录。", nameof(targetFilePath));
        UnixFileMode originalMode = File.GetUnixFileMode(directory);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return new PosixDirectoryWriteDenyScope(directory, originalMode);
    }

    private sealed class PosixDirectoryWriteDenyScope(string directory, UnixFileMode originalMode) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(directory, originalMode);
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [DllImport("libSystem.B.dylib", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int link(string oldPath, string newPath);

    [DllImport("libSystem.B.dylib")]
    private static extern uint geteuid();
}
