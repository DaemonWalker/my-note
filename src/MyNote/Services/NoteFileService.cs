using System.Text;
using System.Text.RegularExpressions;
using MyNote.Infrastructure;
using MyNote.Models;

namespace MyNote.Services;

public sealed class NoteOperationException : Exception
{
    public NoteOperationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public static class NotePathUtility
{
    private static readonly Regex MonthRegex = new(@"^\d{4}-(0[1-9]|1[0-2])$", RegexOptions.Compiled);
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "CONIN$", "CONOUT$"
    };

    public static bool IsValidMonthName(string? month)
        => !string.IsNullOrWhiteSpace(month) && MonthRegex.IsMatch(month);

    public static string NormalizeMonth(string month)
    {
        if (!IsValidMonthName(month))
        {
            throw new NoteOperationException($"月份目录名“{month}”不合法，必须为 YYYY-MM（01～12 月）格式。");
        }

        return month;
    }

    public static string NormalizeFileName(string? userInput)
    {
        if (string.IsNullOrWhiteSpace(userInput))
        {
            throw new NoteOperationException("笔记文件名不能为空，请输入标题或文件名。");
        }

        if (userInput[^1] is ' ' or '.')
        {
            throw new NoteOperationException("笔记文件名不能以空格或点号结尾。");
        }

        string name = NotePathPolicy.NormalizeFileName(userInput.Trim());
        if (name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^3] + ".md";
        }
        else
        {
            name += ".md";
        }

        string stem = name[..^3];
        if (string.IsNullOrWhiteSpace(stem) || name is "." or ".." || stem is "." or "..")
        {
            throw new NoteOperationException("笔记文件名不能为空或仅由点号组成。");
        }

        if (name.Length > 200)
        {
            throw new NoteOperationException("笔记文件名长度超限（含 .md 后缀不能超过 200 个字符）。");
        }

        if (Encoding.UTF8.GetByteCount(name) > 240)
        {
            throw new NoteOperationException("笔记文件名长度超过 UTF-8 编码上限（含 .md 后缀不能超过 240 字节）。");
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.IndexOfAny(['/', '\\', '<', '>', ':', '"', '|', '?', '*']) >= 0
            || name.Any(c => c < 32 || c == 127))
        {
            throw new NoteOperationException("笔记文件名包含 Windows 非法字符或路径分隔符（不能包含 / \\ : * ? \" < > | 及控制字符）。");
        }

        if (stem.EndsWith(' ') || stem.EndsWith('.'))
        {
            throw new NoteOperationException("笔记文件名不能以空格或点号结尾。");
        }

        int dotIndex = stem.IndexOf('.');
        string firstSegment = dotIndex >= 0 ? stem[..dotIndex] : stem;
        if (ReservedDeviceNames.Contains(stem) || ReservedDeviceNames.Contains(firstSegment))
        {
            throw new NoteOperationException($"“{(ReservedDeviceNames.Contains(stem) ? stem : firstSegment)}”是 Windows 保留设备名，请换一个文件名。");
        }

        return name;
    }

    public static string NormalizeFullPath(string path) => Path.GetFullPath(path);

    public static bool IsPathEqual(string? a, string? b)
        => a != null && b != null
            && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    public static string ToNotesRelativePath(string notesDirectory, string notePath)
    {
        string notesFull = Path.GetFullPath(notesDirectory);
        string noteFull = Path.GetFullPath(notePath);
        if (!NotePathPolicy.IsUnderDirectory(notesFull, noteFull, allowEqual: false))
        {
            throw new NoteOperationException("笔记路径不在 notes 目录内。");
        }

        string normalized = NotePathPolicy.NormalizeRelativePath(Path.GetRelativePath(notesFull, noteFull));
        ValidateRelativePath(normalized);
        return normalized;
    }

    public static string ResolveFromNotesRelativePath(string notesDirectory, string relativePath)
    {
        ValidateRelativePath(relativePath);
        string notesFull = Path.GetFullPath(notesDirectory);
        string candidate = Path.GetFullPath(Path.Combine(notesFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!NotePathPolicy.IsUnderDirectory(notesFull, candidate, allowEqual: false))
        {
            throw new NoteOperationException("笔记相对路径试图逃逸 notes 目录。");
        }

        EnsureNoSymlink(notesFull, candidate);
        return candidate;
    }

    public static void ValidateRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Contains('\\') || relativePath.StartsWith('/') || Path.IsPathRooted(relativePath))
        {
            throw new NoteOperationException($"笔记相对路径“{relativePath}”格式不合法（应为 YYYY-MM/文件名.md）。");
        }

        string[] parts = relativePath.Split('/');
        if (parts.Length != 2 || !IsValidMonthName(parts[0]))
        {
            throw new NoteOperationException($"笔记相对路径“{relativePath}”必须只包含一层 YYYY-MM 目录。");
        }

        if (!parts[1].EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            throw new NoteOperationException($"笔记相对路径文件名“{parts[1]}”不合法。");
        }

        string normalizedName = NormalizeFileName(parts[1]);
        string inputStem = NotePathPolicy.NormalizeFileName(parts[1][..^3]);
        if (!string.Equals(normalizedName[..^3], inputStem, StringComparison.Ordinal))
        {
            throw new NoteOperationException($"笔记相对路径文件名“{parts[1]}”不合法。");
        }
    }

    public static void EnsureNoSymlink(string rootDirectory, string fullPath)
    {
        try
        {
            NotePathPolicy.EnsureNoSymlinkSegments(rootDirectory, fullPath);
        }
        catch (InvalidOperationException ex)
        {
            throw new NoteOperationException(ex.Message, ex);
        }
    }

    public static bool ExistsCaseInsensitive(string directory, string fileName)
    {
        if (!Directory.Exists(directory))
        {
            return false;
        }

        return Directory.EnumerateFiles(directory)
            .Any(f => string.Equals(Path.GetFileName(f), fileName, StringComparison.OrdinalIgnoreCase));
    }
}

public interface INoteFileService
{
    Task<IReadOnlyList<NoteMonthGroupData>> ScanAsync(CancellationToken cancellationToken = default);
    Task<NoteInfo> CreateAsync(string? targetMonth, string userFileName, CancellationToken cancellationToken = default);
    Task<NoteInfo> RenameAsync(string notePath, string newFileName, CancellationToken cancellationToken = default);
    Task<string> DeleteToTrashAsync(string notePath, CancellationToken cancellationToken = default);
    Task SaveContentAsync(string notePath, string content, CancellationToken cancellationToken = default);
}

public sealed class NoteFileService : INoteFileService
{
    private readonly AppPaths _paths;
    private readonly INoteChangeNotifier _notifier;
    private readonly IAppLogger? _logger;
    private readonly Func<DateTimeOffset> _clock;

    public NoteFileService(
        AppPaths paths,
        INoteChangeNotifier? notifier = null,
        IAppLogger? logger = null,
        Func<DateTimeOffset>? clock = null)
    {
        _paths = paths;
        _notifier = notifier ?? new NoteChangeNotifier();
        _logger = logger;
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    public string NotesDirectory => _paths.NotesDirectory;
    public string TrashDirectory => _paths.TrashDirectory;

    public string ResolveMonthDirectory(string month)
    {
        string validMonth = NotePathUtility.NormalizeMonth(month);
        string dir = Path.GetFullPath(Path.Combine(_paths.NotesDirectory, validMonth));
        string notesRoot = Path.GetFullPath(_paths.NotesDirectory);
        string expectedParent = Path.GetDirectoryName(dir) ?? string.Empty;
        if (!string.Equals(expectedParent, notesRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new NoteOperationException("目标月份目录试图逃逸 notes 目录。");
        }

        return dir;
    }

    public Task<IReadOnlyList<NoteMonthGroupData>> ScanAsync(CancellationToken cancellationToken = default)
        => Task.Run(() => ScanCore(cancellationToken), cancellationToken);

    private IReadOnlyList<NoteMonthGroupData> ScanCore(CancellationToken cancellationToken)
    {
        var result = new List<NoteMonthGroupData>();
        string notesRoot = Path.GetFullPath(_paths.NotesDirectory);
        if (!Directory.Exists(notesRoot) || NotePathPolicy.HasReparsePointOrLink(notesRoot))
        {
            return result;
        }

        foreach (string dir in Directory.EnumerateDirectories(notesRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string month = Path.GetFileName(dir);
            if (!NotePathUtility.IsValidMonthName(month) || NotePathPolicy.HasLinkSegments(notesRoot, dir))
            {
                continue;
            }

            var notes = new List<NoteInfo>();
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!file.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    || NotePathPolicy.HasLinkSegments(notesRoot, file))
                {
                    continue;
                }

                string fileName = Path.GetFileName(file);
                try
                {
                    NotePathUtility.NormalizeFileName(fileName);
                }
                catch (NoteOperationException)
                {
                    continue;
                }

                var info = new FileInfo(file);
                string fullPath = Path.GetFullPath(file);
                notes.Add(new NoteInfo(
                    fullPath,
                    NotePathUtility.ToNotesRelativePath(notesRoot, fullPath),
                    fileName,
                    Path.GetFileNameWithoutExtension(fileName),
                    month,
                    new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                    info.Length));
            }

            if (notes.Count > 0)
            {
                IReadOnlyList<NoteInfo> ordered = notes
                    .OrderByDescending(n => n.LastWriteTimeUtc)
                    .ThenBy(n => n.FileName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(n => n.FileName, StringComparer.Ordinal)
                    .ToList();
                result.Add(new NoteMonthGroupData(month, ordered));
            }
        }

        return result
            .OrderByDescending(g => g.Month, StringComparer.Ordinal)
            .ToList();
    }

    public Task<NoteInfo> CreateAsync(string? targetMonth, string userFileName, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            string month = string.IsNullOrWhiteSpace(targetMonth)
                ? _clock().ToString("yyyy-MM")
                : NotePathUtility.NormalizeMonth(targetMonth.Trim());
            string fileName = NotePathUtility.NormalizeFileName(userFileName);
            string monthDir = ResolveMonthDirectory(month);
            string targetPath = Path.Combine(monthDir, fileName);
            string notesRoot = Path.GetFullPath(_paths.NotesDirectory);
            NotePathUtility.EnsureNoSymlink(notesRoot, targetPath);

            if (NotePathUtility.ExistsCaseInsensitive(monthDir, fileName))
            {
                throw new NoteOperationException($"月份 {month} 中已存在同名文件“{fileName}”（文件名不区分大小写），请换一个名称。");
            }

            try
            {
                Directory.CreateDirectory(monthDir);
                NotePathUtility.EnsureNoSymlink(notesRoot, targetPath);
                byte[] emptyUtf8 = SafeFileWriter.Utf8NoBom.GetBytes(string.Empty);
                using (var fs = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(emptyUtf8);
                    fs.Flush(true);
                }

                var info = new FileInfo(targetPath);
                string relative = NotePathUtility.ToNotesRelativePath(_paths.NotesDirectory, targetPath);
                return new NoteInfo(
                    Path.GetFullPath(targetPath),
                    relative,
                    Path.GetFileName(targetPath),
                    Path.GetFileNameWithoutExtension(targetPath),
                    month,
                    new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                    info.Length);
            }
            catch (IOException ex) when (File.Exists(targetPath) || Directory.Exists(targetPath))
            {
                throw new NoteOperationException($"创建失败：{month} 中已存在同名文件“{fileName}”。", ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.Log(AppLogLevel.Error, $"新建笔记失败：{targetPath}", ex);
                throw new NoteOperationException($"新建笔记失败：{ex.Message}", ex);
            }
        }, cancellationToken);

    public Task<NoteInfo> RenameAsync(string notePath, string newFileName, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            string sourcePath = Path.GetFullPath(notePath);
            string notesRoot = Path.GetFullPath(_paths.NotesDirectory);
            NotePathUtility.EnsureNoSymlink(notesRoot, sourcePath);
            string relativeOld = NotePathUtility.ToNotesRelativePath(_paths.NotesDirectory, sourcePath);
            string month = relativeOld.Split('/')[0];
            string monthDir = ResolveMonthDirectory(month);

            if (!File.Exists(sourcePath))
            {
                throw new NoteOperationException("原笔记文件不存在，无法重命名。");
            }

            string normalizedName = NotePathUtility.NormalizeFileName(newFileName);
            string sourceName = Path.GetFileName(sourcePath);
            string targetPath = Path.GetFullPath(Path.Combine(monthDir, normalizedName));
            NotePathUtility.EnsureNoSymlink(notesRoot, targetPath);

            if (string.Equals(sourceName, normalizedName, StringComparison.Ordinal))
            {
                var sameInfo = new FileInfo(sourcePath);
                return new NoteInfo(sourcePath, relativeOld, sourceName, Path.GetFileNameWithoutExtension(sourceName), month,
                    new DateTimeOffset(sameInfo.LastWriteTimeUtc, TimeSpan.Zero), sameInfo.Length);
            }

            bool occupied = Directory.EnumerateFiles(monthDir)
                .Any(f => string.Equals(Path.GetFileName(f), normalizedName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(Path.GetFullPath(f), sourcePath, StringComparison.OrdinalIgnoreCase));
            if (occupied)
            {
                throw new NoteOperationException($"月份 {month} 中已存在同名文件“{normalizedName}”（文件名不区分大小写），已保留原名。");
            }

            try
            {
                File.Move(sourcePath, targetPath, overwrite: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.Log(AppLogLevel.Error, $"重命名笔记失败：{sourcePath} -> {targetPath}", ex);
                throw new NoteOperationException($"重命名失败，已保留原名：{ex.Message}", ex);
            }

            string relativeNew = NotePathUtility.ToNotesRelativePath(_paths.NotesDirectory, targetPath);
            _notifier.PublishRenamed(sourcePath, targetPath, relativeOld, relativeNew);
            var info = new FileInfo(targetPath);
            return new NoteInfo(
                targetPath,
                relativeNew,
                Path.GetFileName(targetPath),
                Path.GetFileNameWithoutExtension(targetPath),
                month,
                new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                info.Length);
        }, cancellationToken);

    public Task<string> DeleteToTrashAsync(string notePath, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            string sourcePath = Path.GetFullPath(notePath);
            string notesRoot = Path.GetFullPath(_paths.NotesDirectory);
            NotePathUtility.EnsureNoSymlink(notesRoot, sourcePath);
            string relative = NotePathUtility.ToNotesRelativePath(_paths.NotesDirectory, sourcePath);
            if (!File.Exists(sourcePath))
            {
                throw new NoteOperationException("原笔记文件不存在，可能已被移动或删除。");
            }

            string trashDir = Path.GetFullPath(_paths.TrashDirectory);
            NotePathUtility.EnsureNoSymlink(trashDir, trashDir);
            Directory.CreateDirectory(trashDir);
            string fileName = Path.GetFileName(sourcePath);
            string stem = NotePathPolicy.NormalizeFileName(Path.GetFileNameWithoutExtension(fileName));
            string targetPath = Path.Combine(trashDir, fileName);

            int attempt = 0;
            while (File.Exists(targetPath) || Directory.Exists(targetPath)
                || NotePathPolicy.HasReparsePointOrLink(targetPath)
                || NotePathUtility.ExistsCaseInsensitive(trashDir, Path.GetFileName(targetPath)))
            {
                attempt++;
                string suffix = $"{_clock():yyyyMMddHHmmssfff}" + (attempt > 1 ? $"_{attempt}" : string.Empty);
                int maxStemBytes = Math.Max(0, 255 - Encoding.UTF8.GetByteCount(suffix) - 4);
                string truncatedStem = TruncateUtf8(stem, maxStemBytes);
                targetPath = Path.Combine(trashDir, $"{truncatedStem}_{suffix}.md");
            }

            NotePathUtility.EnsureNoSymlink(trashDir, targetPath);
            try
            {
                File.Move(sourcePath, targetPath, overwrite: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.Log(AppLogLevel.Error, $"删除笔记移入 trash 失败：{sourcePath}", ex);
                throw new NoteOperationException($"移入 trash 失败，原笔记未删除：{ex.Message}", ex);
            }

            _notifier.PublishDeleted(sourcePath, relative, targetPath);
            return Path.GetFullPath(targetPath);
        }, cancellationToken);

    public async Task SaveContentAsync(string notePath, string content, CancellationToken cancellationToken = default)
    {
        string fullPath = Path.GetFullPath(notePath);
        string notesRoot = Path.GetFullPath(_paths.NotesDirectory);
        NotePathUtility.EnsureNoSymlink(notesRoot, fullPath);
        string relative = NotePathUtility.ToNotesRelativePath(_paths.NotesDirectory, fullPath);
        await Task.Run(async () =>
        {
            NotePathUtility.EnsureNoSymlink(notesRoot, fullPath);
            await SafeFileWriter.WriteUtf8NoBomAtomicAsync(fullPath, content, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        _notifier.PublishSaved(fullPath, relative);
    }

    private static string TruncateUtf8(string stem, int maxBytes)
    {
        var builder = new StringBuilder();
        int bytes = 0;
        foreach (Rune rune in stem.EnumerateRunes())
        {
            int runeBytes = rune.Utf8SequenceLength;
            if (bytes + runeBytes > maxBytes)
            {
                break;
            }

            builder.Append(rune.ToString());
            bytes += runeBytes;
        }

        return builder.ToString();
    }
}
