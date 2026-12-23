using System.Numerics.Tensors;
using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

public sealed class CountingRealEmbedder : ITextEmbedder
{
    private readonly ITextEmbedder _inner;

    public CountingRealEmbedder(ITextEmbedder inner) => _inner = inner;

    private int _docCalls;
    private int _queryCalls;

    public int Dimension => _inner.Dimension;
    public int DocumentOnlyCalls => Volatile.Read(ref _docCalls);
    public int QueryCallCount => Volatile.Read(ref _queryCalls);
    public List<string> DocumentInputs { get; } = new();

    public Task<float[]> EmbedQueryAsync(string queryText, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _queryCalls);
        return _inner.EmbedQueryAsync(queryText, cancellationToken);
    }

    public Task<float[]> EmbedDocumentAsync(string documentEmbeddingInput, CancellationToken cancellationToken = default)
    {
        lock (DocumentInputs)
        {
            DocumentInputs.Add(documentEmbeddingInput);
        }

        Interlocked.Increment(ref _docCalls);
        return _inner.EmbedDocumentAsync(documentEmbeddingInput, cancellationToken);
    }

    public void ResetCounts()
    {
        Interlocked.Exchange(ref _docCalls, 0);
        Interlocked.Exchange(ref _queryCalls, 0);
        lock (DocumentInputs)
        {
            DocumentInputs.Clear();
        }
    }
}

[Collection("AvaloniaUi")]
public sealed class RealBgeIndexAndSearchIntegrationTests : IClassFixture<BgeEmbeddingFixture>, IDisposable
{
    private readonly BgeEmbeddingFixture _fixture;
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "mynote-m3-real-bge-" + Guid.NewGuid().ToString("N"));

    public RealBgeIndexAndSearchIntegrationTests(BgeEmbeddingFixture fixture)
    {
        _fixture = fixture;
    }

    public void Dispose() => TestModelPaths.SafeDeleteDir(_tempRoot);

    private AppPaths NewPaths(string name)
    {
        var paths = new AppPaths(Path.Combine(_tempRoot, name));
        paths.EnsureDirectories();
        return paths;
    }

    [Fact]
    [Trait("Category", "RequiresModel")]
    public async Task RealBge_QueryPrefix_AppliedOnlyOnQuerySide_AndEndToEndSemanticSearch()
    {
        var wrapper = new BgeTextEmbedder(_fixture.Embedder);
        float[] queryVec = await wrapper.EmbedQueryAsync("SQLite WAL", TestContext.Current.CancellationToken);
        float[] directQuery = _fixture.Embedder.EncodeQuery("SQLite WAL");
        float[] docVec = _fixture.Embedder.EncodeDocument("SQLite WAL");

        Assert.Equal(SearchConstants.EmbeddingDimension, queryVec.Length);
        Assert.True(TensorPrimitives.Dot(queryVec, directQuery) > 0.9999, "ITextEmbedder 查询入口必须经 EncodeQuery 加 BGE 查询前缀");
        Assert.True(TensorPrimitives.Dot(queryVec, docVec) < 0.999, "查询向量（带指令前缀）应与裸文档编码有明显差异，验证前缀真实生效");

        var paths = NewPaths("e2e");
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var counting = new CountingRealEmbedder(wrapper);
        using var coordinator = new NoteIndexCoordinator(paths, notifier, counting, _fixture.Encoder, NullAppLogger.Instance);
        await coordinator.StartAsync();
        await coordinator.WaitForIdleAsync();

        string sqliteBody = "# SQLite 与 WAL 调优\n\n## WAL 崩溃恢复\n\nSQLite 在 WAL 预写日志模式下，事务提交先写日志文件并执行 fsync 持久化。突然断电重启后，数据库引擎检查 WAL 帧的校验和连续性，只恢复最后一个完整提交点之后校验和有效的帧，未提交事务的残缺帧会被直接丢弃，从而保证崩溃原子性。\n\n## 检查点机制\n\n检查点负责将预写日志中已提交的页面写回主数据库文件。若存在长时间不结束的读事务持有旧快照，检查点无法回收该快照之前的日志，导致 WAL 文件不断膨胀并拖慢新事务的索引定位速度。\n";
        string coffeeBody = "# 咖啡豆烘焙曲线记录\n\n## 风味发展\n\n浅度烘焙的咖啡豆在一爆刚结束时出锅，能够最大程度保留耶加雪菲产区的茉莉花香与柑橘柠檬酸质。若继续延长发展时间进入中深烘焙，酸度迅速柔化并转化为坚果、黑巧克力与焦糖甜感，表面油脂渗出明显。\n\n## 研磨与冲煮\n\n手冲咖啡粉层若研磨过细，水流阻力过大导致萃取时间超过四分钟，容易萃取出木质苦涩物质。调整研磨刻度到白砂糖粗细并配合九十三度水温，能将萃取时间稳定在合适的两分钟区间。\n";
        string runBody = "# 马拉松赛前训练安排\n\n## 配速策略\n\n全马目标完赛时间四小时十分钟的选手，建议全程配速控制在每公里五分四十五秒左右。起跑后前二十分钟应比目标配速慢五到八秒，让身体逐步完成从糖酵解向脂肪供能的转换，避免过早耗尽肌糖原导致后半程撞墙。\n";

        string relSql = "2026-12/SQLite与WAL调优.md";
        string relCoffee = "2026-12/咖啡豆烘焙记录.md";
        string relRun = "2026-12/马拉松训练安排.md";
        await noteFiles.SaveContentAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, relSql), sqliteBody);
        await noteFiles.SaveContentAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, relCoffee), coffeeBody);
        await noteFiles.SaveContentAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, relRun), runBody);
        await coordinator.WaitForIdleAsync();

        Assert.True(counting.DocumentOnlyCalls > 0);
        var search = new SemanticSearchService(coordinator, wrapper, paths);

        SemanticSearchResult r = await search.SearchAsync("SQLite WAL 断电恢复如何保证已提交事务不丢？", 5, 0.1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(SemanticSearchStatus.Success, r.Status);
        Assert.NotEmpty(r.MainResults);
        Assert.Equal(relSql, r.MainResults[0].RelativePath);
        Assert.True(r.MainResults.Zip(r.MainResults.Skip(1), (a, b) => a.RepresentativeScore >= b.RepresentativeScore).All(x => x));
        Assert.True(r.LowScoreResults.Count == 0 || r.LowScoreResults.All(x => x.RepresentativeScore < 0.1));
        Assert.All(r.MainResults, item =>
        {
            Assert.False(string.IsNullOrWhiteSpace(item.Text));
            Assert.True(item.SourceChunks.Count >= 1);
        });

        // 查询结果点击参数交给 OpenNoteAndSelectAsync 可由 M2 定位
        SearchResultItem top = r.MainResults[0];
        Assert.Equal(top.Text.Length, top.MergedEndOffset - top.MergedStartOffset);
        Assert.Equal(top.Text, coordinator.CurrentSnapshot.ExtractOriginalText(top.SourceChunks[0].FileId, top.MergedStartOffset, top.MergedEndOffset));

        // 增量只改咖啡段：其它文件与未改片段 0 新推理，只对未配对的新正文做 1 次推理
        counting.ResetCounts();
        string modifiedCoffee = coffeeBody.Replace("九十三度水温", "八十八度水温");
        await noteFiles.SaveContentAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, relCoffee), modifiedCoffee);
        await coordinator.WaitForIdleAsync();
        Assert.True(counting.DocumentOnlyCalls >= 1);
        Assert.True(counting.DocumentOnlyCalls <= 2, $"只修改咖啡一小节应只重算对应 1 个片段，实际推理 {counting.DocumentOnlyCalls} 次");

        // 重命名 SQLite 笔记：0 次 ONNX 文档推理，结果路径更新为新路径
        counting.ResetCounts();
        string newRelSql = "2026-12/SQLite数据库实战手册.md";
        await noteFiles.RenameAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, relSql), "SQLite数据库实战手册.md");
        await coordinator.WaitForIdleAsync();
        Assert.Equal(0, counting.DocumentOnlyCalls);
        Assert.Null(await coordinator.Store.GetFileByPathAsync(relSql));
        Assert.NotNull(await coordinator.Store.GetFileByPathAsync(newRelSql));

        SemanticSearchResult afterRename = await search.SearchAsync("WAL 检查点无法回收旧快照日志膨胀", 3, null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(afterRename.MainResults, x => x.RelativePath == newRelSql);
        Assert.DoesNotContain(afterRename.MainResults, x => x.RelativePath == relSql);

        // 删除后 trash 中文件永不入结果
        string trashPath = await noteFiles.DeleteToTrashAsync(NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, newRelSql));
        await coordinator.WaitForIdleAsync();
        Assert.True(File.Exists(trashPath));
        Assert.Null(await coordinator.Store.GetFileByPathAsync(newRelSql));
        SemanticSearchResult afterDelete = await search.SearchAsync("WAL 检查点日志膨胀", 5, null, cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain(afterDelete.MainResults, x => x.RelativePath.Contains("SQLite数据库实战手册"));
    }

    [AvaloniaFact]
    [Trait("Category", "RequiresModel")]
    public async Task RealBge_SemanticClick_UnopenedNoteGetsNativeSelection_AndCtrlCCopiesOriginal()
    {
        var wrapper = new BgeTextEmbedder(_fixture.Embedder);
        var paths = NewPaths("ui-select");
        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var draftStore = new DraftStore(paths, NullAppLogger.Instance);
        var workspace = new WorkspaceViewModel(paths, noteFiles, draftStore, new FakeNoteDialogService(),
            null, null, NullAppLogger.Instance, TimeSpan.FromSeconds(2), null);
        await workspace.InitializeWorkspaceAsync();

        using var coordinator = new NoteIndexCoordinator(paths, notifier, wrapper, _fixture.Encoder, NullAppLogger.Instance);
        await coordinator.StartAsync();
        await coordinator.WaitForIdleAsync();

        string targetParagraph = "SQLite 索引页采用 B+ 树结构组织键值指针，叶子节点通过双向链表串联相邻页，范围扫描只需要在叶子层顺序前进而不必回到根节点重新查找。";
        string md = "# 数据库索引原理\n\n## B+ 树叶子链\n\n" + targetParagraph + "\n";
        string full = NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-12/数据库索引原理.md");
        await noteFiles.SaveContentAsync(full, md);
        await coordinator.WaitForIdleAsync();

        var store = new SettingsStore(paths);
        await store.LoadAsync();
        store.UpdateAsync(s => { s.TopK = 3; s.SimilarityThresholdEnabled = false; return s; }).GetAwaiter().GetResult();
        var settingsVm = new SettingsViewModel(store);
        settingsVm.LoadFromStore();

        var semantic = new SemanticSearchService(coordinator, wrapper, paths, store);
        var keyword = new KeywordSearchService(paths);
        var searchVm = new SearchViewModel(workspace, settingsVm, store, keyword, semantic, null, NullAppLogger.Instance);
        var window = new MyNote.Views.MainWindow { DataContext = new MainWindowViewModel(workspace, settingsVm, store,
            new MyNote.Views.SettingsWindowService(() => new MyNote.Views.SettingsWindow()),
            null, null, null, null, searchPanel: searchVm), Width = 1280, Height = 780 };
        window.Show();
        await TestVisualTreeExtensions.PumpUiAsync(50);

        try
        {
            searchVm.SemanticQuery = "B+ 树叶子节点双向链表范围扫描";
            searchVm.SetSearchMode("Semantic");
            await searchVm.SearchAsync();

            Assert.NotEmpty(searchVm.SemanticResults);
            SearchResultItem target = searchVm.SemanticResults[0].Model;
            Assert.Equal("2026-12/数据库索引原理.md", target.RelativePath);

            // 笔记此前未打开 Tab，点击搜索项直接打开并 Selection 选中
            await searchVm.OpenSemanticResultItemAsync(searchVm.SemanticResults[0]);
            await TestVisualTreeExtensions.PumpUiAsync(80);

            var editors = window.GetVisualDescendants().OfType<AvaloniaEdit.TextEditor>().Where(e => e.IsEffectivelyVisible).ToList();
            Assert.Single(editors);
            var editor = editors[0];
            Assert.Equal(target.Length, editor.SelectionLength);
            Assert.Equal(target.Text, editor.SelectedText);
        }
        finally
        {
            if (window.IsVisible)
            {
                window.Close();
            }

            workspace.Dispose();
            await TestVisualTreeExtensions.PumpUiAsync(50);
        }
    }
}
