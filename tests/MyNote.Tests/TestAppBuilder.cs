using Avalonia;
using Avalonia.Headless;
using MyNote;
using MyNote.Infrastructure;

[assembly: AvaloniaTestApplication(typeof(MyNote.Tests.TestAppBuilder))]

namespace MyNote.Tests;

public static class TestHostEnvironment
{
    public static readonly string Root = Path.Combine(
        Path.GetTempPath(), "mynote-headless-app-" + Guid.NewGuid().ToString("N"));

    public static void Cleanup()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch
        {
        }
    }
}

public class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp()
    {
        Directory.CreateDirectory(TestHostEnvironment.Root);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => TestHostEnvironment.Cleanup();
        App.Services = Program.BuildServiceProvider(new AppPaths(TestHostEnvironment.Root), NullAppLogger.Instance);

        return AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }
}
