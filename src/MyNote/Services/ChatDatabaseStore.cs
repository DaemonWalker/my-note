using System.Text.Json;
using Microsoft.Data.Sqlite;
using MyNote.Infrastructure;
using MyNote.Models;

namespace MyNote.Services;

public sealed class ChatDatabaseStore : IDisposable
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly IAppLogger? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _initSync = new();
    private Task? _initTask;
    private SqliteConnection? _connection;
    private bool _disposed;

    public ChatDatabaseStore(string databasePath, IAppLogger? logger = null)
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

    public ChatDatabaseStore(AppPaths paths, IAppLogger? logger = null)
        : this(paths.ChatDatabaseFile, logger)
    {
    }

    public string DatabasePath => _databasePath;

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_initSync)
        {
            _initTask ??= InitializeCoreAsync(cancellationToken);
        }

        return _initTask;
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? dir = Path.GetDirectoryName(_databasePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            EnsureConnectionOpen();
            await using (var pragma = _connection!.CreateCommand())
            {
                pragma.CommandText = """
                    PRAGMA journal_mode=WAL;
                    PRAGMA synchronous=NORMAL;
                    PRAGMA foreign_keys=ON;
                    PRAGMA busy_timeout=10000;
                    """;
                await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var schema = _connection.CreateCommand())
            {
                schema.CommandText = SchemaSql;
                await schema.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var version = _connection.CreateCommand())
            {
                version.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
                await version.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            lock (_initSync)
            {
                _initTask = null;
            }

            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ChatSessionData> LoadSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnectionOpen();
            var session = new ChatSessionData { SessionId = sessionId, ReferenceNotesEnabled = true };

            await using (var cmd = _connection!.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT reference_notes_enabled, initial_knowledge_text, initial_prompt,
                           source_note_relative_path, source_start_offset, source_end_offset, source_text_snapshot,
                           original_references_json, accumulated_references_json
                    FROM chat_sessions WHERE id = @id;
                    """;
                cmd.Parameters.AddWithValue("@id", sessionId);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    session.ReferenceNotesEnabled = reader.GetInt32(0) != 0;
                    session.InitialKnowledgeText = reader.GetString(1);
                    session.InitialPrompt = reader.GetString(2);
                    session.SourceNoteRelativePath = reader.IsDBNull(3) ? null : reader.GetString(3);
                    session.SourceStartOffset = reader.IsDBNull(4) ? null : reader.GetInt32(4);
                    session.SourceEndOffset = reader.IsDBNull(5) ? null : reader.GetInt32(5);
                    session.SourceTextSnapshot = reader.IsDBNull(6) ? null : reader.GetString(6);
                    session.OriginalReferences = DeserializeRefs(reader.GetString(7));
                    session.AccumulatedReferences = DeserializeRefs(reader.GetString(8));
                }
            }

            await using (var msgCmd = _connection.CreateCommand())
            {
                msgCmd.CommandText = """
                    SELECT id, role, content, quoted_text, has_source_selection,
                           source_note_relative_path, source_start_offset, source_end_offset, source_text_snapshot,
                           sequence, created_at, is_stopped, references_json, added_reference_ids_json
                    FROM chat_messages WHERE session_id = @sid ORDER BY sequence ASC;
                    """;
                msgCmd.Parameters.AddWithValue("@sid", sessionId);
                await using var reader = await msgCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    session.Messages.Add(new ChatMessageData
                    {
                        Id = reader.GetString(0),
                        SessionId = sessionId,
                        Role = reader.GetString(1),
                        Content = reader.GetString(2),
                        QuotedText = reader.IsDBNull(3) ? null : reader.GetString(3),
                        HasSourceSelection = reader.GetInt32(4) != 0,
                        SourceNoteRelativePath = reader.IsDBNull(5) ? null : reader.GetString(5),
                        SourceStartOffset = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                        SourceEndOffset = reader.IsDBNull(7) ? null : reader.GetInt32(7),
                        SourceTextSnapshot = reader.IsDBNull(8) ? null : reader.GetString(8),
                        Sequence = reader.GetInt64(9),
                        CreatedAt = DateTimeOffset.Parse(reader.GetString(10), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind),
                        IsStopped = reader.GetInt32(11) != 0,
                        References = DeserializeRefs(reader.GetString(12)),
                        AddedReferenceIds = JsonSerializer.Deserialize<List<string>>(reader.GetString(13), JsonOptions) ?? new List<string>()
                    });
                }
            }

            return session;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveSessionAsync(ChatSessionData session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(session.SessionId);
        ChatSessionData snapshot = session.Clone();
        await InitializeAsync(CancellationToken.None).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnectionOpen();
            using (var tx = _connection!.BeginTransaction())
            {
                await using (var up = _connection.CreateCommand())
                {
                    up.Transaction = tx;
                    up.CommandText = """
                        INSERT INTO chat_sessions(
                            id, updated_at, reference_notes_enabled, initial_knowledge_text, initial_prompt,
                            source_note_relative_path, source_start_offset, source_end_offset, source_text_snapshot,
                            original_references_json, accumulated_references_json)
                        VALUES(
                            @id, @updated, @refEnabled, @knowledge, @initialPrompt,
                            @srcRel, @srcStart, @srcEnd, @srcSnap,
                            @origRefs, @accRefs)
                        ON CONFLICT(id) DO UPDATE SET
                            updated_at = excluded.updated_at,
                            reference_notes_enabled = excluded.reference_notes_enabled,
                            initial_knowledge_text = excluded.initial_knowledge_text,
                            initial_prompt = excluded.initial_prompt,
                            source_note_relative_path = excluded.source_note_relative_path,
                            source_start_offset = excluded.source_start_offset,
                            source_end_offset = excluded.source_end_offset,
                            source_text_snapshot = excluded.source_text_snapshot,
                            original_references_json = excluded.original_references_json,
                            accumulated_references_json = excluded.accumulated_references_json;
                        """;
                    up.Parameters.AddWithValue("@id", snapshot.SessionId);
                    up.Parameters.AddWithValue("@updated", DateTimeOffset.UtcNow.ToString("O"));
                    up.Parameters.AddWithValue("@refEnabled", snapshot.ReferenceNotesEnabled ? 1 : 0);
                    up.Parameters.AddWithValue("@knowledge", snapshot.InitialKnowledgeText ?? string.Empty);
                    up.Parameters.AddWithValue("@initialPrompt", snapshot.InitialPrompt ?? string.Empty);
                    up.Parameters.AddWithValue("@srcRel", (object?)snapshot.SourceNoteRelativePath ?? DBNull.Value);
                    up.Parameters.AddWithValue("@srcStart", (object?)snapshot.SourceStartOffset ?? DBNull.Value);
                    up.Parameters.AddWithValue("@srcEnd", (object?)snapshot.SourceEndOffset ?? DBNull.Value);
                    up.Parameters.AddWithValue("@srcSnap", (object?)snapshot.SourceTextSnapshot ?? DBNull.Value);
                    up.Parameters.AddWithValue("@origRefs", JsonSerializer.Serialize(snapshot.OriginalReferences, JsonOptions));
                    up.Parameters.AddWithValue("@accRefs", JsonSerializer.Serialize(snapshot.AccumulatedReferences, JsonOptions));
                    await up.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var del = _connection.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM chat_messages WHERE session_id = @sid;";
                    del.Parameters.AddWithValue("@sid", snapshot.SessionId);
                    await del.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                foreach (ChatMessageData msg in snapshot.Messages.OrderBy(m => m.Sequence))
                {
                    await using var ins = _connection.CreateCommand();
                    ins.Transaction = tx;
                    ins.CommandText = """
                        INSERT INTO chat_messages(
                            id, session_id, role, content, quoted_text, has_source_selection,
                            source_note_relative_path, source_start_offset, source_end_offset, source_text_snapshot,
                            sequence, created_at, is_stopped, references_json, added_reference_ids_json)
                        VALUES(
                            @id, @sid, @role, @content, @quoted, @hasSrc,
                            @srcRel, @srcStart, @srcEnd, @srcSnap,
                            @seq, @created, @stopped, @refs, @addedIds);
                        """;
                    ins.Parameters.AddWithValue("@id", msg.Id);
                    ins.Parameters.AddWithValue("@sid", snapshot.SessionId);
                    ins.Parameters.AddWithValue("@role", msg.Role);
                    ins.Parameters.AddWithValue("@content", msg.Content ?? string.Empty);
                    ins.Parameters.AddWithValue("@quoted", (object?)msg.QuotedText ?? DBNull.Value);
                    ins.Parameters.AddWithValue("@hasSrc", msg.HasSourceSelection ? 1 : 0);
                    ins.Parameters.AddWithValue("@srcRel", (object?)msg.SourceNoteRelativePath ?? DBNull.Value);
                    ins.Parameters.AddWithValue("@srcStart", (object?)msg.SourceStartOffset ?? DBNull.Value);
                    ins.Parameters.AddWithValue("@srcEnd", (object?)msg.SourceEndOffset ?? DBNull.Value);
                    ins.Parameters.AddWithValue("@srcSnap", (object?)msg.SourceTextSnapshot ?? DBNull.Value);
                    ins.Parameters.AddWithValue("@seq", msg.Sequence);
                    ins.Parameters.AddWithValue("@created", msg.CreatedAt.ToString("O"));
                    ins.Parameters.AddWithValue("@stopped", msg.IsStopped ? 1 : 0);
                    ins.Parameters.AddWithValue("@refs", JsonSerializer.Serialize(msg.References, JsonOptions));
                    ins.Parameters.AddWithValue("@addedIds", JsonSerializer.Serialize(msg.AddedReferenceIds, JsonOptions));
                    await ins.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                tx.Commit();
            }

            _logger?.Log(AppLogLevel.Info, $"聊天会话已事务落库：session={snapshot.SessionId}，消息数={snapshot.Messages.Count}。");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<ChatSessionSummary>> ListSessionsByPrefixAsync(
        string idPrefix,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idPrefix);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnectionOpen();
            var summaries = new List<ChatSessionSummary>();
            await using (var cmd = _connection!.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT s.id, s.updated_at, s.source_note_relative_path,
                           (SELECT COUNT(*) FROM chat_messages m WHERE m.session_id = s.id) AS msg_count,
                           (SELECT CASE WHEN COALESCE(m.content, '') <> '' THEN m.content ELSE COALESCE(m.quoted_text, '') END
                            FROM chat_messages m WHERE m.session_id = s.id AND m.role = 'user'
                            ORDER BY m.sequence ASC LIMIT 1) AS preview
                    FROM chat_sessions s
                    WHERE s.id LIKE @pattern
                      AND EXISTS (SELECT 1 FROM chat_messages m WHERE m.session_id = s.id);
                    """;
                cmd.Parameters.AddWithValue("@pattern", idPrefix + "%");
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    DateTimeOffset updatedAt = DateTimeOffset.Parse(
                        reader.GetString(1),
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind);
                    string preview = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
                    summaries.Add(new ChatSessionSummary(
                        reader.GetString(0),
                        updatedAt,
                        reader.GetInt32(3),
                        preview,
                        reader.IsDBNull(2) ? null : reader.GetString(2)));
                }
            }

            return summaries.OrderByDescending(s => s.UpdatedAt).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureConnectionOpen();
            using (var tx = _connection!.BeginTransaction())
            {
                await using (var delMsg = _connection.CreateCommand())
                {
                    delMsg.Transaction = tx;
                    delMsg.CommandText = "DELETE FROM chat_messages WHERE session_id = @id;";
                    delMsg.Parameters.AddWithValue("@id", sessionId);
                    await delMsg.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var delSession = _connection.CreateCommand())
                {
                    delSession.Transaction = tx;
                    delSession.CommandText = "DELETE FROM chat_sessions WHERE id = @id;";
                    delSession.Parameters.AddWithValue("@id", sessionId);
                    await delSession.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                tx.Commit();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static List<ReferenceSnapshot> DeserializeRefs(string json)
        => JsonSerializer.Deserialize<List<ReferenceSnapshot>>(json, JsonOptions) ?? new List<ReferenceSnapshot>();

    private void EnsureConnectionOpen()
    {
        if (_connection != null)
        {
            return;
        }

        _connection = new SqliteConnection(_connectionString);
        _connection.Open();
        using var pragma = _connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=10000;";
        pragma.ExecuteNonQuery();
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
    }

    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS chat_sessions (
            id TEXT PRIMARY KEY,
            updated_at TEXT NOT NULL,
            reference_notes_enabled INTEGER NOT NULL DEFAULT 1,
            initial_knowledge_text TEXT NOT NULL DEFAULT '',
            initial_prompt TEXT NOT NULL DEFAULT '',
            source_note_relative_path TEXT NULL,
            source_start_offset INTEGER NULL,
            source_end_offset INTEGER NULL,
            source_text_snapshot TEXT NULL,
            original_references_json TEXT NOT NULL DEFAULT '[]',
            accumulated_references_json TEXT NOT NULL DEFAULT '[]'
        );

        CREATE TABLE IF NOT EXISTS chat_messages (
            id TEXT PRIMARY KEY,
            session_id TEXT NOT NULL REFERENCES chat_sessions(id) ON DELETE CASCADE,
            role TEXT NOT NULL CHECK(role IN ('user', 'assistant')),
            content TEXT NOT NULL,
            quoted_text TEXT NULL,
            has_source_selection INTEGER NOT NULL DEFAULT 0,
            source_note_relative_path TEXT NULL,
            source_start_offset INTEGER NULL,
            source_end_offset INTEGER NULL,
            source_text_snapshot TEXT NULL,
            sequence INTEGER NOT NULL,
            created_at TEXT NOT NULL,
            is_stopped INTEGER NOT NULL DEFAULT 0,
            references_json TEXT NOT NULL DEFAULT '[]',
            added_reference_ids_json TEXT NOT NULL DEFAULT '[]',
            UNIQUE(session_id, sequence)
        );

        CREATE INDEX IF NOT EXISTS ix_chat_messages_session_sequence
            ON chat_messages(session_id, sequence);
        """;
}
