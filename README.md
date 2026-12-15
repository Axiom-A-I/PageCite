# PageCite

**Provider-agnostic retrieval-augmented generation (RAG) for .NET 10, built on `Microsoft.Extensions.AI`.**

Plug in any model and any vector store. You get hybrid search, reranking, contextual retrieval,
cited answers, a REST and streaming API, and an MCP server so AI agents can use your knowledge base.

[![CI](https://github.com/Axiom-A-I/PageCite/actions/workflows/ci.yml/badge.svg)](https://github.com/Axiom-A-I/PageCite/actions/workflows/ci.yml)
[![License: PolyForm Shield 1.0.0](https://img.shields.io/badge/license-PolyForm%20Shield%201.0.0-blue.svg)](LICENSE.md)

```csharp
services.AddPageCite(o => o.Rerank = true)
    .UsePostgres(connectionString)                 // or UseSqlite, UseQdrant, UseInMemoryStore
    .UseOpenAICompatible(o =>                      // OpenAI, Ollama, LM Studio, vLLM, Groq, OpenRouter
    {
        o.BaseUrl = "http://localhost:11434/v1";
        o.ChatModel = "llama3.2";
        o.EmbeddingModel = "nomic-embed-text";
    });

await ingest.IngestAsync(new RagDocument("handbook", markdown, "Team handbook"));
var answer = await answers.AskAsync("How do we deploy on Fridays?");
// answer.Answer:    "We don't. Deploys freeze at 15:00 on Fridays [1]."
// answer.Citations: [1] Team handbook › Releases
```

## Features

- **Swap anything.** Models come from any `IChatClient` and `IEmbeddingGenerator`. Stores, chunkers,
  rerankers and loaders are small interfaces with one-line registration.
- **Hybrid search by default.** Dense vectors and keyword search are fused with reciprocal rank
  fusion. Postgres and Qdrant fuse inside the database in one round trip.
- **Contextual retrieval.** Optionally, the model writes a short context for each chunk before it
  is embedded, so a chunk like "revenue grew 3%" still matches a query about the company or year.
- **LLM reranking.** One listwise call reorders the top candidates.
- **PDF, Word, markdown, text and HTML.** PDF citations name the page; Word and markdown
  citations name the section.
- **Grounded answers.** Numbered sources in, `[n]` citations out. Only cited sources are returned.
- **Streaming.** Server-Sent Events send sources first, then tokens.
- **MCP server.** `search`, `ask`, `ingest_document`, `list_documents` and `delete_document` tools
  over HTTP (`/mcp`) or stdio, for Claude Desktop, Claude Code, Cursor and other agents.
- **Clean Architecture.** Domain, Application, Infrastructure and Web layers. Each provider is its own NuGet package.
- **Tested.** Unit tests, API and MCP tests, and one contract suite that every store must pass
  (Postgres and Qdrant run in Testcontainers).

## Quick start

### 1. Run the stack

You need .NET 10 and an OpenAI API key.

```bash
cp .env.example .env.local   # then set OPENAI_API_KEY in .env.local
```

Optional: `docker compose up -d` starts Postgres with pgvector, Qdrant and Ollama locally.

### 2. Try the console sample

```bash
dotnet run --project samples/QuickStart -- docs "How does hybrid search work?"
```

It indexes this repository's `docs/` folder into SQLite and answers with citations.
The sample reads environment variables only: `export OPENAI_API_KEY=sk-...` first.
For Ollama, set `OPENAI_BASE_URL=http://localhost:11434/v1`, `CHAT_MODEL` and `EMBEDDING_MODEL`.

### 3. Run the web host

```bash
dotnet run --project src/PageCite.Web
```

| URL | What |
| --- | --- |
| `/` | Playground: upload PDF, Word, markdown, text or HTML files, ask questions, see streamed answers with clickable citations |
| `/docs` | Interactive API reference (Scalar) |
| `/openapi/v1.json` | OpenAPI document |
| `/mcp` | MCP endpoint (streamable HTTP) |

Or run everything in containers with Ollama, no key needed: `docker compose --profile app up -d --build`,
then open http://localhost:8080.

### Models (OpenAI)

The web host uses OpenAI by default: `gpt-4.1-mini` for chat and `text-embedding-3-small` for
embeddings (about $0.02 per million tokens). `OPENAI_API_KEY` in `.env.local` is used for both.
To use another provider, override `PageCite__OpenAI__*` in `.env.local`; `.env.example` shows Ollama.

A vector table keeps the size of the model that created it. After switching models, use a new
table or drop the old one and re-ingest; the Postgres store reports a size mismatch on first use.

### Hosted Postgres (Neon)

The web host reads `DATABASE_URL` from the environment or from `.env.local` / `.env`.
With the default `Store: Auto`, a `DATABASE_URL` selects the Postgres store; without one, SQLite is used.
Both Npgsql keyword strings and `postgres://` URLs work, so any host's URL can be pasted as is.

To use [Neon](https://neon.tech):

```bash
npm i -g neon@latest
neon init -y --org-id <org-id> --project-id <project-id> --branch production --services postgres
neon deploy        # writes DATABASE_URL and DATABASE_URL_UNPOOLED to .env.local
dotnet run --project src/PageCite.Web
```

The store runs `CREATE EXTENSION IF NOT EXISTS vector` and creates its table and indexes on first use.
Neon branches pair well with tests: `neon checkout dev --create` gives you a disposable copy of the data.
With `DATABASE_URL` set, `dotnet test` also runs the store contract suite and an end-to-end API test
against that database, each on a throwaway table that is dropped afterwards.

## Supported documents

| Type | Extensions | How it is split |
| --- | --- | --- |
| PDF | `.pdf` | One section per page; citations show `Title › Page N` |
| Word | `.docx` | By heading styles; lists become bullets, tables become markdown tables |
| Markdown | `.md`, `.markdown` | By heading |
| Text and data | `.txt`, `.rst`, `.log`, `.csv`, `.json` | By paragraph and sentence |
| Web pages | `.html`, `.htm` | Tags removed, then by paragraph |

Pages without a text layer (scans, phone photos) are read by the chat model's vision support (OCR),
one model call per page; with `gpt-4.1-mini` that is roughly a cent or less per page. Those pages are
cited as `Page N (OCR)`. OCR is on in the web host's `appsettings.json` and off by default in the
library (`AddDocumentLoaders(o => o.Ocr = true)`). With OCR off, such pages are skipped and the
upload result lists them in `warnings`.

Text is cleaned before indexing: ligatures such as `ﬁ` become plain letters, and control characters
that Postgres cannot store are removed. Uploads are limited to 100 MB (`MaxUploadMegabytes`).
Legacy `.doc` files are not supported; save them as `.docx`. Upload with the playground, or:

```bash
curl -F files=@contract.pdf -F files=@handbook.docx http://localhost:5000/api/documents/upload
```

The file name becomes the document id. Uploading a name that is already stored returns `409 Conflict`;
add `?replace=true` to replace it.

## Configuration

All settings live in the `PageCite` section. Settings are read in this order, later ones winning:

1. `appsettings.json`: project defaults, committed. Change these to change the defaults for everyone.
2. `.env`, then `.env.local`: your own settings, git-ignored. Start from `.env.example`.
   Use `__` for nesting, for example `PageCite__TopK=8`.
3. Real environment variables, then command-line arguments.

| Key | Default | Meaning |
| --- | --- | --- |
| `Store` | `Auto` | `Auto` (Postgres if `DATABASE_URL` is set, else SQLite), `InMemory`, `Sqlite`, `Postgres` or `Qdrant` (web host only) |
| `ConnectionStrings:{Store}` | see `appsettings.json` | Connection string for the chosen store |
| `OpenAI:BaseUrl` / `ApiKey` | api.openai.com / `OPENAI_API_KEY` | Any OpenAI-compatible API |
| `OpenAI:ChatModel` | `gpt-4.1-mini` | Chat model |
| `OpenAI:EmbeddingBaseUrl` / `EmbeddingApiKey` | chat endpoint and key | Embedding endpoint, when it differs from the chat one |
| `OpenAI:EmbeddingModel` | `text-embedding-3-small` | Embedding model (1536 dimensions) |
| `MaxUploadMegabytes` | `100` | Largest upload the web host accepts |
| `Documents:Ocr` / `OcrMaxConcurrency` | `true` / `4` | Read scanned PDF pages with the chat model, and how many pages at once |
| `ChunkSize` / `ChunkOverlap` | `400` / `60` | Approximate tokens per chunk and overlap |
| `TopK` | `6` | Chunks given to the model |
| `Mode` | `Hybrid` | `Dense`, `Keyword` or `Hybrid` |
| `Rerank` / `CandidateK` | `false` / `30` | LLM reranking and how many candidates it sees |
| `Contextualize` | `false` | Contextual retrieval at ingest time (one LLM call per chunk) |
| `DenseWeight` / `KeywordWeight` / `RrfK` | `1` / `1` / `60` | Fusion tuning for application-level RRF |

## Use from Claude (MCP)

Claude Code, over HTTP while the web host runs:

```bash
claude mcp add --transport http pagecite http://localhost:5000/mcp
```

Claude Desktop, over stdio (`claude_desktop_config.json`):

```json
{
  "mcpServers": {
    "pagecite": {
      "command": "dotnet",
      "args": ["run", "--project", "/path/to/pagecite/src/PageCite.Web", "--", "--stdio"]
    }
  }
}
```

## Packages

| Package | Purpose |
| --- | --- |
| `PageCite.Domain` | Models and pure algorithms (BM25, RRF, cosine). No dependencies. |
| `PageCite.Application` | Ports, chunkers and the ingest, search and ask use cases |
| `PageCite.Infrastructure` | In-memory store and file loaders (text, markdown, HTML) |
| `PageCite.Infrastructure.Documents` | PDF (PdfPig) and Word `.docx` (Open XML SDK) loaders: `AddDocumentLoaders()` |
| `PageCite.Infrastructure.OpenAI` | Any OpenAI-compatible API |
| `PageCite.Infrastructure.Sqlite` | SQLite store (FTS5 and vectors in one file) |
| `PageCite.Infrastructure.Postgres` | pgvector and full-text search, fused in SQL |
| `PageCite.Infrastructure.Qdrant` | Qdrant dense and sparse vectors, fused server-side |

More detail: [Architecture](docs/architecture.md) · [Providers and extending](docs/providers.md).

## Development

```bash
dotnet build
dotnet test   # Postgres and Qdrant tests need Docker; they are skipped locally without it
```

## License

[PolyForm Shield 1.0.0](LICENSE.md). This project is source-available: you may use, change and share it for
free, including at work and inside commercial products, but you may not use it to provide a product that
competes with it. The license text is what counts; this is only a summary.
