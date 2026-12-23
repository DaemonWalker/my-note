using Microsoft.Data.Sqlite;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class SqliteIndexStoreTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "mynote-m3-store-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TestModelPaths.SafeDeleteDir(_tempRoot);
    }

    private string NewDbPath(string name) => Path.Combine(_tempRoot, name, "data", "index.db");

    private static float[] MakeVector(float seed)
    {
        var v = new float[SearchConstants.EmbeddingDimension];
        for (int i = 0; i < v.Length; i++)
        {
            v[i] = (float)((seed + i * 0.1234567) % 2.0 - 1.0) * (i % 17 == 0 ? 1e6f : 1e-3f);
        }

        v[0] = seed;
        return v;
    }

    private static IndexedChunkWrite MakeWrite(string indexedText, int start, int end, float[] vector, string? hash = null)
        => new(start, end, hash ?? ("h" + start + "_" + end), "章节", vector);

    [Fact]
    public async Task Schema_IsIdempotent_And_Reopen_PreservesData()
    {
        string db = NewDbPath("idempotent");
        var v1 = MakeVector(0.42f);
        using (var store = new SqliteIndexStore(db))
        {
            await store.InitializeAsync();
            await store.InitializeAsync();
            string text = "0123456789第一段正文内容结尾";
            await store.UpsertFileAsync("2026-12/笔记A.md", "笔记A", "2026-12", "fh1", 100, 12345, 7, text,
                new[] { MakeWrite(text, 10, 17, v1) });
            Assert.Single(store.CurrentSnapshot.Chunks);
            Assert.Equal(2, await ScalarIntAsync(db, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('files','chunks');"));
        }

        using (var reopened = new SqliteIndexStore(db))
        {
            await reopened.InitializeAsync();
            await reopened.InitializeAsync();
            IndexedFileRecord? file = await reopened.GetFileByPathAsync("2026-12/笔记A.md");
            Assert.NotNull(file);
            Assert.Equal(7, file!.IndexedRevision);
            Assert.Equal("第一段正文内容", reopened.CurrentSnapshot.Chunks.Single().ChunkId > 0
                ? reopened.CurrentSnapshot.ExtractOriginalText(file.Id, reopened.CurrentSnapshot.Chunks.Single().StartOffset, reopened.CurrentSnapshot.Chunks.Single().EndOffset)
                : null);
            var chunks = await reopened.GetChunksForPathAsync("2026-12/笔记A.md");
            Assert.Single(chunks);
            Assert.Equal(v1, chunks[0].Embedding);
        }

        Assert.Equal(1, await ScalarIntAsync(db, "PRAGMA user_version;"));
    }

    [Fact]
    public async Task ForeignKey_CascadeDeletesChunks_And_BlobRoundTripsExact512Floats()
    {
        string db = NewDbPath("cascade");
        using var store = new SqliteIndexStore(db);
        await store.InitializeAsync();

        string text = "正文一第二正文段落结束标记";
        var v1 = MakeVector(0.99f);
        var v2 = MakeVector(-0.77f);
        long fileId = await store.UpsertFileAsync("2026-12/级联.md", "级联", "2026-12", "hash-x", 200, 999, 1, text,
            new[]
            {
                new IndexedChunkWrite(0, 3, "h1", "H1", v1),
                new IndexedChunkWrite(4, 10, "h2", "H2", v2)
            });

        Assert.Equal(2048, await ScalarIntAsync(db, "SELECT length(embedding) FROM chunks LIMIT 1;"));
        Assert.Equal("blob", await ScalarStringAsync(db, "SELECT typeof(embedding) FROM chunks LIMIT 1;"));
        Assert.Equal(2048, await ScalarIntAsync(db, "SELECT max(length(embedding)) FROM chunks;"));

        var loaded = await store.GetChunksForPathAsync("2026-12/级联.md");
        Assert.Equal(2, loaded.Count);
        Assert.Equal(v1, loaded[0].Embedding);
        Assert.Equal(v2, loaded[1].Embedding);

        // 直接通过 SQL 删除 files 行验证外键级联删除 chunks
        var builder = new SqliteConnectionStringBuilder { DataSource = db, Pooling = false };
        await using (var conn = new SqliteConnection(builder.ToString()))
        {
            await conn.OpenAsync();
            await using (var pragma = conn.CreateCommand())
            {
                pragma.CommandText = "PRAGMA foreign_keys=ON;";
                await pragma.ExecuteNonQueryAsync();
            }

            await using (var del = conn.CreateCommand())
            {
                del.CommandText = "DELETE FROM files WHERE id = $id;";
                del.Parameters.AddWithValue("$id", fileId);
                await del.ExecuteNonQueryAsync();
            }
        }

        Assert.Equal(0, await ScalarIntAsync(db, "SELECT COUNT(*) FROM chunks;"));
        await store.ReloadSnapshotFromDatabaseAsync();
        Assert.Equal(0, store.CurrentSnapshot.Count);
        Assert.Empty(store.CurrentSnapshot.Files);
    }

    [Fact]
    public async Task TransactionFailure_DoesNotReplaceSnapshot_OrModifyDatabase()
    {
        string db = NewDbPath("rollback");
        using var store = new SqliteIndexStore(db);
        await store.InitializeAsync();
        string text1 = "原始正文ABCDEFGH";
        await store.UpsertFileAsync("2026-12/回滚.md", "回滚", "2026-12", "hash-old", 50, 100, 1, text1,
            new[] { MakeWrite(text1, 0, 8, MakeVector(0.5f)) });

        IndexSnapshot beforeSnapshot = store.CurrentSnapshot;
        IndexedFileRecord beforeFile = (await store.GetFileByPathAsync("2026-12/回滚.md"))!;

        store.BeforeCommitForTests = _ => throw new IOException("模拟提交前磁盘故障");
        await Assert.ThrowsAsync<IOException>(() => store.UpsertFileAsync(
            "2026-12/回滚.md", "回滚", "2026-12", "hash-new", 99, 200, 2, "完全替换的新正文内容123456",
            new[] { MakeWrite("完全替换的新正文内容123456", 0, 6, MakeVector(0.9f)) }));

        Assert.Same(beforeSnapshot, store.CurrentSnapshot);
        IndexedFileRecord afterFile = (await store.GetFileByPathAsync("2026-12/回滚.md"))!;
        Assert.Equal(beforeFile.ContentHash, afterFile.ContentHash);
        Assert.Equal(beforeFile.IndexedText, afterFile.IndexedText);
        var oldChunks = await store.GetChunksForPathAsync("2026-12/回滚.md");
        Assert.Single(oldChunks);
        Assert.Equal("h0_8", oldChunks[0].ContentHash);
    }

    [Fact]
    public async Task ParallelReaders_SeeImmutableConsistentSnapshots_AndIncrementalUpdateDoesNotReadDbBlobs()
    {
        string db = NewDbPath("parallel");
        using var store = new SqliteIndexStore(db);
        await store.InitializeAsync();

        string baseText = new('甲', 500);
        for (int i = 0; i < 10; i++)
        {
            await store.UpsertFileAsync($"2026-12/并发{i}.md", $"并发{i}", "2026-12", "fh" + i, 1000, i, i, baseText,
                new[] { MakeWrite(baseText, i * 10, i * 10 + 20, MakeVector(i * 0.05f)) });
        }

        long blobReadsBefore = store.DatabaseBlobReadCount;
        var stop = new CancellationTokenSource();
        long invalidReads = 0;
        long readerChecks = 0;

        Task[] readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                IndexSnapshot snap = store.CurrentSnapshot;
                foreach (IndexedChunkSnapshot c in snap.Chunks)
                {
                    if (!snap.TryGetFile(c.FileId, out IndexedFileSnapshot? f) || f == null
                        || c.StartOffset < 0 || c.EndOffset > f.IndexedText.Length || c.EndOffset < c.StartOffset)
                    {
                        Interlocked.Increment(ref invalidReads);
                    }
                    else
                    {
                        string? extracted = snap.ExtractOriginalText(c.FileId, c.StartOffset, c.EndOffset);
                        if (extracted == null || extracted.Length != c.EndOffset - c.StartOffset)
                        {
                            Interlocked.Increment(ref invalidReads);
                        }
                    }

                    ReadOnlySpan<float> vec = snap.GetVector(0);
                    if (vec.Length != SearchConstants.EmbeddingDimension)
                    {
                        Interlocked.Increment(ref invalidReads);
                    }
                }

                Interlocked.Increment(ref readerChecks);
                Thread.Yield();
            }
        })).ToArray();

        var capturedSnapshots = new List<(IndexSnapshot Snap, int ExpectedCount)>();
        for (int round = 1; round <= 25; round++)
        {
            string text = $"第{round}轮更新正文内容" + new string('字', 100 + round);
            await store.UpsertFileAsync("2026-12/并发0.md", "并发0", "2026-12", "fh0-r" + round, text.Length, round, round + 100, text,
                new[]
                {
                    new IndexedChunkWrite(0, 12, "rh" + round, "新标题", MakeVector(0.8f + round * 0.001f)),
                    new IndexedChunkWrite(20, 40, "rh2" + round, "新标题", MakeVector(0.3f))
                });

            IndexSnapshot snapAfter = store.CurrentSnapshot;
            capturedSnapshots.Add((snapAfter, snapAfter.Chunks.Count));
        }

        stop.Cancel();
        await Task.WhenAll(readers);

        Assert.Equal(0, invalidReads);
        Assert.True(readerChecks > 0);
        Assert.True(store.IncrementalSnapshotAssemblyCount >= 35);
        Assert.True(blobReadsBefore == store.DatabaseBlobReadCount, "增量快照更新不应从 SQLite 重读任何向量 BLOB");

        foreach ((IndexSnapshot snap, int count) in capturedSnapshots)
        {
            Assert.Equal(count, snap.Chunks.Count);
            foreach (IndexedChunkSnapshot c in snap.Chunks)
            {
                Assert.NotNull(snap.ExtractOriginalText(c.FileId, c.StartOffset, c.EndOffset));
            }
        }

        Assert.True(capturedSnapshots[0].Snap.Version < capturedSnapshots[^1].Snap.Version);
        Assert.NotEqual("第25轮更新正文内容",
            capturedSnapshots[0].Snap.ExtractOriginalText(capturedSnapshots[0].Snap.Chunks[0].FileId, 0, 12));
    }

    [Fact]
    public async Task NonNotesAndTrashPaths_AreRejectedAndFilteredFromSnapshot()
    {
        string db = NewDbPath("trashfilter");
        using var store = new SqliteIndexStore(db);
        await store.InitializeAsync();

        await Assert.ThrowsAsync<NoteOperationException>(() => store.UpsertFileAsync(
            "../outside.md", "out", "2026-12", "h", 1, 1, 1, "正文", Array.Empty<IndexedChunkWrite>()));
        await Assert.ThrowsAsync<NoteOperationException>(() => store.UpsertFileAsync(
            "trash/x.md", "x", "2026-12", "h", 1, 1, 1, "正文", Array.Empty<IndexedChunkWrite>()));

        // 直接向数据库写入非 notes 结构路径（模拟历史脏数据），快照加载必须过滤且对账能清除
        var csb = new SqliteConnectionStringBuilder { DataSource = db, Pooling = false };
        await using (var conn = new SqliteConnection(csb.ToString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO files (relative_path, path_key, title, month, content_hash, length, write_time_utc_ticks, indexed_revision, indexed_text) VALUES ('2026-13/bad.md', 'BAD', 'bad', '2026-13', 'h', 1, 1, 1, 'x'), ('trash/a.md', 'TRASH', 'a', '2026-12', 'h', 1, 1, 1, 'x');";
            await cmd.ExecuteNonQueryAsync();
        }

        await store.ReloadSnapshotFromDatabaseAsync();
        Assert.Empty(store.CurrentSnapshot.Files);
    }

    private static async Task<int> ScalarIntAsync(string db, string sql)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = db, Pooling = false };
        await using var conn = new SqliteConnection(csb.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static async Task<string> ScalarStringAsync(string db, string sql)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = db, Pooling = false };
        await using var conn = new SqliteConnection(csb.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
