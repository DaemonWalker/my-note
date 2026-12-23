using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MyNote.Tests;

internal static class TestVisualTreeExtensions
{
    public static T FindByName<T>(this Control root, string name) where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .First(c => string.Equals(c.Name, name, StringComparison.Ordinal));
    }

    public static async Task PumpUiAsync(int delayMs = 0)
    {
        if (delayMs > 0)
        {
            await Task.Delay(delayMs);
        }

        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
    }

    public static string CreateTempCaseDir(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
