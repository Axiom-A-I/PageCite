using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PageCite.Application;
using PageCite.Application.Abstractions;
using PageCite.Domain;
using PageCite.Domain.Retrieval;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using static Qdrant.Client.Grpc.Conditions;
using SearchMode = PageCite.Domain.SearchMode;

namespace PageCite.Infrastructure.Qdrant;

/// <summary>
/// Qdrant store. Each point has a dense vector and a BM25-style sparse vector (Qdrant applies IDF
/// server-side). Hybrid search uses Qdrant's Query API with two prefetches fused by RRF.
/// </summary>
public sealed class QdrantVectorStore(QdrantClient client, string collection = "rag_chunks") : IVectorStore
{
    private const string Dense = "dense";
    private const string Sparse = "bm25";
    private const float K1 = 1.2f;

    /// <inheritdoc />
    public bool SupportsNativeHybrid => true;

    /// <inheritdoc />
    public async Task EnsureCreatedAsync(int dimensions, CancellationToken cancellationToken = default)
    {
        if (await client.CollectionExistsAsync(collection, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await client.CreateCollectionAsync(
            collection,
            vectorsConfig: new VectorParamsMap { Map = { [Dense] = new VectorParams { Size = (ulong)dimensions, Distance = Distance.Cosine } } },
            sparseVectorsConfig: new SparseVectorConfig { Map = { [Sparse] = new SparseVectorParams { Modifier = Modifier.Idf } } },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await client.CreatePayloadIndexAsync(collection, "document_id", PayloadSchemaType.Keyword, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpsertAsync(IReadOnlyCollection<RagChunk> chunks, CancellationToken cancellationToken = default)
    {
        var points = chunks.Select(c =>
        {
            var point = new PointStruct
            {
                Id = PointIdFor(c.Id),
                Vectors = new Dictionary<string, Vector>
                {
                    [Dense] = c.Embedding.ToArray(),
                    [Sparse] = SparseVectorFor(c.IndexText),
                },
            };
            point.Payload["chunk_id"] = c.Id;
            point.Payload["document_id"] = c.DocumentId;
            point.Payload["idx"] = c.Index;
            point.Payload["text"] = c.Text;
            point.Payload["context"] = c.Context ?? string.Empty;
            point.Payload["title"] = c.Title ?? string.Empty;
            point.Payload["source"] = c.Source ?? string.Empty;
            point.Payload["metadata_json"] = JsonSerializer.Serialize(c.Metadata);
            foreach (var (key, value) in c.Metadata)
            {
                point.Payload[$"meta_{key}"] = value;
            }

            return point;
        }).ToList();

        if (points.Count > 0)
        {
            await client.UpsertAsync(collection, points, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task ReplaceDocumentAsync(string documentId, IReadOnlyCollection<RagChunk> chunks, CancellationToken cancellationToken = default)
    {
        // Qdrant has no transactions: write the new chunks first, then drop what the old version left behind.
        await UpsertAsync(chunks, cancellationToken).ConfigureAwait(false);

        var stale = new Filter { Must = { MatchKeyword("document_id", documentId) } };
        if (chunks.Count > 0)
        {
            stale.MustNot.Add(HasId(chunks.Select(c => PointGuidFor(c.Id)).ToList()));
        }

        await client.DeleteAsync(collection, stale, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task DeleteDocumentAsync(string documentId, CancellationToken cancellationToken = default) =>
        client.DeleteAsync(collection, MatchKeyword("document_id", documentId), cancellationToken: cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListDocumentIdsAsync(CancellationToken cancellationToken = default)
    {
        var facets = await client.FacetAsync(collection, "document_id", limit: 100_000, cancellationToken: cancellationToken).ConfigureAwait(false);
        return facets.Hits.Select(f => f.Value.StringValue).Order(StringComparer.Ordinal).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        var filter = BuildFilter(request.Filter);
        var sparse = SparseVectorFor(request.Query);
        var hasSparse = sparse.Item2.Length > 0;
        var hasDense = !request.Vector.IsEmpty;
        var limit = (ulong)request.TopK;

        IReadOnlyList<ScoredPoint> points = (request.Mode, hasDense, hasSparse) switch
        {
            (SearchMode.Hybrid, true, true) => await client.QueryAsync(
                collection,
                query: Fusion.Rrf,
                prefetch:
                [
                    new PrefetchQuery { Query = request.Vector.ToArray(), Using = Dense, Filter = filter, Limit = limit * 2 },
                    new PrefetchQuery { Query = sparse, Using = Sparse, Filter = filter, Limit = limit * 2 },
                ],
                limit: limit,
                payloadSelector: true,
                vectorsSelector: new WithVectorsSelector { Include = new VectorsSelector { Names = { Dense } } },
                cancellationToken: cancellationToken).ConfigureAwait(false),
            (not SearchMode.Keyword, true, _) => await QueryOneAsync(request.Vector.ToArray(), Dense).ConfigureAwait(false),
            (not SearchMode.Dense, _, true) => await QueryOneAsync(sparse, Sparse).ConfigureAwait(false),
            _ => [],
        };

        return points.Select(p => new SearchHit(ToChunk(p), p.Score)).ToList();

        Task<IReadOnlyList<ScoredPoint>> QueryOneAsync(Query query, string vectorName) =>
            client.QueryAsync(
                collection,
                query: query,
                usingVector: vectorName,
                filter: filter,
                limit: limit,
                payloadSelector: true,
                vectorsSelector: new WithVectorsSelector { Include = new VectorsSelector { Names = { Dense } } },
                cancellationToken: cancellationToken);
    }

    /// <summary>BM25-style term weights: saturated term frequency per hashed term. Qdrant adds IDF.</summary>
    public static (float[] Values, uint[] Indices) SparseVectorFor(string text)
    {
        var counts = new Dictionary<uint, int>();
        foreach (var term in TextTokenizer.Tokenize(text))
        {
            var index = BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes(term)), 0);
            counts[index] = counts.GetValueOrDefault(index) + 1;
        }

        var ordered = counts.OrderBy(kv => kv.Key).ToList();
        return (ordered.Select(kv => kv.Value * (K1 + 1) / (kv.Value + K1)).ToArray(), ordered.Select(kv => kv.Key).ToArray());
    }

    private static Filter? BuildFilter(IReadOnlyDictionary<string, string>? filter)
    {
        if (filter is null || filter.Count == 0)
        {
            return null;
        }

        var result = new Filter();
        foreach (var (key, value) in filter)
        {
            result.Must.Add(MatchKeyword($"meta_{MetadataKeys.Validate(key)}", value));
        }

        return result;
    }

    private static PointId PointIdFor(string chunkId) => PointGuidFor(chunkId);

    private static Guid PointGuidFor(string chunkId) => new(MD5.HashData(Encoding.UTF8.GetBytes(chunkId)));

    private static RagChunk ToChunk(ScoredPoint p)
    {
        string Str(string key) => p.Payload.TryGetValue(key, out var v) ? v.StringValue : string.Empty;
        string? Opt(string key) => Str(key) is { Length: > 0 } s ? s : null;

        return new RagChunk
        {
            Id = Str("chunk_id"),
            DocumentId = Str("document_id"),
            Index = p.Payload.TryGetValue("idx", out var idx) ? (int)idx.IntegerValue : 0,
            Text = Str("text"),
            Context = Opt("context"),
            Title = Opt("title"),
            Source = Opt("source"),
            Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(Str("metadata_json") is { Length: > 0 } m ? m : "{}") ?? [],
            Embedding = p.Vectors?.Vectors?.Vectors.TryGetValue(Dense, out var dense) == true ? dense.Dense.Data.ToArray() : ReadOnlyMemory<float>.Empty,
        };
    }
}

/// <summary>Registers the Qdrant store.</summary>
public static class DependencyInjection
{
    /// <summary>Stores chunks in Qdrant. Use the gRPC port (6334 by default).</summary>
    public static PageCiteBuilder UseQdrant(this PageCiteBuilder builder, string host = "localhost", int port = 6334, bool https = false, string? apiKey = null, string collection = "rag_chunks") =>
        builder.UseVectorStore(_ => new QdrantVectorStore(new QdrantClient(host, port, https, apiKey), collection));
}
