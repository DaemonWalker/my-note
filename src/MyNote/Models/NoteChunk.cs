namespace MyNote.Models;

public sealed record NoteChunk
{
    public required string Text { get; init; }
    public required int StartOffset { get; init; }
    public required int EndOffset { get; init; }
    public required string HeadingPath { get; init; }
    public required string ContentHash { get; init; }
    public required string EmbeddingInput { get; init; }
    public required string EmbeddingPrefix { get; init; }
}
