using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class M6SettingsTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "mynote-m6-settings-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestModelPaths.SafeDeleteDir(_tempRoot);

    [AvaloniaFact]
    public async Task UnifiedSettingsWindow_ShowsModelPathRootExampleCalibrationHint_AndOnboardingHasNoCustomUrlInput()
    {
        string root = Path.Combine(_tempRoot, "app");
        var paths = new AppPaths(root);
        var store = new SettingsStore(paths);
        await store.LoadAsync(TestContext.Current.CancellationToken);
        var vm = new SettingsViewModel(store, paths: paths);
        var window = new SettingsWindow { DataContext = vm };
        window.Show();
        try
        {
            await TestVisualTreeExtensions.PumpUiAsync();

            TabControl tabControl = window.FindByName<TabControl>("SettingsTabControl");
            Assert.Equal(3, tabControl.Items.Count);
            Assert.Equal(SettingsViewModel.RetrievalSettingsTabIndex, tabControl.SelectedIndex);
            Assert.True(window.FindByName<TextBox>("TopKTextBox").IsEffectivelyVisible);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBox>(), t => t.Name == "SettingsModelPathTextBox");

            vm.SelectedSettingsTabIndex = SettingsViewModel.LocalModelSettingsTabIndex;
            await TestVisualTreeExtensions.PumpUiAsync(30);
            window.UpdateLayout();

            Assert.Equal(paths.EmbeddingModelDirectory, vm.ModelDirectory);
            TextBox modelPathBox = window.FindByName<TextBox>("SettingsModelPathTextBox");
            Assert.True(modelPathBox.IsEffectivelyVisible);
            Assert.True(modelPathBox.IsReadOnly);
            Assert.Equal(paths.EmbeddingModelDirectory, modelPathBox.Text);
            Assert.NotNull(window.FindByName<Button>("SettingsRecheckModelButton"));
            Assert.NotNull(window.FindByName<Button>("OpenModelDirectoryButton"));
            string? openedDir = null;
            vm.OpenDirectoryActionForTests = p => openedDir = p;
            window.FindByName<Button>("OpenModelDirectoryButton").Command!.Execute(null);
            Assert.Equal(vm.ModelDirectory, openedDir);

            TextBox urlBox = window.FindByName<TextBox>("CustomModelUrlTextBox");
            Assert.Contains("https://modelscope.cn/models/Xenova/bge-small-zh-v1.5/resolve/master/", urlBox.PlaceholderText);
            Assert.Contains("<根地址>/onnx/model.onnx", vm.CustomModelUrlHint);
            Assert.Contains("阻塞下载引导页不含此输入框", vm.CustomModelUrlHint);
            Assert.Contains("0.52", vm.ThresholdRangeHint);
            Assert.Contains("工程校准值", vm.ThresholdRangeHint);

            var onboarding = new ModelDownloadView();
            var onboardingWindow = new Window { Content = onboarding, Width = 800, Height = 600 };
            onboardingWindow.Show();
            try
            {
                await TestVisualTreeExtensions.PumpUiAsync();
                var textBoxes = onboarding.GetVisualDescendants().OfType<TextBox>().ToList();
                Assert.Single(textBoxes);
                Assert.Equal("ModelPathTextBox", textBoxes[0].Name);
            }
            finally
            {
                onboardingWindow.Close();
            }
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public async Task RecheckModel_RealIntegrityCheck_OnlyReadsLocalFiles_ReportsFailureWithoutDeletingGoodFiles()
    {
        string baseline = Path.GetFullPath(TestModelPaths.ResolveModelDirectory());
        string root = Path.Combine(AppContext.BaseDirectory, "mynote-m6-model-check-" + Guid.NewGuid().ToString("N"));
        if (!string.Equals(Path.GetPathRoot(root), Path.GetPathRoot(baseline), StringComparison.OrdinalIgnoreCase))
        {
            string modelParent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(baseline))!;
            root = Path.Combine(modelParent, "mynote-m6-model-check-" + Guid.NewGuid().ToString("N"));
        }

        try
        {
            var paths = new AppPaths(root);
            string modelDir = paths.EmbeddingModelDirectory;
            Directory.CreateDirectory(modelDir);
            foreach (ModelFileSpec spec in ModelManifest.BgeSmallZhV15.Files)
            {
                string src = Path.Combine(baseline, spec.LocalFileName);
                string dst = Path.Combine(modelDir, spec.LocalFileName);
                Assert.True(CreateHardLink(dst, src, IntPtr.Zero), $"创建硬链接失败：{src}");
            }

            var store = new SettingsStore(paths.SettingsFile);
            await store.LoadAsync(TestContext.Current.CancellationToken);
            var vm = new SettingsViewModel(store, paths: paths);
            Assert.Equal(modelDir, vm.ModelDirectory);

            await vm.RecheckModelCommand.ExecuteAsync(null);
            Assert.True(vm.HasModelCheckDetails);
            Assert.Contains("本地模型检查通过", vm.ModelCheckStatusText);
            Assert.Contains("未访问网络", vm.ModelCheckStatusText);
            Assert.False(vm.IsModelChecking);

            string badVocab = Path.Combine(modelDir, "vocab.txt");
            File.Delete(badVocab);
            File.WriteAllText(badVocab, "corrupted vocab", Encoding.UTF8);

            await vm.RecheckModelCommand.ExecuteAsync(null);
            Assert.False(vm.IsModelChecking);
            Assert.Contains("本地模型检查未通过", vm.ModelCheckStatusText);
            Assert.Contains("vocab.txt", vm.ModelCheckStatusText);
            Assert.Contains("未删除或修改任何已有文件", vm.ModelCheckDetailsText);
            Assert.True(File.Exists(Path.Combine(modelDir, "model.onnx")));
            Assert.Equal("corrupted vocab", File.ReadAllText(badVocab, Encoding.UTF8));

            ModelIntegrityReport baselineCheck = await ModelIntegrityChecker.CheckAsync(baseline, ModelManifest.BgeSmallZhV15);
            Assert.True(baselineCheck.IsComplete, "测试不得破坏仓库根开发基准模型");
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [AvaloniaFact]
    public void ProductionDi_MissingModelFiles_ResolvesMainWindowAndSemanticServiceWithoutLoadingOnnx()
    {
        string root = Path.Combine(_tempRoot, "di-missing-model");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();

        using Microsoft.Extensions.DependencyInjection.ServiceProvider services = Program.BuildServiceProvider(paths, NullAppLogger.Instance);
        var window = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<MainWindow>(services);
        try
        {
            Assert.IsType<MainWindowViewModel>(window.DataContext);
            var semantic = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<ISemanticSearchService>(services);
            Assert.NotNull(semantic);
            Assert.Empty(Directory.GetFiles(paths.EmbeddingModelDirectory));
        }
        finally
        {
            window.Close();
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    [Fact]
    public async Task RecheckModel_UnreadableDirectory_ShowsReadableChineseError()
    {
        var store = new SettingsStore(Path.Combine(_tempRoot, "err", "config", "settings.json"));
        await store.LoadAsync(TestContext.Current.CancellationToken);
        var vm = new SettingsViewModel(store);
        vm.IntegrityCheckerOverride = (_, _) => throw new UnauthorizedAccessException("拒绝访问");

        await vm.RecheckModelCommand.ExecuteAsync(null);
        Assert.Contains("模型检查失败", vm.ModelCheckStatusText);
        Assert.Contains("拒绝访问", vm.ModelCheckStatusText);
        Assert.False(vm.IsModelChecking);
    }

    [Fact]
    public async Task SaveSettings_RootUrlValidation_AndAtomicSave_PreservesProfilesAndUnknownFields()
    {
        string settingsFile = Path.Combine(_tempRoot, "atomic", "config", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsFile)!);
        await File.WriteAllTextAsync(settingsFile,
            """
            {
              "TopK": 5,
              "Profiles": [
                { "Id": "p1", "Name": "既有", "Provider": "DeepSeek", "BaseUrl": "https://api.deepseek.com/v1", "ApiKey": "sk-keep-123", "ModelName": "deepseek-chat" }
              ],
              "ActiveProfileId": "p1",
              "UnknownFutureField": { "nested": true }
            }
            """, new UTF8Encoding(false));

        var store = new SettingsStore(settingsFile);
        await store.LoadAsync(TestContext.Current.CancellationToken);
        var vm = new SettingsViewModel(store);

        vm.CustomModelDownloadBaseUrl = "https://modelscope.cn/models/Xenova/bge-small-zh-v1.5/resolve/master/onnx/model.onnx";
        await vm.SaveSettingsCommand.ExecuteAsync(null);
        Assert.Contains("保存失败", vm.SaveStatusText);
        Assert.Contains("根地址", vm.SaveStatusText);

        vm.CustomModelDownloadBaseUrl = "ftp://mirror.example.com/root/";
        await vm.SaveSettingsCommand.ExecuteAsync(null);
        Assert.Contains("保存失败", vm.SaveStatusText);
        Assert.Equal(string.Empty, store.Current.CustomModelDownloadBaseUrl);

        vm.TopKText = "9";
        vm.SimilarityThresholdEnabled = false;
        vm.SimilarityThresholdText = "0.48";
        vm.CustomModelDownloadBaseUrl = " https://modelscope.cn/models/Xenova/bge-small-zh-v1.5/resolve/master/ ";
        await vm.SaveSettingsCommand.ExecuteAsync(null);

        Assert.Contains("已原子保存", vm.SaveStatusText);
        AppSettings saved = store.Current;
        Assert.Equal(9, saved.TopK);
        Assert.False(saved.SimilarityThresholdEnabled);
        Assert.Equal(0.48, saved.SimilarityThreshold);
        Assert.Equal("https://modelscope.cn/models/Xenova/bge-small-zh-v1.5/resolve/master/", saved.CustomModelDownloadBaseUrl);
        Assert.Single(saved.Profiles);
        Assert.Equal("sk-keep-123", saved.Profiles[0].ApiKey);
        Assert.Equal("p1", saved.ActiveProfileId);
        Assert.NotNull(saved.ExtensionData);
        Assert.True(saved.ExtensionData!.ContainsKey("UnknownFutureField"));

        var reloaded = new SettingsStore(settingsFile);
        await reloaded.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(9, reloaded.Current.TopK);
        Assert.Equal("sk-keep-123", reloaded.Current.Profiles[0].ApiKey);
    }

    [Theory]
    [InlineData("{ broken json with sk-corrupt-key-999")]
    [InlineData("{\"TopK\": 0, \"Profiles\": [{\"Id\":\"k1\",\"Name\":\"n\",\"ApiKey\":\"sk-corrupt-key-999\"}], \"ActiveProfileId\": \"k1\"}")]
    public async Task CorruptedSettings_AllUiSavePathsBlocked_OriginalKeyBytesNeverOverwritten(string badJson)
    {
        string settingsFile = Path.Combine(_tempRoot, "corrupt-" + Guid.NewGuid().ToString("N"), "config", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsFile)!);
        byte[] originalBytes = Encoding.UTF8.GetBytes(badJson);
        await File.WriteAllBytesAsync(settingsFile, originalBytes);

        var store = new SettingsStore(settingsFile);
        await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(store.IsCorrupted);

        var vm = new SettingsViewModel(store);
        Assert.True(vm.HasCorruptionNotice);
        vm.TopKText = "12";
        await vm.SaveSettingsCommand.ExecuteAsync(null);
        Assert.Contains("保存失败", vm.SaveStatusText);
        Assert.Contains("API Key", vm.SaveStatusText);
        Assert.True(vm.HasCorruptionNotice);

        await vm.SaveRetrievalSettingsCommand.ExecuteAsync(null);
        Assert.Contains("保存失败", vm.SaveStatusText);
        Assert.True(vm.HasCorruptionNotice);

        vm.NewProfileCommand.Execute(null);
        Assert.NotNull(vm.ProfileEditor);
        vm.ProfileEditor!.Name = "新档案";
        await vm.SaveProfileCommand.ExecuteAsync(null);
        Assert.Contains("保存失败", vm.ProfileStatusText);
        Assert.True(vm.HasCorruptionNotice);

        await vm.SelectActiveProfileAsync(null);
        Assert.Contains("切换激活档案失败", vm.ProfileStatusText);
        Assert.True(vm.HasCorruptionNotice);

        byte[] afterBytes = await File.ReadAllBytesAsync(settingsFile);
        Assert.Equal(originalBytes, afterBytes);
        Assert.Contains("sk-corrupt-key-999", Encoding.UTF8.GetString(afterBytes));
    }
}
