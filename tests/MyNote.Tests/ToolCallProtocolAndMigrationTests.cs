using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using MyNote.Models;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class ToolCallProtocolAndMigrationTests
{
    [Fact]
    public void Sanitizer_FillsMissing_RemovesOrphans_ReordersAdjacent_AndNormalizesDuplicateIds()
    {
        var messages = new List<ChatMessage>
        {
            new("user", "hi"),
            new(ChatRoles.Tool, "{\"orphan\":1}", ToolCallId: "orphan-top"),
            new("assistant", "", new List<ToolCallInfo>
            {
                new() { Id = "b", Function = new ToolCallFunction { Name = "apply_edit", Arguments = "{}" } },
                new() { Id = "a", Function = new ToolCallFunction { Name = "ask_user", Arguments = "{}" } },
                new() { Id = "", Function = new ToolCallFunction { Name = "ask_user", Arguments = "{}" } }
            }),
            new(ChatRoles.Tool, "result-a", ToolCallId: "a"),
            new(ChatRoles.Tool, "result-b", ToolCallId: "b"),
            new(ChatRoles.Tool, "dup-a", ToolCallId: "a"),
            new(ChatRoles.Tool, "orphan-end", ToolCallId: "nobody"),
            new("user", "next")
        };

        List<ChatMessage> clean = ToolCallHistorySanitizer.Sanitize(messages);

        Assert.Equal("user", clean[0].Role);
        Assert.Equal("assistant", clean[1].Role);
        Assert.Equal(3, clean[1].ToolCalls!.Count);
        Assert.All(clean[1].ToolCalls!, c => Assert.False(string.IsNullOrWhiteSpace(c.Id)));
        Assert.Equal(3, clean[1].ToolCalls!.Select(c => c.Id).Distinct().Count());
        Assert.True(string.IsNullOrWhiteSpace(clean[1].Content));

        var tail = clean.Skip(2).ToList();
        Assert.Equal(new[] { "tool", "tool", "tool", "user" }, tail.Select(m => m.Role).ToArray());
        Assert.Equal(clean[1].ToolCalls![0].Id, tail[0].ToolCallId);
        Assert.Equal("result-b", tail[0].Content);
        Assert.Equal(clean[1].ToolCalls![1].Id, tail[1].ToolCallId);
        Assert.Equal("result-a", tail[1].Content);
        Assert.Equal(clean[1].ToolCalls![2].Id, tail[2].ToolCallId);
        Assert.Contains("cancelled", tail[2].Content);
        Assert.Equal("next", tail[3].Content);

        List<ChatMessage> cleanAgain = ToolCallHistorySanitizer.Sanitize(clean);
        Assert.Equal(clean.Select(m => m.ToolCallId ?? m.Role), cleanAgain.Select(m => m.ToolCallId ?? m.Role));
        Assert.Equal(clean[1].ToolCalls!.Select(c => c.Id).ToArray(), cleanAgain[1].ToolCalls!.Select(c => c.Id).ToArray());
    }

    [Fact]
    public void Sanitizer_DuplicateInputIds_MatchToolRepliesDeterministically()
    {
        var messages = new List<ChatMessage>
        {
            new("assistant", null!, new List<ToolCallInfo>
            {
                new() { Id = "dup", Function = new ToolCallFunction { Name = "ask_user", Arguments = "{\"a\":1}" } },
                new() { Id = "dup", Function = new ToolCallFunction { Name = "ask_user", Arguments = "{\"a\":2}" } }
            }),
            new(ChatRoles.Tool, "first", ToolCallId: "dup"),
            new(ChatRoles.Tool, "second", ToolCallId: "dup")
        };

        List<ChatMessage> clean = ToolCallHistorySanitizer.Sanitize(messages);
        Assert.Equal(3, clean.Count);
        string id0 = clean[0].ToolCalls![0].Id;
        string id1 = clean[0].ToolCalls![1].Id;
        Assert.NotEqual(id0, id1);
        Assert.Equal(id0, clean[1].ToolCallId);
        Assert.Equal("first", clean[1].Content);
        Assert.Equal(id1, clean[2].ToolCallId);
        Assert.Equal("second", clean[2].Content);
    }

    [Fact]
    public void PairedTruncation_RemovesIncompleteTailToolBlock_AndKeepsCompletePairs()
    {
        var list = new List<ChatMessageData>
        {
            new() { Sequence = 1, Role = ChatRoles.User, Content = "u1" },
            new() { Sequence = 2, Role = ChatRoles.Assistant, ToolCalls = new List<ToolCallInfo> { new() { Id = "t1" } } },
            new() { Sequence = 3, Role = ChatRoles.Tool, ToolCallId = "t1", Content = "{}" },
            new() { Sequence = 4, Role = ChatRoles.User, Content = "u2" },
            new() { Sequence = 5, Role = ChatRoles.Assistant, ToolCalls = new List<ToolCallInfo> { new() { Id = "t2" } } }
        };

        List<ChatMessageData> kept = ToolCallHistorySanitizer.TruncateSessionAfterSequencePreservingPairs(list, 4);
        Assert.Equal(4, kept.Count);

        List<ChatMessageData> cutEarlier = ToolCallHistorySanitizer.TruncateSessionAfterSequencePreservingPairs(list, 5);
        Assert.Equal(4, cutEarlier.Count); // incomplete tail assistant seq=5 removed
        Assert.Equal("u2", cutEarlier[^1].Content);
    }

    [Fact]
    public async Task SqliteV2ToV3Migration_PreservesQaExpansionAndHistory_AllowsToolRole_EnforcesUniqueAndFk()
    {
        string root = Path.Combine(Path.GetTempPath(), "mynote-v2-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string dbPath = Path.Combine(root, "chat.db");
        try
        {
            await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA foreign_keys=ON;
                    PRAGMA user_version=2;
                    CREATE TABLE chat_sessions (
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
                        accumulated_references_json TEXT NOT NULL DEFAULT '[]',
                        expansion_mode TEXT NOT NULL DEFAULT 'auto'
                    );
                    CREATE TABLE chat_messages (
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
                    CREATE INDEX ix_chat_messages_session_sequence ON chat_messages(session_id, sequence);
                    INSERT INTO chat_sessions(id, updated_at, expansion_mode) VALUES
                        ('qa', '2026-12-01T00:00:00Z', 'auto'),
                        ('expansion', '2026-12-01T00:00:00Z', 'excerpt'),
                        ('expansion-history:h1', '2026-12-01T00:00:00Z', 'insight');
                    INSERT INTO chat_messages(id, session_id, role, content, sequence, created_at) VALUES
                        ('q1', 'qa', 'user', '问答问题', 1, '2026-12-01T00:00:00Z'),
                        ('q2', 'qa', 'assistant', '问答回复', 2, '2026-12-01T00:00:00Z'),
                        ('e1', 'expansion', 'user', '扩写原文', 1, '2026-12-01T00:00:00Z'),
                        ('e2', 'expansion', 'assistant', '扩写回复', 2, '2026-12-01T00:00:00Z'),
                        ('h1', 'expansion-history:h1', 'user', '历史问题', 1, '2026-12-01T00:00:00Z'),
                        ('h2', 'expansion-history:h1', 'assistant', '历史回复', 2, '2026-12-01T00:00:00Z');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            using (var store = new ChatDatabaseStore(dbPath))
            {
                ChatSessionData qa = await store.LoadSessionAsync("qa");
                ChatSessionData exp = await store.LoadSessionAsync("expansion");
                ChatSessionData hist = await store.LoadSessionAsync("expansion-history:h1");
                Assert.Equal(2, qa.Messages.Count);
                Assert.Equal(2, exp.Messages.Count);
                Assert.Equal(2, hist.Messages.Count);
                Assert.Equal(ExpansionModes.Excerpt, exp.ExpansionMode);
                Assert.Equal(ExpansionModes.Insight, hist.ExpansionMode);

                exp.Messages.Add(new ChatMessageData
                {
                    SessionId = exp.SessionId,
                    Sequence = 3,
                    Role = ChatRoles.Assistant,
                    Content = "",
                    ToolCalls = new List<ToolCallInfo>
                    {
                        new() { Id = "tc1", Function = new ToolCallFunction { Name = "apply_edit", Arguments = "{\"summary\":\"s\",\"edits\":[]}" } }
                    }
                });
                exp.Messages.Add(new ChatMessageData
                {
                    SessionId = exp.SessionId,
                    Sequence = 4,
                    Role = ChatRoles.Tool,
                    ToolCallId = "tc1",
                    Content = "{\"success\":true}",
                    ToolReceiptJson = "{\"Summary\":\"回执摘要\",\"Items\":[]}"
                });
                await store.SaveSessionAsync(exp);

                // 归档更新同样携带新字段
                ChatSessionData archiveClone = exp.Clone();
                archiveClone.SessionId = "expansion-history:h2";
                foreach (ChatMessageData m in archiveClone.Messages)
                {
                    m.Id = Guid.NewGuid().ToString("N");
                    m.SessionId = archiveClone.SessionId;
                }
                await store.SaveSessionAsync(archiveClone);
            }

            using (var store2 = new ChatDatabaseStore(dbPath))
            {
                ChatSessionData loaded = await store2.LoadSessionAsync("expansion");
                Assert.Equal(4, loaded.Messages.Count);
                Assert.Equal(ExpansionModes.Excerpt, loaded.ExpansionMode);
                ChatMessageData tool = loaded.Messages[3];
                Assert.Equal(ChatRoles.Tool, tool.Role);
                Assert.Equal("tc1", tool.ToolCallId);
                Assert.Equal("{\"success\":true}", tool.Content);
                Assert.Contains("回执摘要", tool.ToolReceiptJson);
                Assert.Equal("apply_edit", loaded.Messages[2].ToolCalls[0].Function.Name);

                ChatSessionData archived = await store2.LoadSessionAsync("expansion-history:h2");
                Assert.Equal(4, archived.Messages.Count);
                Assert.Equal("tc1", archived.Messages[3].ToolCallId);
                Assert.NotEqual(loaded.Messages[3].Id, archived.Messages[3].Id);

                // UNIQUE(session_id, sequence) 与外键约束
                await Assert.ThrowsAsync<SqliteException>(async () =>
                {
                    var s = loaded.Clone();
                    s.Messages[0].Sequence = s.Messages[1].Sequence;
                    await store2.SaveSessionAsync(s);
                });

                using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
                {
                    await conn.OpenAsync();
                    await using (var pragma = conn.CreateCommand())
                    {
                        pragma.CommandText = "PRAGMA foreign_keys=ON;";
                        await pragma.ExecuteNonQueryAsync();
                    }

                    await using (var version = conn.CreateCommand())
                    {
                        version.CommandText = "PRAGMA user_version;";
                        Assert.Equal(3L, (long)(await version.ExecuteScalarAsync())!);
                    }

                    await using (var check = conn.CreateCommand())
                    {
                        check.CommandText = "PRAGMA foreign_key_check;";
                        await using var reader = await check.ExecuteReaderAsync();
                        Assert.False(await reader.ReadAsync());
                    }

                    await using (var fk = conn.CreateCommand())
                    {
                        fk.CommandText = "INSERT INTO chat_messages(id, session_id, role, content, sequence, created_at) VALUES('bad', 'missing-session', 'tool', '{}', 1, '2026-12-01');";
                        await Assert.ThrowsAsync<SqliteException>(async () => await fk.ExecuteNonQueryAsync());
                    }

                    await using (var del = conn.CreateCommand())
                    {
                        del.CommandText = "DELETE FROM chat_sessions WHERE id='qa';";
                        await del.ExecuteNonQueryAsync();
                    }

                    await using (var left = conn.CreateCommand())
                    {
                        left.CommandText = "SELECT COUNT(*) FROM chat_messages WHERE session_id='qa';";
                        Assert.Equal(0L, (long)(await left.ExecuteScalarAsync())!);
                    }
                }
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [Fact]
    public async Task ChatClient_SseParallelToolCalls_SplitFragments_AndStopFinishReason_UsageAndNoExtraParams()
    {
        await using var server = new LoopbackChatServer();
        string args0 = "{\"summary\":\"改\",\"edits\":[{\"mode\":\"replace\",\"anchor\":\"甲\\\"乙\",\"content\":\"新\\\\行\"}]}";
        string args1 = "{\"questions\":[{\"id\":\"q\",\"question\":\"选？\",\"selectionMode\":\"single\",\"options\":[]}]}";
        string chunk1 = "data: {\"choices\":[{\"delta\":{\"content\":\"先说一句。\",\"tool_calls\":[{\"index\":0,\"id\":\"call_0\",\"type\":\"function\",\"function\":{\"name\":\"apply_edit\",\"arguments\":" + JsonSerializer.Serialize(args0[..17]) + "}},{\"index\":1,\"id\":\"call_1\",\"function\":{\"name\":\"ask_user\",\"arguments\":" + JsonSerializer.Serialize(args1[..12]) + "}}]}}]}\n\n";
        string chunk2 = ": keep-alive\n\ndata: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":" + JsonSerializer.Serialize(args0[17..]) + "}},{\"index\":1,\"function\":{\"arguments\":" + JsonSerializer.Serialize(args1[12..]) + "}}]},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":321,\"completion_tokens\":45}}\n\ndata: [DONE]\n\n";
        byte[] fullSse = Encoding.UTF8.GetBytes(chunk1 + chunk2);

        server.Handler = _ => new RawHttpResponse
        {
            Headers = new List<KeyValuePair<string, string>> { new("Content-Type", "text/event-stream") },
            WriteBodyAsync = async (stream, ct) =>
            {
                for (int i = 0; i < fullSse.Length; i += 7)
                {
                    int n = Math.Min(7, fullSse.Length - i);
                    await stream.WriteAsync(fullSse.AsMemory(i, n), ct);
                    await Task.Delay(5, ct);
                }
            }
        };

        var profile = new ModelProfile { BaseUrl = server.BaseUrl + "/v1", ModelName = "m", StreamEnabled = true, IdleTimeoutSeconds = 10 };
        using var client = new ChatClient();
        var deltas = new List<string>();
        ChatResult result = await client.SendAsync(profile, new[] { new ChatMessage("user", "go") }, deltas.Add, CancellationToken.None, ExpansionToolSchemas.GetTools(true));

        Assert.Equal(ChatCompletionState.Completed, result.CompletionState);
        Assert.Equal("先说一句。", result.Content);
        Assert.Single(deltas);
        Assert.Equal(2, result.ToolCalls.Count);
        Assert.Equal("call_0", result.ToolCalls[0].Id);
        Assert.Equal(args0, result.ToolCalls[0].Function.Arguments);
        Assert.Equal("ask_user", result.ToolCalls[1].Function.Name);
        Assert.Equal(args1, result.ToolCalls[1].Function.Arguments);
        Assert.Equal(321, result.PromptTokens);
        Assert.Equal(45, result.CompletionTokens);
        Assert.Equal("stop", result.FinishReason);

        JsonNode body = JsonNode.Parse(server.Requests.Single().BodyText)!;
        Assert.NotNull(body["tools"]);
        Assert.Equal(2, body["tools"]!.AsArray().Count);
        Assert.Null(body["max_tokens"]);
        Assert.Null(body["stream_options"]);
    }

    [Fact]
    public void Sanitizer_DeduplicatesToolCallIdsAcrossDifferentAssistants()
    {
        var list = new List<ChatMessage>
        {
            new("assistant", "", new List<ToolCallInfo> { new() { Id = "same", Function = new ToolCallFunction { Name = "apply_edit", Arguments = "{\"a\":1}" } } }),
            new("tool", "r1", ToolCallId: "same"),
            new("user", "继续"),
            new("assistant", "", new List<ToolCallInfo> { new() { Id = "same", Function = new ToolCallFunction { Name = "apply_edit", Arguments = "{\"a\":2}" } } }),
            new("tool", "r2", ToolCallId: "same")
        };
        List<ChatMessage> clean = ToolCallHistorySanitizer.Sanitize(list);
        Assert.Equal(5, clean.Count);
        string firstId = clean[0].ToolCalls![0].Id;
        string secondId = clean[3].ToolCalls![0].Id;
        Assert.NotEqual(firstId, secondId);
        Assert.Equal("r1", clean[1].Content);
        Assert.Equal("r2", clean[4].Content);
    }

    [Fact]
    public async Task ChatClient_ToolFragmentsWithHeartbeats_ResetIdleTimeoutAcrossTotalDuration()
    {
        await using var server = new LoopbackChatServer();
        var sb = new StringBuilder();
        for (int i = 0; i < 6; i++)
        {
            string piece = new string('x', 1000);
            sb.Append(": keep-alive\n\ndata: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,")
                .Append(i == 0 ? "\"id\":\"hb_t\"," : "")
                .Append("\"function\":{\"name\":\"apply_edit\",\"arguments\":")
                .Append(JsonSerializer.Serialize(piece))
                .Append("}}]}}]}\n\n");
        }
        string body = sb.ToString();
        server.Handler = _ => new RawHttpResponse
        {
            Headers = new List<KeyValuePair<string, string>> { new("Content-Type", "text/event-stream") },
            WriteBodyAsync = async (stream, ct) =>
            {
                foreach (string line in body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(line + "\n\n");
                    await stream.WriteAsync(bytes, ct);
                    await Task.Delay(250, ct);
                }
                await stream.WriteAsync(Encoding.UTF8.GetBytes("data: [DONE]\n\n"), ct);
            }
        };

        var profile = new ModelProfile { BaseUrl = server.BaseUrl + "/v1", ModelName = "m", StreamEnabled = true, IdleTimeoutSeconds = 1 };
        using var client = new ChatClient();
        ChatResult result = await client.SendAsync(profile, new[] { new ChatMessage("user", "hb-tools") }, null, default, ExpansionToolSchemas.GetTools(true));
        Assert.Single(result.ToolCalls);
        Assert.Equal(6000, result.ToolCalls[0].Function.Arguments.Length);
    }

    [Fact]
    public async Task ChatClient_NonStreamToolCalls_NullContent_SerializationAndExtraJsonOverride()
    {
        await using var server = new LoopbackChatServer();
        server.Handler = _ => RawHttpResponse.Json("""
            {"choices":[{"message":{"role":"assistant","content":null,"tool_calls":[{"id":"n1","type":"function","function":{"name":"apply_edit","arguments":"{\"edits\":[]}"}}]},"finish_reason":"tool_calls"}],"usage":{"prompt_tokens":10,"completion_tokens":12}}
            """);

        var profile = new ModelProfile { BaseUrl = server.BaseUrl + "/v1", ModelName = "m", StreamEnabled = false, IdleTimeoutSeconds = 10 };
        using var client = new ChatClient();
        var msgs = new List<ChatMessage>
        {
            new("assistant", "", new List<ToolCallInfo> { new() { Id = "prev", Function = new ToolCallFunction { Name = "ask_user", Arguments = "{}" } } }),
            new("tool", "{\"ok\":true}", ToolCallId: "prev")
        };
        ChatResult result = await client.SendAsync(profile, msgs, null, default, ExpansionToolSchemas.GetTools(true));
        Assert.Single(result.ToolCalls);
        Assert.Equal("", result.Content);
        Assert.Equal(12, result.CompletionTokens);

        JsonNode sent = JsonNode.Parse(server.Requests.Single().BodyText)!;
        Assert.Null(sent["messages"]![0]!["content"]);
        Assert.Equal("prev", sent["messages"]![1]!["tool_call_id"]!.GetValue<string>());

        profile.ExtraJson = "{\"tools\":[{\"type\":\"function\",\"function\":{\"name\":\"custom_override\",\"parameters\":{}}}],\"stream\":false}";
        server.Handler = _ => RawHttpResponse.Json("{\"choices\":[{\"message\":{\"content\":\"纯文本结果\"}}]}");
        ChatResult overridden = await client.SendAsync(profile, new[] { new ChatMessage("user", "x") }, null, default, ExpansionToolSchemas.GetTools(true));
        Assert.Equal("纯文本结果", overridden.Content);
        Assert.Empty(overridden.ToolCalls);
        JsonNode sent2 = JsonNode.Parse(server.Requests.Last().BodyText)!;
        Assert.False(sent2["stream"]!.GetValue<bool>());
        Assert.Equal("custom_override", sent2["tools"]![0]!["function"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task ChatClient_StreamArgumentsOverflow_ThrowsDedicatedException_AndDoesNotReturnToolCalls()
    {
        await using var server = new LoopbackChatServer();
        var sseBuilder = new StringBuilder();
        for (int i = 0; i < 32; i++)
        {
            string piece = new string('a', 1000);
            string idPart = i == 0 ? "\"id\":\"big\",\"type\":\"function\"," : string.Empty;
            sseBuilder.Append("data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,").Append(idPart)
                .Append("\"function\":{\"name\":\"apply_edit\",\"arguments\":").Append(JsonSerializer.Serialize(piece))
                .Append("}}]}}]}\n\n");
        }
        sseBuilder.Append("data: [DONE]\n\n");
        server.Handler = _ => RawHttpResponse.Sse(sseBuilder.ToString());

        var profile = new ModelProfile { BaseUrl = server.BaseUrl + "/v1", ModelName = "m", StreamEnabled = true, IdleTimeoutSeconds = 10 };
        using var client = new ChatClient();
        ChatClientException ex = await Assert.ThrowsAsync<ChatClientException>(() =>
            client.SendAsync(profile, new[] { new ChatMessage("user", "x") }, null, default, ExpansionToolSchemas.GetTools(true)));
        Assert.True(ex.IsToolArgumentOverflow, $"{ex.Kind}: {ex.Message} inner={ex.InnerException?.GetType().Name}:{ex.InnerException?.Message}");
    }
}
