# Architecture

PageCite follows Clean Architecture. Dependencies point inward: Web → Infrastructure → Application → Domain.

```mermaid
flowchart LR
  subgraph Web["PageCite.Web (composition root)"]
    API["REST + SSE /api"]
    MCP["MCP server /mcp, --stdio"]
    UI["Playground /"]
  end
  subgraph Infra["Infrastructure"]
    MEM["InMemory store + file loaders"]
    SQL["Sqlite store"]
    PG["Postgres store"]
    QD["Qdrant store"]
    OAI["OpenAI-compatible provider"]
    DOCS["PDF + Word loaders"]
  end
  subgraph App["Application"]
    ING["IngestionService"]
    SRCH["SearchService"]
    ANS["AnswerService"]
    PORTS["Ports: IVectorStore, IChunker, IReranker, IContextualizer, IDocumentLoader"]
  end
  subgraph Dom["Domain (no dependencies)"]
    MODELS["RagDocument, RagChunk, SearchHit, Citation"]
    ALGO["BM25, RRF, cosine, tokenizer"]
  end
  Web --> Infra --> App --> Dom
  Web --> App
```

## Layers

| Layer | Project | Depends on | Holds |
| --- | --- | --- | --- |
| Domain | `PageCite.Domain` | nothing | Models and pure retrieval algorithms |
| Application | `PageCite.Application` | Domain, `Microsoft.Extensions.AI` abstractions | Ports, chunkers, use cases, prompts, DI |
| Infrastructure | `PageCite.Infrastructure.*` | Application | Vector stores, model provider, file loaders |
| Web | `PageCite.Web` | everything | HTTP API, MCP server, playground |

Each infrastructure provider is its own package, so a consumer only pulls the drivers it uses.

## Ingestion

1. A loader turns a file into a `RagDocument`. PDF and Word loaders emit markdown: PDF pages become
   `## Page N` sections and Word heading styles become `#` headings, so their chunks get the same
   heading paths as markdown files (`Contract › Page 4`, `Handbook › Travel › Hotels`).
2. `AutoChunker` picks `MarkdownChunker` for markdown and `RecursiveTextChunker` otherwise.
   Markdown chunks start with their heading path, e.g. `Setup › Docker`.
3. When `Contextualize` is on, `LlmContextualizer` asks the chat model for a 1-2 sentence
   context per chunk. The document goes first in the prompt so providers with prompt caching reuse it.
   For documents over 48,000 characters the model sees the opening and the part around the chunk.
4. Chunks are embedded in batches and upserted. Re-ingesting a document id replaces its chunks
   in one transaction (Qdrant writes the new chunks before removing stale ones), so a failure never loses the document.

## Retrieval

`SearchService` supports three modes:

- **Dense**: cosine similarity on embeddings.
- **Keyword**: BM25 (in-memory), FTS5 (SQLite), `tsvector` (Postgres) or sparse vectors (Qdrant).
- **Hybrid** (default): both, fused with reciprocal rank fusion. Postgres and Qdrant fuse inside the
  database in one round trip; other stores are fused by the application layer.

With `Rerank` on, the service fetches `CandidateK` candidates and the `LlmReranker` orders them
in a single listwise call before the top `TopK` are kept.

## Answering

`AnswerService` numbers the retrieved chunks as `<source id="n">` blocks and instructs the model
to cite with `[n]`. Only sources whose markers appear in the answer are returned as citations.
Streaming returns the sources before the first token, so a UI can show them immediately.
