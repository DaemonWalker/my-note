using System.Text.Json;
using Avalonia.Headless.XUnit;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class M5RealBgeIntegrationTests : IClassFixture<BgeEmbeddingFixture>, IDisposable
{
    private readonly BgeEmbeddingFixture _fixture;
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "mynote-m5-real-bge-" + Guid.NewGuid().ToString("N"));

    public M5RealBgeIntegrationTests(BgeEmbeddingFixture fixture)
    {
        _fixture = fixture;
    }

    public void Dispose() => TestModelPaths.SafeDeleteDir(_tempRoot);

    [AvaloniaFact]
    [Trait("Category", "RequiresModel")]
    public async Task RealBge_ExpansionExcludesSourceOverlapViaM3_BeforeLlmSystemInjection()
    {
        string root = Path.Combine(_tempRoot, "exp");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var settingsStore = new SettingsStore(paths);
        await settingsStore.LoadAsync();
        await settingsStore.UpdateAsync(s =>
        {
            s.TopK = 4;
            s.SimilarityThresholdEnabled = false;
            return s;
        });

        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var embedder = new BgeTextEmbedder(_fixture.Embedder);
        using var coordinator = new NoteIndexCoordinator(paths, notifier, embedder, _fixture.Encoder, NullAppLogger.Instance);
        await coordinator.StartAsync();

        string p1 = "光合作用中的光反应发生在叶绿体类囊体膜上，光能被叶绿素吸收后用于分解水分子并释放氧气，同时合成 ATP 与 NADPH 作为后续暗反应的能量和还原力载体。";
        string p2 = "暗反应阶段卡尔文循环在叶绿体基质中进行，核酮糖二磷酸羧化酶催化二氧化碳固定生成三碳化合物，随后消耗 ATP 与 NADPH 还原为三碳糖并再生底物。";
        string p3 = "影响光合速率的主要环境因素包括光照强度、二氧化碳浓度、温度与水分供应，当气孔因干旱关闭时二氧化碳进入受阻，光合效率会明显下降并启动光呼吸保护机制。";
        string sourceBody = $"# 植物光合作用详解\n\n## 光反应阶段\n\n{p1}\n\n## 卡尔文循环\n\n{p2}\n\n## 环境因素调控\n\n{p3}\n";
        string relSource = "2026-12/植物光合作用.md";
        string fullSource = NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, relSource);
        await noteFiles.SaveContentAsync(fullSource, sourceBody);
        await coordinator.WaitForIdleAsync();

        int selStart = sourceBody.IndexOf(p2, StringComparison.Ordinal);
        Assert.True(selStart >= 0);

        var realSearch = new SemanticSearchService(coordinator, embedder, paths, settingsStore);
        await using var server = new LoopbackChatServer();
        string? capturedSystem = null;
        string? capturedLastUser = null;
        server.Handler = req =>
        {
            var rootObj = System.Text.Json.Nodes.JsonNode.Parse(req.BodyText)!.AsObject();
            var arr = rootObj["messages"]!.AsArray();
            capturedSystem = arr[0]!["content"]!.GetValue<string>();
            capturedLastUser = arr.Last()!["content"]!.GetValue<string>();
            string content = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = "AI扩写正文" } } } });
            return RawHttpResponse.Sse($"data: {content}\n\ndata: [DONE]\n\n");
        };
        using var chatClient = new ChatClient();
        var pm = new ModelProfileManager(settingsStore);
        await pm.SaveProfileAsync(new ModelProfile
        {
            Name = "loop", BaseUrl = server.BaseUrl + "/v1", ModelName = "loop-model", StreamEnabled = true, IdleTimeoutSeconds = 10
        });
        await pm.SetActiveProfileAsync(settingsStore.Current.ActiveProfileId!);

        var workspace = new WorkspaceViewModel(paths, noteFiles, new DraftStore(paths), NullNoteDialogService.Instance);
        EditorTabViewModel tab = (await workspace.OpenNoteAsync(fullSource))!;
        tab.SelectRangeAndFocus(selStart, p2.Length);
        tab.SyncSelection(selStart, p2.Length);

        var vm = new ExpansionChatViewModel(workspace, null, realSearch, chatClient, pm, settingsStore, null, null, paths);
        await vm.InitializeAsync();
        vm.QuoteCurrentSelection();
        vm.InputPrompt = "进一步解释其生化机制";
        await vm.SendAsync();

        Assert.Empty(vm.ErrorText);
        Assert.Equal(2, vm.Messages.Count);
        Assert.True(vm.CurrentSessionData.OriginalReferences.Count > 0);
        foreach (ReferenceSnapshot r in vm.CurrentSessionData.OriginalReferences)
        {
            Assert.False(string.IsNullOrWhiteSpace(r.NoteRelativePath));
            Assert.False(Path.IsPathRooted(r.NoteRelativePath));
            if (string.Equals(r.NoteRelativePath, relSource, StringComparison.OrdinalIgnoreCase))
            {
                Assert.False(r.StartOffset < selStart + p2.Length && selStart < r.EndOffset,
                    $"源选区重叠参考未被过滤：{r.StartOffset}..{r.EndOffset} vs 选区 {selStart}..{selStart + p2.Length}");
            }
        }

        Assert.NotNull(capturedSystem);
        Assert.NotNull(capturedLastUser);
        Assert.Contains("【本轮本地参考上下文】", capturedLastUser);
        Assert.DoesNotContain("【本轮本地参考上下文】", capturedSystem);
        Assert.Single(server.Requests);
    }

    [AvaloniaFact]
    [Trait("Category", "RequiresModel")]
    public async Task RealBge_QaRag_WithLoopbackLlm_PersistsRefsAndJumpsToSelection()
    {
        string root = Path.Combine(_tempRoot, "qa");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var settingsStore = new SettingsStore(paths);
        await settingsStore.LoadAsync();
        await settingsStore.UpdateAsync(s =>
        {
            s.TopK = 3;
            s.SimilarityThresholdEnabled = false;
            return s;
        });

        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var embedder = new BgeTextEmbedder(_fixture.Embedder);
        using var coordinator = new NoteIndexCoordinator(paths, notifier, embedder, _fixture.Encoder, NullAppLogger.Instance);
        await coordinator.StartAsync();

        string coffeeBody = "# 咖啡豆烘焙温度曲线\n\n浅度烘焙时咖啡豆在一爆结束后迅速冷却出锅，能够保留明亮的柠檬酸与花香气息，烘焙时间越长酸味逐渐转为焦糖甜与坚果苦韵。\n\n手冲咖啡建议使用九十二摄氏度热水与一比十五粉水比例，研磨度以中细白砂糖颗粒为参考。";
        string sqliteBody = "# SQLite 事务隔离级别\n\nSQLite 默认启用 SERIALIZABLE 串行化隔离级别，写入事务通过预写日志 WAL 或回滚日志保证崩溃恢复原子性，多个读事务可并发读取一致性快照。\n";
        string relCoffee = "2026-12/咖啡烘焙曲线.md";
        await noteFiles.SaveContentAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, relCoffee), coffeeBody);
        await noteFiles.SaveContentAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-12/SQLite事务隔离.md"), sqliteBody);
        await coordinator.WaitForIdleAsync();

        var realSearch = new SemanticSearchService(coordinator, embedder, paths, settingsStore);
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Json("{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"浅烘保留花香与柠檬酸。**原样Markdown**\"},\"finish_reason\":\"stop\"}]}");
        using var chatClient = new ChatClient();
        var pm = new ModelProfileManager(settingsStore);
        await pm.SaveProfileAsync(new ModelProfile
        {
            Name = "loop-non", BaseUrl = server.BaseUrl + "/v1", ModelName = "loop-model", StreamEnabled = false, IdleTimeoutSeconds = 10
        });
        await pm.SetActiveProfileAsync(settingsStore.Current.ActiveProfileId!);

        var workspace = new WorkspaceViewModel(paths, noteFiles, new DraftStore(paths), NullNoteDialogService.Instance);
        var vm = new QaChatViewModel(workspace, null, realSearch, chatClient, pm, settingsStore, null, null, paths);
        await vm.InitializeAsync();
        vm.InputPrompt = "浅度烘焙咖啡豆为什么保留酸味和花香？";
        await vm.SendAsync();

        Assert.Empty(vm.ErrorText);
        Assert.Equal(2, vm.Messages.Count);
        Assert.Equal("浅烘保留花香与柠檬酸。**原样Markdown**", vm.Messages[1].Model.Content);
        Assert.True(vm.Messages[1].Model.References.Count > 0);

        ReferenceSnapshot firstRef = vm.Messages[1].Model.References[0];
        Assert.False(Path.IsPathRooted(firstRef.NoteRelativePath));
        await vm.OpenReferenceAsync(firstRef);
        Assert.Empty(vm.ErrorText);
        EditorTabViewModel? opened = workspace.Tabs.FirstOrDefault(t => t.FilePath != null && t.FilePath.EndsWith(firstRef.NoteFileName));
        Assert.NotNull(opened);
        Assert.True(opened!.SelectionLength > 0);
        string selected = opened.Document.GetText(opened.SelectionStart, opened.SelectionLength);
        Assert.Equal(firstRef.Text, selected);
    }
}
