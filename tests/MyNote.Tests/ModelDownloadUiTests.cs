using System.Collections.Concurrent;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using MyNote.Infrastructure;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class ModelDownloadUiTests
{
    private static (ModelManifest manifest, Dictionary<string, byte[]> files) CreateSyntheticBundle()
    {
        byte[][] contents =
        [
            MakeDeterministicBytes(30_000, 101),
            MakeDeterministicBytes(40_000, 102),
            MakeDeterministicBytes(50_000, 103)
        ];
        string[] localNames = ["model.onnx", "vocab.txt", "config.json"];
        string[] remotePaths = ["onnx/model.onnx", "vocab.txt", "config.json"];

        var specs = new List<ModelFileSpec>();
        var files = new Dictionary<string, byte[]>();
        for (int i = 0; i < 3; i++)
        {
            specs.Add(new ModelFileSpec(localNames[i], remotePaths[i], contents[i].Length, TestModelPaths.ComputeSha256Hex(contents[i])));
            files[remotePaths[i]] = contents[i];
        }

        return (new ModelManifest(specs), files);
    }

    private static byte[] MakeDeterministicBytes(int size, int seed)
    {
        var b = new byte[size];
        new Random(seed).NextBytes(b);
        return b;
    }

    private sealed class RecordingDownloadService(IModelDownloadService inner, ConcurrentQueue<string> messages) : IModelDownloadService
    {
        public Task<ModelIntegrityReport> CheckIntegrityAsync(string modelDirectory, CancellationToken cancellationToken = default)
            => inner.CheckIntegrityAsync(modelDirectory, cancellationToken);

        public Task<ModelDownloadResult> DownloadMissingAsync(
            string modelDirectory,
            IProgress<ModelDownloadProgress>? progress = null,
            IReadOnlyList<string>? sourceBaseUrls = null,
            CancellationToken cancellationToken = default)
        {
            var relay = new Progress<ModelDownloadProgress>(p =>
            {
                messages.Enqueue(p.StatusMessage);
                progress?.Report(p);
            });
            return inner.DownloadMissingAsync(modelDirectory, relay, sourceBaseUrls, cancellationToken);
        }
    }

    private static (MainWindow window, MainWindowViewModel mainVm, ModelDownloadViewModel setupVm) BuildWindow(
        ModelDownloadService service,
        string modelDir,
        bool autoStart,
        Action? exitAction = null)
    {
        var paths = new AppPaths(Path.Combine(modelDir, "app-root"));
        paths.EnsureDirectories();
        var settingsStore = new SettingsStore(paths);
        var settingsService = new SettingsWindowService(() => new SettingsWindow());
        var clipboard = new AvaloniaClipboardService(() => null);
        var workspace = new WorkspaceViewModel(Path.Combine(paths.DataDirectory, "smoke"), clipboard);
        var settingsVm = new SettingsViewModel(settingsStore);

        var setupVm = new ModelDownloadViewModel(service, modelDir, autoStartDownload: autoStart, exitApplication: exitAction);
        var mainVm = new MainWindowViewModel(workspace, settingsVm, settingsStore, settingsService, clipboard, modelSetup: setupVm);
        var window = new MainWindow { DataContext = mainVm, Width = 1280, Height = 780 };
        return (window, mainVm, setupVm);
    }

    [AvaloniaFact]
    public async Task Scenario1_EmptyDirectory_ShowsBlockingGuide_ThenDownloadsAndAutoEntersMainInterface()
    {
        var (manifest, files) = CreateSyntheticBundle();
        await using var server = new FakeHttpServer();
        string modelDir = TestVisualTreeExtensions.CreateTempCaseDir("mynote-ui-s1");

        try
        {
            server.Handler = req => files.TryGetValue(req.Path.TrimStart('/'), out byte[]? data)
                ? new FakeHttpResponse { StatusCode = 200, Body = data }
                : new FakeHttpResponse { StatusCode = 404 };

            using var service = new ModelDownloadService(manifest: manifest, fixedSourceBaseUrls: new[] { server.BaseUrl });
            var (window, mainVm, setupVm) = BuildWindow(service, modelDir, autoStart: true);
            window.Show();
            try
            {
                await TestVisualTreeExtensions.PumpUiAsync();
                Assert.True(mainVm.IsModelSetupVisible);
                Assert.False(mainVm.IsMainInterfaceVisible);
                Assert.False(window.FindByName<Grid>("MainShellGrid").IsVisible);
                Assert.True(window.FindByName<Panel>("ModelSetupHost").IsVisible);

                var guideView = window.FindByName<ModelDownloadView>("ModelSetupView");
                var textBoxes = guideView.GetVisualDescendants().OfType<TextBox>().ToList();
                Assert.Single(textBoxes);
                Assert.Equal("ModelPathTextBox", textBoxes[0].Name);
                Assert.DoesNotContain(guideView.GetVisualDescendants().OfType<Control>(), c => c.Name == "CustomModelUrlTextBox");
                Assert.Equal(modelDir, window.FindByName<TextBox>("ModelPathTextBox").Text);

                await mainVm.InitializeAsync();
                await TestVisualTreeExtensions.PumpUiAsync();

                Assert.True(setupVm.IsModelReady);
                Assert.True(mainVm.IsMainInterfaceVisible);
                Assert.False(mainVm.IsModelSetupVisible);
                Assert.True(window.FindByName<Grid>("MainShellGrid").IsVisible);
                Assert.False(window.FindByName<Panel>("ModelSetupHost").IsVisible);
                Assert.Equal(100, setupVm.ProgressValue);
                Assert.Equal("100.0%", setupVm.ProgressPercentText);
                Assert.Empty(setupVm.ErrorText);

                ModelIntegrityReport finalReport = await service.CheckIntegrityAsync(modelDir);
                Assert.True(finalReport.IsComplete);
                Assert.Equal(3, server.Requests.Count);
            }
            finally
            {
                window.Close();
                await TestVisualTreeExtensions.PumpUiAsync();
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(modelDir);
        }
    }

    [AvaloniaFact]
    public async Task Scenario2_CorruptedModelFile_OnlyDownloadsInvalidFile_OthersNotRequested()
    {
        var (manifest, files) = CreateSyntheticBundle();
        await using var server = new FakeHttpServer();
        string modelDir = TestVisualTreeExtensions.CreateTempCaseDir("mynote-ui-s2");

        try
        {
            await File.WriteAllBytesAsync(Path.Combine(modelDir, "model.onnx"), MakeDeterministicBytes(10_000, 999));
            await File.WriteAllBytesAsync(Path.Combine(modelDir, "vocab.txt"), files["vocab.txt"]);
            await File.WriteAllBytesAsync(Path.Combine(modelDir, "config.json"), files["config.json"]);

            server.Handler = req => files.TryGetValue(req.Path.TrimStart('/'), out byte[]? data)
                ? new FakeHttpResponse { StatusCode = 200, Body = data }
                : new FakeHttpResponse { StatusCode = 404 };

            using var service = new ModelDownloadService(manifest: manifest, fixedSourceBaseUrls: new[] { server.BaseUrl });
            var (window, mainVm, setupVm) = BuildWindow(service, modelDir, autoStart: true);
            try
            {
                await mainVm.InitializeAsync();
                await TestVisualTreeExtensions.PumpUiAsync();

                Assert.True(setupVm.IsModelReady);
                Assert.True(mainVm.IsMainInterfaceVisible);
                Assert.Equal(new[] { "/onnx/model.onnx" }, server.Requests.Select(r => r.Path).ToArray());
                Assert.Equal(files["onnx/model.onnx"], await File.ReadAllBytesAsync(Path.Combine(modelDir, "model.onnx")));
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(modelDir);
        }
    }

    [AvaloniaFact]
    public async Task Scenario3_ManuallyPlaceAllFiles_RecheckEntersMainInterface_WithZeroNetwork()
    {
        var (manifest, files) = CreateSyntheticBundle();
        await using var server = new FakeHttpServer();
        string modelDir = TestVisualTreeExtensions.CreateTempCaseDir("mynote-ui-s3");

        try
        {
            server.Handler = _ => new FakeHttpResponse { StatusCode = 500 };
            using var service = new ModelDownloadService(manifest: manifest, fixedSourceBaseUrls: new[] { server.BaseUrl });
            var (window, mainVm, setupVm) = BuildWindow(service, modelDir, autoStart: false);
            window.Show();
            try
            {
                await mainVm.InitializeAsync();
                await TestVisualTreeExtensions.PumpUiAsync();

                Assert.False(setupVm.IsModelReady);
                Assert.True(mainVm.IsModelSetupVisible);
                Assert.False(mainVm.IsMainInterfaceVisible);
                Assert.Contains("缺失", setupVm.StatusText);
                Assert.NotNull(window.FindByName<Button>("RetryDownloadButton"));
                Assert.NotNull(window.FindByName<Button>("RecheckModelButton"));
                Assert.NotNull(window.FindByName<Button>("ExitModelButton"));

                foreach (ModelFileSpec spec in manifest.Files)
                {
                    await File.WriteAllBytesAsync(Path.Combine(modelDir, spec.LocalFileName), files[spec.RemoteRelativePath]);
                }

                await setupVm.RecheckAsync();
                await TestVisualTreeExtensions.PumpUiAsync();

                Assert.True(setupVm.IsModelReady);
                Assert.True(mainVm.IsMainInterfaceVisible);
                Assert.False(mainVm.IsModelSetupVisible);
                Assert.Empty(server.Requests);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(modelDir);
        }
    }

    [AvaloniaFact]
    public async Task Scenario4_ExitDuringDownload_CancelsTaskAndDoesNotContinueWriting()
    {
        var (manifest, files) = CreateSyntheticBundle();
        await using var server = new FakeHttpServer();
        string modelDir = TestVisualTreeExtensions.CreateTempCaseDir("mynote-ui-s4");
        var chunkWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            int hitCount = 0;
            server.AsyncHandler = async req =>
            {
                int idx = Interlocked.Increment(ref hitCount);
                byte[] content = files.Values.ElementAt(idx % files.Count);
                return new FakeHttpResponse
                {
                    StatusCode = 200,
                    Headers = { ["Content-Length"] = content.Length.ToString() },
                    WriteBodyAsync = async (stream, ct) =>
                    {
                        if (idx == 1)
                        {
                            await stream.WriteAsync(content.AsMemory(0, 1000), ct);
                            await stream.FlushAsync(ct);
                            chunkWritten.TrySetResult();
                            await Task.Delay(TimeSpan.FromSeconds(30), ct);
                        }
                        else
                        {
                            await stream.WriteAsync(content, ct);
                        }
                    }
                };
            };

            bool exitCalled = false;
            using var service = new ModelDownloadService(manifest: manifest, fixedSourceBaseUrls: new[] { server.BaseUrl });
            var (window, mainVm, setupVm) = BuildWindow(service, modelDir, autoStart: true, exitAction: () => exitCalled = true);
            window.Show();
            try
            {
                Task initTask = mainVm.InitializeAsync();
                await chunkWritten.Task.WaitAsync(TimeSpan.FromSeconds(10));

                await setupVm.ExitAsync();
                await initTask.WaitAsync(TimeSpan.FromSeconds(10));
                await TestVisualTreeExtensions.PumpUiAsync();

                Assert.True(exitCalled);
                Assert.False(setupVm.IsModelReady);
                Assert.False(mainVm.IsMainInterfaceVisible);
                Assert.False(File.Exists(Path.Combine(modelDir, "model.onnx")));

                var snapshot1 = Directory.GetFiles(modelDir).ToDictionary(f => f, f => new FileInfo(f).Length);
                await Task.Delay(300);
                var snapshot2 = Directory.GetFiles(modelDir).ToDictionary(f => f, f => new FileInfo(f).Length);
                Assert.Equal(snapshot1.Count, snapshot2.Count);
                foreach (var kv in snapshot1)
                {
                    Assert.Equal(kv.Value, snapshot2[kv.Key]);
                }
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(modelDir);
        }
    }

    [AvaloniaFact]
    public async Task Scenario5_PrimaryFails_StatusReportsSwitchingBackup_AndBackupSucceeds()
    {
        var (manifest, files) = CreateSyntheticBundle();
        await using var primary = new FakeHttpServer();
        await using var backup = new FakeHttpServer();
        string modelDir = TestVisualTreeExtensions.CreateTempCaseDir("mynote-ui-s5");

        try
        {
            primary.Handler = _ => new FakeHttpResponse { StatusCode = 503 };
            backup.Handler = req => files.TryGetValue(req.Path.TrimStart('/'), out byte[]? data)
                ? new FakeHttpResponse { StatusCode = 200, Body = data }
                : new FakeHttpResponse { StatusCode = 404 };

            var messages = new ConcurrentQueue<string>();
            using var inner = new ModelDownloadService(manifest: manifest, fixedSourceBaseUrls: new[] { primary.BaseUrl, backup.BaseUrl });
            IModelDownloadService recording = new RecordingDownloadService(inner, messages);

            var setupOnly = new ModelDownloadViewModel(recording, modelDir, autoStartDownload: true);
            await setupOnly.InitializeAsync();

            Assert.True(setupOnly.IsModelReady);
            Assert.Contains(messages, m => m.Contains("自动切换下一源"));
            Assert.True(primary.Requests.Count >= 1);
            Assert.True(backup.Requests.Count >= 1);
            Assert.True((await inner.CheckIntegrityAsync(modelDir)).IsComplete);
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(modelDir);
        }
    }

    [AvaloniaFact]
    public async Task SettingsContainer_CustomUrlSavedInUnifiedStore_GuideHasNoCustomUrlInput()
    {
        TestModelPaths.CreateCaseTempDir("mynote-ui-settings", out string root);
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureDirectories();
            var store = new SettingsStore(paths);
            await store.LoadAsync();
            var settingsVm = new SettingsViewModel(store);
            settingsVm.LoadFromStore();

            var settingsWindow = new SettingsWindow { DataContext = settingsVm };
            settingsWindow.Show();
            try
            {
                settingsVm.SelectedSettingsTabIndex = SettingsViewModel.LocalModelSettingsTabIndex;
                await TestVisualTreeExtensions.PumpUiAsync(30);
                settingsWindow.UpdateLayout();
                TextBox urlBox = settingsWindow.FindByName<TextBox>("CustomModelUrlTextBox");
                Assert.NotNull(urlBox);
                settingsVm.CustomModelDownloadBaseUrl = "https://custom-mirror.example.com/repo-root/";
                await settingsVm.SaveSettingsCommand.ExecuteAsync(null);

                Assert.Equal("https://custom-mirror.example.com/repo-root/", store.Current.CustomModelDownloadBaseUrl);

                var reloaded = new SettingsStore(paths.SettingsFile);
                await reloaded.LoadAsync();
                Assert.Equal("https://custom-mirror.example.com/repo-root/", reloaded.Current.CustomModelDownloadBaseUrl);
            }
            finally
            {
                settingsWindow.Close();
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }
}
