using System.Net;
using System.Text;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

public sealed class MacFilePolicyTests
{
    private static string NewTempRoot(string label)
        => Path.Combine(Path.GetTempPath(), $"mynote-mac-{label}-{Guid.NewGuid():N}");

    private static AppPaths CreatePaths(string root)
    {
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        return paths;
    }

    private static void DeleteQuietly(string path, bool isDirectory = false)
    {
        try
        {
            if (isDirectory)
            {
                if (Directory.Exists(path) || Directory.Exists(Path.Combine(path, ".")))
                {
                    Directory.Delete(path);
                }
                else if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            else if (File.Exists(path) || new FileInfo(path).LinkTarget != null)
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void DeleteTreeQuietly(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void FileName_Utf8ByteBoundaries_TrailingCharsReservedPrefixesAndMdCase()
    {
        string name79 = NotePathUtility.NormalizeFileName(new string('汉', 79) + ".md");
        Assert.Equal(240, Encoding.UTF8.GetByteCount(name79));
        Assert.EndsWith(".md", name79);

        var tooManyChinese = Assert.Throws<NoteOperationException>(() =>
            NotePathUtility.NormalizeFileName(new string('汉', 80) + ".md"));
        Assert.Contains("长度", tooManyChinese.Message);

        string emoji60 = string.Concat(Enumerable.Repeat("😀", 60));
        Assert.True((emoji60 + ".md").Length <= 200);
        var tooManyEmoji = Assert.Throws<NoteOperationException>(() =>
            NotePathUtility.NormalizeFileName(emoji60));
        Assert.Contains("长度", tooManyEmoji.Message);

        Assert.Equal(200, NotePathUtilityLength(new string('a', 197)));
        Assert.Throws<NoteOperationException>(() => NotePathUtility.NormalizeFileName(new string('a', 198)));

        Assert.Throws<NoteOperationException>(() => NotePathUtility.NormalizeFileName("尾部空格 "));
        Assert.Throws<NoteOperationException>(() => NotePathUtility.NormalizeFileName("尾部点号."));
        Assert.Throws<NoteOperationException>(() => NotePathUtility.NormalizeFileName("CON.txt.md"));
        Assert.Throws<NoteOperationException>(() => NotePathUtility.NormalizeFileName("conout$.md"));
        Assert.Throws<NoteOperationException>(() => NotePathUtility.NormalizeFileName("CONIN$"));
        Assert.Equal("my.note.md", NotePathUtility.NormalizeFileName("my.note"));

        Assert.Equal(".md", NotePathUtility.NormalizeFileName("Alpha.MD")[^3..]);
        Assert.Equal("é.md", NotePathUtility.NormalizeFileName("e\u0301.md"));
    }

    private static int NotePathUtilityLength(string name)
        => NotePathUtility.NormalizeFileName(name).Length;

    [Fact]
    public async Task ExternalUppercaseMd_IsScannedAndSearchableWithDiskFileNamePreserved()
    {
        string root = NewTempRoot("uppercase-md");
        try
        {
            AppPaths paths = CreatePaths(root);
            string monthDir = Path.Combine(paths.NotesDirectory, "2026-01");
            Directory.CreateDirectory(monthDir);
            string upperMd = Path.Combine(monthDir, "Foo.MD");
            await File.WriteAllTextAsync(upperMd, "EXTCASEWORD body", Encoding.UTF8);

            Assert.True(SqliteIndexStore.IsIndexableRelativePath("2026-01/Foo.MD"));

            var service = new NoteFileService(paths, new NoteChangeNotifier(), NullAppLogger.Instance);
            IReadOnlyList<NoteMonthGroupData> groups = await service.ScanAsync();
            NoteInfo found = Assert.Single(groups.SelectMany(g => g.Notes));
            Assert.Equal("Foo.MD", found.FileName);
            Assert.Equal(upperMd, found.FilePath);

            var keyword = new KeywordSearchService(paths, NullAppLogger.Instance);
            IReadOnlyList<KeywordSearchResultItem> matches = await keyword.SearchAsync("EXTCASEWORD");
            Assert.Single(matches, m => m.FilePath == upperMd && m.FileName == "Foo.MD");
        }
        finally
        {
            DeleteTreeQuietly(root);
        }
    }

    [Fact]
    public async Task NfcAndNfd_SharePathKeyAndSingleSqliteRecord()
    {
        Assert.Equal("\u00e9", NotePathPolicy.NormalizeFileName("e\u0301"));
        Assert.Equal(
            NotePathPolicy.ComputePathKey("2026-01/cafe\u0301.md"),
            NotePathPolicy.ComputePathKey("./2026-01\\caf\u00e9.md"));

        string root = NewTempRoot("nfc-sqlite");
        try
        {
            string dbPath = Path.Combine(root, "data", "index.db");
            using var store = new SqliteIndexStore(dbPath);
            await store.InitializeAsync();

            const string nfdRel = "2026-01/cafe\u0301.md";
            const string nfcRel = "2026-01/caf\u00e9.md";
            string text = "正文";
            long id1 = await store.UpsertFileAsync(nfdRel, "caf\u00e9", "2026-01", "h1", text.Length, 1, 1, text,
                Array.Empty<IndexedChunkWrite>());
            IndexedFileRecord? fetched = await store.GetFileByPathAsync(nfcRel);
            Assert.NotNull(fetched);
            Assert.Equal(nfcRel, fetched!.RelativePath);
            Assert.Equal(NotePathPolicy.ComputePathKey(nfcRel), fetched.PathKey);

            long id2 = await store.UpsertFileAsync(nfcRel, "caf\u00e9", "2026-01", "h2", text.Length, 2, 2, text,
                Array.Empty<IndexedChunkWrite>());
            Assert.Equal(id1, id2);
            Assert.Single(await store.GetAllFilesAsync());

            Assert.True(await store.DeleteFileByPathAsync(nfdRel));
            Assert.Empty(await store.GetAllFilesAsync());
        }
        finally
        {
            DeleteTreeQuietly(root);
        }
    }

    [Fact]
    public async Task Symlinks_AreSkippedAndRejectedAcrossNotesSearchAndPreview()
    {
        string workspaceRoot = NewTempRoot("symlink-notes");
        string externalRoot = NewTempRoot("symlink-external");
        string monthLink = string.Empty;
        string linkMd = string.Empty;
        string leakPng = string.Empty;
        try
        {
            AppPaths paths = CreatePaths(workspaceRoot);
            string monthDir = Path.Combine(paths.NotesDirectory, "2026-01");
            Directory.CreateDirectory(monthDir);
            string normalMd = Path.Combine(monthDir, "normal.md");
            await File.WriteAllTextAsync(normalMd, "正常正文", Encoding.UTF8);

            Directory.CreateDirectory(externalRoot);
            string secretMd = Path.Combine(externalRoot, "secret.md");
            string secretPng = Path.Combine(externalRoot, "secret.png");
            byte[] secretImageBytes = Encoding.UTF8.GetBytes("OUTSIDE_SECRET_PNG_MARKER_7f3a");
            await File.WriteAllTextAsync(secretMd, "SYMLINK_SECRET_MARKDOWN_BODY", Encoding.UTF8);
            await File.WriteAllBytesAsync(secretPng, secretImageBytes);

            linkMd = Path.Combine(monthDir, "link.md");
            leakPng = Path.Combine(monthDir, "leak.png");
            monthLink = Path.Combine(paths.NotesDirectory, "2026-02");

            try
            {
                File.CreateSymbolicLink(linkMd, secretMd);
                File.CreateSymbolicLink(leakPng, secretPng);
                Directory.CreateSymbolicLink(monthLink, externalRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return;
            }

            Assert.True(NotePathPolicy.HasReparsePointOrLink(linkMd));
            Assert.True(NotePathPolicy.HasReparsePointOrLink(monthLink));
            Assert.False(NotePathPolicy.HasReparsePointOrLink(normalMd));

            var service = new NoteFileService(paths, new NoteChangeNotifier(), NullAppLogger.Instance);
            IReadOnlyList<NoteMonthGroupData> groups = await service.ScanAsync();
            Assert.DoesNotContain(groups, g => g.Month == "2026-02");
            Assert.DoesNotContain(groups.SelectMany(g => g.Notes), n => n.FileName == "link.md");
            Assert.Contains(groups.SelectMany(g => g.Notes), n => n.FilePath == normalMd);

            var keyword = new KeywordSearchService(paths);
            Assert.Empty(await keyword.SearchAsync("SYMLINK_SECRET_MARKDOWN_BODY"));

            await Assert.ThrowsAsync<NoteOperationException>(() => service.DeleteToTrashAsync(linkMd));
            await Assert.ThrowsAsync<NoteOperationException>(() => service.RenameAsync(linkMd, "moved.md"));
            await Assert.ThrowsAsync<NoteOperationException>(() => service.SaveContentAsync(linkMd, "越界覆盖"));
            var readResolve = Assert.Throws<NoteOperationException>(() =>
                NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, "2026-01/link.md"));
            Assert.Contains("不支持符号链接", readResolve.Message);

            Assert.True(File.Exists(secretMd));
            Assert.Equal("SYMLINK_SECRET_MARKDOWN_BODY", await File.ReadAllTextAsync(secretMd, Encoding.UTF8));
            Assert.True(Directory.Exists(monthLink));

            Assert.Equal(MarkdownPreviewLinkKind.InvalidLocal,
                MarkdownPreviewLinkResolver.Resolve(paths.NotesDirectory, normalMd, "link.md").Kind);
            Assert.Equal(MarkdownPreviewLinkKind.LocalNote,
                MarkdownPreviewLinkResolver.Resolve(paths.NotesDirectory, normalMd, "normal.md").Kind);

            using var server = new MarkdownPreviewLoopbackServer(paths, NullAppLogger.Instance);
            server.EnsureStarted();
            var renderer = new MarkdownPreviewHtmlRenderer(paths.NotesDirectory);
            string html = renderer.RenderBodyHtml("![x](leak.png)", monthDir, server.BaseUrl);
            Assert.DoesNotContain("<img", html);

            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
            using HttpResponseMessage imgResponse = await http.GetAsync(
                server.BaseUrl + "image?src=" + Uri.EscapeDataString("2026-01/leak.png"));
            Assert.NotEqual(HttpStatusCode.OK, imgResponse.StatusCode);
            byte[] body = await imgResponse.Content.ReadAsByteArrayAsync();
            Assert.NotEqual(secretImageBytes, body);
            Assert.Equal(secretImageBytes, await File.ReadAllBytesAsync(secretPng));
        }
        finally
        {
            if (!string.IsNullOrEmpty(linkMd)) DeleteQuietly(linkMd);
            if (!string.IsNullOrEmpty(leakPng)) DeleteQuietly(leakPng);
            if (!string.IsNullOrEmpty(monthLink)) DeleteQuietly(monthLink, isDirectory: true);
            DeleteTreeQuietly(workspaceRoot);
            DeleteTreeQuietly(externalRoot);
        }
    }

    [Fact]
    public void PathContainment_RejectsSiblingPrefixAndDotDotEscape()
    {
        string root = NewTempRoot("path-boundary");
        string notes = Path.Combine(root, "notes");
        string sibling = Path.Combine(root, "notes-evil", "a.md");
        string inside = Path.Combine(notes, "2026-01", "a.md");

        Assert.True(NotePathPolicy.IsUnderDirectory(notes, inside));
        Assert.True(NotePathPolicy.IsUnderDirectory(notes, notes));
        Assert.False(NotePathPolicy.IsUnderDirectory(notes, notes, allowEqual: false));
        Assert.False(NotePathPolicy.IsUnderDirectory(notes, sibling));
        Assert.False(NotePathPolicy.IsUnderDirectory(notes, Path.Combine(notes, "..", "notes-evil", "b.md")));
        Assert.False(NotePathPolicy.IsUnderDirectory(notes, Path.Combine(notes, "..")));
    }
}
