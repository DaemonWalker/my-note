using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.VisualTree;
using AvaloniaEdit;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class KeywordAndSearchUiTests
{

    private sealed class SearchUiContext : IAsyncDisposable
    {
        public required AppPaths Paths { get; init; }
        public required NoteChangeNotifier Notifier { get; init; }
        public required NoteFileService NoteFiles { get; init; }
        public required WorkspaceViewModel Workspace { get; init; }
        public required SettingsStore Store { get; init; }
        public required SettingsViewModel SettingsVm { get; init; }
        public required FakeEmbedder Embedder { get; init; }
        public required NoteIndexCoordinator Coordinator { get; init; }
        public required SearchViewModel Search { get; init; }
        public required MainWindowViewModel MainVm { get; init; }
        public required MainWindow Window { get; init; }
        public required SettingsWindowService SettingsWindows { get; init; }

        public async ValueTask DisposeAsync()
        {
            SettingsWindows.CurrentInstance?.Close();
            if (Window.IsVisible)
            {
                Window.Close();
            }

            for (int i = 0; i < 20 && Window.IsVisible; i++)
            {
                await TestVisualTreeExtensions.PumpUiAsync(10);
            }

            Workspace.Dispose();
            Coordinator.Dispose();
            Store.Dispose();
            TestModelPaths.SafeDeleteDir(Paths.Root);
        }
    }

    private static async Task<SearchUiContext> CreateContextAsync()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-m3-search-ui");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var draftStore = new DraftStore(paths, NullAppLogger.Instance);
        var workspace = new WorkspaceViewModel(paths, noteFiles, draftStore, new FakeNoteDialogService(),
            null, null, NullAppLogger.Instance, TimeSpan.FromSeconds(2), null);
        await workspace.InitializeWorkspaceAsync();

        var store = new SettingsStore(paths, NullAppLogger.Instance);
        await store.LoadAsync();
        var settingsVm = new SettingsViewModel(store);
        settingsVm.LoadFromStore();

        var embedder = new FakeEmbedder();
        var coordinator = new NoteIndexCoordinator(paths, notifier, embedder, M3IndexTestFactory.CreateEncoder(), NullAppLogger.Instance);
        await coordinator.StartAsync();
        await coordinator.WaitForIdleAsync();

        var semantic = new SemanticSearchService(coordinator, embedder, paths, store);
        var keyword = new KeywordSearchService(paths, NullAppLogger.Instance);
        var search = new SearchViewModel(workspace, settingsVm, store, keyword, semantic, () => coordinator, NullAppLogger.Instance);
        await search.StartIndexCoordinatorAsync();

        var settingsWindows = new SettingsWindowService(() => new SettingsWindow());
        var mainVm = new MainWindowViewModel(workspace, settingsVm, store, settingsWindows,
            null, NullAppLogger.Instance, null, null, search);
        var window = new MainWindow { DataContext = mainVm, Width = 1280, Height = 780 };
        window.Show();
        await TestVisualTreeExtensions.PumpUiAsync(50);

        return new SearchUiContext
        {
            Paths = paths,
            Notifier = notifier,
            NoteFiles = noteFiles,
            Workspace = workspace,
            Store = store,
            SettingsVm = settingsVm,
            Embedder = embedder,
            Coordinator = coordinator,
            Search = search,
            MainVm = mainVm,
            Window = window,
            SettingsWindows = settingsWindows
        };
    }

    private static async Task<string> PumpUntilAsync(Func<bool> condition, string message, int iterations = 80)
    {
        for (int i = 0; i < iterations; i++)
        {
            if (condition())
            {
                return "OK";
            }

            await TestVisualTreeExtensions.PumpUiAsync(25);
        }

        throw new Xunit.Sdk.XunitException("等待 UI 条件超时：" + message);
    }

    private static TextEditor VisibleEditor(Window window)
        => window.FindByName<ItemsControl>("EditorsItemsControl")
            .GetVisualDescendants().OfType<TextEditor>().Single(e => e.IsEffectivelyVisible);

    [AvaloniaFact]
    public async Task KeywordSearch_CaseInsensitiveEnglishAndChineseSubstring_FirstBodyMatchSelects_FilenameOnlyDoesNotSelect()
    {
        SearchUiContext c = await CreateContextAsync();
        try
        {
            NoteInfo n1 = await c.NoteFiles.CreateAsync("2026-12", "英文大小写笔记");
            string body = "前言第一段：First Keyword 出现在这里，后面还有 second KEYWORD 一次。\n\n正文包含连续中文短语数据库预写日志机制，用于案例验证。";
            await c.NoteFiles.SaveContentAsync(n1.FilePath, body);
            await c.Coordinator.WaitForIdleAsync();

            NoteInfo n2 = await c.NoteFiles.CreateAsync("2026-12", "专用SQLite文件名笔记");
            await c.NoteFiles.SaveContentAsync(n2.FilePath, "正文完全不包含那个英文缩写，只谈其它日常话题内容。");

            TextBox searchBox = c.Window.FindByName<TextBox>("NotesSearchBox");
            Assert.True(c.Window.FindByName<Button>("KeywordModeButton").Content?.ToString() == "关键词");
            Assert.True(c.Window.FindByName<Button>("SemanticModeButton").Content?.ToString() == "语义");

            searchBox.Text = "KeYwOrD";
            await c.Search.SearchAsync();

            Assert.True(c.Search.KeywordResultsVisible);
            Assert.False(c.Workspace.Notes.IsNoteListContainerVisible);
            Assert.False(c.Window.FindByName<Grid>("NotesListContainer").IsVisible);
            Assert.Contains(c.Search.KeywordResults, r => r.FileName == "英文大小写笔记.md" && r.Month == "2026-12");
            var kwItem = c.Search.KeywordResults.Single(r => r.FileName == "英文大小写笔记.md");
            Assert.False(string.IsNullOrWhiteSpace(kwItem.Model.Snippet));
            Assert.True(kwItem.Model.FileNameMatched || kwItem.Model.ContentMatched);
            int expectedFirst = body.IndexOf("Keyword", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(expectedFirst, kwItem.Model.FirstMatchOffset);

            // 通过真实 UI 按钮 Command 打开正文命中
            await PumpUntilAsync(() => c.Window.GetVisualDescendants().OfType<Button>()
                .Any(b => b.Name == "KeywordResultOpenButton"), "关键词结果打开按钮完成容器实例化");
            Button btn = c.Window.GetVisualDescendants().OfType<Button>()
                .First(b => b.Name == "KeywordResultOpenButton");
            btn.Command!.Execute(btn.CommandParameter);
            await PumpUntilAsync(() =>
            {
                try
                {
                    var ed = VisibleEditor(c.Window);
                    return ed.SelectedText == kwItem.Model.MatchedText;
                }
                catch
                {
                    return false;
                }
            }, "正文命中应打开并选中首个匹配词");

            TextEditor editor = VisibleEditor(c.Window);
            Assert.Equal(expectedFirst, editor.SelectionStart);
            Assert.Equal("KeYwOrD".Length, editor.SelectionLength);
            Assert.Equal("Keyword", editor.SelectedText);

            // 中文连续子串命中
            searchBox.Text = "数据库预写日志";
            await c.Search.SearchAsync();
            Assert.NotEmpty(c.Search.KeywordResults);
            var zhItem = c.Search.KeywordResults[0];
            await c.Search.OpenKeywordResultItemAsync(zhItem);
            await TestVisualTreeExtensions.PumpUiAsync(50);
            Assert.Equal("数据库预写日志", VisibleEditor(c.Window).SelectedText);

            // 仅文件名命中（正文不含 sqlite）：点击打开不选正文
            searchBox.Text = "sqlite";
            await c.Search.SearchAsync();
            var fileOnly = c.Search.KeywordResults.Single(r => r.FileName.StartsWith("专用SQLite"));
            Assert.True(fileOnly.Model.FileNameMatched);
            Assert.False(fileOnly.Model.ContentMatched);
            Assert.Contains("文件名命中", fileOnly.Snippet);
            Assert.DoesNotContain(c.Search.KeywordResults, r => r.FileName == "英文大小写笔记.md");

            EditorTabViewModel? previouslyActive = c.Workspace.SelectedTab;
            await c.Search.OpenKeywordResultItemAsync(fileOnly);
            await TestVisualTreeExtensions.PumpUiAsync(50);
            Assert.True(NotePathUtility.IsPathEqual(c.Workspace.SelectedTab?.FilePath, n2.FilePath));
            Assert.Equal(0, VisibleEditor(c.Window).SelectionLength);
            Assert.NotSame(previouslyActive, c.Workspace.SelectedTab);
        }
        finally
        {
            await c.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task DualMode_KeywordAndSemantic_PreserveOwnQueryResultsSelectionAndExpansion_WithoutLlmOrEmbedderForKeyword()
    {
        SearchUiContext c = await CreateContextAsync();
        try
        {
            NoteInfo n1 = await c.NoteFiles.CreateAsync("2026-12", "双模式素材");
            c.Embedder.AddScoreRule(new string('关', 20), 0.75);
            c.Embedder.AddScoreRule(new string('键', 20), 0.50);
            string text = "# 双模式素材\n\n" + new string('关', 110) + "\n\n" + new string('键', 110) + "\n";
            await c.NoteFiles.SaveContentAsync(n1.FilePath, text);
            await c.Coordinator.WaitForIdleAsync();

            TextBox searchBox = c.Window.FindByName<TextBox>("NotesSearchBox");
            searchBox.Text = new string('关', 30);
            await c.Search.SearchAsync();
            Assert.True(c.Search.KeywordResults.Count > 0);
            int kwCount = c.Search.KeywordResults.Count;

            int docCallsBeforeKeywordRepeat = c.Embedder.DocumentCallCount;
            Assert.Equal(0, c.Embedder.QueryCallCount);

            // 关键词重复搜索不叠加
            await c.Search.SearchAsync();
            Assert.Equal(kwCount, c.Search.KeywordResults.Count);
            Assert.Equal(docCallsBeforeKeywordRepeat, c.Embedder.DocumentCallCount);

            await c.Search.OpenKeywordResultItemAsync(c.Search.KeywordResults[0]);
            KeywordResultItemViewModel selectedKw = c.Search.SelectedKeywordResult!;
            Assert.NotNull(selectedKw);

            // 切到语义模式
            c.Window.FindByName<Button>("SemanticModeButton").Command!.Execute("Semantic");
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(c.Search.IsSemanticMode);
            Assert.Equal(string.Empty, searchBox.Text);
            Assert.False(c.Window.FindByName<Border>("KeywordSearchResultsContainer").IsVisible);

            searchBox.Text = "自然语言语义查询词";
            c.Search.Settings.TopKText = "3";
            c.Search.Settings.SimilarityThresholdText = "0.60";
            await c.SettingsVm.SaveRetrievalSettingsCommand.ExecuteAsync(null);
            await c.Search.SearchAsync();

            Assert.True(c.Search.SemanticResultsVisible);
            Assert.True(c.Search.SemanticResults.Count > 0);
            Assert.True(c.Search.SemanticResults.Count(r => r.Model.RepresentativeScore >= 0.60) == c.Search.SemanticResults.Count);
            Assert.NotEmpty(c.Search.SemanticLowScoreResults);
            var lowB = c.Window.FindByName<Button>("LowScoreToggleButton");
            Assert.True(lowB.IsEffectivelyVisible, "chain=" + string.Join(",", lowB.GetVisualAncestors().Prepend(lowB).OfType<Control>().Select(a => (a.Name ?? "?") + "=" + a.IsVisible)));

            // 展开低分区并选择一条主结果
            c.Window.FindByName<Button>("LowScoreToggleButton").Command!.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(c.Search.IsLowScoreExpanded);
            Assert.True(c.Window.FindByName<ItemsControl>("SemanticLowScoreItemsControl").IsVisible);
            await c.Search.OpenSemanticResultItemAsync(c.Search.SemanticResults[0]);
            SemanticResultItemViewModel selectedSem = c.Search.SelectedSemanticResult!;
            Assert.NotNull(selectedSem);

            // 切回关键词：查询、结果、选中项、普通列表全部恢复
            c.Window.FindByName<Button>("KeywordModeButton").Command!.Execute("Keyword");
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal(new string('关', 30), searchBox.Text);
            Assert.Equal(kwCount, c.Search.KeywordResults.Count);
            Assert.Same(selectedKw, c.Search.SelectedKeywordResult);
            Assert.True(c.Window.FindByName<Border>("KeywordSearchResultsContainer").IsVisible);
            Assert.False(c.Window.FindByName<Border>("SemanticSearchResultsContainer").IsVisible);

            // 再切回语义：语义查询、结果、低分展开状态原样保留
            c.Window.FindByName<Button>("SemanticModeButton").Command!.Execute("Semantic");
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal("自然语言语义查询词", searchBox.Text);
            Assert.NotEmpty(c.Search.SemanticResults);
            Assert.Same(selectedSem, c.Search.SelectedSemanticResult);
            Assert.True(c.Search.IsLowScoreExpanded);
            Assert.True(c.Window.FindByName<Border>("SemanticSearchResultsContainer").IsVisible);

            // 清空查询返回普通月份列表
            c.Window.FindByName<Button>("NotesClearSearchButton").Command!.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.True(c.Workspace.Notes.IsNoteListContainerVisible);
            Assert.False(c.Window.FindByName<Border>("SemanticSearchResultsContainer").IsVisible);
        }
        finally
        {
            await c.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task SemanticUi_WaitingPrompt_EmptyThresholdMessage_LowScoreKLabel_ClickSelectionPersistsAndCopies()
    {
        SearchUiContext c = await CreateContextAsync();
        try
        {
            NoteInfo n1 = await c.NoteFiles.CreateAsync("2026-12", "低分候选笔记A");
            NoteInfo n2 = await c.NoteFiles.CreateAsync("2026-12", "低分候选笔记B");
            c.Embedder.AddScoreRule(new string('甲', 20), 0.42);
            c.Embedder.AddScoreRule(new string('乙', 20), 0.45);
            await c.NoteFiles.SaveContentAsync(n1.FilePath, "# 甲文\n\n" + new string('甲', 120) + "\n");
            await c.NoteFiles.SaveContentAsync(n2.FilePath, "# 乙文\n\n" + new string('乙', 120) + "\n");
            await c.Coordinator.WaitForIdleAsync();

            await c.Store.UpdateAsync(s =>
            {
                s.TopK = 5;
                s.SimilarityThresholdEnabled = true;
                s.SimilarityThreshold = 0.99;
                return s;
            });
            c.SettingsVm.LoadFromStore();

            c.Window.FindByName<Button>("SemanticModeButton").Command!.Execute("Semantic");
            c.Window.FindByName<TextBox>("NotesSearchBox").Text = "低分测试查询";
            await c.Search.SearchAsync();
            await TestVisualTreeExtensions.PumpUiAsync(30);

            TextBlock emptyText = c.Window.FindByName<TextBlock>("SemanticEmptyStateText");
            Assert.True(emptyText.IsVisible);
            Assert.Equal("没有找到达到相似度阈值的结果", emptyText.Text);
            Assert.Empty(c.Search.SemanticResults);
            Assert.Equal(2, c.Search.SemanticLowScoreResults.Count);
            Assert.Equal("查看最接近的 5 条低分结果", c.Window.FindByName<Button>("LowScoreToggleButton").Content?.ToString());

            string labelText = c.Window.FindByName<Button>("LowScoreToggleButton").Content!.ToString()!;
            Assert.Matches(new Regex("查看最接近的\\s*5\\s*条低分结果", RegexOptions.IgnoreCase), labelText);
            Assert.DoesNotContain('K', labelText);
            Assert.DoesNotContain('k', labelText);

            // 展开低分并点击 -> 原生 Selection 持续且可 Ctrl+C
            Button lowToggle = c.Window.FindByName<Button>("LowScoreToggleButton");
            lowToggle.Command!.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync(30);
            Assert.True(lowToggle.IsEffectivelyVisible);
            Button lowItemButton = c.Window.GetVisualDescendants().OfType<Button>().First(b => b.Name == "SemanticLowScoreOpenButton");
            lowItemButton.Command!.Execute(lowItemButton.CommandParameter);
            await PumpUntilAsync(() =>
            {
                try
                {
                    return VisibleEditor(c.Window).SelectionLength > 0;
                }
                catch
                {
                    return false;
                }
            }, "点击低分结果后应产生非空原生选区");

            TextEditor editor = VisibleEditor(c.Window);
            string selectedText = editor.SelectedText;
            await Task.Delay(350);
            await TestVisualTreeExtensions.PumpUiAsync(30);
            Assert.Equal(selectedText, editor.SelectedText);

            IClipboard clipboard = TopLevel.GetTopLevel(c.Window)!.Clipboard!;
            c.Window.KeyPress(Key.C, TestPlatform.PrimaryRawModifier, PhysicalKey.C, "c");
            c.Window.KeyRelease(Key.C, TestPlatform.PrimaryRawModifier, PhysicalKey.C, "c");
            await TestVisualTreeExtensions.PumpUiAsync(50);
            Assert.Equal(selectedText, await clipboard.TryGetTextAsync());

            // 改 TopK=7 后低分文案显示 7
            await c.Store.UpdateAsync(s =>
            {
                s.TopK = 7;
                s.SimilarityThreshold = 0.99;
                return s;
            });
            c.SettingsVm.LoadFromStore();
            await c.Search.SearchAsync();
            await TestVisualTreeExtensions.PumpUiAsync(30);
            Assert.Equal("查看最接近的 7 条低分结果", c.Window.FindByName<Button>("LowScoreToggleButton").Content?.ToString());
            Assert.True(c.Search.IsLowScoreSectionVisible);

            // 阈值关闭时低分池为空、展开区不可见
            await c.Store.UpdateAsync(s =>
            {
                s.SimilarityThresholdEnabled = false;
                return s;
            });
            c.SettingsVm.LoadFromStore();
            await c.Search.SearchAsync();
            Assert.False(c.Search.IsLowScoreSectionVisible);
            Assert.Empty(c.Search.SemanticLowScoreResults);

            // 等待提示：阻塞索引任务 -> 搜索显示“正在等待索引更新…”
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            c.Embedder.BeforeDocumentAsync = async input =>
            {
                if (input.Contains("WAITING_UI_MARKER"))
                {
                    started.TrySetResult();
                    await gate.Task;
                }
            };
            string waitRel = "2026-12/等待索引笔记.md";
            await M3IndexTestFactory.WriteNoteFileAsync(c.Paths, waitRel, "WAITING_UI_MARKER " + new string('等', 90));
            c.Coordinator.EnqueueIndexFile(waitRel);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            c.Window.FindByName<TextBox>("NotesSearchBox").Text = "等待索引测试";
            Task searchTask = c.Search.SearchAsync();
            await PumpUntilAsync(() => c.Search.SemanticStatusText == SearchConstants.WaitingForIndexMessage,
                "等待期间 UI 状态应显示 正在等待索引更新…", 40);
            Assert.True(c.Window.FindByName<Button>("CancelSearchButton").IsEffectivelyVisible);

            // 点击取消按钮只取消本次搜索，不取消后台索引
            c.Window.FindByName<Button>("CancelSearchButton").Command!.Execute(null);
            await searchTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("已取消本次搜索", c.Search.SemanticStatusText);
            Assert.True(c.Coordinator.PendingCount > 0);
            gate.TrySetResult();
            await c.Coordinator.WaitForIdleAsync(TimeSpan.FromSeconds(10));
            Assert.Contains(c.Coordinator.CurrentSnapshot.Files, f => f.RelativePath == waitRel);
        }
        finally
        {
            await c.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task RetrievalSettingsPopup_AndGlobalSettingsWindow_SyncImmediately_ShareStore_PersistAndRejectInvalid()
    {
        SearchUiContext c = await CreateContextAsync();
        try
        {
            // 打开搜索栏“检索设置”弹层
            c.Window.FindByName<Button>("RetrievalSettingsButton").Command!.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            Border popup = c.Window.FindByName<Border>("RetrievalSettingsPanel");
            Assert.True(popup.IsVisible);
            TextBox popupTopK = c.Window.FindByName<TextBox>("RetrievalTopKBox");
            TextBox popupThreshold = c.Window.FindByName<TextBox>("RetrievalThresholdBox");
            CheckBox popupEnabled = c.Window.FindByName<CheckBox>("RetrievalThresholdEnabledBox");

            // 通过右上角“设置”打开统一设置窗口（同一 SettingsViewModel 单例）
            c.MainVm.OpenSettingsCommand.Execute(null);
            await TestVisualTreeExtensions.PumpUiAsync();
            SettingsWindow settingsWindow = c.SettingsWindows.CurrentInstance!;
            Assert.True(settingsWindow.IsVisible);
            Assert.Same(c.SettingsVm, settingsWindow.DataContext);
            TextBox winTopK = settingsWindow.FindByName<TextBox>("TopKTextBox");
            TextBox winThreshold = settingsWindow.FindByName<TextBox>("SimilarityThresholdTextBox");

            // 弹层改 TopK -> 设置窗口立即同步；设置窗口改阈值 -> 弹层立即同步
            popupTopK.Text = "7";
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal("7", winTopK.Text);

            winThreshold.Text = "-0.35";
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal("-0.35", popupThreshold.Text);

            // 从弹层保存 -> 写入同一个 settings.json，两处 TextBox 同步
            c.Window.FindByName<Button>("RetrievalSettingsSaveButton").Command!.Execute(null);
            await PumpUntilAsync(() => c.Store.Current.TopK == 7, "弹层保存 TopK=7 生效");
            await TestVisualTreeExtensions.PumpUiAsync();
            Assert.Equal(-0.35, c.Store.Current.SimilarityThreshold, 6);
            Assert.Equal("7", winTopK.Text);

            string settingsFile = c.Paths.SettingsFile;
            string savedJson = await File.ReadAllTextAsync(settingsFile, Encoding.UTF8);
            Assert.Contains("\"TopK\": 7", savedJson);

            // 非法输入不覆盖最后有效值与文件
            popupTopK.Text = "0";
            await c.SettingsVm.SaveRetrievalSettingsCommand.ExecuteAsync(null);
            Assert.Equal(7, c.Store.Current.TopK);
            Assert.Equal(savedJson, await File.ReadAllTextAsync(settingsFile, Encoding.UTF8));

            popupTopK.Text = "abc";
            await c.SettingsVm.SaveRetrievalSettingsCommand.ExecuteAsync(null);
            Assert.Equal(7, c.Store.Current.TopK);

            popupTopK.Text = "7";
            popupThreshold.Text = "-1.5";
            popupEnabled.IsChecked = true;
            await c.SettingsVm.SaveRetrievalSettingsCommand.ExecuteAsync(null);
            Assert.Equal(-0.35, c.Store.Current.SimilarityThreshold, 6);

            // 阈值支持关闭/不限制（关闭时不强求阈值文本合法）
            popupThreshold.Text = "非法文本";
            popupEnabled.IsChecked = false;
            await c.SettingsVm.SaveRetrievalSettingsCommand.ExecuteAsync(null);
            Assert.False(c.Store.Current.SimilarityThresholdEnabled);

            // 重新加载持久化与模拟 M4 档案写入保留检索字段
            popupThreshold.Text = "0.62";
            popupEnabled.IsChecked = true;
            await c.SettingsVm.SaveRetrievalSettingsCommand.ExecuteAsync(null);
            Assert.True(c.Store.Current.SimilarityThresholdEnabled);
            Assert.Equal(0.62, c.Store.Current.SimilarityThreshold, 6);

            await c.Store.UpdateAsync(s =>
            {
                s.Profiles.Add(new ModelProfile
                {
                    Id = "m4-profile-1",
                    Name = "M4档案",
                    BaseUrl = "http://localhost:11434/v1",
                    ModelName = "qwen3",
                    ApiKey = "sk-m4-test"
                });
                s.ActiveProfileId = "m4-profile-1";
                return s;
            });
            Assert.Equal(7, c.Store.Current.TopK);
            Assert.Equal(0.62, c.Store.Current.SimilarityThreshold, 6);
            Assert.True(c.Store.Current.SimilarityThresholdEnabled);

            var reloadedStore = new SettingsStore(settingsFile);
            AppSettings reloaded = await reloadedStore.LoadAsync();
            Assert.Equal(7, reloaded.TopK);
            Assert.Equal(0.62, reloaded.SimilarityThreshold, 6);
            Assert.True(reloaded.SimilarityThresholdEnabled);
            Assert.Equal("m4-profile-1", reloaded.ActiveProfileId);
        }
        finally
        {
            await c.DisposeAsync();
        }
    }
}
