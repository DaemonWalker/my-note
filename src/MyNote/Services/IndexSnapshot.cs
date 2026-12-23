using MyNote.Models;

namespace MyNote.Services;

public sealed record IndexedFileSnapshot(
    long FileId,
    string RelativePath,
    string PathKey,
    string Title,
    string Month,
    string ContentHash,
    long Length,
    long WriteTimeUtcTicks,
    long IndexedRevision,
    string IndexedText);

public sealed record IndexedChunkSnapshot(
    long ChunkId,
    long FileId,
    int Ordinal,
    int StartOffset,
    int EndOffset,
    string ContentHash,
    string HeadingPath,
    int VectorOffset)
{
    public int Length => EndOffset - StartOffset;
}

public sealed class IndexSnapshot
{
    private readonly float[] _vectors;
    private readonly Dictionary<long, IndexedFileSnapshot> _filesById;

    internal IndexSnapshot(
        long version,
        IReadOnlyList<IndexedFileSnapshot> files,
        IReadOnlyList<IndexedChunkSnapshot> chunks,
        float[] vectors)
    {
        Version = version;
        Files = files;
        Chunks = chunks;
        _vectors = vectors;
        _filesById = new Dictionary<long, IndexedFileSnapshot>(files.Count);
        foreach (IndexedFileSnapshot file in files)
        {
            _filesById[file.FileId] = file;
        }
    }

    public static readonly IndexSnapshot Empty = new(0, Array.Empty<IndexedFileSnapshot>(),
        Array.Empty<IndexedChunkSnapshot>(), Array.Empty<float>());

    public long Version { get; }

    public IReadOnlyList<IndexedFileSnapshot> Files { get; }

    public IReadOnlyList<IndexedChunkSnapshot> Chunks { get; }

    public int Count => Chunks.Count;

    public ReadOnlyMemory<float> Vectors => _vectors;

    internal float[] MutableVectorStorage => _vectors;

    public ReadOnlySpan<float> GetVector(int chunkIndex)
        => _vectors.AsSpan(Chunks[chunkIndex].VectorOffset, SearchConstants.EmbeddingDimension);

    public bool TryGetFile(long fileId, out IndexedFileSnapshot? file)
        => _filesById.TryGetValue(fileId, out file);

    public string? GetIndexedText(long fileId)
        => _filesById.TryGetValue(fileId, out IndexedFileSnapshot? file) ? file.IndexedText : null;

    public string? ExtractOriginalText(long fileId, int startOffset, int endOffset)
    {
        if (!_filesById.TryGetValue(fileId, out IndexedFileSnapshot? file))
        {
            return null;
        }

        string text = file.IndexedText;
        if (startOffset < 0 || endOffset < startOffset || endOffset > text.Length)
        {
            return null;
        }

        return text.Substring(startOffset, endOffset - startOffset);
    }
}
