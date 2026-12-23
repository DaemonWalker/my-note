namespace MyNote.Services;

public interface ITextEmbedder
{
    int Dimension { get; }

    Task<float[]> EmbedQueryAsync(string queryText, CancellationToken cancellationToken = default);

    Task<float[]> EmbedDocumentAsync(string documentEmbeddingInput, CancellationToken cancellationToken = default);
}

public sealed class BgeTextEmbedder : ITextEmbedder
{
    private readonly BgeEmbeddingService _embeddingService;

    public BgeTextEmbedder(BgeEmbeddingService embeddingService)
    {
        _embeddingService = embeddingService ?? throw new ArgumentNullException(nameof(embeddingService));
    }

    public int Dimension => _embeddingService.HiddenSize;

    public Task<float[]> EmbedQueryAsync(string queryText, CancellationToken cancellationToken = default)
        => _embeddingService.EncodeQueryAsync(queryText, cancellationToken);

    public Task<float[]> EmbedDocumentAsync(string documentEmbeddingInput, CancellationToken cancellationToken = default)
        => _embeddingService.EncodeDocumentAsync(documentEmbeddingInput, cancellationToken);
}
