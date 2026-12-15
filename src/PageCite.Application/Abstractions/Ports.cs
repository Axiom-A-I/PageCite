using PageCite.Domain;

namespace PageCite.Application.Abstractions;

/// <summary>
/// Stores chunks with their embeddings and searches them.
/// Implement this to plug in a new vector database.
/// </summary>
public interface IVectorStore
{
    /// <summary>
    /// True when the store fuses dense and keyword results itself for <see cref="SearchMode.Hybrid"/>.
    /// When false, the pipeline runs dense and keyword searches separately and fuses them with RRF.
    /// </summary>
    bool SupportsNativeHybrid { get; }

    /// <summary>Creates tables, collections or indexes if missing. Safe to call repeatedly.</summary>
    /// <param name="dimensions">Embedding dimensions.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task EnsureCreatedAsync(int dimensions, CancellationToken cancellationToken = default);

    /// <summary>Inserts or replaces chunks by id.</summary>
    Task UpsertAsync(IReadOnlyCollection<RagChunk> chunks, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces every chunk of a document with <paramref name="chunks"/>. If this fails, the old version must
    /// not be lost: use one transaction, or write the new chunks before removing the stale ones.
    /// </summary>
    Task ReplaceDocumentAsync(string documentId, IReadOnlyCollection<RagChunk> chunks, CancellationToken cancellationToken = default);

    /// <summary>Deletes every chunk of a document.</summary>
    Task DeleteDocumentAsync(string documentId, CancellationToken cancellationToken = default);

    /// <summary>Lists ids of stored documents.</summary>
    Task<IReadOnlyList<string>> ListDocumentIdsAsync(CancellationToken cancellationToken = default);

    /// <summary>Searches the store.</summary>
    Task<IReadOnlyList<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Splits a document into chunks.</summary>
public interface IChunker
{
    /// <summary>Splits <paramref name="document"/>. Returned chunks have no embedding yet.</summary>
    IReadOnlyList<RagChunk> Chunk(RagDocument document);
}

/// <summary>Reorders candidate hits by relevance to the query.</summary>
public interface IReranker
{
    /// <summary>Returns up to <paramref name="topK"/> hits, best first.</summary>
    Task<IReadOnlyList<SearchHit>> RerankAsync(
        string query,
        IReadOnlyList<SearchHit> candidates,
        int topK,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Adds situating context to chunks before they are embedded ("contextual retrieval").
/// </summary>
public interface IContextualizer
{
    /// <summary>Returns the chunks with <see cref="RagChunk.Context"/> filled in.</summary>
    Task<IReadOnlyList<RagChunk>> ContextualizeAsync(
        RagDocument document,
        IReadOnlyList<RagChunk> chunks,
        CancellationToken cancellationToken = default);
}

/// <summary>Turns a file or other source into a <see cref="RagDocument"/>.</summary>
public interface IDocumentLoader
{
    /// <summary>True if this loader handles the given path or URI.</summary>
    bool CanLoad(string path);

    /// <summary>Loads the document.</summary>
    Task<RagDocument> LoadAsync(string path, CancellationToken cancellationToken = default);
}
