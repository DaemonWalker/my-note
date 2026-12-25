using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class ProfilePersistenceAndUiTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "mynote-m4-profile-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private string NewSettingsFile(string name) => Path.Combine(_tempRoot, name, "config", "settings.json");

    [Fact]
    public void Defaults_MatchSpec_StreamTrue_Idle60_M3Threshold052()
    {
        var profile = new ModelProfile();
        Assert.Equal(60, profile.IdleTimeoutSeconds);
        Assert.True(profile.StreamEnabled);
        Assert.Equal(string.Empty, profile.ProxyUrl);
        Assert.Equal(string.Empty, profile.ExtraJson);
        Assert.Equal(ProfileProviderTypes.Custom, profile.ProviderType);
        Assert.NotNull(profile.EnabledParameters);
        Assert.NotNull(profile.CustomHeaders);
        Assert.Equal(0.52, AppSettings.DefaultSimilarityThresholdValue);
    }

    [Fact]
    public async Task ManyCustomProfiles_RoundTrip_IndependentFields_PreserveM3AndUnknownFields()
    {
        string file = NewSettingsFile("many");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string initialJson = """
            {
              "TopK": 11,
              "SimilarityThresholdEnabled": false,
              "SimilarityThreshold": 0.63,
              "CustomModelDownloadBaseUrl": "https://mirror.example.com/models/",
              "UnknownRootSection": { "keep": [1, 2, 3] },
              "Profiles": [
                { "Id": "legacy-1", "Name": "旧档案", "Provider": "DeepSeek", "BaseUrl": "https://api.deepseek.com/v1", "ApiKey": "sk-legacy", "ModelName": "deepseek-flash", "CustomProfileField": 99 }
              ],
              "ActiveProfileId": "legacy-1"
            }
            """;
        await File.WriteAllTextAsync(file, initialJson, new UTF8Encoding(false));

        var store = new SettingsStore(file);
        await store.LoadAsync();
        var manager = new ModelProfileManager(store);

        // 旧 Provider 字段自动归一化为 ProviderType
        Assert.Equal(ProfileProviderTypes.DeepSeek, store.Current.Profiles[0].ProviderType);

        for (int i = 0; i < 30; i++)
        {
            var p = new ModelProfile
            {
                Id = $"custom-{i:D2}",
                Name = $"自定义方案 {i:D2}",
                BaseUrl = $"http://127.0.0.1:{18000 + i}/v1",
                ApiKey = $"sk-local-{i}",
                ModelName = $"model-{i}",
                IdleTimeoutSeconds = 15 + i,
                StreamEnabled = i % 2 == 0,
                ProxyUrl = i % 3 == 0 ? $"http://127.0.0.1:{19000 + i}" : string.Empty,
                ExtraJson = $"{{\"custom_index\":{i}}}",
                EnabledParameters = new List<ProfileParameter>
                {
                    new() { Name = "temperature", Kind = ProfileParameterKinds.Number, Enabled = true, Value = (0.1 * (i + 1)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) },
                    new() { Name = "top_p", Kind = ProfileParameterKinds.Number, Enabled = false, Value = "0.9" }
                },
                CustomHeaders = new List<ProfileCustomHeader>
                {
                    new() { Key = "X-Index", Value = i.ToString() }
                }
            };
            p.SetProviderType(ProfileProviderTypes.Custom);
            await manager.SaveProfileAsync(p);
        }

        // 重命名保持 Id 不变、编辑字段独立
        ModelProfile renameTarget = manager.GetProfiles().First(p => p.Id == "custom-05");
        renameTarget.Name = "改名后的方案";
        renameTarget.ModelName = "renamed-model";
        await manager.SaveProfileAsync(renameTarget);

        // 通过重启新实例恢复
        var freshStore = new SettingsStore(file);
        AppSettings reloaded = await freshStore.LoadAsync();
        Assert.Equal(31, reloaded.Profiles.Count);
        Assert.Equal(31, reloaded.Profiles.Select(p => p.Id).Distinct().Count());
        Assert.Equal("legacy-1", reloaded.ActiveProfileId);
        Assert.Equal(11, reloaded.TopK);
        Assert.False(reloaded.SimilarityThresholdEnabled);
        Assert.Equal(0.63, reloaded.SimilarityThreshold, 6);
        Assert.Equal("https://mirror.example.com/models/", reloaded.CustomModelDownloadBaseUrl);
        Assert.True(reloaded.ExtensionData!.ContainsKey("UnknownRootSection"));

        ModelProfile legacy = reloaded.Profiles[0];
        Assert.Equal("DeepSeek", legacy.ProviderType);
        Assert.Equal("DeepSeek", legacy.Provider);
        Assert.True(legacy.ExtensionData!.ContainsKey("CustomProfileField"));

        for (int i = 0; i < 30; i++)
        {
            ModelProfile p = reloaded.Profiles.Single(x => x.Id == $"custom-{i:D2}");
            Assert.Equal(ProfileProviderTypes.Custom, p.ProviderType);
            Assert.Equal($"http://127.0.0.1:{18000 + i}/v1", p.BaseUrl);
            Assert.Equal($"sk-local-{i}", p.ApiKey);
            Assert.Equal(i == 5 ? "renamed-model" : $"model-{i}", p.ModelName);
            Assert.Equal(i == 5 ? "改名后的方案" : $"自定义方案 {i:D2}", p.Name);
            Assert.Equal(15 + i, p.IdleTimeoutSeconds);
            Assert.Equal(i % 2 == 0, p.StreamEnabled);
            Assert.Equal(i % 3 == 0 ? $"http://127.0.0.1:{19000 + i}" : string.Empty, p.ProxyUrl);
            Assert.Equal($"{{\"custom_index\":{i}}}", JsonNodeToNormalizedString(p.ExtraJson));
            Assert.True(p.EnabledParameters[0].Enabled);
            Assert.False(p.EnabledParameters[1].Enabled);
            Assert.Equal($"X-Index", p.CustomHeaders[0].Key);
            Assert.Equal(i.ToString(), p.CustomHeaders[0].Value);
        }
    }

    private static string JsonNodeToNormalizedString(string extraJson)
    {
        using var doc = JsonDocument.Parse(extraJson);
        return doc.RootElement.GetRawText();
    }

    [Fact]
    public async Task ActiveProfile_Unique_SwitchAndDelete_DeterministicNoDangling()
    {
        string file = NewSettingsFile("active");
        var store = new SettingsStore(file);
        await store.LoadAsync();
        var manager = new ModelProfileManager(store);

        foreach ((string id, string name) in new[] { ("id-z", "Zeta"), ("id-a", "Alpha"), ("id-b", "Beta") })
        {
            await manager.SaveProfileAsync(new ModelProfile { Id = id, Name = name, BaseUrl = "http://127.0.0.1:11434/v1", ModelName = "m" });
        }

        Assert.Equal(3, store.Current.Profiles.Select(p => p.Id).Distinct().Count());
        Assert.NotNull(store.Current.ActiveProfileId); // 首个保存档案自动激活

        await manager.SetActiveProfileAsync("id-z");
        Assert.Equal("id-z", store.Current.ActiveProfileId);
        Assert.Equal("Zeta", manager.GetActiveProfile()!.Name);

        await Assert.ThrowsAsync<SettingsStoreException>(() => manager.SetActiveProfileAsync("not-exist"));
        Assert.Equal("id-z", store.Current.ActiveProfileId);

        await manager.DeleteProfileAsync("id-z");
        // 剩余 Alpha、Beta，按名称稳定排序第一个是 Alpha(id-a)
        Assert.Equal("id-a", store.Current.ActiveProfileId);

        await manager.DeleteProfileAsync("id-a");
        Assert.Equal("id-b", store.Current.ActiveProfileId);

        await manager.DeleteProfileAsync("id-b");
        Assert.Null(store.Current.ActiveProfileId);
        Assert.Null(manager.GetActiveProfile());
    }

    [Fact]
    public async Task CorruptedJson_PreservedAndNotOverwritten_ProfileSaveRefused()
    {
        string file = NewSettingsFile("corrupt");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        byte[] original = Encoding.UTF8.GetBytes("{ broken \"ApiKey\": \"sk-corrupt-survives-999\" ");
        await File.WriteAllBytesAsync(file, original);

        var store = new SettingsStore(file);
        await store.LoadAsync();
        Assert.True(store.IsCorrupted);
        Assert.False(string.IsNullOrWhiteSpace(store.LastLoadError));

        var manager = new ModelProfileManager(store);
        await Assert.ThrowsAsync<SettingsStoreException>(() => manager.SaveProfileAsync(
            new ModelProfile { Name = "x", BaseUrl = "http://127.0.0.1:1/v1", ModelName = "m" }));

        var vm = new SettingsViewModel(store, manager);
        vm.NewProfileCommand.Execute(null);
        vm.ProfileEditor!.Name = "尝试覆盖";
        await vm.SaveProfileCommand.ExecuteAsync(null);

        Assert.Contains("保存失败", vm.ProfileStatusText);
        Assert.Equal(original, await File.ReadAllBytesAsync(file));
        Assert.NotEmpty(Directory.GetFiles(Path.GetDirectoryName(file)!, "settings.json.corrupt-*.bak"));
    }

    [Fact]
    public void PresetSnapshots_HaveCheckedDateAndOfficialSourceUrls()
    {
        Assert.Equal("2026-12-23", ModelPresets.CheckedDate);
        Assert.All(ModelPresets.DeepSeekSourceUrls, u => Assert.StartsWith("https://api-docs.deepseek.com/", u));
        Assert.All(ModelPresets.KimiSourceUrls, u => Assert.StartsWith("https://platform.moonshot.cn/", u));

        Assert.Equal("https://api.deepseek.com/v1", ModelPresets.DeepSeekBaseUrl);
        Assert.Equal("https://api.moonshot.cn/v1", ModelPresets.KimiBaseUrl);
        Assert.Contains("deepseek-flash", ModelPresets.GetModelPresets(ProfileProviderTypes.DeepSeek));
        Assert.Contains("deepseek-v4-pro", ModelPresets.GetModelPresets(ProfileProviderTypes.DeepSeek));
        Assert.Contains("kimi-k3.1-pro", ModelPresets.GetModelPresets(ProfileProviderTypes.Kimi));
        Assert.Contains("low", ModelPresets.GetReasoningEffortPresets(ProfileProviderTypes.DeepSeek));
        Assert.Contains("high", ModelPresets.GetReasoningEffortPresets(ProfileProviderTypes.Kimi));
        Assert.Contains("max", ModelPresets.GetReasoningEffortPresets(ProfileProviderTypes.Kimi));

        Assert.Equal("http://localhost:11434/v1", ModelPresets.LocalServiceShortcuts[0].BaseUrl);
        Assert.Equal("http://127.0.0.1:8080/v1", ModelPresets.LocalServiceShortcuts[1].BaseUrl);
        Assert.Equal("http://127.0.0.1:8080/v1", ModelPresets.LocalServiceShortcuts[2].BaseUrl);
        Assert.Equal("http://127.0.0.1:8080/v1", ModelPresets.LocalServiceShortcuts[3].BaseUrl);
    }

    private async Task<(SettingsStore store, SettingsViewModel settingsVm, MainWindowViewModel mainVm, SettingsWindowService windowService, AppPaths paths)> CreateUiContextAsync(string name)
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, name));
        paths.EnsureDirectories();
        var store = new SettingsStore(paths);
        await store.LoadAsync();
        var manager = new ModelProfileManager(store);
        var chatClient = new ChatClient();
        var settingsVm = new SettingsViewModel(store, manager, chatClient);
        var settingsWindowService = new SettingsWindowService(() => new SettingsWindow());
        var workspace = new WorkspaceViewModel(Path.Combine(paths.DataDirectory, "notes-smoke"), new AvaloniaClipboardService(() => null));
        var mainVm = new MainWindowViewModel(workspace, settingsVm, store, settingsWindowService, new AvaloniaClipboardService(() => null));
        return (store, settingsVm, mainVm, settingsWindowService, paths);
    }

    [AvaloniaFact]
    public async Task SettingsWindow_ThreeProviderTypes_ComboBoxManualInput_LiveUrlPreview_AndLocalButtonsVisibility()
    {
        var (store, settingsVm, mainVm, windowService, _) = await CreateUiContextAsync("ui-basic");
        try
        {
            mainVm.OpenSettingsCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            SettingsWindow window = Assert.IsType<SettingsWindow>(windowService.CurrentInstance);
            Assert.True(window.IsVisible);
            Assert.Same(settingsVm, window.DataContext);

            settingsVm.NewProfileCommand.Execute("Custom");
            await TestVisualTreeExtensions.PumpUiAsync(30);
            window.UpdateLayout();

            Assert.Equal(SettingsViewModel.ProfileSettingsTabIndex, window.FindByName<TabControl>("SettingsTabControl").SelectedIndex);
            ComboBox providerCombo = window.FindByName<ComboBox>("ProviderTypeComboBox");
            Assert.Equal(new[] { "DeepSeek", "月之暗面（Kimi）", "自定义" }, providerCombo.Items.Cast<string>().ToArray());
            ComboBox modelCombo = window.FindByName<ComboBox>("ModelNameComboBox");
            Assert.True(modelCombo.IsEditable);
            Assert.True(window.FindByName<StackPanel>("LocalServiceShortcutPanel").IsVisible);

            // 切换 DeepSeek
            providerCombo.SelectedIndex = 0;
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal(ModelPresets.DeepSeekBaseUrl, window.FindByName<TextBox>("BaseUrlBox").Text);
            Assert.Equal(ModelPresets.DeepSeekBaseUrl + "/chat/completions", window.FindByName<SelectableTextBlock>("UrlPreviewText").Text);
            Assert.False(window.FindByName<StackPanel>("LocalServiceShortcutPanel").IsVisible);
            Assert.Contains("deepseek-flash", modelCombo.Items.Cast<string>());

            // 切换 Kimi
            providerCombo.SelectedIndex = 1;
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal(ModelPresets.KimiBaseUrl, window.FindByName<TextBox>("BaseUrlBox").Text);
            Assert.Contains("kimi-k3.1-pro", modelCombo.Items.Cast<string>());

            // ComboBox 手输任意模型 ID 与下拉选择推荐 ID
            modelCombo.Text = "my-hand-typed-kimi-id-123";
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal("my-hand-typed-kimi-id-123", settingsVm.ProfileEditor!.ModelName);

            modelCombo.SelectedItem = "kimi-k3";
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal("kimi-k3", settingsVm.ProfileEditor.ModelName);

            // URL 拼接不自动补 /v1 且实时预览
            TextBox baseUrlBox = window.FindByName<TextBox>("BaseUrlBox");
            baseUrlBox.Text = "https://api.deepseek.com";
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal("https://api.deepseek.com/chat/completions", window.FindByName<SelectableTextBlock>("UrlPreviewText").Text);

            baseUrlBox.Text = "not-a-url";
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.False(settingsVm.ProfileEditor.IsUrlValid);
            Assert.False(string.IsNullOrWhiteSpace(window.FindByName<TextBlock>("UrlValidationText").Text));
        }
        finally
        {
            windowService.CurrentInstance?.Close();
            await TestVisualTreeExtensions.PumpUiAsync();
        }
    }

    [AvaloniaFact]
    public async Task FourLocalShortcutButtons_OnlyChangeBaseUrl_AndPortRemainsEditable()
    {
        var (store, settingsVm, mainVm, windowService, _) = await CreateUiContextAsync("ui-shortcuts");
        try
        {
            mainVm.OpenSettingsCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            SettingsWindow window = windowService.CurrentInstance!;
            settingsVm.NewProfileCommand.Execute(ProfileProviderTypes.Custom);
            await TestVisualTreeExtensions.PumpUiAsync(30);
            window.UpdateLayout();

            ProfileEditorViewModel editor = settingsVm.ProfileEditor!;
            editor.ApiKey = "sk-local-keep";
            editor.ModelName = "local-model-keep";
            editor.ProxyUrl = "http://127.0.0.1:17777";
            editor.ExtraJson = "{\"keep\":true}";
            editor.Parameters[0].Enabled = true;
            editor.Parameters[0].Value = "0.33";
            editor.AddHeaderCommand.Execute(null);
            editor.CustomHeaders[0].Key = "X-Keep";
            editor.CustomHeaders[0].Value = "v-keep";
            editor.StreamEnabled = false;
            await TestVisualTreeExtensions.PumpUiAsync();

            (string buttonName, string expectedUrl)[] cases =
            {
                ("OllamaShortcutButton", "http://localhost:11434/v1"),
                ("LlamaCppShortcutButton", "http://127.0.0.1:8080/v1"),
                ("StrataShortcutButton", "http://127.0.0.1:8080/v1"),
                ("BasaltShortcutButton", "http://127.0.0.1:8080/v1")
            };

            TextBox baseUrlBox = window.FindByName<TextBox>("BaseUrlBox");
            foreach ((string buttonName, string expectedUrl) in cases)
            {
                editor.BaseUrl = "http://127.0.0.1:1234/v1";
                await TestVisualTreeExtensions.PumpUiAsync();

                Button button = window.FindByName<Button>(buttonName);
                Assert.NotNull(button.Command);
                button.Command!.Execute(button.CommandParameter);
                await TestVisualTreeExtensions.PumpUiAsync();

                Assert.Equal(expectedUrl, baseUrlBox.Text);
                Assert.Equal(expectedUrl, editor.BaseUrl);
                Assert.Equal(expectedUrl + "/chat/completions", window.FindByName<SelectableTextBlock>("UrlPreviewText").Text);

                Assert.Equal("sk-local-keep", editor.ApiKey);
                Assert.Equal("local-model-keep", editor.ModelName);
                Assert.Equal("http://127.0.0.1:17777", editor.ProxyUrl);
                Assert.Equal("{\"keep\":true}", editor.ExtraJson);
                Assert.True(editor.Parameters[0].Enabled);
                Assert.Equal("0.33", editor.Parameters[0].Value);
                Assert.False(editor.StreamEnabled);
                Assert.Single(editor.CustomHeaders);
                Assert.Equal("X-Keep", editor.CustomHeaders[0].Key);
            }

            // 端口可继续编辑且预览同步
            baseUrlBox.Text = "http://127.0.0.1:19090/v1";
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal("http://127.0.0.1:19090/v1/chat/completions", window.FindByName<SelectableTextBlock>("UrlPreviewText").Text);

            // 非自定义厂商隐藏四个快捷按钮
            window.FindByName<ComboBox>("ProviderTypeComboBox").SelectedIndex = 0;
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.False(window.FindByName<StackPanel>("LocalServiceShortcutPanel").IsVisible);
        }
        finally
        {
            windowService.CurrentInstance?.Close();
            await TestVisualTreeExtensions.PumpUiAsync();
        }
    }

    [AvaloniaFact]
    public async Task ProfileEditor_SaveValidation_UnsavedDiscard_RetrievalFieldsPreserved()
    {
        var (store, settingsVm, mainVm, windowService, paths) = await CreateUiContextAsync("ui-save");
        try
        {
            settingsVm.TopKText = "9";
            settingsVm.SimilarityThresholdEnabled = true;
            settingsVm.SimilarityThresholdText = "0.58";
            settingsVm.CustomModelDownloadBaseUrl = "https://custom-model-root.example.com/";
            await settingsVm.SaveSettingsCommand.ExecuteAsync(null);

            mainVm.OpenSettingsCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            SettingsWindow window = windowService.CurrentInstance!;

            settingsVm.NewProfileCommand.Execute(ProfileProviderTypes.Custom);
            await TestVisualTreeExtensions.PumpUiAsync(30);
            window.UpdateLayout();
            settingsVm.ProfileEditor!.Name = "本地 Qwen";
            settingsVm.ProfileEditor.BaseUrl = "http://localhost:11434/v1";
            settingsVm.ProfileEditor.ModelName = "qwen2.5:7b";
            settingsVm.ProfileEditor.ApiKey = "ollama";
            settingsVm.ProfileEditor.IdleTimeoutSecondsText = "45";
            settingsVm.ProfileEditor.ExtraJson = "{\"keep_alive\":\"10m\"}";
            window.FindByName<TextBox>("ProfileNameBox").Text = "本地 Qwen";

            // 非法保存被拒绝且不入库
            settingsVm.ProfileEditor.IdleTimeoutSecondsText = "abc";
            await settingsVm.SaveProfileCommand.ExecuteAsync(null);
            Assert.Empty(store.Current.Profiles);
            Assert.Contains("保存失败", window.FindByName<TextBlock>("ProfileStatusText").Text);

            settingsVm.ProfileEditor.IdleTimeoutSecondsText = "0";
            await settingsVm.SaveProfileCommand.ExecuteAsync(null);
            Assert.Empty(store.Current.Profiles);

            settingsVm.ProfileEditor.IdleTimeoutSecondsText = "45";
            settingsVm.ProfileEditor.ExtraJson = "[]";
            await settingsVm.SaveProfileCommand.ExecuteAsync(null);
            Assert.Empty(store.Current.Profiles);

            settingsVm.ProfileEditor.ExtraJson = "{\"keep_alive\":\"10m\"}";
            await settingsVm.SaveProfileCommand.ExecuteAsync(null);

            ModelProfile saved = Assert.Single(store.Current.Profiles);
            Assert.Equal("本地 Qwen", saved.Name);
            Assert.Equal(45, saved.IdleTimeoutSeconds);
            Assert.Equal("{\"keep_alive\":\"10m\"}", JsonNodeToNormalizedString(saved.ExtraJson));
            Assert.Equal(9, store.Current.TopK);
            Assert.Equal(0.58, store.Current.SimilarityThreshold, 6);
            Assert.Equal("https://custom-model-root.example.com/", store.Current.CustomModelDownloadBaseUrl);
            Assert.Equal(saved.Id, store.Current.ActiveProfileId);

            string savedFileJson = await File.ReadAllTextAsync(paths.SettingsFile);
            Assert.Contains("本地 Qwen", savedFileJson);

            // 未保存修改不自动写盘；关闭窗口再重开文件内容不变
            string beforeClose = await File.ReadAllTextAsync(paths.SettingsFile);
            window.FindByName<TextBox>("ProfileNameBox").Text = "未保存的改名";
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal("本地 Qwen", store.Current.Profiles[0].Name);
            window.UnsavedChangesPromptOverride = _ => Task.FromResult(UnsavedProfileChangesDecision.Discard);
            windowService.CurrentInstance!.Close();
            for (int i = 0; i < 50 && windowService.CurrentInstance != null; i++)
            {
                await TestVisualTreeExtensions.PumpUiAsync(20);
            }
            Assert.Equal(beforeClose, await File.ReadAllTextAsync(paths.SettingsFile));

            // 重开窗口加载磁盘配置
            settingsVm.LoadFromStore();
            mainVm.OpenSettingsCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.NotNull(windowService.CurrentInstance);
            Assert.Same(settingsVm, windowService.CurrentInstance!.DataContext);

            // 切换检索设置保存不丢失档案与激活 ID
            settingsVm.TopKText = "13";
            await settingsVm.SaveRetrievalSettingsCommand.ExecuteAsync(null);
            Assert.Single(store.Current.Profiles);
            Assert.Equal(saved.Id, store.Current.ActiveProfileId);
            Assert.Equal(13, store.Current.TopK);
        }
        finally
        {
            windowService.CurrentInstance?.Close();
            await TestVisualTreeExtensions.PumpUiAsync();
        }
    }

    [AvaloniaFact]
    public async Task MainWindowProfileMenu_AndSettingsPage_ActiveSelection_SyncBothWays()
    {
        var (store, settingsVm, mainVm, windowService, _) = await CreateUiContextAsync("ui-active-sync");
        try
        {
            var manager = new ModelProfileManager(store);
            await manager.SaveProfileAsync(new ModelProfile { Id = "p1", Name = "DeepSeek 对话", BaseUrl = ModelPresets.DeepSeekBaseUrl, ModelName = "deepseek-flash" });
            await manager.SaveProfileAsync(new ModelProfile { Id = "p2", Name = "本地 Ollama", BaseUrl = ModelPresets.OllamaBaseUrl, ModelName = "qwen2.5:7b" });
            await manager.SetActiveProfileAsync("p1");
            settingsVm.LoadFromStore();

            var window = new MainWindow { DataContext = mainVm, Width = 1280, Height = 780 };
            window.Show();
            try
            {
                await TestVisualTreeExtensions.PumpUiAsync();
                Button profileBtn = window.FindByName<Button>("ActiveProfileMenuButton");
                Assert.Equal("DeepSeek 对话", settingsVm.ActiveProfileDisplayName);
                Assert.Contains(profileBtn.GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text == settingsVm.ActiveProfileDisplayName);

                Flyout flyout = Assert.IsType<Flyout>(profileBtn.Flyout);
                profileBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await TestVisualTreeExtensions.PumpUiAsync();
                Assert.True(flyout.IsOpen);
                var flyoutRoot = Assert.IsAssignableFrom<Avalonia.Visual>(flyout.Content);
                var itemButtons = flyoutRoot.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.Tag is string).ToList();
                Assert.Equal(2, itemButtons.Count);
                Assert.Equal("p1", itemButtons[0].Tag);
                Assert.Contains(itemButtons[0].GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text == "✓" && t.IsVisible);
                Assert.DoesNotContain(itemButtons[1].GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text == "✓" && t.IsVisible);

                // 主窗口标题栏菜单切换到 p2
                itemButtons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                for (int i = 0; i < 50 && store.Current.ActiveProfileId != "p2"; i++)
                {
                    await Task.Delay(20);
                    await TestVisualTreeExtensions.PumpUiAsync();
                }
                Assert.False(flyout.IsOpen);
                Assert.Equal("p2", store.Current.ActiveProfileId);
                Assert.Equal("p2", settingsVm.ActiveProfileId);
                Assert.Equal("本地 Ollama", settingsVm.ActiveProfileDisplayName);
                Assert.True(settingsVm.ProfileItems.First(i => i.Id == "p2").IsActive);

                // 设置页“设为当前激活”同步回主窗口菜单勾选与按钮文字
                settingsVm.SelectedProfileItem = settingsVm.ProfileItems.First(i => i.Id == "p1");
                await settingsVm.SetActiveProfileCommand.ExecuteAsync(null);
                await TestVisualTreeExtensions.PumpUiAsync();
                Assert.Equal("p1", store.Current.ActiveProfileId);
                Assert.Contains(itemButtons[0].GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text == "✓" && t.IsVisible);
                Assert.Equal("DeepSeek 对话", settingsVm.ActiveProfileDisplayName);

                // 菜单底部“管理 API 方案…”打开设置窗口并定位到 API 方案 Tab（已打开时也能切过去）
                settingsVm.SelectedSettingsTabIndex = SettingsViewModel.LocalModelSettingsTabIndex;
                mainVm.OpenSettingsCommand.Execute(null);
                await TestVisualTreeExtensions.PumpUiAsync();
                SettingsWindow settingsWindow = Assert.IsType<SettingsWindow>(windowService.CurrentInstance);
                settingsWindow.DeleteProfilePromptOverride = (_, _) => Task.FromResult(true);
                Assert.Equal(SettingsViewModel.LocalModelSettingsTabIndex,
                    settingsWindow.FindByName<TabControl>("SettingsTabControl").SelectedIndex);

                var manageBtn = flyoutRoot.GetVisualDescendants().OfType<Button>()
                    .First(b => Equals(b.Content, "管理 API 方案…"));
                manageBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await TestVisualTreeExtensions.PumpUiAsync();
                Assert.Equal(SettingsViewModel.ProfileSettingsTabIndex,
                    settingsWindow.FindByName<TabControl>("SettingsTabControl").SelectedIndex);

                // 删除激活档案后标题栏同步到剩余第一个
                settingsVm.SelectedProfileItem = settingsVm.ProfileItems.First(i => i.Id == "p1");
                await settingsVm.DeleteProfileCommand.ExecuteAsync(null);
                for (int i = 0; i < 50 && store.Current.ActiveProfileId != "p2"; i++) await Task.Delay(20);
                Assert.Equal("p2", store.Current.ActiveProfileId);
                Assert.Equal("p2", settingsVm.ActiveProfileId);
                Assert.Equal("本地 Ollama", settingsVm.ActiveProfileDisplayName);
            }
            finally
            {
                windowService.CurrentInstance?.Close();
                window.Close();
            }
        }
        finally
        {
            windowService.CurrentInstance?.Close();
        }
    }

    [AvaloniaFact]
    public async Task SettingsWindow_NewProfileSaveThenDelete_ViaUiButtons_Succeeds()
    {
        var (store, settingsVm, mainVm, windowService, _) = await CreateUiContextAsync("ui-save-delete");
        var mainWindow = new MainWindow { DataContext = mainVm, Width = 1280, Height = 780 };
        mainWindow.Show();
        try
        {
            mainVm.OpenSettingsCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            SettingsWindow window = windowService.CurrentInstance!;

            TabItem profileTab = window.FindByName<TabItem>("ProfileSettingsTab");
            profileTab.IsSelected = true;
            await TestVisualTreeExtensions.PumpUiAsync(30);
            window.UpdateLayout();

            Button newButton = window.FindByName<Button>("NewProfileButton");
            newButton.Command!.Execute(newButton.CommandParameter);
            await TestVisualTreeExtensions.PumpUiAsync(30);
            window.UpdateLayout();
            settingsVm.ProfileEditor!.Name = "待删除方案";
            settingsVm.ProfileEditor.BaseUrl = "https://api.deepseek.com/v1";
            settingsVm.ProfileEditor.ModelName = "deepseek-flash";
            settingsVm.ProfileEditor.ApiKey = "sk-delete-test";

            window.DeleteProfilePromptOverride = (_, _) => Task.FromResult(true);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Name == "SaveProfileButton");
            Button saveButton = window.FindByName<Button>("SaveSettingsButton");
            saveButton.Command!.Execute(saveButton.CommandParameter);
            for (int i = 0; i < 100 && store.Current.Profiles.Count == 0; i++)
            {
                await TestVisualTreeExtensions.PumpUiAsync(20);
            }
            Assert.Single(store.Current.Profiles);
            await TestVisualTreeExtensions.PumpUiAsync();

            Button deleteButton = window.FindByName<Button>("DeleteProfileButton");
            deleteButton.Command!.Execute(deleteButton.CommandParameter);
            for (int i = 0; i < 100 && store.Current.Profiles.Count != 0; i++)
            {
                await TestVisualTreeExtensions.PumpUiAsync(20);
            }
            await TestVisualTreeExtensions.PumpUiAsync(50);

            Assert.Empty(store.Current.Profiles);
            Assert.Null(store.Current.ActiveProfileId);
            Assert.Empty(settingsVm.ProfileItems);
            Assert.Null(settingsVm.ProfileEditor);
            Assert.Contains("已删除", window.FindByName<TextBlock>("ProfileStatusText").Text);
        }
        finally
        {
            windowService.CurrentInstance?.Close();
            mainWindow.Close();
            await TestVisualTreeExtensions.PumpUiAsync();
        }
    }

    [AvaloniaFact]
    public async Task TestConnectionButton_UsesRealClient_PreventsConcurrent_AndCancelWorks()
    {
        await using var server = new LoopbackChatServer();
        int concurrentCount = 0;
        int maxConcurrent = 0;
        server.Handler = req =>
        {
            int current = Interlocked.Increment(ref concurrentCount);
            maxConcurrent = Math.Max(maxConcurrent, current);
            return new RawHttpResponse
            {
                WriteBodyAsync = async (stream, ct) =>
                {
                    await Task.Delay(350, ct);
                    Interlocked.Decrement(ref concurrentCount);
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(
                        "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"连接测试 OK\"}}]}"), ct);
                }
            };
        };

        var (store, settingsVm, _, _, _) = await CreateUiContextAsync("ui-conn-test");
        settingsVm.NewProfileCommand.Execute(ProfileProviderTypes.Custom);
        ProfileEditorViewModel editor = settingsVm.ProfileEditor!;
        editor.BaseUrl = server.BaseUrl + "/v1";
        editor.ModelName = "conn-model";
        editor.StreamEnabled = true; // ExtraJson 覆盖为流式时也能正确解析

        // 第一次正常返回（非流式初始 stream=false）
        await editor.TestConnectionCommand.ExecuteAsync(null);
        Assert.True(editor.ConnectionTestResultText.Contains("连接成功"), editor.ConnectionTestResultText);
        Assert.False(editor.IsTestingConnection);

        // 并发点击门禁
        Task first = editor.TestConnectionCommand.ExecuteAsync(null);
        for (int i = 0; i < 30 && !editor.IsTestingConnection; i++) await Task.Delay(10);
        Assert.True(editor.IsTestingConnection);
        editor.TestConnectionCommand.Execute(null); // IsRunning 期间不重复执行
        editor.TestConnectionCommand.Execute(null);
        await first;
        Assert.Equal(1, maxConcurrent);

        // 取消按钮测试连接
        Task second = editor.TestConnectionCommand.ExecuteAsync(null);
        for (int i = 0; i < 30 && !editor.IsTestingConnection; i++) await Task.Delay(10);
        editor.CancelTestConnectionCommand.Execute(null);
        await second;
        Assert.False(editor.IsTestingConnection);
        Assert.Contains("取消", editor.ConnectionTestResultText);

        // ExtraJson 覆盖 stream=true 后走流式解析
        server.Handler = _ => RawHttpResponse.Sse("data: " + "{\"choices\":[{\"delta\":{\"content\":\"SSE-OK\"}}]}" + "\n\ndata: [DONE]\n\n");
        editor.ExtraJson = "{\"stream\":true}";
        await editor.TestConnectionCommand.ExecuteAsync(null);
        Assert.Contains("连接成功", editor.ConnectionTestResultText);
        Assert.Contains("SSE-OK", editor.ConnectionTestResultText);
        Assert.Contains("流式", editor.ConnectionTestResultText);
    }

    [Fact]
    public async Task ActiveSwitch_NextRoundUsesNewProfile_InFlightRequestNotInterrupted()
    {
        await using var server = new LoopbackChatServer();
        var firstDeltaReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Handler = req =>
        {
            string model = JsonDocument.Parse(req.BodyText).RootElement.GetProperty("model").GetString()!;
            var response = RawHttpResponse.Sse(string.Empty);
            response.WriteBodyAsync = async (stream, ct) =>
            {
                if (model == "model-A")
                {
                    await stream.WriteAsync(LoopbackChatServer.Utf8("data: {\"choices\":[{\"delta\":{\"content\":\"A1\"}}]}\n\n"), ct);
                    for (int i = 0; i < 4; i++)
                    {
                        await Task.Delay(150, ct);
                        await stream.WriteAsync(LoopbackChatServer.Utf8($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"A{i + 2}\"}}}}]}}\n\n"), ct);
                    }

                    await stream.WriteAsync(LoopbackChatServer.Utf8("data: [DONE]\n\n"), ct);
                }
                else
                {
                    await stream.WriteAsync(LoopbackChatServer.Utf8($"data: {{\"choices\":[{{\"delta\":{{\"content\":\"from-{model}\"}}}}]}}\n\ndata: [DONE]\n\n"), ct);
                }
            };
            return response;
        };

        string file = NewSettingsFile("next-round");
        var store = new SettingsStore(file);
        await store.LoadAsync();
        var manager = new ModelProfileManager(store);
        string profileAId = Guid.NewGuid().ToString("N");
        string profileBId = Guid.NewGuid().ToString("N");
        await manager.SaveProfileAsync(new ModelProfile { Id = profileAId, Name = "A", BaseUrl = server.BaseUrl + "/v1", ModelName = "model-A", StreamEnabled = true, IdleTimeoutSeconds = 5 });
        await manager.SaveProfileAsync(new ModelProfile { Id = profileBId, Name = "B", BaseUrl = server.BaseUrl + "/v1", ModelName = "model-B", StreamEnabled = true, IdleTimeoutSeconds = 5 });
        await manager.SetActiveProfileAsync(profileAId);

        var client = new ChatClient();
        ModelProfile turn1Profile = manager.GetActiveProfile()!;
        Assert.Equal("model-A", turn1Profile.ModelName);
        var sbA = new StringBuilder();
        Task<ChatResult> inFlight = client.SendAsync(turn1Profile, new[] { new ChatMessage("user", "第一轮") }, delta =>
        {
            sbA.Append(delta);
            if (delta == "A1") firstDeltaReceived.TrySetResult();
        });

        await firstDeltaReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(inFlight.IsCompleted);

        // 进行中的 A 请求未结束时切换激活档案为 B
        await manager.SetActiveProfileAsync(profileBId);
        ChatResult resultA = await inFlight.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(resultA.IsCompleted);
        Assert.Equal("A1A2A3A4A5", resultA.Content);

        // 下一轮读取激活档案得到 B，发送 model-B
        ModelProfile turn2Profile = manager.GetActiveProfile()!;
        Assert.Equal(profileBId, turn2Profile.Id);
        ChatResult resultB = await client.SendAsync(turn2Profile, new[] { new ChatMessage("user", "第二轮") });
        Assert.Equal("from-model-B", resultB.Content);

        Assert.Equal(2, server.Requests.Count);
        Assert.Equal("model-A", JsonDocument.Parse(server.Requests[0].BodyText).RootElement.GetProperty("model").GetString());
        Assert.Equal("model-B", JsonDocument.Parse(server.Requests[1].BodyText).RootElement.GetProperty("model").GetString());
    }

    [AvaloniaFact]
    public async Task ParameterCheckBoxes_InSettingsWindow_SerializeOnlyCheckedToTypedJsonBody()
    {
        var (store, settingsVm, _, windowService, _) = await CreateUiContextAsync("ui-param-checkboxes");
        try
        {
            settingsVm.NewProfileCommand.Execute(ProfileProviderTypes.DeepSeek);
            settingsVm.ProfileEditor!.BaseUrl = "https://api.deepseek.com/v1";

            windowService.ShowOrFocus(settingsVm);
            await TestVisualTreeExtensions.PumpUiAsync();
            SettingsWindow window = windowService.CurrentInstance!;
            window.UpdateLayout();
            await TestVisualTreeExtensions.PumpUiAsync();
            window.UpdateLayout();

            settingsVm.IsAdvancedExpanded = true;
            await TestVisualTreeExtensions.PumpUiAsync(30);
            window.UpdateLayout();
            ItemsControl list = window.FindByName<ItemsControl>("ParametersItemsControl");
            Assert.Equal(4, settingsVm.ProfileEditor!.Parameters.Count); // temperature, top_p, max_tokens, reasoning_effort

            // 在可视树中找到每行对应的“启用”勾选框与值输入框
            List<StackPanel> rows = list.GetVisualDescendants().OfType<StackPanel>()
                .Where(sp => sp.Children.OfType<CheckBox>().Any(c => Equals(c.Content, "启用")))
                .ToList();
            Assert.Equal(4, rows.Count);

            // 勾选 temperature（第 0 行）和 reasoning_effort（第 3 行），其余不勾选；再加一个 max_tokens 勾选行测试整数
            rows[0].Children.OfType<CheckBox>().First(c => Equals(c.Content, "启用")).IsChecked = true;
            rows[0].Children.OfType<TextBox>().Last().Text = "0.66";
            rows[2].Children.OfType<CheckBox>().First(c => Equals(c.Content, "启用")).IsChecked = true;
            rows[2].Children.OfType<TextBox>().Last().Text = "512";
            rows[3].Children.OfType<CheckBox>().First(c => Equals(c.Content, "启用")).IsChecked = true;
            rows[3].Children.OfType<TextBox>().Last().Text = "max";
            await TestVisualTreeExtensions.PumpUiAsync();

            Assert.True(settingsVm.ProfileEditor.Parameters[0].Enabled);
            Assert.False(settingsVm.ProfileEditor.Parameters[1].Enabled);
            Assert.True(settingsVm.ProfileEditor.Parameters[2].Enabled);
            Assert.True(settingsVm.ProfileEditor.Parameters[3].Enabled);

            await settingsVm.SaveProfileCommand.ExecuteAsync(null);
            ModelProfile saved = Assert.Single(store.Current.Profiles);
            string bodyJson = ChatClient.BuildRequestJson(saved, new[] { new ChatMessage("user", "hi") }, null, out _, out bool finalStream);
            Assert.True(finalStream); // stream 默认 true

            JsonObject body = JsonNode.Parse(bodyJson)!.AsObject();
            Assert.Equal(JsonValueKind.Number, body["temperature"]!.GetValueKind());
            Assert.Equal(0.66, body["temperature"]!.GetValue<double>(), 6);
            Assert.False(body.ContainsKey("top_p"));
            Assert.Equal(JsonValueKind.Number, body["max_tokens"]!.GetValueKind());
            Assert.Equal(512, body["max_tokens"]!.GetValue<int>());
            Assert.Equal("max", body["reasoning_effort"]!.GetValue<string>());
            Assert.Equal("deepseek-flash", body["model"]!.GetValue<string>());
        }
        finally
        {
            windowService.CurrentInstance?.Close();
            await TestVisualTreeExtensions.PumpUiAsync();
        }
    }

    [AvaloniaFact]
    public async Task ApiSchemeWorkspace_UsesUnifiedSave_CollapsedAdvancedAndMaskedApiKey()
    {
        var (store, settingsVm, mainVm, windowService, _) = await CreateUiContextAsync("api-scheme-workspace");
        try
        {
            mainVm.OpenSettingsCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            SettingsWindow window = windowService.CurrentInstance!;
            settingsVm.SelectedSettingsTabIndex = SettingsViewModel.ProfileSettingsTabIndex;
            settingsVm.NewProfileCommand.Execute(ProfileProviderTypes.Custom);
            await TestVisualTreeExtensions.PumpUiAsync(30);
            window.UpdateLayout();

            TabItem profileTab = window.FindByName<TabItem>("ProfileSettingsTab");
            Assert.Equal("API 方案", profileTab.Header);
            Assert.Equal("＋ 添加方案", window.FindByName<Button>("NewProfileButton").Content);
            Assert.Equal("设为当前", window.FindByName<Button>("ActivateProfileButton").Content);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b => b.Name == "SaveProfileButton");

            Expander advanced = window.FindByName<Expander>("AdvancedSettingsExpander");
            Assert.False(settingsVm.IsAdvancedExpanded);
            Assert.False(advanced.IsExpanded);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<ItemsControl>(), c => c.IsEffectivelyVisible && c.Name == "ParametersItemsControl");

            TextBox apiKeyBox = window.FindByName<TextBox>("ApiKeyBox");
            Assert.NotEqual('\0', apiKeyBox.PasswordChar);
            apiKeyBox.Text = "sk-secret-for-mask-test";
            Button visibility = window.FindByName<Button>("ApiKeyVisibilityButton");
            visibility.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal('\0', apiKeyBox.PasswordChar);
            Assert.Equal("隐藏", visibility.Content);
            visibility.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.NotEqual('\0', apiKeyBox.PasswordChar);

            settingsVm.ProfileEditor!.Name = "统一保存测试";
            settingsVm.ProfileEditor.BaseUrl = "http://127.0.0.1:11434/v1";
            settingsVm.ProfileEditor.ModelName = "qwen3";
            settingsVm.TopKText = "8";
            settingsVm.ProfileEditor.IdleTimeoutSecondsText = "45";
            Assert.Contains("45", settingsVm.ProfileEditor.AdvancedSummary);
            await settingsVm.SaveSettingsCommand.ExecuteAsync(null);

            Assert.Equal("统一保存测试", Assert.Single(store.Current.Profiles).Name);
            Assert.Equal(8, store.Current.TopK);
            Assert.Equal("sk-secret-for-mask-test", store.Current.Profiles[0].ApiKey);
            Assert.False(settingsVm.ProfileEditor.IsDirty);

            settingsVm.IsAdvancedExpanded = true;
            await TestVisualTreeExtensions.PumpUiAsync(30);
            window.UpdateLayout();
            Assert.Contains(window.GetVisualDescendants().OfType<ItemsControl>(), c => c.IsEffectivelyVisible && c.Name == "ParametersItemsControl");
        }
        finally
        {
            windowService.CurrentInstance?.Close();
            await TestVisualTreeExtensions.PumpUiAsync();
        }
    }

    [AvaloniaFact]
    public async Task ApiSchemeWorkspace_SwitchPrompt_CancelDiscardSaveAndDeleteConfirm()
    {
        var (store, settingsVm, mainVm, windowService, _) = await CreateUiContextAsync("api-scheme-switch-prompt");
        var manager = new ModelProfileManager(store);
        await manager.SaveProfileAsync(new ModelProfile
        {
            Id = "first",
            Name = "方案一",
            BaseUrl = ModelPresets.DeepSeekBaseUrl,
            ModelName = "deepseek-flash"
        });
        await manager.SaveProfileAsync(new ModelProfile
        {
            Id = "second",
            Name = "方案二",
            BaseUrl = ModelPresets.KimiBaseUrl,
            ModelName = "kimi-k3"
        });
        settingsVm.LoadFromStore();

        try
        {
            mainVm.OpenSettingsCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync(30);
            SettingsWindow window = windowService.CurrentInstance!;
            settingsVm.SelectedSettingsTabIndex = SettingsViewModel.ProfileSettingsTabIndex;
            settingsVm.SelectedProfileItem = settingsVm.ProfileItems.Single(i => i.Id == "first");
            await TestVisualTreeExtensions.PumpUiAsync(30);
            window.UpdateLayout();

            settingsVm.ProfileEditor!.Name = "方案一（未保存）";
            UnsavedProfileChangesDecision decision = UnsavedProfileChangesDecision.Cancel;
            int promptCount = 0;
            window.UnsavedChangesPromptOverride = _ =>
            {
                promptCount++;
                return Task.FromResult(decision);
            };
            ListBox list = window.FindByName<ListBox>("ProfileListBox");
            ModelProfileListItemViewModel secondItem = settingsVm.ProfileItems.Single(i => i.Id == "second");

            list.SelectedItem = secondItem;
            await TestVisualTreeExtensions.PumpUiAsync(30);
            Assert.Equal(1, promptCount);
            Assert.Equal("first", settingsVm.SelectedProfileItem?.Id);
            Assert.True(settingsVm.ProfileEditor.IsDirty);

            decision = UnsavedProfileChangesDecision.Discard;
            list.SelectedItem = secondItem;
            await TestVisualTreeExtensions.PumpUiAsync(30);
            Assert.Equal("second", settingsVm.SelectedProfileItem?.Id);
            Assert.Equal("方案二", settingsVm.ProfileEditor!.Name);
            Assert.Equal("方案一", store.Current.Profiles.Single(p => p.Id == "first").Name);

            settingsVm.ProfileEditor.Name = "方案二（已保存）";
            decision = UnsavedProfileChangesDecision.Save;
            list.SelectedItem = settingsVm.ProfileItems.Single(i => i.Id == "first");
            for (int i = 0; i < 50 && settingsVm.SelectedProfileItem?.Id != "first"; i++)
            {
                await TestVisualTreeExtensions.PumpUiAsync(20);
            }
            Assert.Equal("first", settingsVm.SelectedProfileItem?.Id);
            Assert.Equal("方案二（已保存）", store.Current.Profiles.Single(p => p.Id == "second").Name);

            window.DeleteProfilePromptOverride = (_, _) => Task.FromResult(false);
            await settingsVm.DeleteProfileCommand.ExecuteAsync(null);
            Assert.Equal(2, store.Current.Profiles.Count);
            window.DeleteProfilePromptOverride = (_, _) => Task.FromResult(true);
            await settingsVm.DeleteProfileCommand.ExecuteAsync(null);
            Assert.Single(store.Current.Profiles);
        }
        finally
        {
            SettingsWindow? window = windowService.CurrentInstance;
            if (window != null)
            {
                window.UnsavedChangesPromptOverride = _ => Task.FromResult(UnsavedProfileChangesDecision.Discard);
            }
            window?.Close();
            await TestVisualTreeExtensions.PumpUiAsync();
        }
    }

    [AvaloniaFact]
    public async Task SettingsWindow_CloseWithDirtyProfile_CancelKeepsWindowThenDiscardClosesWithoutWriting()
    {
        var (store, settingsVm, _, _, _) = await CreateUiContextAsync("api-scheme-close-prompt");
        settingsVm.NewProfileCommand.Execute(ProfileProviderTypes.DeepSeek);
        settingsVm.ProfileEditor!.Name = "关闭测试方案";
        var window = new SettingsWindow { DataContext = settingsVm };
        window.Show();
        try
        {
            await TestVisualTreeExtensions.PumpUiAsync();
            int prompts = 0;
            window.UnsavedChangesPromptOverride = _ =>
            {
                prompts++;
                return Task.FromResult(UnsavedProfileChangesDecision.Cancel);
            };
            window.Close();
            await TestVisualTreeExtensions.PumpUiAsync(30);
            Assert.True(window.IsVisible);
            Assert.Equal(1, prompts);
            Assert.Empty(store.Current.Profiles);

            window.UnsavedChangesPromptOverride = _ => Task.FromResult(UnsavedProfileChangesDecision.Discard);
            window.Close();
            for (int i = 0; i < 50 && window.IsVisible; i++)
            {
                await TestVisualTreeExtensions.PumpUiAsync(20);
            }
            Assert.False(window.IsVisible);
            Assert.Empty(store.Current.Profiles);
        }
        finally
        {
            if (window.IsVisible)
            {
                window.UnsavedChangesPromptOverride = _ => Task.FromResult(UnsavedProfileChangesDecision.Discard);
                window.Close();
            }
        }
    }
}
