using PageCite.Application.Abstractions;
using PageCite.Domain;
using PageCite.Domain.Retrieval;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PageCite.Application.Services;

/// <summary>Ingest use case: chunk, optionally contextualize, embed and store documents.</summary>
public sealed class IngestionService(
    IChunker chunker,
    IEmbeddingGenerator<string, Embedding<float>> embedder,
    IVectorStore store,
    VectorStoreInitializer initializer,
    IOptions<RagOptions> options,
    ILogger<IngestionService> logger,
    IContextualizer? contextualizer = null)
{
    private readonly RagOptions _options = options.Value;

    /// <summary>Ingests a document, replacing any earlier version with the same id.</summary>
    public async Task<IngestResult> IngestAsync(RagDocument document, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(document.Id);
        document = document with
        {
            Content = TextNormalizer.Normalize(document.Content),
            Title = document.Title is null ? null : TextNormalizer.Normalize(document.Title),
        };

        var chunks = chunker.Chunk(document);
        if (chunks.Count == 0)
        {
            await DeleteAsync(document.Id, cancellationToken).ConfigureAwait(false);
            return new IngestResult(document.Id, 0, false);
        }

        var contextualized = _options.Contextualize && contextualizer is not null;
        if (contextualized)
        {
            chunks = await contextualizer!.ContextualizeAsync(document, chunks, cancellationToken).ConfigureAwait(false);
        }

        var embedded = new List<RagChunk>(chunks.Count);
        foreach (var batch in chunks.Chunk(Math.Max(1, _options.EmbeddingBatchSize)))
        {
            var vectors = await embedder.GenerateAsync(batch.Select(c => c.IndexText), cancellationToken: cancellationToken).ConfigureAwait(false);
            embedded.AddRange(batch.Select((c, i) => c with { Embedding = vectors[i].Vector }));
        }

        await initializer.EnsureAsync(embedded[0].Embedding.Length, cancellationToken).ConfigureAwait(false);
        await store.ReplaceDocumentAsync(document.Id, embedded, cancellationToken).ConfigureAwait(false);

        logger.LogInformation("Ingested {DocumentId}: {Chunks} chunks (contextualized: {Contextualized})", document.Id, embedded.Count, contextualized);
        return new IngestResult(document.Id, embedded.Count, contextualized);
    }

    /// <summary>Ingests many documents one after another.</summary>
    public async Task<IReadOnlyList<IngestResult>> IngestManyAsync(IAsyncEnumerable<RagDocument> documents, CancellationToken cancellationToken = default)
    {
        var results = new List<IngestResult>();
        await foreach (var document in documents.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            results.Add(await IngestAsync(document, cancellationToken).ConfigureAwait(false));
        }

        return results;
    }

    /// <summary>Deletes a document and its chunks.</summary>
    public async Task DeleteAsync(string documentId, CancellationToken cancellationToken = default)
    {
        await initializer.EnsureAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await store.DeleteDocumentAsync(documentId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lists stored document ids.</summary>
    public async Task<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        await initializer.EnsureAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        return await store.ListDocumentIdsAsync(cancellationToken).ConfigureAwait(false);
    }
}
