using System.Diagnostics;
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

    private readonly bool _suppressOsDialog;

    public Win32NativeErrorDialog(bool suppressOsDialog = false)
    {
        _suppressOsDialog = suppressOsDialog;
    }

    public void ShowError(string title, string message)
    {
        string safeTitle = string.IsNullOrWhiteSpace(title) ? "MyNote 启动错误" : title;
        string safeMessage = string.IsNullOrWhiteSpace(message) ? "程序初始化失败。" : message;

        if (_suppressOsDialog || Environment.GetEnvironmentVariable("MYNOTE_SMOKE_SILENT_ERRORS") == "1")
        {
            Console.Error.WriteLine($"[{safeTitle}] {safeMessage}");
            return;
        }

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
        else
        {
            ShowMacAlert(safeTitle, safeMessage);
            return;
        }

        Console.Error.WriteLine($"[{safeTitle}] {safeMessage}");
    }

    internal static ProcessStartInfo BuildMacAlertProcessStartInfo(string title, string message)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "/usr/bin/osascript",
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-e");
        startInfo.ArgumentList.Add("on run argv\ndisplay alert (item 1 of argv) message (item 2 of argv) as critical\nend run");
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(title);
        startInfo.ArgumentList.Add(message);
        return startInfo;
    }

    private static void ShowMacAlert(string title, string message)
    {
        Process? process = null;
        try
        {
            process = Process.Start(BuildMacAlertProcessStartInfo(title, message));
            if (process == null)
            {
                Console.Error.WriteLine($"[{title}] {message}");
                return;
            }

            Task<string> stderrTask = process.StandardError.ReadToEndAsync();
            Task exitTask = process.WaitForExitAsync();
            Task completed = Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(120))).GetAwaiter().GetResult();
            if (completed != exitTask || exitTask.Status != TaskStatus.RanToCompletion)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                }

                Console.Error.WriteLine($"[{title}] {message}");
                return;
            }

            string stderr = stderrTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
            {
                Console.Error.WriteLine($"[{title}] {message}" + (string.IsNullOrWhiteSpace(stderr) ? string.Empty : $"\n{stderr.Trim()}"));
            }
        }
        catch
        {
            Console.Error.WriteLine($"[{title}] {message}");
        }
        finally
        {
            process?.Dispose();
        }
    }

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
