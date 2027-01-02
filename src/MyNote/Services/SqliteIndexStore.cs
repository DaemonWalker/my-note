using Microsoft.Data.Sqlite;
using MyNote.Infrastructure;
using MyNote.Models;

namespace MyNote.Services;

public sealed record IndexedFileRecord(
    long Id,
    string RelativePath,
    string PathKey,
    string Title,
    string Month,
    string ContentHash,
    long Length,
    long WriteTimeUtcTicks,
    long IndexedRevision,
    string IndexedText);

public sealed record ExistingChunkRecord(
    long ChunkId,
    long FileId,
    int Ordinal,
    int StartOffset,
    int EndOffset,
    string ContentHash,
    float[] Embedding);

public sealed record IndexedChunkWrite(
    int StartOffset,
    int EndOffset,
    string ContentHash,
    string HeadingPath,
    float[] Embedding);

public sealed class SqliteIndexStore : IDisposable
{
    public const int CurrentSchemaVersion = 1;

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly IAppLogger? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SqliteConnection? _connection;
    private IndexSnapshot _snapshot = IndexSnapshot.Empty;
    private long _nextSnapshotVersion = 1;
    private bool _disposed;

    public SqliteIndexStore(string databasePath, IAppLogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = Path.GetFullPath(databasePath);
        _logger = logger;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 10
        }.ToString();
    }

    public string DatabasePath => _databasePath;

    public IndexSnapshot CurrentSnapshot => Volatile.Read(ref _snapshot);

    public long DatabaseBlobReadCount { get; private set; }
    public long DatabaseBlobReadBytes { get; private set; }
    public long FullSnapshotLoadCount { get; private set; }
    public long IncrementalSnapshotAssemblyCount { get; private set; }

    internal Func<CancellationToken, Task>? BeforeCommitForTests { get; set; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnectionOpen();

            await using (var pragmaCmd = _connection!.CreateCommand())
            {
                pragmaCmd.CommandText = """
                    PRAGMA journal_mode=WAL;
                    PRAGMA synchronous=NORMAL;
                    PRAGMA foreign_keys=ON;
                    PRAGMA busy_timeout=10000;
                    """;
                await pragmaCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var schemaCmd = _connection.CreateCommand())
            {
                schemaCmd.CommandText = SchemaSql;
                await schemaCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var versionCmd = _connection.CreateCommand())
            {
                versionCmd.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
                await versionCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            _snapshot = await LoadSnapshotFromDatabaseCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS files (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            relative_path TEXT NOT NULL,
            path_key TEXT NOT NULL,
            title TEXT NOT NULL,
            month TEXT NOT NULL,
            content_hash TEXT NOT NULL,
            length INTEGER NOT NULL,
            write_time_utc_ticks INTEGER NOT NULL,
            indexed_revision INTEGER NOT NULL,
            indexed_text TEXT NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_files_path_key ON files(path_key);

        CREATE TABLE IF NOT EXISTS chunks (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
            ordinal INTEGER NOT NULL,
            start_offset INTEGER NOT NULL,
            end_offset INTEGER NOT NULL,
            content_text TEXT NOT NULL,
            content_hash TEXT NOT NULL,
            heading_path TEXT NOT NULL,
            embedding BLOB NOT NULL CHECK (length(embedding) = 2048)
        );
        CREATE INDEX IF NOT EXISTS ux_chunks_file_ordinal ON chunks(file_id, ordinal);
        CREATE INDEX IF NOT EXISTS ix_chunks_content_hash ON chunks(content_hash);
        """;

    private void EnsureConnectionOpen()
    {
        if (_connection == null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
            _connection = new SqliteConnection(_connectionString);
            _connection.Open();
            using var fkCmd = _connection.CreateCommand();
            fkCmd.CommandText = "PRAGMA foreign_keys=ON;";
            fkCmd.ExecuteNonQuery();
        }
    }

    public static string ComputePathKey(string relativePath)
        => NotePathPolicy.ComputePathKey(relativePath);

    public static bool IsIndexableRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        try
        {
            string normalized = NotePathPolicy.NormalizeRelativePath(relativePath);
            NotePathUtility.ValidateRelativePath(normalized);
            return true;
        }
        catch (NoteOperationException)
        {
            return false;
        }
    }

    public async Task<IndexedFileRecord?> GetFileByPathAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        string pathKey = ComputePathKey(relativePath);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnectionOpen();
            return await QuerySingleFileCoreAsync("WHERE path_key = $key", cmd => cmd.Parameters.AddWithValue("$key", pathKey), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<IndexedFileRecord>> GetAllFilesAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnectionOpen();
            var list = new List<IndexedFileRecord>();
            await using var cmd = _connection!.CreateCommand();
            cmd.CommandText = "SELECT id, relative_path, path_key, title, month, content_hash, length, write_time_utc_ticks, indexed_revision, indexed_text FROM files ORDER BY id;";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                list.Add(ReadFileRecord(reader));
            }

            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ExistingChunkRecord>> GetChunksForPathAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        string pathKey = ComputePathKey(relativePath);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnectionOpen();
            var result = new List<ExistingChunkRecord>();
            await using var cmd = _connection!.CreateCommand();
            cmd.CommandText = """
                SELECT c.id, c.file_id, c.ordinal, c.start_offset, c.end_offset, c.content_hash, c.embedding
                FROM chunks c
                INNER JOIN files f ON f.id = c.file_id
                WHERE f.path_key = $key
                ORDER BY c.ordinal;
                """;
            cmd.Parameters.AddWithValue("$key", pathKey);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                byte[] blob = reader.GetFieldValue<byte[]>(6);
                DatabaseBlobReadCount++;
                DatabaseBlobReadBytes += blob.Length;
                result.Add(new ExistingChunkRecord(
                    reader.GetInt64(0),
                    reader.GetInt64(1),
                    reader.GetInt32(2),
                    reader.GetInt32(3),
                    reader.GetInt32(4),
                    reader.GetString(5),
                    BytesToVector(blob)));
            }

            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<long> UpsertFileAsync(
        string relativePath,
        string title,
        string month,
        string contentHash,
        long length,
        long writeTimeUtcTicks,
        long indexedRevision,
        string indexedText,
        IReadOnlyList<IndexedChunkWrite> chunks,
        string? replaceOldRelativePath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        string normalizedRel = NotePathPolicy.NormalizeRelativePath(relativePath);
        if (!IsIndexableRelativePath(normalizedRel))
        {
            throw new NoteOperationException($"拒绝索引 notes 之外或非 YYYY-MM/*.md 的路径：{relativePath}");
        }

        string pathKey = ComputePathKey(normalizedRel);
        string? oldPathKey = replaceOldRelativePath != null ? ComputePathKey(replaceOldRelativePath) : null;

        foreach (IndexedChunkWrite chunk in chunks)
        {
            if (chunk.Embedding.Length != SearchConstants.EmbeddingDimension)
            {
                throw new ArgumentException($"片段向量维度必须为 {SearchConstants.EmbeddingDimension}。", nameof(chunks));
            }

            if (chunk.StartOffset < 0 || chunk.EndOffset < chunk.StartOffset || chunk.EndOffset > indexedText.Length)
            {
                throw new ArgumentException("片段字符偏移超出文件正文范围。", nameof(chunks));
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnectionOpen();
            long fileId;
            long resolvedOldFileId = -1;
            long[] chunkIds = new long[chunks.Count];

            using (var tx = _connection!.BeginTransaction())
            {
                try
                {
                    long? existingTargetId = await QueryFileIdCoreAsync(pathKey, tx, cancellationToken).ConfigureAwait(false);
                    if (oldPathKey != null)
                    {
                        long? oldId = await QueryFileIdCoreAsync(oldPathKey, tx, cancellationToken).ConfigureAwait(false);
                        if (oldId.HasValue)
                        {
                            resolvedOldFileId = oldId.Value;
                        }
                    }

                    if (existingTargetId.HasValue)
                    {
                        fileId = existingTargetId.Value;
                        await using var updateFile = _connection.CreateCommand();
                        updateFile.Transaction = tx;
                        updateFile.CommandText = """
                            UPDATE files
                            SET relative_path = $rel, path_key = $pk, title = $title, month = $month,
                                content_hash = $hash, length = $len, write_time_utc_ticks = $wt,
                                indexed_revision = $rev, indexed_text = $text
                            WHERE id = $id;
                            """;
                        AddFileParameters(updateFile, fileId, normalizedRel, pathKey, title, month, contentHash, length, writeTimeUtcTicks, indexedRevision, indexedText);
                        await updateFile.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await using var insertFile = _connection.CreateCommand();
                        insertFile.Transaction = tx;
                        insertFile.CommandText = """
                            INSERT INTO files (relative_path, path_key, title, month, content_hash, length, write_time_utc_ticks, indexed_revision, indexed_text)
                            VALUES ($rel, $pk, $title, $month, $hash, $len, $wt, $rev, $text);
                            SELECT last_insert_rowid();
                            """;
                        AddFileParameters(insertFile, 0, normalizedRel, pathKey, title, month, contentHash, length, writeTimeUtcTicks, indexedRevision, indexedText);
                        fileId = (long)(await insertFile.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
                    }

                    if (resolvedOldFileId > 0 && resolvedOldFileId != fileId)
                    {
                        await using var delOld = _connection.CreateCommand();
                        delOld.Transaction = tx;
                        delOld.CommandText = "DELETE FROM files WHERE id = $oldId;";
                        delOld.Parameters.AddWithValue("$oldId", resolvedOldFileId);
                        await delOld.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }

                    await using (var delChunks = _connection.CreateCommand())
                    {
                        delChunks.Transaction = tx;
                        delChunks.CommandText = "DELETE FROM chunks WHERE file_id = $fid;";
                        delChunks.Parameters.AddWithValue("$fid", fileId);
                        await delChunks.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    }

                    for (int i = 0; i < chunks.Count; i++)
                    {
                        IndexedChunkWrite c = chunks[i];
                        await using var insertChunk = _connection.CreateCommand();
                        insertChunk.Transaction = tx;
                        insertChunk.CommandText = """
                            INSERT INTO chunks (file_id, ordinal, start_offset, end_offset, content_text, content_hash, heading_path, embedding)
                            VALUES ($fid, $ord, $start, $end, $body, $hash, $heading, $emb);
                            SELECT last_insert_rowid();
                            """;
                        insertChunk.Parameters.AddWithValue("$fid", fileId);
                        insertChunk.Parameters.AddWithValue("$ord", i);
                        insertChunk.Parameters.AddWithValue("$start", c.StartOffset);
                        insertChunk.Parameters.AddWithValue("$end", c.EndOffset);
                        insertChunk.Parameters.AddWithValue("$body", indexedText.Substring(c.StartOffset, c.EndOffset - c.StartOffset));
                        insertChunk.Parameters.AddWithValue("$hash", c.ContentHash);
                        insertChunk.Parameters.AddWithValue("$heading", c.HeadingPath);
                        insertChunk.Parameters.AddWithValue("$emb", VectorToBytes(c.Embedding));
                        chunkIds[i] = (long)(await insertChunk.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
                    }

                    if (BeforeCommitForTests != null)
                    {
                        await BeforeCommitForTests(cancellationToken).ConfigureAwait(false);
                    }

                    tx.Commit();
                }
                catch
                {
                    try
                    {
                        tx.Rollback();
                    }
                    catch
                    {
                    }

                    throw;
                }
            }

            var newFile = new IndexedFileSnapshot(
                fileId, normalizedRel, pathKey, title, month, contentHash, length, writeTimeUtcTicks, indexedRevision, indexedText);

            var updatedFiles = new List<IndexedFileSnapshot>();
            var keptOldChunks = new List<IndexedChunkSnapshot>();
            var removedFileIds = new HashSet<long> { fileId };
            if (resolvedOldFileId > 0)
            {
                removedFileIds.Add(resolvedOldFileId);
            }

            IndexSnapshot prev = _snapshot;
            foreach (IndexedFileSnapshot f in prev.Files)
            {
                if (f.FileId != fileId && (resolvedOldFileId <= 0 || f.FileId != resolvedOldFileId)
                    && !string.Equals(f.PathKey, pathKey, StringComparison.Ordinal)
                    && (oldPathKey == null || !string.Equals(f.PathKey, oldPathKey, StringComparison.Ordinal)))
                {
                    updatedFiles.Add(f);
                }
            }

            updatedFiles.Add(newFile);
            updatedFiles.Sort((a, b) => a.FileId.CompareTo(b.FileId));

            foreach (IndexedChunkSnapshot c in prev.Chunks)
            {
                if (!removedFileIds.Contains(c.FileId))
                {
                    keptOldChunks.Add(c);
                }
            }

            int totalNewCount = keptOldChunks.Count + chunks.Count;
            var newVectors = new float[totalNewCount * SearchConstants.EmbeddingDimension];
            var newChunks = new List<IndexedChunkSnapshot>(totalNewCount);
            int dstVectorOffset = 0;

            foreach (IndexedChunkSnapshot oldChunk in keptOldChunks)
            {
                ReadOnlySpan<float> vec = prev.MutableVectorStorage.AsSpan(oldChunk.VectorOffset, SearchConstants.EmbeddingDimension);
                vec.CopyTo(newVectors.AsSpan(dstVectorOffset, SearchConstants.EmbeddingDimension));
                newChunks.Add(oldChunk with { VectorOffset = dstVectorOffset });
                dstVectorOffset += SearchConstants.EmbeddingDimension;
            }

            for (int i = 0; i < chunks.Count; i++)
            {
                IndexedChunkWrite c = chunks[i];
                c.Embedding.CopyTo(newVectors.AsSpan(dstVectorOffset, SearchConstants.EmbeddingDimension));
                newChunks.Add(new IndexedChunkSnapshot(
                    chunkIds[i], fileId, i, c.StartOffset, c.EndOffset, c.ContentHash, c.HeadingPath, dstVectorOffset));
                dstVectorOffset += SearchConstants.EmbeddingDimension;
            }

            newChunks.Sort((a, b) =>
            {
                int byFile = a.FileId.CompareTo(b.FileId);
                return byFile != 0 ? byFile : a.Ordinal.CompareTo(b.Ordinal);
            });
            var alignedChunks = new List<IndexedChunkSnapshot>(totalNewCount);
            var alignedVectors = new float[totalNewCount * SearchConstants.EmbeddingDimension];
            for (int i = 0; i < newChunks.Count; i++)
            {
                IndexedChunkSnapshot c = newChunks[i];
                int oldPos = c.VectorOffset;
                c = c with { VectorOffset = i * SearchConstants.EmbeddingDimension };
                newVectors.AsSpan(oldPos, SearchConstants.EmbeddingDimension).CopyTo(alignedVectors.AsSpan(i * SearchConstants.EmbeddingDimension, SearchConstants.EmbeddingDimension));
                alignedChunks.Add(c);
            }

            _snapshot = new IndexSnapshot(_nextSnapshotVersion++, updatedFiles, alignedChunks, alignedVectors);
            IncrementalSnapshotAssemblyCount++;
            return fileId;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> DeleteFileByPathAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        return (await DeleteFilesAsync(new[] { relativePath }, cancellationToken).ConfigureAwait(false)) > 0;
    }

    public async Task<int> DeleteFilesAsync(IReadOnlyCollection<string> relativePaths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relativePaths);
        if (relativePaths.Count == 0)
        {
            return 0;
        }

        var keys = new HashSet<string>(relativePaths.Select(ComputePathKey), StringComparer.Ordinal);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnectionOpen();
            int deletedRows;
            using (var tx = _connection!.BeginTransaction())
            {
                int totalChanges = 0;
                foreach (string key in keys)
                {
                    await using var del = _connection.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM files WHERE path_key = $key;";
                    del.Parameters.AddWithValue("$key", key);
                    totalChanges += await del.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                if (BeforeCommitForTests != null)
                {
                    await BeforeCommitForTests(cancellationToken).ConfigureAwait(false);
                }

                tx.Commit();
                deletedRows = totalChanges;
            }

            if (deletedRows > 0)
            {
                RemoveFromSnapshot(keys);
            }

            return deletedRows;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ReloadSnapshotFromDatabaseAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnectionOpen();
            _snapshot = await LoadSnapshotFromDatabaseCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void RemoveFromSnapshot(HashSet<string> removedKeys)
    {
        IndexSnapshot prev = _snapshot;
        var keptFiles = new List<IndexedFileSnapshot>();
        var removedFileIds = new HashSet<long>();
        foreach (IndexedFileSnapshot f in prev.Files)
        {
            if (removedKeys.Contains(f.PathKey))
            {
                removedFileIds.Add(f.FileId);
            }
            else
            {
                keptFiles.Add(f);
            }
        }

        var keptChunks = prev.Chunks.Where(c => !removedFileIds.Contains(c.FileId)).ToList();
        var vectors = new float[keptChunks.Count * SearchConstants.EmbeddingDimension];
        var aligned = new List<IndexedChunkSnapshot>(keptChunks.Count);
        for (int i = 0; i < keptChunks.Count; i++)
        {
            IndexedChunkSnapshot c = keptChunks[i];
            int srcOffset = c.VectorOffset;
            prev.MutableVectorStorage.AsSpan(srcOffset, SearchConstants.EmbeddingDimension)
                .CopyTo(vectors.AsSpan(i * SearchConstants.EmbeddingDimension, SearchConstants.EmbeddingDimension));
            aligned.Add(c with { VectorOffset = i * SearchConstants.EmbeddingDimension });
        }

        _snapshot = new IndexSnapshot(_nextSnapshotVersion++, keptFiles, aligned, vectors);
        IncrementalSnapshotAssemblyCount++;
    }

    private async Task<IndexSnapshot> LoadSnapshotFromDatabaseCoreAsync(CancellationToken cancellationToken)
    {
        var files = new Dictionary<long, IndexedFileSnapshot>();
        var validPaths = new HashSet<string>(StringComparer.Ordinal);

        await using (var fileCmd = _connection!.CreateCommand())
        {
            fileCmd.CommandText = "SELECT id, relative_path, path_key, title, month, content_hash, length, write_time_utc_ticks, indexed_revision, indexed_text FROM files ORDER BY id;";
            await using var reader = await fileCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                IndexedFileRecord rec = ReadFileRecord(reader);
                if (!IsIndexableRelativePath(rec.RelativePath))
                {
                    continue;
                }

                var snapFile = new IndexedFileSnapshot(
                    rec.Id, rec.RelativePath, rec.PathKey, rec.Title, rec.Month, rec.ContentHash,
                    rec.Length, rec.WriteTimeUtcTicks, rec.IndexedRevision, rec.IndexedText);
                files[rec.Id] = snapFile;
                validPaths.Add(rec.PathKey);
            }
        }

        var chunks = new List<IndexedChunkSnapshot>();
        var vectorList = new List<float>();
        await using (var chunkCmd = _connection!.CreateCommand())
        {
            chunkCmd.CommandText = "SELECT id, file_id, ordinal, start_offset, end_offset, content_hash, heading_path, embedding FROM chunks ORDER BY file_id, ordinal;";
            await using var reader = await chunkCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long fileId = reader.GetInt64(1);
                if (!files.ContainsKey(fileId))
                {
                    continue;
                }

                byte[] blob = reader.GetFieldValue<byte[]>(7);
                DatabaseBlobReadCount++;
                DatabaseBlobReadBytes += blob.Length;
                float[] vector = BytesToVector(blob);
                vectorList.AddRange(vector);
                chunks.Add(new IndexedChunkSnapshot(
                    reader.GetInt64(0), fileId, reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4),
                    reader.GetString(5), reader.GetString(6), (chunks.Count) * SearchConstants.EmbeddingDimension));
            }
        }

        FullSnapshotLoadCount++;
        return new IndexSnapshot(_nextSnapshotVersion++, files.Values.OrderBy(f => f.FileId).ToList(), chunks, vectorList.ToArray());
    }

    private static async Task<long?> QueryFileIdCoreAsync(string pathKey, SqliteTransaction tx, CancellationToken ct)
    {
        await using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT id FROM files WHERE path_key = $key;";
        cmd.Parameters.AddWithValue("$key", pathKey);
        object? result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is long id ? id : null;
    }

    private async Task<IndexedFileRecord?> QuerySingleFileCoreAsync(
        string whereClause,
        Action<SqliteCommand> addParams,
        CancellationToken ct)
    {
        await using var cmd = _connection!.CreateCommand();
        cmd.CommandText = $"SELECT id, relative_path, path_key, title, month, content_hash, length, write_time_utc_ticks, indexed_revision, indexed_text FROM files {whereClause};";
        addParams(cmd);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadFileRecord(reader) : null;
    }

    private static IndexedFileRecord ReadFileRecord(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetInt64(6),
        reader.GetInt64(7),
        reader.GetInt64(8),
        reader.GetString(9));

    private static void AddFileParameters(
        SqliteCommand cmd, long id, string rel, string pk, string title, string month, string hash,
        long length, long writeTicks, long rev, string text)
    {
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$rel", rel);
        cmd.Parameters.AddWithValue("$pk", pk);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$month", month);
        cmd.Parameters.AddWithValue("$hash", hash);
        cmd.Parameters.AddWithValue("$len", length);
        cmd.Parameters.AddWithValue("$wt", writeTicks);
        cmd.Parameters.AddWithValue("$rev", rev);
        cmd.Parameters.AddWithValue("$text", text);
    }

    private static byte[] VectorToBytes(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] BytesToVector(byte[] blob)
    {
        if (blob.Length != SearchConstants.EmbeddingBlobBytes)
        {
            throw new InvalidDataException($"向量 BLOB 长度必须为 {SearchConstants.EmbeddingBlobBytes} 字节，实际 {blob.Length}。");
        }

        var vector = new float[SearchConstants.EmbeddingDimension];
        Buffer.BlockCopy(blob, 0, vector, 0, blob.Length);
        return vector;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gate.Wait();
        try
        {
            _connection?.Close();
            _connection?.Dispose();
            _connection = null;
        }
        finally
        {
            _gate.Release();
            _gate.Dispose();
        }

        _logger?.Log(AppLogLevel.Info, "SQLite 索引存储已关闭");
    }
}
