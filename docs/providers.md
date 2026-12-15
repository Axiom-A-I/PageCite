# Providers

## Model providers

PageCite needs two services from `Microsoft.Extensions.AI`:

- `IChatClient` for answers, reranking and contextual retrieval.
- `IEmbeddingGenerator<string, Embedding<float>>` for embeddings.

`PageCite.Infrastructure.OpenAI` registers both for any OpenAI-compatible API:

| Service | `BaseUrl` | Example models |
| --- | --- | --- |
| OpenAI | *(empty)* | `gpt-4.1-mini`, `text-embedding-3-small` |
| Ollama | `http://localhost:11434/v1` | `llama3.2`, `nomic-embed-text` |
| LM Studio | `http://localhost:1234/v1` | any loaded model |
| vLLM | `http://host:8000/v1` | served model |
| Groq | `https://api.groq.com/openai/v1` | chat only; set `EmbeddingBaseUrl` elsewhere |
| OpenRouter | `https://openrouter.ai/api/v1` | chat only; set `EmbeddingBaseUrl` elsewhere |

Chat and embeddings can come from different servers: set `EmbeddingBaseUrl` and `EmbeddingApiKey`.

Any other `Microsoft.Extensions.AI` client works too. Register it yourself before or instead of
`UseOpenAICompatible`:

```csharp
services.AddSingleton<IChatClient>(myAnthropicOrAzureClient);
services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(myEmbedder);
services.AddPageCite().UseSqlite("rag.db");
```

## Vector stores

| Store | Package | Dense | Keyword | Hybrid fusion | Best for |
| --- | --- | --- | --- | --- | --- |
| InMemory | `PageCite.Infrastructure` | exact cosine | BM25 | application RRF | tests, demos |
| SQLite | `PageCite.Infrastructure.Sqlite` | exact cosine | FTS5 BM25 | application RRF | local apps, < ~100k chunks |
| Postgres | `PageCite.Infrastructure.Postgres` | pgvector HNSW | `tsvector` + GIN | in-SQL RRF | existing Postgres, production |
| Qdrant | `PageCite.Infrastructure.Qdrant` | HNSW | sparse BM25 + IDF | Qdrant Query API RRF | large corpora |

## Writing your own store

Implement `IVectorStore` from `PageCite.Application.Abstractions`:

```csharp
public sealed class MyStore : IVectorStore
{
    public bool SupportsNativeHybrid => false; // the application fuses Dense + Keyword for you
    public Task EnsureCreatedAsync(int dimensions, CancellationToken ct = default) { ... }
    public Task UpsertAsync(IReadOnlyCollection<RagChunk> chunks, CancellationToken ct = default) { ... }
    public Task ReplaceDocumentAsync(string documentId, IReadOnlyCollection<RagChunk> chunks, CancellationToken ct = default) { ... } // must not lose the old version on failure
    public Task DeleteDocumentAsync(string documentId, CancellationToken ct = default) { ... }
    public Task<IReadOnlyList<string>> ListDocumentIdsAsync(CancellationToken ct = default) { ... }
    public Task<IReadOnlyList<SearchHit>> SearchAsync(SearchRequest request, CancellationToken ct = default) { ... }
}

services.AddPageCite().UseVectorStore<MyStore>();
```

Then add a subclass of `VectorStoreContract` in `tests/PageCite.IntegrationTests` so it is held
to the same behaviour as the built-in stores.

Rerankers (`IReranker`), chunkers (`IChunker`), contextualizers (`IContextualizer`) and loaders
(`IDocumentLoader`) plug in the same way with `UseReranker<T>()`, `UseChunker<T>()` and so on.
