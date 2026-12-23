using System.Text.Json;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class DraftStoreTests
{
    private static string TempDir() => TestVisualTreeExtensions.CreateTempCaseDir("mynote-draft-store");

    private static WorkspaceDraftState StateWith(params WorkspaceDraftEntry[] entries) => new()
    {
        ActiveNoteRelativePath = entries.FirstOrDefault()?.RelativePath,
        Tabs = entries.ToList()
    };

    private static WorkspaceDraftEntry DirtyEntry(string rel, string content, string hash = "hash-a") => new()
    {
        RelativePath = rel,
        IsDirty = true,
        DraftContent = content,
        BaselineSha256 = hash
    };

    [Theory]
    [InlineData("save")]
    [InlineData("discard")]
    [InlineData("delete")]
    public async Task InFlightStaleDebounce_BlockedAfterSerialization_CannotResurrectAfterThreeCleanupTypes(string cleanupMode)
    {
        string dir = TempDir();
        try
        {
            string file = Path.Combine(dir, "data", DraftStore.DefaultFileName);
            var store = new DraftStore(file, NullAppLogger.Instance);
            var seed = StateWith(DirtyEntry("2026-12/a.md", "OLD_DIRTY", "h1"), DirtyEntry("2026-12/b.md", "KEEP_Y", "h2"));
            await store.WriteAsync(seed);

            var staleSnapshot = StateWith(DirtyEntry("2026-12/a.md", "STALE_OLD_DRAFT_SHOULD_NOT_REVIVE", "h1"), DirtyEntry("2026-12/b.md", "KEEP_Y_OLD", "h2"));
            var releaseStale = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int hookHits = 0;
            store.AfterSerializeBeforeCommitAsync = async _ =>
            {
                if (Interlocked.Increment(ref hookHits) == 1)
                {
                    hookEntered.TrySetResult();
                    await releaseStale.Task.ConfigureAwait(false);
                }
            };

            Task<DraftWriteOutcome> staleTask = store.WriteAsync(staleSnapshot);
            await hookEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            WorkspaceDraftState cleanupSnapshot = cleanupMode switch
            {
                "save" => StateWith(
                    new WorkspaceDraftEntry { RelativePath = "2026-12/a.md", IsDirty = false, DraftContent = null, BaselineSha256 = "hSaved" },
                    DirtyEntry("2026-12/b.md", "KEEP_Y", "h2")),
                _ => StateWith(DirtyEntry("2026-12/b.md", "KEEP_Y", "h2"))
            };

            DraftWriteOutcome cleanupOutcome = await store.WriteAsync(cleanupSnapshot).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(cleanupOutcome.Committed);

            releaseStale.TrySetResult();
            DraftWriteOutcome staleOutcome = await staleTask.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(staleOutcome.Dropped, "晚到的旧代次防抖写入必须被丢弃");
            Assert.False(staleOutcome.Committed);

            var reloadedStore = new DraftStore(file, NullAppLogger.Instance);
            WorkspaceDraftState onDisk = await reloadedStore.LoadAsync();
            Assert.Equal(cleanupOutcome.Generation, onDisk.Generation);
            Assert.DoesNotContain(onDisk.Tabs, t => t.DraftContent != null && t.DraftContent.Contains("STALE_OLD", StringComparison.Ordinal));
            if (cleanupMode == "save")
            {
                var a = Assert.Single(onDisk.Tabs, t => t.RelativePath == "2026-12/a.md");
                Assert.False(a.IsDirty);
                Assert.Null(a.DraftContent);
            }
            else
            {
                Assert.DoesNotContain(onDisk.Tabs, t => t.RelativePath == "2026-12/a.md");
            }

            var b = Assert.Single(onDisk.Tabs, t => t.RelativePath == "2026-12/b.md");
            Assert.True(b.IsDirty);
            Assert.Equal("KEEP_Y", b.DraftContent);
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.tmp"));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task NormalExitFullSnapshot_CannotBeOverwrittenByOlderBlockedDebounce_AndDraftsRemain()
    {
        string dir = TempDir();
        try
        {
            string file = Path.Combine(dir, "data", DraftStore.DefaultFileName);
            var store = new DraftStore(file, NullAppLogger.Instance);
            await store.WriteAsync(StateWith(DirtyEntry("2026-12/a.md", "OLD_V0")));

            var releaseStale = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hookEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int hits = 0;
            store.AfterSerializeBeforeCommitAsync = async _ =>
            {
                if (Interlocked.Increment(ref hits) == 1)
                {
                    hookEntered.TrySetResult();
                    await releaseStale.Task;
                }
            };

            Task<DraftWriteOutcome> staleDebounce = store.WriteAsync(StateWith(DirtyEntry("2026-12/a.md", "DEBOUNCE_OLD")));
            await hookEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            var exitSnapshot = new WorkspaceDraftState
            {
                ActiveNoteRelativePath = "2026-12/b.md",
                Tabs =
                [
                    DirtyEntry("2026-12/a.md", "EXIT_LATEST_DIRTY"),
                    new WorkspaceDraftEntry { RelativePath = "2026-12/b.md", IsDirty = false, BaselineSha256 = "cleanHash" }
                ]
            };
            DraftWriteOutcome exitOutcome = await store.WriteAsync(exitSnapshot).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(exitOutcome.Committed);

            releaseStale.TrySetResult();
            Assert.True((await staleDebounce.WaitAsync(TimeSpan.FromSeconds(3))).Dropped);

            WorkspaceDraftState loaded = await new DraftStore(file).LoadAsync();
            Assert.Equal(2, loaded.Tabs.Count);
            Assert.Equal("2026-12/b.md", loaded.ActiveNoteRelativePath);
            Assert.Equal("EXIT_LATEST_DIRTY", loaded.Tabs[0].DraftContent);
            Assert.True(loaded.Tabs[0].IsDirty);
            Assert.False(loaded.Tabs[1].IsDirty);
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task InterruptedAtomicWrite_LeavesPreviousCompleteCache_NoHalfJsonAndNoTempLeft()
    {
        string dir = TempDir();
        try
        {
            string file = Path.Combine(dir, "data", DraftStore.DefaultFileName);
            var store = new DraftStore(file, NullAppLogger.Instance);
            await store.WriteAsync(StateWith(DirtyEntry("2026-12/a.md", "完整旧版")));
            byte[] completeBefore = await File.ReadAllBytesAsync(file);

            bool hookCheckedTemp = false;
            store.BeforeAtomicReplaceAsync = async (tempFile, _) =>
            {
                byte[] tempBytes = await File.ReadAllBytesAsync(tempFile);
                using JsonDocument doc = JsonDocument.Parse(tempBytes);
                Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
                hookCheckedTemp = true;
                throw new IOException("模拟原子替换前断电/进程中断");
            };

            await Assert.ThrowsAsync<IOException>(() => store.WriteAsync(StateWith(DirtyEntry("2026-12/a.md", "新版本未完成提交"))));
            Assert.True(hookCheckedTemp);
            Assert.Equal(completeBefore, await File.ReadAllBytesAsync(file));

            WorkspaceDraftState loaded = await new DraftStore(file).LoadAsync();
            Assert.Equal("完整旧版", Assert.Single(loaded.Tabs).DraftContent);
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.tmp"));

            store.BeforeAtomicReplaceAsync = null;
            await store.WriteAsync(StateWith(DirtyEntry("2026-12/a.md", "恢复后的完整新版")));
            Assert.Equal("恢复后的完整新版", Assert.Single((await new DraftStore(file).LoadAsync()).Tabs).DraftContent);
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }

    [Fact]
    public async Task CorruptedRootJson_BacksUpAndStartsEmpty_IndividualCorruptEntriesSkippedAndOthersRecovered()
    {
        string dir = TempDir();
        try
        {
            string file = Path.Combine(dir, "data", DraftStore.DefaultFileName);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "{ this is broken json ...", System.Text.Encoding.UTF8);

            var store = new DraftStore(file, NullAppLogger.Instance);
            WorkspaceDraftState state = await store.LoadAsync();
            Assert.Empty(state.Tabs);
            Assert.False(string.IsNullOrWhiteSpace(store.LastLoadWarning));
            Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.corrupt-*.bak"));

            string partialJson = """
            {
              "SchemaVersion": 1,
              "Generation": 42,
              "ActiveNoteRelativePath": "2026-12/good.md",
              "Tabs": [
                { "RelativePath": "2026-12/good.md", "IsDirty": true, "DraftContent": "有效草稿", "BaselineSha256": "abc", "Generation": 40 },
                12345,
                { "RelativePath": "../escape.md", "IsDirty": true, "DraftContent": "evil" },
                { "RelativePath": "2026-12/nocontent.md", "IsDirty": true, "DraftContent": null }
              ]
            }
            """;
            await File.WriteAllTextAsync(file, partialJson, System.Text.Encoding.UTF8);
            var store2 = new DraftStore(file, NullAppLogger.Instance);
            WorkspaceDraftState recovered = await store2.LoadAsync();
            Assert.True(recovered.Tabs.Count == 1, $"实际数量={recovered.Tabs.Count}，警告={store2.LastLoadWarning}");
            var only = recovered.Tabs[0];
            Assert.Equal("2026-12/good.md", only.RelativePath);
            Assert.Equal("有效草稿", only.DraftContent);
            Assert.Equal(42, recovered.Generation);
            Assert.False(string.IsNullOrWhiteSpace(store2.LastLoadWarning));
            Assert.Equal("2026-12/good.md", recovered.ActiveNoteRelativePath);

            long nextGenBefore = store2.LastCommittedGeneration;
            await store2.WriteAsync(recovered);
            Assert.True(store2.LastCommittedGeneration > nextGenBefore);
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(dir);
        }
    }
}
