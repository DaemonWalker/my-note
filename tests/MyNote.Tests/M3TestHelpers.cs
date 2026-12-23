using System.Collections.Concurrent;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.Tests;

public sealed class FakeEmbedder : ITextEmbedder
{
    private readonly object _sync = new();
    private readonly List<(string Substring, double Score)> _scoreRules = new();
    private readonly List<string> _docCalls = new();
    private readonly List<string> _queryCalls = new();
    private int _activeDocCalls;

    public int Dimension => SearchConstants.EmbeddingDimension;

    public float[] QueryVector { get; set; } = BasisQueryVector();
    public double DefaultDocumentScore { get; set; } = 0.1;
    public TimeSpan DocumentDelay { get; set; } = TimeSpan.Zero;
    public TimeSpan QueryDelay { get; set; } = TimeSpan.Zero;

    public Func<string, Task>? BeforeDocumentAsync { get; set; }
    public Func<string, bool>? ShouldFailDocument { get; set; }
    public Func<string, bool>? ShouldFailQuery { get; set; }

    public IReadOnlyList<string> DocumentCalls { get { lock (_sync) { return _docCalls.ToList(); } } }
    public IReadOnlyList<string> QueryCalls { get { lock (_sync) { return _queryCalls.ToList(); } } }
    public int DocumentCallCount => DocumentCalls.Count;
    public int QueryCallCount => QueryCalls.Count;
    public int MaxConcurrentDocumentCalls { get; private set; }

    public void AddScoreRule(string bodySubstring, double score)
    {
        lock (_sync)
        {
            _scoreRules.Add((bodySubstring, score));
        }
    }

    public static float[] BasisQueryVector()
    {
        var v = new float[SearchConstants.EmbeddingDimension];
        v[0] = 1f;
        return v;
    }

    public static float[] VectorForScore(double score)
    {
        var v = new float[SearchConstants.EmbeddingDimension];
        v[0] = (float)score;
        v[1] = (float)Math.Sqrt(Math.Max(0.0, 1.0 - score * score));
        return v;
    }

    public async Task<float[]> EmbedQueryAsync(string queryText, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            _queryCalls.Add(queryText);
        }

        if (ShouldFailQuery?.Invoke(queryText) == true)
        {
            throw new InvalidOperationException("模拟查询向量推理失败");
        }

        if (QueryDelay > TimeSpan.Zero)
        {
            await Task.Delay(QueryDelay, cancellationToken).ConfigureAwait(false);
        }

        return QueryVector.ToArray();
    }

    public async Task<float[]> EmbedDocumentAsync(string documentEmbeddingInput, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            _docCalls.Add(documentEmbeddingInput);
        }

        int concurrent = Interlocked.Increment(ref _activeDocCalls);
        lock (_sync)
        {
            if (concurrent > MaxConcurrentDocumentCalls)
            {
                MaxConcurrentDocumentCalls = concurrent;
            }
        }

        try
        {
            if (BeforeDocumentAsync != null)
            {
                await BeforeDocumentAsync(documentEmbeddingInput).WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (ShouldFailDocument?.Invoke(documentEmbeddingInput) == true)
            {
                throw new InvalidOperationException("模拟文档向量推理失败");
            }

            if (DocumentDelay > TimeSpan.Zero)
            {
                await Task.Delay(DocumentDelay, cancellationToken).ConfigureAwait(false);
            }

            double score = DefaultDocumentScore;
            lock (_sync)
            {
                foreach (var rule in _scoreRules)
                {
                    if (documentEmbeddingInput.Contains(rule.Substring, StringComparison.Ordinal))
                    {
                        score = rule.Score;
                    }
                }
            }

            return VectorForScore(score);
        }
        finally
        {
            Interlocked.Decrement(ref _activeDocCalls);
        }
    }
}

public sealed class StubIndexCoordinator : IIndexCoordinator
{
    public long CurrentSequence { get; set; }
    public IndexSnapshot CurrentSnapshot { get; set; } = IndexSnapshot.Empty;
    public string CurrentStatusText { get; set; } = "索引已就绪";

    public event EventHandler<string>? StatusTextChanged;

    public Func<long, CancellationToken, Task<IndexBarrierResult>>? OnWaitBarrier { get; set; }
    public List<long> WaitedBarriers { get; } = new();

    public bool IsBarrierCompleted(long sequence) => false;

    public Task<long> StartAsync(CancellationToken cancellationToken = default) => Task.FromResult(0L);

    public Task<IndexBarrierResult> WaitForBarrierAsync(long sequence, CancellationToken cancellationToken = default)
    {
        WaitedBarriers.Add(sequence);
        if (OnWaitBarrier != null)
        {
            return OnWaitBarrier(sequence, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new IndexBarrierResult(Array.Empty<string>()));
    }

    public Task WaitForIdleAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public void RaiseStatus(string text) => StatusTextChanged?.Invoke(this, text);
}

public static class M3IndexTestFactory
{
    public static BgeTextEncoder CreateEncoder()
        => new(TestModelPaths.ResolveModelDirectory());

    public static NoteChunk MakeChunk(int start, int end, string hash)
        => new()
        {
            Text = string.Empty,
            StartOffset = start,
            EndOffset = end,
            HeadingPath = string.Empty,
            ContentHash = hash,
            EmbeddingInput = string.Empty,
            EmbeddingPrefix = string.Empty
        };

    public static IndexSnapshot BuildSnapshot(IEnumerable<(long FileId, string RelPath, string Text)> files)
    {
        var fileList = new List<IndexedFileSnapshot>();
        var chunkList = new List<IndexedChunkSnapshot>();
        var vectors = new List<float>();
        int order = 0;
        foreach (var (fileId, rel, text) in files)
        {
            int start = text.IndexOf("片段", StringComparison.Ordinal);
            if (start < 0)
            {
                start = 0;
            }

            string body = text[start..];
            string hash = $"hash-{fileId}-{order}";
            fileList.Add(new IndexedFileSnapshot(
                fileId, rel, SqliteIndexStore.ComputePathKey(rel), Path.GetFileNameWithoutExtension(rel),
                rel.Split('/')[0], "filehash", text.Length, 0, order + 1, text));
            chunkList.Add(new IndexedChunkSnapshot(
                order + 1, fileId, 0, start, text.Length, hash, string.Empty, chunkList.Count * SearchConstants.EmbeddingDimension));
            vectors.AddRange(FakeEmbedder.VectorForScore(0.5));
            order++;
        }

        return new IndexSnapshot(1, fileList, chunkList, vectors.ToArray());
    }

    public static async Task WriteNoteFileAsync(AppPaths paths, string relativePath, string content)
    {
        string full = NotePathUtility.ResolveFromNotesRelativePath(paths.NotesDirectory, relativePath);
        await SafeFileWriter.WriteUtf8NoBomAtomicAsync(full, content);
    }
}
