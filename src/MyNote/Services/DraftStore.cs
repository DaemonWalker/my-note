using System.Text.Json;
using MyNote.Infrastructure;
using MyNote.Models;

namespace MyNote.Services;

public sealed record DraftWriteOutcome(bool Committed, bool Dropped, long Generation)
{
    public static DraftWriteOutcome Commit(long generation) => new(true, false, generation);
    public static DraftWriteOutcome Drop(long generation) => new(false, true, generation);
}

public sealed class DraftStore : IDisposable
{
    public const string DefaultFileName = "draft-cache.json";

    private static readonly JsonSerializerOptions JsonOptions = SettingsJson.Options;

    private readonly string _filePath;
    private readonly string _directory;
    private readonly IAppLogger? _logger;
    private readonly SemaphoreSlim _commitLock = new(1, 1);
    private readonly object _stateSync = new();

    private long _generationCounter;
    private long _lastCommittedGeneration;
    private WorkspaceDraftState _current = new();
    private string? _lastLoadWarning;
    private bool _disposed;

    public DraftStore(AppPaths paths, IAppLogger? logger = null)
        : this(Path.Combine(paths.DataDirectory, DefaultFileName), logger)
    {
    }

    public DraftStore(string filePath, IAppLogger? logger = null)
    {
        _filePath = Path.GetFullPath(filePath);
        _directory = Path.GetDirectoryName(_filePath)
            ?? throw new ArgumentException("草稿文件路径必须包含目录。", nameof(filePath));
        _logger = logger;
    }

    public string FilePath => _filePath;

    public Func<CancellationToken, Task>? AfterSerializeBeforeCommitAsync { get; set; }

    public Func<string, CancellationToken, Task>? BeforeAtomicReplaceAsync { get; set; }

    public WorkspaceDraftState Current
    {
        get { lock (_stateSync) { return _current.DeepClone(); } }
    }

    public string? LastLoadWarning
    {
        get { lock (_stateSync) { return _lastLoadWarning; } }
    }

    public long LastCommittedGeneration => Interlocked.Read(ref _lastCommittedGeneration);

    public async Task<WorkspaceDraftState> LoadAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _commitLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_filePath))
            {
                lock (_stateSync)
                {
                    _current = new WorkspaceDraftState { Generation = _generationCounter };
                    _lastLoadWarning = null;
                    return _current.DeepClone();
                }
            }

            byte[] bytes = await File.ReadAllBytesAsync(_filePath, cancellationToken).ConfigureAwait(false);
            WorkspaceDraftState loaded = ParseStateResilient(bytes, out string? warning);
            Interlocked.Exchange(ref _generationCounter, Math.Max(Interlocked.Read(ref _generationCounter), loaded.Generation));
            Interlocked.Exchange(ref _lastCommittedGeneration, loaded.Generation);
            lock (_stateSync)
            {
                _current = loaded.DeepClone();
                _lastLoadWarning = warning;
                return loaded.DeepClone();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            string? backupPath = BackupCorruptFileSafe();
            string message = $"草稿/工作区缓存文件读取失败（{ex.Message}），已保留原文件" +
                (backupPath != null ? $"并另存备份“{backupPath}”" : "（备份写入失败）") +
                "，本次从空工作区启动。";
            _logger?.Log(AppLogLevel.Error, message, ex);
            lock (_stateSync)
            {
                _lastLoadWarning = message;
                _current = new WorkspaceDraftState { Generation = _generationCounter };
                return _current.DeepClone();
            }
        }
        finally
        {
            _commitLock.Release();
        }
    }

    private WorkspaceDraftState ParseStateResilient(byte[] bytes, out string? warning)
    {
        ReadOnlyMemory<byte> jsonMemory = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes.AsMemory(3)
            : bytes.AsMemory();
        using JsonDocument doc = JsonDocument.Parse(jsonMemory, new JsonDocumentOptions { AllowTrailingCommas = true });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("草稿缓存根节点不是 JSON 对象。");
        }

        var state = new WorkspaceDraftState();
        var warnings = new List<string>();
        JsonElement root = doc.RootElement;

        if (root.TryGetProperty(nameof(WorkspaceDraftState.Generation), out JsonElement genEl)
            && genEl.ValueKind == JsonValueKind.Number && genEl.TryGetInt64(out long gen) && gen >= 0)
        {
            state.Generation = gen;
        }

        if (root.TryGetProperty(nameof(WorkspaceDraftState.ActiveNoteRelativePath), out JsonElement activeEl)
            && activeEl.ValueKind == JsonValueKind.String)
        {
            string? active = activeEl.GetString();
            if (!string.IsNullOrWhiteSpace(active))
            {
                try
                {
                    NotePathUtility.ValidateRelativePath(active);
                    state.ActiveNoteRelativePath = active;
                }
                catch (NoteOperationException)
                {
                    warnings.Add("上次激活笔记相对路径无效，已忽略该项。");
                }
            }
        }

        if (root.TryGetProperty(nameof(WorkspaceDraftState.SelectedMonth), out JsonElement monthEl)
            && monthEl.ValueKind == JsonValueKind.String)
        {
            string? month = monthEl.GetString();
            if (NotePathUtility.IsValidMonthName(month))
            {
                state.SelectedMonth = month;
            }
        }

        if (root.TryGetProperty(nameof(WorkspaceDraftState.Tabs), out JsonElement tabsEl)
            && tabsEl.ValueKind == JsonValueKind.Array)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in tabsEl.EnumerateArray())
            {
                try
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        throw new JsonException("Tab 记录不是对象。");
                    }

                    WorkspaceDraftEntry? entry = item.Deserialize<WorkspaceDraftEntry>(JsonOptions);
                    if (entry == null || string.IsNullOrWhiteSpace(entry.RelativePath))
                    {
                        throw new JsonException("Tab 记录缺少路径。");
                    }

                    NotePathUtility.ValidateRelativePath(entry.RelativePath);
                    if (entry.IsDirty && entry.DraftContent == null)
                    {
                        throw new JsonException("脏草稿缺少正文内容。");
                    }

                    if (!seen.Add(entry.RelativePath))
                    {
                        warnings.Add($"存在重复的 Tab 记录 {entry.RelativePath}，已忽略重复项。");
                        continue;
                    }

                    state.Tabs.Add(entry);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or NoteOperationException)
                {
                    warnings.Add($"一条草稿记录损坏已跳过（{ex.Message}），其余 Tab 继续恢复。");
                }
            }
        }

        if (warnings.Count > 0)
        {
            string message = string.Join(" ", warnings);
            _logger?.Log(AppLogLevel.Warn, message);
            warning = message;
            return state;
        }

        warning = null;
        return state;
    }

    public async Task<DraftWriteOutcome> WriteAsync(WorkspaceDraftState snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ObjectDisposedException.ThrowIf(_disposed, this);

        long generation = Interlocked.Increment(ref _generationCounter);
        WorkspaceDraftState toWrite = snapshot.DeepClone();
        toWrite.SchemaVersion = 1;
        toWrite.Generation = generation;
        foreach (WorkspaceDraftEntry entry in toWrite.Tabs)
        {
            NotePathUtility.ValidateRelativePath(entry.RelativePath);
            entry.Generation = generation;
        }

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(toWrite, JsonOptions);

        if (AfterSerializeBeforeCommitAsync != null)
        {
            await AfterSerializeBeforeCommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await _commitLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (generation < Interlocked.Read(ref _lastCommittedGeneration))
            {
                _logger?.Log(AppLogLevel.Info, $"丢弃过期草稿缓存写入：generation={generation}，已提交代次={_lastCommittedGeneration}。");
                return DraftWriteOutcome.Drop(generation);
            }

            Directory.CreateDirectory(_directory);
            string tempFile = Path.Combine(_directory, $".{Path.GetFileName(_filePath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (FileStream fs = PosixFilePermissions.CreateOwnerOnlyFileStream(tempFile, FileMode.CreateNew))
                {
                    await fs.WriteAsync(jsonBytes, CancellationToken.None).ConfigureAwait(false);
                    await fs.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                    fs.Flush(true);
                }

                if (BeforeAtomicReplaceAsync != null)
                {
                    await BeforeAtomicReplaceAsync(tempFile, cancellationToken).ConfigureAwait(false);
                }

                if (generation < Interlocked.Read(ref _lastCommittedGeneration))
                {
                    return DraftWriteOutcome.Drop(generation);
                }

                File.Move(tempFile, _filePath, overwrite: true);
                PosixFilePermissions.SetFileOwnerOnly(_filePath);
                Interlocked.Exchange(ref _lastCommittedGeneration, generation);
                lock (_stateSync)
                {
                    _current = toWrite.DeepClone();
                    _lastLoadWarning = null;
                }

                return DraftWriteOutcome.Commit(generation);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempFile))
                    {
                        File.Delete(tempFile);
                    }
                }
                catch (Exception ex)
                {
                    _logger?.Log(AppLogLevel.Warn, "清理草稿临时文件失败：" + ex.Message);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or JsonException)
        {
            _logger?.Log(AppLogLevel.Error, $"草稿缓存原子写入失败，正式缓存保持上一完整版本：generation={generation}", ex);
            throw;
        }
        finally
        {
            _commitLock.Release();
        }
    }

    private string? BackupCorruptFileSafe()
    {
        try
        {
            Directory.CreateDirectory(_directory);
            string backup = Path.Combine(_directory, $"{Path.GetFileName(_filePath)}.corrupt-{DateTime.Now:yyyyMMddHHmmssfff}.bak");
            File.Copy(_filePath, backup, overwrite: false);
            return backup;
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Error, "备份损坏草稿缓存失败：" + ex.Message, ex);
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _commitLock.Dispose();
    }
}
