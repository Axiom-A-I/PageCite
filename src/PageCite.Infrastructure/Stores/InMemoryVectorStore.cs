using PageCite.Application.Abstractions;
using PageCite.Domain;
using PageCite.Domain.Retrieval;

namespace PageCite.Infrastructure.Stores;

/// <summary>
/// Thread-safe in-memory store with brute-force cosine search and BM25.
/// Good for tests, demos and small corpora (tens of thousands of chunks).
/// </summary>
public sealed class InMemoryVectorStore : IVectorStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, RagChunk> _chunks = new(StringComparer.Ordinal);
    private readonly Bm25Index _bm25 = new();

    /// <inheritdoc />
    public bool SupportsNativeHybrid => false;

    /// <inheritdoc />
    public Task EnsureCreatedAsync(int dimensions, CancellationToken cancellationToken = default) => Task.CompletedTask;

    /// <inheritdoc />
    public Task UpsertAsync(IReadOnlyCollection<RagChunk> chunks, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Upsert(chunks);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ReplaceDocumentAsync(string documentId, IReadOnlyCollection<RagChunk> chunks, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Delete(documentId);
            Upsert(chunks);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteDocumentAsync(string documentId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            Delete(documentId);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ListDocumentIdsAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<string> ids = _chunks.Values.Select(c => c.DocumentId).Distinct().Order(StringComparer.Ordinal).ToList();
            return Task.FromResult(ids);
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            IReadOnlyList<SearchHit> result = request.Mode switch
            {
                SearchMode.Dense => Dense(request),
                SearchMode.Keyword => Keyword(request),
                _ => ReciprocalRankFusion.Fuse([(Dense(request), 1.0), (Keyword(request), 1.0)], request.TopK),
            };
            return Task.FromResult(result);
        }
    }

    private void Upsert(IReadOnlyCollection<RagChunk> chunks)
    {
        foreach (var chunk in chunks)
        {
            _chunks[chunk.Id] = chunk;
            _bm25.Upsert(chunk.Id, chunk.IndexText);
        }
    }

    private void Delete(string documentId)
    {
        foreach (var id in _chunks.Values.Where(c => c.DocumentId == documentId).Select(c => c.Id).ToList())
        {
            _chunks.Remove(id);
            _bm25.Remove(id);
        }
    }

    private List<SearchHit> Dense(SearchRequest request)
    {
        if (request.Vector.IsEmpty)
        {
            return [];
        }

        return _chunks.Values
            .Where(c => MetadataFilter.Matches(c, request.Filter))
            .Select(c => new SearchHit(c, VectorMath.Cosine(c.Embedding.Span, request.Vector.Span)))
            .OrderByDescending(h => h.Score)
            .Take(request.TopK)
            .ToList();
    }

    private List<SearchHit> Keyword(SearchRequest request) =>
        _bm25.Score(request.Query, id => MetadataFilter.Matches(_chunks[id], request.Filter))
            .OrderByDescending(x => x.Score)
            .Take(request.TopK)
            .Select(x => new SearchHit(_chunks[x.Id], x.Score))
            .ToList();
}
