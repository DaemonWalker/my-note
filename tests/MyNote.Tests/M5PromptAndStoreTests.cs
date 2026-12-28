using Microsoft.Data.Sqlite;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class M5PromptAndStoreTests
{
    private static ChatMessageData User(long seq, string content, string? quoted = null) => new()
    {
        SessionId = ChatSessionIds.Qa,
        Role = ChatRoles.User,
        Sequence = seq,
        Content = content,
        QuotedText = quoted
    };

    private static ChatMessageData Assistant(long seq, string content, bool stopped = false) => new()
    {
        SessionId = ChatSessionIds.Qa,
        Role = ChatRoles.Assistant,
        Sequence = seq,
        Content = content,
        IsStopped = stopped
    };

    [Fact]
    public void RetrievalQuery_UsesLastTwoCompletePairs_SkipsOrphanUserAndIncludesStoppedPartial()
    {
        var msgs = new List<ChatMessageData>
        {
            User(1, "问题1"), Assistant(2, "回答1"),
            User(3, "问题2"), Assistant(4, "已停止部分回答", stopped: true),
            User(5, "非流式取消孤立user"),
            User(6, "问题3"), Assistant(7, "回答3"),
            User(8, "当前问题4")
        };

        string query = ChatPromptBuilder.BuildRetrievalQuery(msgs, msgs[^1]);
        Assert.Equal("问题2\n已停止部分回答\n问题3\n回答3\n当前问题4", query);
        Assert.DoesNotContain("问题1", query);
        Assert.DoesNotContain("非流式取消孤立user", query);

        string currentContent = msgs[^1].Content;
        Assert.Equal("当前问题4", currentContent);
    }

    [Fact]
    public void RetrievalQuery_ExpansionQuotedFirstTurnInRecentPairs_UsesKnowledgePlusPrompt()
    {
        var first = User(1, "只写要求", quoted: "选区知识点原文");
        first.SessionId = ChatSessionIds.Expansion;
        var a1 = Assistant(2, "首轮回复");
        a1.SessionId = ChatSessionIds.Expansion;
        var follow = User(3, "继续补充例子");
        follow.SessionId = ChatSessionIds.Expansion;

        string query = ChatPromptBuilder.BuildRetrievalQuery(new List<ChatMessageData> { first, a1 }, follow);
        Assert.Equal("选区知识点原文\n只写要求\n首轮回复\n继续补充例子", query);

        string firstOnly = ChatPromptBuilder.GetRetrievalUserText(User(1, "请展开", quoted: "知识点K"));
        Assert.Equal("知识点K\n请展开", firstOnly);
        Assert.Equal("知识点K", ChatPromptBuilder.GetRetrievalUserText(User(1, "", quoted: "知识点K")));
    }

    [Fact]
    public void BuildChatMessages_QaStructure_SystemFirstRawHistoryAndNoRepeatedHistoricalRefs()
    {
        var session = new ChatSessionData
        {
            SessionId = ChatSessionIds.Qa,
            Messages = new List<ChatMessageData>
            {
                User(1, "第一轮问题"),
                Assistant(2, "**加粗原文** 与 `code`", stopped: true),
                User(3, "当前问题")
            }
        };
        var currentRef = new ReferenceSnapshot
        {
            NoteRelativePath = "2026-12/笔记.md",
            NoteTitle = "笔记",
            HeadingPath = "章节A",
            Text = "本轮参考正文原文",
            StartOffset = 0,
            EndOffset = 8,
            Score = 0.9
        };

        string sys = ChatPromptBuilder.BuildSystemPrompt(false, new List<ReferenceSnapshot> { currentRef });
        Assert.Equal(ChatPromptBuilder.BuildSystemPrompt(false), sys);
        Assert.DoesNotContain("本轮参考正文原文", sys);
        session.Messages[2].ModelContextText = ChatPromptBuilder.FormatReferenceContextBlock(new List<ReferenceSnapshot> { currentRef }, isExpansion: false);
        List<ChatMessage> messages = ChatPromptBuilder.BuildChatMessages(session, new List<ReferenceSnapshot> { currentRef }, sys);

        Assert.Equal(4, messages.Count);
        Assert.Equal("system", messages[0].Role);
        Assert.DoesNotContain("本轮参考正文原文", messages[0].Content);
        Assert.Contains("本轮参考正文原文", messages[3].Content);
        Assert.Contains("笔记.md", messages[3].Content);
        Assert.Contains("章节A", messages[3].Content);
        Assert.DoesNotContain("为这个句子生成表示以用于检索相关文章", messages[0].Content);
        Assert.Equal("第一轮问题", messages[1].Content);
        Assert.Equal("user", messages[1].Role);
        Assert.Equal("**加粗原文** 与 `code`", messages[2].Content);
        Assert.Equal("assistant", messages[2].Role);
        Assert.DoesNotContain("已停止", messages[2].Content);
        Assert.StartsWith("当前问题", messages[3].Content);

        string emptyContext = ChatPromptBuilder.FormatReferenceContextBlock(Array.Empty<ReferenceSnapshot>(), isExpansion: false);
        Assert.Contains("本轮未检索到达到阈值的本地参考", emptyContext);
    }

    [Fact]
    public void BuildChatMessages_ExpansionQuotedFirstTurn_UsesExactTemplateAndDefaultInstruction()
    {
        var quotedWithPrompt = new ChatSessionData
        {
            SessionId = ChatSessionIds.Expansion,
            Messages = new List<ChatMessageData>
            {
                new() { Role = ChatRoles.User, Sequence = 1, QuotedText = "原始知识点", Content = "请分三点展开" },
                Assistant(2, "展开结果"),
                User(3, "再精简")
            }
        };

        List<ChatMessage> msgs = ChatPromptBuilder.BuildChatMessages(quotedWithPrompt, Array.Empty<ReferenceSnapshot>(), "SYS");
        Assert.Equal(4, msgs.Count);
        Assert.Equal("SYS", msgs[0].Content);
        Assert.Equal("【原文】\n原始知识点\n\n【扩写要求】\n请分三点展开", msgs[1].Content);
        Assert.Equal("展开结果", msgs[2].Content);
        Assert.Equal("再精简", msgs[3].Content);

        var noPrompt = new ChatSessionData
        {
            SessionId = ChatSessionIds.Expansion,
            Messages = new List<ChatMessageData>
            {
                new() { Role = ChatRoles.User, Sequence = 1, QuotedText = "纯选区", Content = "" }
            }
        };
        List<ChatMessage> msgs2 = ChatPromptBuilder.BuildChatMessages(noPrompt, Array.Empty<ReferenceSnapshot>(), "SYS");
        Assert.Equal("【原文】\n纯选区\n\n【扩写要求】\n" + ChatPromptBuilder.DefaultExpansionInstruction, msgs2[1].Content);
    }

    [Fact]
    public async Task ChatDatabaseStore_RoundTripsAllFieldsRelativePathsAndSeparatesSessions()
    {
        string root = Path.Combine(Path.GetTempPath(), "mynote-m5-db-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            paths.EnsureDirectories();
            string dbPath = paths.ChatDatabaseFile;
            Assert.EndsWith(Path.Combine("data", "chat.db"), dbPath);

            using (var store = new ChatDatabaseStore(dbPath))
            {
                await store.InitializeAsync();
                var exp = new ChatSessionData
                {
                    SessionId = ChatSessionIds.Expansion,
                    ReferenceNotesEnabled = false,
                    InitialKnowledgeText = "知识点",
                    InitialPrompt = "首轮Prompt",
                    SourceNoteRelativePath = "2026-12/源笔记.md",
                    SourceStartOffset = 5,
                    SourceEndOffset = 10,
                    SourceTextSnapshot = "知识点",
                    OriginalReferences = new List<ReferenceSnapshot> { Ref("r1", "2026-12/参考A.md") },
                    AccumulatedReferences = new List<ReferenceSnapshot> { Ref("r1", "2026-12/参考A.md"), Ref("r2", "2026-12/参考B.md") },
                    Messages = new List<ChatMessageData>
                    {
                        new()
                        {
                            Id = "m1", SessionId = ChatSessionIds.Expansion, Role = "user", Sequence = 1,
                            Content = "首轮Prompt", QuotedText = "知识点", HasSourceSelection = true,
                            SourceNoteRelativePath = "2026-12/源笔记.md", SourceStartOffset = 5, SourceEndOffset = 10,
                            SourceTextSnapshot = "知识点", AddedReferenceIds = new List<string>()
                        },
                        new()
                        {
                            Id = "m2", SessionId = ChatSessionIds.Expansion, Role = "assistant", Sequence = 2,
                            Content = "原始**输出**", IsStopped = true,
                            References = new List<ReferenceSnapshot> { Ref("r1", "2026-12/参考A.md") }
                        }
                    }
                };
                await store.SaveSessionAsync(exp);

                var qa = new ChatSessionData
                {
                    SessionId = ChatSessionIds.Qa,
                    Messages = new List<ChatMessageData> { new() { Id = "q1", SessionId = ChatSessionIds.Qa, Role = "user", Sequence = 1, Content = "问答内容" } }
                };
                await store.SaveSessionAsync(qa);
            }

            using (var reopened = new ChatDatabaseStore(dbPath))
            {
                ChatSessionData loaded = await reopened.LoadSessionAsync(ChatSessionIds.Expansion);
                Assert.False(loaded.ReferenceNotesEnabled);
                Assert.Equal("知识点", loaded.InitialKnowledgeText);
                Assert.Equal("首轮Prompt", loaded.InitialPrompt);
                Assert.Equal("2026-12/源笔记.md", loaded.SourceNoteRelativePath);
                Assert.False(Path.IsPathRooted(loaded.SourceNoteRelativePath));
                Assert.Equal(5, loaded.SourceStartOffset);
                Assert.Equal(10, loaded.SourceEndOffset);
                Assert.Equal(2, loaded.AccumulatedReferences.Count);
                Assert.Single(loaded.OriginalReferences);
                Assert.Equal(2, loaded.Messages.Count);
                Assert.Equal("知识点", loaded.Messages[0].QuotedText);
                Assert.True(loaded.Messages[1].IsStopped);
                Assert.Equal("原始**输出**", loaded.Messages[1].Content);
                Assert.Single(loaded.Messages[1].References);
                Assert.Equal("2026-12/参考A.md", loaded.Messages[1].References[0].NoteRelativePath);

                // Atomic overwrite truncating messages and session state
                loaded.ClearExpansionHistoryAndSource(resetReferenceSwitch: false);
                await reopened.SaveSessionAsync(loaded);
                ChatSessionData cleared = await reopened.LoadSessionAsync(ChatSessionIds.Expansion);
                Assert.Empty(cleared.Messages);
                Assert.False(cleared.ReferenceNotesEnabled);
                Assert.Null(cleared.SourceNoteRelativePath);
                Assert.Empty(cleared.AccumulatedReferences);

                ChatSessionData qaLoaded = await reopened.LoadSessionAsync(ChatSessionIds.Qa);
                Assert.Single(qaLoaded.Messages);
                Assert.Equal("问答内容", qaLoaded.Messages[0].Content);
            }

            using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode;";
                Assert.Equal("wal", Convert.ToString(cmd.ExecuteScalar())?.ToLowerInvariant());
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [Fact]
    public void PortableRelativeSourcePath_ResolvesUnderMovedRoot()
    {
        string rootA = Path.Combine(Path.GetTempPath(), "mynote-portA-" + Guid.NewGuid().ToString("N"));
        string rootB = Path.Combine(Path.GetTempPath(), "mynote-portB-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pathsA = new AppPaths(rootA);
            pathsA.EnsureDirectories();
            string fullA = NotePathUtility.ResolveFromNotesRelativePath(pathsA.NotesDirectory, "2026-12/迁移.md");
            Directory.CreateDirectory(Path.GetDirectoryName(fullA)!);
            File.WriteAllText(fullA, "0123456789迁移文本");
            string rel = NotePathUtility.ToNotesRelativePath(pathsA.NotesDirectory, fullA);
            Assert.Equal("2026-12/迁移.md", rel);

            Directory.CreateDirectory(rootB);
            CopyDirectory(pathsA.NotesDirectory, new AppPaths(rootB).NotesDirectory);
            var session = new ChatSessionData { SourceNoteRelativePath = rel };
            string? resolvedB = session.ResolveSourceNotePath(new AppPaths(rootB).NotesDirectory);
            Assert.NotNull(resolvedB);
            Assert.StartsWith(Path.GetFullPath(rootB), resolvedB!);
            Assert.True(File.Exists(resolvedB));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(rootA);
            TestModelPaths.SafeDeleteDir(rootB);
        }
    }

    private static ReferenceSnapshot Ref(string id, string rel) => new()
    {
        Id = id,
        NoteRelativePath = rel,
        NoteTitle = Path.GetFileNameWithoutExtension(rel),
        Text = "片段正文",
        StartOffset = 0,
        EndOffset = 4,
        Score = 0.8
    };

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.GetFiles(src))
        {
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        }

        foreach (string d in Directory.GetDirectories(src))
        {
            CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)));
        }
    }
}
