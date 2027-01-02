using System.Text;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class NoteFileServiceTests
{
    private static (AppPaths Paths, NoteChangeNotifier Notifier, NoteFileService Service, List<NoteSavedEventArgs> Saved, List<NoteRenamedEventArgs> Renamed, List<NoteDeletedEventArgs> Deleted) CreateService(string root)
    {
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        var notifier = new NoteChangeNotifier();
        var service = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var saved = new List<NoteSavedEventArgs>();
        var renamed = new List<NoteRenamedEventArgs>();
        var deleted = new List<NoteDeletedEventArgs>();
        notifier.NoteSaved += (_, e) => saved.Add(e);
        notifier.NoteRenamed += (_, e) => renamed.Add(e);
        notifier.NoteDeleted += (_, e) => deleted.Add(e);
        return (paths, notifier, service, saved, renamed, deleted);
    }

    [Fact]
    public async Task Create_SameMonthCaseInsensitiveBlocked_CrossMonthAllowed_AutoMdAndSelectedMonth()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-m2-create");
        try
        {
            var (paths, _, service, _, _, _) = CreateService(root);
            NoteInfo first = await service.CreateAsync("2026-12", "Alpha");
            Assert.Equal(Path.Combine(paths.NotesDirectory, "2026-12", "Alpha.md"), first.FilePath);
            Assert.True(File.Exists(first.FilePath));
            Assert.Equal("2026-12/Alpha.md", first.RelativePath);

            var ex = await Assert.ThrowsAsync<NoteOperationException>(() => service.CreateAsync("2026-12", "alpha.MD"));
            Assert.Contains("同名", ex.Message);
            Assert.Contains("不区分大小写", ex.Message);
            Assert.Single(Directory.EnumerateFiles(Path.Combine(paths.NotesDirectory, "2026-12")));

            NoteInfo crossMonth = await service.CreateAsync("2026-11", "ALPHA");
            Assert.True(File.Exists(crossMonth.FilePath));
            Assert.EndsWith("ALPHA.md", crossMonth.FilePath);

            NoteInfo defaultMonth = await service.CreateAsync(null, "无后缀标题");
            Assert.Equal(DateTime.Now.ToString("yyyy-MM"), defaultMonth.Month);
            Assert.EndsWith("无后缀标题.md", defaultMonth.FilePath);

            NoteInfo existingMd = await service.CreateAsync("2026-12", "已有后缀.md");
            Assert.EndsWith("已有后缀.md", existingMd.FileName);
            Assert.False(existingMd.FileName.EndsWith(".md.md"));
            Assert.Equal(Array.Empty<byte>(), await File.ReadAllBytesAsync(existingMd.FilePath));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [Fact]
    public async Task Create_InvalidCharactersSeparatorsReservedNamesAndTraversal_RejectedWithChinesePrompt()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-m2-invalid");
        try
        {
            var (paths, _, service, _, _, _) = CreateService(root);
            string[] invalidInputs =
            [
                "", "   ", ".md", "..", ".", "../escape", "..\\escape", "sub/escape", "sub\\escape",
                "a:b", "a*b", "a?b", "a<b", "a>b", "a|b", "a\"b", "CON", "con.md", "LPT1.md", "NUL"
            ];

            foreach (string input in invalidInputs)
            {
                var ex = await Assert.ThrowsAsync<NoteOperationException>(() => service.CreateAsync("2026-12", input));
                Assert.False(string.IsNullOrWhiteSpace(ex.Message), $"输入 {input} 应给出中文提示");
            }

            await Assert.ThrowsAsync<NoteOperationException>(() => service.CreateAsync("2026-13", "badmonth"));
            await Assert.ThrowsAsync<NoteOperationException>(() => service.CreateAsync("../2026-12", "bad"));

            string notesFull = Path.GetFullPath(paths.NotesDirectory);
            Assert.True(!Directory.Exists(notesFull) || !Directory.EnumerateFiles(notesFull, "*.md", SearchOption.AllDirectories).Any());
            Assert.False(File.Exists(Path.Combine(root, "escape.md")));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [Fact]
    public async Task Scan_SortsMonthsDescendingAndMtimeDescendingWithStableTie_IgnoresTrashNonMdAndInvalidDirs()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-m2-scan");
        try
        {
            var (paths, _, service, _, _, _) = CreateService(root);
            string mDec = Path.Combine(paths.NotesDirectory, "2026-12");
            string mJun = Path.Combine(paths.NotesDirectory, "2026-06");
            string mJan = Path.Combine(paths.NotesDirectory, "2026-01");
            Directory.CreateDirectory(mDec);
            Directory.CreateDirectory(mJun);
            Directory.CreateDirectory(mJan);
            Directory.CreateDirectory(Path.Combine(paths.NotesDirectory, "2026-13"));
            Directory.CreateDirectory(Path.Combine(paths.NotesDirectory, "random-dir"));

            string older = Path.Combine(mDec, "older.md");
            string newer = Path.Combine(mDec, "newer.md");
            string tieB = Path.Combine(mDec, "B.md");
            string tieA = Path.Combine(mDec, "a.md");
            await File.WriteAllTextAsync(older, "old", Encoding.UTF8);
            await File.WriteAllTextAsync(newer, "new", Encoding.UTF8);
            await File.WriteAllTextAsync(tieB, "b", Encoding.UTF8);
            await File.WriteAllTextAsync(tieA, "a", Encoding.UTF8);

            var baseTime = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(older, baseTime.AddHours(-1));
            File.SetLastWriteTimeUtc(newer, baseTime.AddHours(1));
            File.SetLastWriteTimeUtc(tieA, baseTime.AddMinutes(30));
            File.SetLastWriteTimeUtc(tieB, baseTime.AddMinutes(30));

            await File.WriteAllTextAsync(Path.Combine(mDec, "ignore.txt"), "txt", Encoding.UTF8);
            Directory.CreateDirectory(Path.Combine(mDec, "sub"));
            await File.WriteAllTextAsync(Path.Combine(mDec, "sub", "nested.md"), "nested", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(mJun, "june.md"), "jun", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(mJan, "jan.md"), "jan", Encoding.UTF8);
            await File.WriteAllTextAsync(Path.Combine(paths.NotesDirectory, "2026-13", "invalid.md"), "bad", Encoding.UTF8);
            Directory.CreateDirectory(paths.TrashDirectory);
            await File.WriteAllTextAsync(Path.Combine(paths.TrashDirectory, "trash.md"), "trash", Encoding.UTF8);

            var groups1 = await service.ScanAsync();
            var groups2 = await service.ScanAsync();

            Assert.Equal(new[] { "2026-12", "2026-06", "2026-01" }, groups1.Select(g => g.Month).ToArray());
            Assert.Equal(new[] { "newer.md", "a.md", "B.md", "older.md" }, groups1[0].Notes.Select(n => n.FileName).ToArray());
            Assert.Equal(groups1[0].Notes.Select(n => n.FileName), groups2[0].Notes.Select(n => n.FileName));
            Assert.DoesNotContain(groups1.SelectMany(g => g.Notes), n => n.FileName == "ignore.txt" || n.FileName == "nested.md" || n.Month == "2026-13");
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [Fact]
    public async Task Rename_ChangesOnlyFileName_ContentUnchanged_PublishesOnce_CollisionKeepsOriginal()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-m2-rename");
        try
        {
            var (_, _, service, saved, renamed, _) = CreateService(root);
            NoteInfo a = await service.CreateAsync("2026-12", "旧名");
            await File.WriteAllTextAsync(a.FilePath, "正文保持不变 🚀\n", new UTF8Encoding(false));
            NoteInfo other = await service.CreateAsync("2026-12", "已占用");

            var collision = await Assert.ThrowsAsync<NoteOperationException>(() => service.RenameAsync(a.FilePath, "已占用.md"));
            Assert.True(File.Exists(a.FilePath));
            Assert.True(File.Exists(other.FilePath));
            Assert.Equal("正文保持不变 🚀\n", await File.ReadAllTextAsync(a.FilePath, Encoding.UTF8));
            Assert.Empty(renamed);

            NoteInfo result = await service.RenameAsync(a.FilePath, "新名字");
            Assert.True(File.Exists(result.FilePath));
            Assert.False(File.Exists(a.FilePath));
            Assert.Equal("新名字.md", result.FileName);
            Assert.Equal("正文保持不变 🚀\n", await File.ReadAllTextAsync(result.FilePath, Encoding.UTF8));
            Assert.Single(renamed);
            Assert.Equal(a.FilePath, renamed[0].OldPath);
            Assert.Equal(result.FilePath, renamed[0].NewPath);
            Assert.Empty(saved);

            await Assert.ThrowsAsync<NoteOperationException>(() => service.RenameAsync(result.FilePath, "CON"));
            Assert.True(File.Exists(result.FilePath));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [Fact]
    public async Task Delete_MovesToTrash_UniqueTimestampSuffixNeverOverwrites_TrashExcludedFromScan()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-m2-delete");
        try
        {
            var (_, _, service, _, _, deleted) = CreateService(root);
            Directory.CreateDirectory(service.TrashDirectory);
            string existingTrash = Path.Combine(service.TrashDirectory, "same.md");
            await File.WriteAllTextAsync(existingTrash, "旧的 trash 内容", new UTF8Encoding(false));

            var trashPaths = new List<string>();
            string[] months = ["2026-10", "2026-11", "2026-12", "2026-06"];
            for (int i = 0; i < 4; i++)
            {
                NoteInfo note = await service.CreateAsync(months[i], "same.md");
                await File.WriteAllTextAsync(note.FilePath, $"note-{i}", new UTF8Encoding(false));
                string trash = await service.DeleteToTrashAsync(note.FilePath);
                trashPaths.Add(trash);
                Assert.False(File.Exists(note.FilePath));
            }

            Assert.Equal(4, trashPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.NotEqual(existingTrash, trashPaths[0]);
            Assert.All(trashPaths, p => Assert.True(File.Exists(p)));
            Assert.Equal("旧的 trash 内容", await File.ReadAllTextAsync(existingTrash, Encoding.UTF8));
            Assert.Equal(4, deleted.Count);
            Assert.Equal(4, deleted.Select(d => d.TrashPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            var groups = await service.ScanAsync();
            Assert.DoesNotContain(groups.SelectMany(g => g.Notes), n => n.FilePath.StartsWith(service.TrashDirectory, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }

    [Fact]
    public async Task Save_SafeUtf8NoBom_MonotonicSaveSequence_FailurePreservesOldFileAndPublishesZero()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-m2-save");
        try
        {
            var (_, _, service, saved, _, _) = CreateService(root);
            NoteInfo note = await service.CreateAsync("2026-12", "savetest");
            await service.SaveContentAsync(note.FilePath, "第一版中文内容 🚀", TestContext.Current.CancellationToken);
            byte[] bytes1 = await File.ReadAllBytesAsync(note.FilePath);
            Assert.False(bytes1.Length >= 3 && bytes1[0] == 0xEF && bytes1[1] == 0xBB && bytes1[2] == 0xBF);
            Assert.Equal("第一版中文内容 🚀", Encoding.UTF8.GetString(bytes1));

            await service.SaveContentAsync(note.FilePath, "第二版内容", TestContext.Current.CancellationToken);
            Assert.Equal(2, saved.Count);
            Assert.True(saved[1].SaveSequence > saved[0].SaveSequence);
            Assert.Equal(1, saved[0].SaveSequence);

            if (TestPlatform.CanSimulateSaveFailure)
            {
                using (TestPlatform.AcquireSaveFailureScope(note.FilePath))
                {
                    await Assert.ThrowsAnyAsync<Exception>(() => service.SaveContentAsync(note.FilePath, "写不进去的新内容"))
                        .ContinueWith(t =>
                        {
                            Assert.True(t.Result is IOException or UnauthorizedAccessException, "应抛出 IO 或访问拒绝异常");
                        });
                }

                Assert.Equal("第二版内容", await File.ReadAllTextAsync(note.FilePath, Encoding.UTF8));
                Assert.Equal(2, saved.Count);
                Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(note.FilePath)!, "*.tmp"));
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }
}
