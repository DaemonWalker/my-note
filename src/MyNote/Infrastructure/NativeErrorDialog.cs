using System.Runtime.InteropServices;

namespace MyNote.Infrastructure;

public interface INativeErrorDialog
{
    void ShowError(string title, string message);
}

public sealed class Win32NativeErrorDialog : INativeErrorDialog
{
    private const uint MbOk = 0x00000000;
    private const uint MbIconError = 0x00000010;
    private const uint MbSetForeground = 0x00010000;
    private const uint MbTopmost = 0x00040000;

    public void ShowError(string title, string message)
    {
        string safeTitle = string.IsNullOrWhiteSpace(title) ? "MyNote 启动错误" : title;
        string safeMessage = string.IsNullOrWhiteSpace(message) ? "程序初始化失败。" : message;

        if (OperatingSystem.IsWindows())
        {
            try
            {
                MessageBoxW(IntPtr.Zero, safeMessage, safeTitle, MbOk | MbIconError | MbSetForeground | MbTopmost);
                return;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
            }
        }

        Console.Error.WriteLine($"[{safeTitle}] {safeMessage}");
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
