using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using MyNote.Infrastructure;
using MyNote.Models;

namespace MyNote.Services;

public sealed class IndexCoordinatorOptions
{
    public int MaxAttemptsPerFile { get; set; } = 2;
    public int RetryDelayMilliseconds { get; set; } = 150;
}

public enum IndexWorkKind
{
    IndexFile,
    RenameFile,
    DeleteFile,
    ReconcileAll
}

public sealed record IndexWorkItem(long Sequence, IndexWorkKind Kind, string RelativePath, string? NewRelativePath = null);

public sealed class NoteIndexCoordinator : IIndexCoordinator, IDisposable
{
    public const string ReadyStatusText = "索引已就绪";
    public const string InitialStatusText = "索引尚未启动";

    private readonly AppPaths _paths;
    private readonly INoteChangeNotifier _notifier;
    private readonly ITextEmbedder _embedder;
    private readonly RuleAChunker _chunker;
    private readonly IAppLogger? _logger;
    private readonly IndexCoordinatorOptions _options;
    private readonly SqliteIndexStore _store;
    private readonly bool _ownsStore;
    private readonly Channel<IndexWorkItem> _channel;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly object _enqueueSync = new();
    private readonly object _completionSync = new();
    private readonly ConcurrentDictionary<string, long> _pathVersions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string RelativePath, long Sequence)> _failedPaths = new(StringComparer.Ordinal);

    private TaskCompletionSource _progressTcs = NewTcs();
    private long _sequence;
    private long _lastCompletedSequence;
    private int _pendingCount;
    private Task? _workerTask;
    private Task<long>? _startTask;
    private readonly object _startSync = new();
    private bool _disposed;
    private string _statusText = InitialStatusText;
    private int _queueBatchTotal;
    private int _queueBatchCompleted;
    private bool _reconcileInProgress;

    public NoteIndexCoordinator(
        AppPaths paths,
        INoteChangeNotifier notifier,
        ITextEmbedder embedder,
        BgeTextEncoder encoder,
        IAppLogger? logger = null,
        IndexCoordinatorOptions? options = null,
        SqliteIndexStore? store = null)
        : this(paths, notifier, embedder, new RuleAChunker(encoder ?? throw new ArgumentNullException(nameof(encoder))), logger, options, store)
    {
    }

    public NoteIndexCoordinator(
        AppPaths paths,
        INoteChangeNotifier notifier,
        ITextEmbedder embedder,
        RuleAChunker chunker,
        IAppLogger? logger = null,
        IndexCoordinatorOptions? options = null,
        SqliteIndexStore? store = null)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));
        _embedder = embedder ?? throw new ArgumentNullException(nameof(embedder));
        _chunker = chunker ?? throw new ArgumentNullException(nameof(chunker));
        _logger = logger;
        _options = options ?? new IndexCoordinatorOptions();
        _ownsStore = store == null;
        _store = store ?? new SqliteIndexStore(paths.IndexDatabaseFile, logger);
        _channel = Channel.CreateUnbounded<IndexWorkItem>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
    }

    public SqliteIndexStore Store => _store;

    public long CurrentSequence => Interlocked.Read(ref _sequence);

    public IndexSnapshot CurrentSnapshot => _store.CurrentSnapshot;

    public string CurrentStatusText
    {
        get { lock (_completionSync) { return _statusText; } }
    }

    private long _coalescedWorkItemCount;
    private long _droppedStaleResultCount;
    private long _skippedUnchangedFileCount;
    private long _reconcileSkippedUnchangedCount;
    private long _indexedFileCount;
    private long _reconcileBatchCount;

    public int PendingCount => Volatile.Read(ref _pendingCount);
    public long CoalescedWorkItemCount => Interlocked.Read(ref _coalescedWorkItemCount);
    public long DroppedStaleResultCount => Interlocked.Read(ref _droppedStaleResultCount);
    public long SkippedUnchangedFileCount => Interlocked.Read(ref _skippedUnchangedFileCount);
    public long ReconcileSkippedUnchangedCount => Interlocked.Read(ref _reconcileSkippedUnchangedCount);
    public long IndexedFileCount => Interlocked.Read(ref _indexedFileCount);
    public long ReconcileBatchCount => Interlocked.Read(ref _reconcileBatchCount);

    public event EventHandler<string>? StatusTextChanged;

    public Task<long> StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_startSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _startTask ??= StartCoreAsync(cancellationToken);
        }
    }

    private async Task<long> StartCoreAsync(CancellationToken cancellationToken)
    {
        await _store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        _notifier.NoteSaved += OnNoteSaved;
        _notifier.NoteRenamed += OnNoteRenamed;
        _notifier.NoteDeleted += OnNoteDeleted;
        _workerTask = Task.Run(() => RunWorkerLoopAsync(_lifetimeCts.Token));
        SetStatusText(ReadyStatusText);
        return EnqueueStartupReconcile();
    }

    private void OnNoteSaved(object? sender, NoteSavedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (TryNormalizeRelativePath(e.RelativePath, out string rel) || TryNormalizeFromFullPath(e.NotePath, out rel))
        {
            EnqueueIndexFile(rel);
        }
    }

    private void OnNoteRenamed(object? sender, NoteRenamedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (TryNormalizeRelativePath(e.OldRelativePath, out string oldRel) || TryNormalizeFromFullPath(e.OldPath, out oldRel))
        {
            if (TryNormalizeRelativePath(e.NewRelativePath, out string newRel) || TryNormalizeFromFullPath(e.NewPath, out newRel))
            {
                EnqueueRename(oldRel, newRel);
            }
        }
    }

    private void OnNoteDeleted(object? sender, NoteDeletedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (TryNormalizeRelativePath(e.RelativePath, out string rel) || TryNormalizeFromFullPath(e.NotePath, out rel))
        {
            EnqueueDelete(rel);
        }
    }

    private bool TryNormalizeFromFullPath(string fullPath, out string relativePath)
    {
        relativePath = string.Empty;
        try
        {
            string candidate = NotePathUtility.ToNotesRelativePath(_paths.NotesDirectory, fullPath);
            return TryNormalizeRelativePath(candidate, out relativePath);
        }
        catch (Exception ex) when (ex is NoteOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static bool TryNormalizeRelativePath(string? candidate, out string relativePath)
    {
        relativePath = string.Empty;
        if (string.IsNullOrWhiteSpace(candidate) || Path.IsPathRooted(candidate))
        {
            return false;
        }

        string normalized = NotePathPolicy.NormalizeRelativePath(candidate);
        if (!SqliteIndexStore.IsIndexableRelativePath(normalized))
        {
            return false;
        }

        relativePath = normalized;
        return true;
    }

    public long EnqueueIndexFile(string relativePathOrFullPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string rel = ResolveRelativeInput(relativePathOrFullPath);
        lock (_enqueueSync)
        {
            bool wasIdle = _pendingCount == 0;
            long seq = EnqueueCore(new IndexWorkItem(0, IndexWorkKind.IndexFile, rel));
            lock (_completionSync)
            {
                if (wasIdle && !_reconcileInProgress)
                {
                    _queueBatchTotal = 1;
                    _queueBatchCompleted = 0;
                }
                else if (!_reconcileInProgress)
                {
                    _queueBatchTotal++;
                }
            }

            return seq;
        }
    }

    public long EnqueueRename(string oldRelativePath, string newRelativePath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string oldRel = ResolveRelativeInput(oldRelativePath);
        string newRel = ResolveRelativeInput(newRelativePath);
        lock (_enqueueSync)
        {
            bool wasIdle = _pendingCount == 0;
            long seq = EnqueueCore(new IndexWorkItem(0, IndexWorkKind.RenameFile, oldRel, newRel));
            lock (_completionSync)
            {
                if (wasIdle && !_reconcileInProgress)
                {
                    _queueBatchTotal = 1;
                    _queueBatchCompleted = 0;
                }
                else if (!_reconcileInProgress)
                {
                    _queueBatchTotal++;
                }
            }

            return seq;
        }
    }

    public long EnqueueDelete(string relativePathOrFullPath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string rel = ResolveRelativeInput(relativePathOrFullPath);
        lock (_enqueueSync)
        {
            return EnqueueCore(new IndexWorkItem(0, IndexWorkKind.DeleteFile, rel));
        }
    }

    public long EnqueueStartupReconcile()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_enqueueSync)
        {
            return EnqueueCore(new IndexWorkItem(0, IndexWorkKind.ReconcileAll, string.Empty));
        }
    }

    private long EnqueueCore(IndexWorkItem template)
    {
        long seq = ++_sequence;
        var item = template with { Sequence = seq };
        BumpPathVersion(ComputeKey(item.RelativePath), seq);
        if (item.NewRelativePath != null)
        {
            BumpPathVersion(ComputeKey(item.NewRelativePath), seq);
        }

        Interlocked.Increment(ref _pendingCount);
        if (!_channel.Writer.TryWrite(item))
        {
            Interlocked.Decrement(ref _pendingCount);
            throw new InvalidOperationException("索引工作队列已关闭，无法接收新任务。");
        }

        return seq;
    }

    private string ResolveRelativeInput(string path)
    {
        if (TryNormalizeRelativePath(path, out string rel))
        {
            return rel;
        }

        if (Path.IsPathRooted(path) && TryNormalizeFromFullPath(path, out rel))
        {
            return rel;
        }

        throw new NoteOperationException($"路径不在 notes/YYYY-MM/*.md 内，不能加入索引：{path}");
    }

    private static string ComputeKey(string relativePath) => SqliteIndexStore.ComputePathKey(relativePath);

    private void BumpPathVersion(string pathKey, long seq)
        => _pathVersions.AddOrUpdate(pathKey, seq, (_, old) => Math.Max(old, seq));

    private bool IsPathSuperseded(string pathKey, long baselineSequence)
        => _pathVersions.TryGetValue(pathKey, out long latest) && latest > baselineSequence;

    public bool IsBarrierCompleted(long sequence)
    {
        lock (_completionSync)
        {
            return _lastCompletedSequence >= sequence;
        }
    }

    public async Task<IndexBarrierResult> WaitForBarrierAsync(long sequence, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task waitTask;
            lock (_completionSync)
            {
                if (_lastCompletedSequence >= sequence)
                {
                    break;
                }

                waitTask = _progressTcs.Task;
            }

            await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        string[] failed = _failedPaths.Values
            .Where(f => f.Sequence <= sequence)
            .Select(f => f.RelativePath)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new IndexBarrierResult(failed);
    }

    public async Task WaitForIdleAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout.HasValue)
        {
            cts.CancelAfter(timeout.Value);
        }

        try
        {
            while (true)
            {
                Task waitTask;
                lock (_completionSync)
                {
                    if (Volatile.Read(ref _pendingCount) == 0 && _lastCompletedSequence >= Interlocked.Read(ref _sequence))
                    {
                        return;
                    }

                    waitTask = _progressTcs.Task;
                }

                await waitTask.WaitAsync(cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"等待索引空闲超时（timeout={timeout}），仍有 {_pendingCount} 个任务未完成。");
        }
    }

    public async Task<long> ReconcileNowAsync(CancellationToken cancellationToken = default)
    {
        long seq = EnqueueStartupReconcile();
        IndexBarrierResult result = await WaitForBarrierAsync(seq, cancellationToken).ConfigureAwait(false);
        if (result.HasFailures)
        {
            throw new InvalidOperationException($"{SearchConstants.PartialIndexFailureMessage}：{string.Join("、", result.FailedRelativePaths)}");
        }

        return seq;
    }

    private static TaskCompletionSource NewTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void SignalProgressLocked()
    {
        TaskCompletionSource old = _progressTcs;
        _progressTcs = NewTcs();
        old.TrySetResult();
    }

    private void SetStatusText(string text)
    {
        lock (_completionSync)
        {
            if (string.Equals(_statusText, text, StringComparison.Ordinal))
            {
                return;
            }

            _statusText = text;
        }

        StatusTextChanged?.Invoke(this, text);
    }

    private async Task RunWorkerLoopAsync(CancellationToken lifetimeToken)
    {
        try
        {
            await foreach (IndexWorkItem item in _channel.Reader.ReadAllAsync(lifetimeToken).ConfigureAwait(false))
            {
                try
                {
                    await ProcessWorkItemAsync(item, lifetimeToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    string failRel = item.NewRelativePath ?? item.RelativePath;
                    if (item.Kind == IndexWorkKind.ReconcileAll)
                    {
                        failRel = "启动对账批次";
                    }

                    _logger?.Log(AppLogLevel.Error, $"索引任务失败 seq={item.Sequence} kind={item.Kind} path={failRel}", ex);
                    if (!string.IsNullOrEmpty(item.RelativePath) || item.Kind == IndexWorkKind.ReconcileAll)
                    {
                        _failedPaths[ComputeKey(failRel)] = (failRel, item.Sequence);
                    }
                }
                finally
                {
                    string? statusToRaise = null;
                    lock (_completionSync)
                    {
                        _lastCompletedSequence = Math.Max(_lastCompletedSequence, item.Sequence);
                        Interlocked.Decrement(ref _pendingCount);
                        if (!_reconcileInProgress && _pendingCount == 0)
                        {
                            string target = _failedPaths.IsEmpty ? ReadyStatusText : $"部分笔记索引失败（{_failedPaths.Count} 个文件）";
                            if (!string.Equals(_statusText, target, StringComparison.Ordinal))
                            {
                                _statusText = target;
                                statusToRaise = target;
                            }
                        }

                        SignalProgressLocked();
                    }

                    if (statusToRaise != null)
                    {
                        StatusTextChanged?.Invoke(this, statusToRaise);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Error, "索引后台队列发生未预期异常并停止", ex);
            lock (_completionSync)
            {
                SignalProgressLocked();
            }
        }
    }

    private void RaiseStatusText(string text)
    {
        bool changed = false;
        lock (_completionSync)
        {
            if (!string.Equals(_statusText, text, StringComparison.Ordinal))
            {
                _statusText = text;
                changed = true;
            }
        }

        if (changed)
        {
            StatusTextChanged?.Invoke(this, text);
        }
    }

    private async Task ProcessWorkItemAsync(IndexWorkItem item, CancellationToken lifetimeToken)
    {
        switch (item.Kind)
        {
            case IndexWorkKind.ReconcileAll:
                await ProcessReconcileAsync(item, lifetimeToken).ConfigureAwait(false);
                return;

            case IndexWorkKind.DeleteFile:
            {
                string key = ComputeKey(item.RelativePath);
                await _store.DeleteFileByPathAsync(item.RelativePath, lifetimeToken).ConfigureAwait(false);
                _failedPaths.TryRemove(key, out _);
                return;
            }

            case IndexWorkKind.IndexFile:
            case IndexWorkKind.RenameFile:
            {
                string pathKey = ComputeKey(item.NewRelativePath ?? item.RelativePath);
                string oldKey = ComputeKey(item.RelativePath);
                if (IsPathSuperseded(pathKey, item.Sequence) || IsPathSuperseded(oldKey, item.Sequence))
                {
                    Interlocked.Increment(ref _coalescedWorkItemCount);
                    return;
                }

                bool showQueueProgress = false;
                string progressText = string.Empty;
                lock (_completionSync)
                {
                    if (!_reconcileInProgress)
                    {
                        showQueueProgress = true;
                        progressText = $"正在建立索引 {_queueBatchCompleted} / {Math.Max(_queueBatchTotal, _queueBatchCompleted + 1)}…";
                    }
                }

                if (showQueueProgress)
                {
                    RaiseStatusText(progressText);
                }

                string failKey = pathKey;
                string failRel = item.NewRelativePath ?? item.RelativePath;
                string targetRel = item.Kind == IndexWorkKind.RenameFile ? item.NewRelativePath! : item.RelativePath;
                string? replaceOldRel = item.Kind == IndexWorkKind.RenameFile ? item.RelativePath : null;
                bool ok = await RunWithRetryAsync(async () =>
                {
                    bool committed = await IndexOneFileCoreAsync(
                        targetRel,
                        replaceOldRel,
                        item.Sequence,
                        forceIndex: false,
                        lifetimeToken).ConfigureAwait(false);
                    return committed || !IsPathSuperseded(oldKey, item.Sequence);
                }, failKey, failRel, item.Sequence, lifetimeToken).ConfigureAwait(false);

                if (ok)
                {
                    _failedPaths.TryRemove(failKey, out _);
                    if (item.Kind == IndexWorkKind.RenameFile)
                    {
                        _failedPaths.TryRemove(oldKey, out _);
                    }
                }

                string? progressAfter = null;
                lock (_completionSync)
                {
                    _queueBatchCompleted++;
                    if (!_reconcileInProgress && Volatile.Read(ref _pendingCount) > 0)
                    {
                        progressAfter = $"正在建立索引 {_queueBatchCompleted} / {Math.Max(_queueBatchTotal, _queueBatchCompleted)}…";
                    }
                }

                if (progressAfter != null)
                {
                    RaiseStatusText(progressAfter);
                }

                return;
            }
        }
    }

    private async Task<bool> RunWithRetryAsync(Func<Task<bool>> action, string failKey, string failRel, long sequence, CancellationToken lifetimeToken)
    {
        int maxAttempts = Math.Max(1, _options.MaxAttemptsPerFile);
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.Log(attempt < maxAttempts ? AppLogLevel.Warn : AppLogLevel.Error,
                    $"索引文件失败（第 {attempt}/{maxAttempts} 次）path={failRel}：{ex.Message}", ex);
                if (attempt < maxAttempts)
                {
                    await Task.Delay(Math.Max(0, _options.RetryDelayMilliseconds), lifetimeToken).ConfigureAwait(false);
                }
            }
        }

        _failedPaths[failKey] = (failRel, sequence);
        return false;
    }

    private async Task<bool> IndexOneFileCoreAsync(
        string relativePath,
        string? replaceOldRelativePath,
        long baselineSequence,
        bool forceIndex,
        CancellationToken ct)
    {
        string pathKey = ComputeKey(relativePath);
        string oldKey = replaceOldRelativePath != null ? ComputeKey(replaceOldRelativePath) : pathKey;
        string fullPath = NotePathUtility.ResolveFromNotesRelativePath(_paths.NotesDirectory, relativePath);
        if (string.IsNullOrEmpty(relativePath) || relativePath.StartsWith("trash/", StringComparison.OrdinalIgnoreCase))
        {
            throw new NoteOperationException("非法索引目标路径。");
        }

        NotePathUtility.EnsureNoSymlink(_paths.NotesDirectory, fullPath);
        string title = Path.GetFileNameWithoutExtension(relativePath);
        string month = relativePath.Split('/')[0];

        if (!File.Exists(fullPath))
        {
            if (!IsPathSuperseded(oldKey, baselineSequence))
            {
                await _store.DeleteFileByPathAsync(relativePath, ct).ConfigureAwait(false);
            }

            return false;
        }

        byte[] bytes = await ReadFileSharedAsync(fullPath, ct).ConfigureAwait(false);
        string contentHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        string text = SafeFileWriter.DecodeUtf8Bytes(bytes);
        long byteLength = bytes.LongLength;
        long writeTicks = File.GetLastWriteTimeUtc(fullPath).Ticks;

        if (!forceIndex && string.IsNullOrEmpty(replaceOldRelativePath))
        {
            IndexedFileRecord? existing = await _store.GetFileByPathAsync(relativePath, ct).ConfigureAwait(false);
            if (existing != null && string.Equals(existing.ContentHash, contentHash, StringComparison.Ordinal)
                && string.Equals(existing.Title, title, StringComparison.Ordinal)
                && string.Equals(existing.RelativePath, relativePath, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _skippedUnchangedFileCount);
                return true;
            }
        }

        IReadOnlyList<NoteChunk> newChunks = _chunker.Chunk(title, text);
        string oldChunkSourcePath = replaceOldRelativePath ?? relativePath;
        IReadOnlyList<ExistingChunkRecord> oldChunks = await _store.GetChunksForPathAsync(oldChunkSourcePath, ct).ConfigureAwait(false);

        var reusePools = new Dictionary<string, Queue<float[]>>(StringComparer.Ordinal);
        foreach (ExistingChunkRecord old in oldChunks.OrderBy(c => c.StartOffset).ThenBy(c => c.Ordinal))
        {
            if (!reusePools.TryGetValue(old.ContentHash, out Queue<float[]>? q))
            {
                q = new Queue<float[]>();
                reusePools[old.ContentHash] = q;
            }

            q.Enqueue(old.Embedding);
        }

        var writes = new List<IndexedChunkWrite>(newChunks.Count);
        for (int i = 0; i < newChunks.Count; i++)
        {
            NoteChunk nc = newChunks[i];
            float[] vector;
            if (reusePools.TryGetValue(nc.ContentHash, out Queue<float[]>? pool) && pool.Count > 0)
            {
                vector = pool.Dequeue();
            }
            else
            {
                vector = await _embedder.EmbedDocumentAsync(nc.EmbeddingInput, ct).ConfigureAwait(false);
                if (vector.Length != SearchConstants.EmbeddingDimension)
                {
                    throw new InvalidDataException($"Embedding 向量维度 {vector.Length} 与要求的 {SearchConstants.EmbeddingDimension} 不符。");
                }
            }

            writes.Add(new IndexedChunkWrite(nc.StartOffset, nc.EndOffset, nc.ContentHash, nc.HeadingPath, vector));
        }

        if (IsPathSuperseded(oldKey, baselineSequence)
            || (replaceOldRelativePath != null && !string.Equals(oldKey, pathKey, StringComparison.Ordinal) && IsPathSuperseded(pathKey, baselineSequence)))
        {
            Interlocked.Increment(ref _droppedStaleResultCount);
            return false;
        }

        if (!File.Exists(fullPath))
        {
            Interlocked.Increment(ref _droppedStaleResultCount);
            return false;
        }

        await _store.UpsertFileAsync(
            relativePath, title, month, contentHash, byteLength, writeTicks, baselineSequence,
            text, writes, replaceOldRelativePath, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _indexedFileCount);
        return true;
    }

    private static async Task<byte[]> ReadFileSharedAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, useAsync: true);
        using var ms = new MemoryStream();
        await fs.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    private async Task ProcessReconcileAsync(IndexWorkItem item, CancellationToken ct)
    {
        lock (_completionSync)
        {
            _reconcileInProgress = true;
        }

        try
        {
            List<(string FullPath, string RelativePath)> diskFiles = await Task.Run(() => ScanDiskNotes(), ct).ConfigureAwait(false);
            var diskMap = new Dictionary<string, (string FullPath, string RelativePath)>(StringComparer.Ordinal);
            foreach (var df in diskFiles
                .OrderBy(d => d.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.RelativePath, StringComparer.Ordinal)
                .ThenBy(d => d.FullPath, StringComparer.Ordinal))
            {
                string key = ComputeKey(df.RelativePath);
                if (diskMap.TryGetValue(key, out (string FullPath, string RelativePath) existing))
                {
                    _logger?.Log(AppLogLevel.Warn, $"磁盘笔记规范化后路径键冲突，保留 {existing.RelativePath} 并跳过 {df.RelativePath}");
                    continue;
                }

                diskMap[key] = df;
            }

            IReadOnlyList<IndexedFileRecord> dbFiles = await _store.GetAllFilesAsync(ct).ConfigureAwait(false);
            var staleDbPaths = new List<string>();
            var dbByKey = new Dictionary<string, IndexedFileRecord>(StringComparer.Ordinal);
            foreach (IndexedFileRecord dbf in dbFiles)
            {
                if (!SqliteIndexStore.IsIndexableRelativePath(dbf.RelativePath) || !diskMap.ContainsKey(dbf.PathKey))
                {
                    staleDbPaths.Add(dbf.RelativePath);
                }
                else
                {
                    dbByKey[dbf.PathKey] = dbf;
                }
            }

            if (staleDbPaths.Count > 0)
            {
                await _store.DeleteFilesAsync(staleDbPaths, ct).ConfigureAwait(false);
            }

            var toIndex = new List<(string RelativePath, string? Text, string? Hash)>();
            foreach (var df in diskMap.Values
                .OrderBy(d => d.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(d => d.RelativePath, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                string key = ComputeKey(df.RelativePath);
                if (IsPathSuperseded(key, item.Sequence))
                {
                    continue;
                }

                if (dbByKey.TryGetValue(key, out IndexedFileRecord? dbf))
                {
                    string hash = await ComputeFileHashAsync(df.FullPath, ct).ConfigureAwait(false);
                    string title = Path.GetFileNameWithoutExtension(df.RelativePath);
                    string month = df.RelativePath.Split('/')[0];
                    if (string.Equals(dbf.ContentHash, hash, StringComparison.Ordinal)
                        && string.Equals(dbf.Title, title, StringComparison.Ordinal)
                        && string.Equals(dbf.Month, month, StringComparison.Ordinal)
                        && string.Equals(dbf.RelativePath, df.RelativePath, StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref _reconcileSkippedUnchangedCount);
                        continue;
                    }
                }

                toIndex.Add((df.RelativePath, null, null));
            }

            int total = toIndex.Count;
            Interlocked.Increment(ref _reconcileBatchCount);
            if (total > 0)
            {
                SetStatusText($"正在建立索引 0 / {total}…");
            }

            int done = 0;
            foreach (var target in toIndex)
            {
                ct.ThrowIfCancellationRequested();
                string key = ComputeKey(target.RelativePath);
                if (!IsPathSuperseded(key, item.Sequence))
                {
                    bool ok = await RunWithRetryAsync(async () =>
                    {
                        bool committed = await IndexOneFileCoreAsync(
                            target.RelativePath, null, item.Sequence, forceIndex: true,
                            ct).ConfigureAwait(false);
                        return committed || IsPathSuperseded(key, item.Sequence);
                    }, key, target.RelativePath, item.Sequence, ct).ConfigureAwait(false);

                    if (ok)
                    {
                        _failedPaths.TryRemove(key, out _);
                    }
                }

                done++;
                if (total > 0)
                {
                    SetStatusText($"正在建立索引 {done} / {total}…");
                }
            }

            if (total == 0)
            {
                SetStatusText(ReadyStatusText);
            }
        }
        finally
        {
            string? finalStatus = null;
            lock (_completionSync)
            {
                _reconcileInProgress = false;
                if (_pendingCount == 0)
                {
                    string target = _failedPaths.IsEmpty ? ReadyStatusText : $"部分笔记索引失败（{_failedPaths.Count} 个文件）";
                    if (!string.Equals(_statusText, target, StringComparison.Ordinal))
                    {
                        _statusText = target;
                        finalStatus = target;
                    }
                }

                SignalProgressLocked();
            }

            if (finalStatus != null)
            {
                StatusTextChanged?.Invoke(this, finalStatus);
            }
        }
    }

    private List<(string FullPath, string RelativePath)> ScanDiskNotes()
    {
        var result = new List<(string, string)>();
        string notesRoot = Path.GetFullPath(_paths.NotesDirectory);
        if (!Directory.Exists(notesRoot))
        {
            return result;
        }

        foreach (string monthDir in Directory.EnumerateDirectories(notesRoot, "*", SearchOption.TopDirectoryOnly))
        {
            string month = Path.GetFileName(monthDir);
            if (!NotePathUtility.IsValidMonthName(month) || NotePathPolicy.HasLinkSegments(notesRoot, monthDir))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(monthDir, "*", SearchOption.TopDirectoryOnly))
            {
                if (!file.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    || NotePathPolicy.HasLinkSegments(notesRoot, file))
                {
                    continue;
                }

                string full = Path.GetFullPath(file);
                string rel = NotePathPolicy.NormalizeRelativePath(Path.GetRelativePath(notesRoot, full));
                if (SqliteIndexStore.IsIndexableRelativePath(rel))
                {
                    result.Add((full, rel));
                }
            }
        }

        return result;
    }

    private static async Task<string> ComputeFileHashAsync(string path, CancellationToken ct)
    {
        byte[] bytes = await ReadFileSharedAsync(path, ct).ConfigureAwait(false);
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifier.NoteSaved -= OnNoteSaved;
        _notifier.NoteRenamed -= OnNoteRenamed;
        _notifier.NoteDeleted -= OnNoteDeleted;

        lock (_enqueueSync)
        {
            _channel.Writer.TryComplete();
        }

        if (_workerTask != null)
        {
            try
            {
                if (!_workerTask.Wait(TimeSpan.FromSeconds(3)))
                {
                    _lifetimeCts.Cancel();
                    _workerTask.Wait(TimeSpan.FromSeconds(2));
                }
            }
            catch
            {
            }
        }

        _lifetimeCts.Cancel();
        if (_ownsStore)
        {
            _store.Dispose();
        }

        _lifetimeCts.Dispose();
    }
}
