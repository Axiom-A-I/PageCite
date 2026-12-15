using PageCite.Application.Abstractions;
using PageCite.Domain;
using PageCite.Domain.Retrieval;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace PageCite.Application.Services;

/// <summary>Search use case: dense, keyword or hybrid retrieval, then optional reranking.</summary>
public sealed class SearchService(
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    IVectorStore store,
    VectorStoreInitializer initializer,
    IOptions<RagOptions> options,
    IReranker? reranker = null)
{
    private readonly RagOptions _options = options.Value;

    /// <summary>Returns the best chunks for the query.</summary>
    public async Task<IReadOnlyList<SearchHit>> SearchAsync(RagQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query.Text);

        var topK = query.TopK ?? _options.TopK;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topK, nameof(query.TopK));
        var mode = query.Mode ?? _options.Mode;
        var rerank = (query.Rerank ?? _options.Rerank) && reranker is not null;
        var candidateK = rerank ? Math.Max(_options.CandidateK, topK) : topK;

        var vector = mode == SearchMode.Keyword
            ? ReadOnlyMemory<float>.Empty
            : await embedder.GenerateVectorAsync(query.Text, cancellationToken: cancellationToken).ConfigureAwait(false);

        await initializer.EnsureAsync(vector.IsEmpty ? null : vector.Length, cancellationToken).ConfigureAwait(false);

        var request = new SearchRequest { Query = query.Text, Vector = vector, TopK = candidateK, Mode = mode, Filter = query.Filter };
        var hits = await RetrieveAsync(request, cancellationToken).ConfigureAwait(false);

        return rerank
            ? await reranker!.RerankAsync(query.Text, hits, topK, cancellationToken).ConfigureAwait(false)
            : hits.Take(topK).ToList();
    }

    private async Task<IReadOnlyList<SearchHit>> RetrieveAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        if (request.Mode != SearchMode.Hybrid || store.SupportsNativeHybrid)
        {
            return await store.SearchAsync(request, cancellationToken).ConfigureAwait(false);
        }

        // Over-fetch each list so fusion has enough overlap to work with.
        var perList = request.TopK * 2;
        var dense = store.SearchAsync(request with { Mode = SearchMode.Dense, TopK = perList }, cancellationToken);
        var keyword = store.SearchAsync(request with { Mode = SearchMode.Keyword, TopK = perList }, cancellationToken);
        await Task.WhenAll(dense, keyword).ConfigureAwait(false);

        return ReciprocalRankFusion.Fuse(
            [(await dense.ConfigureAwait(false), _options.DenseWeight), (await keyword.ConfigureAwait(false), _options.KeywordWeight)],
            request.TopK,
            _options.RrfK);
    }
}
