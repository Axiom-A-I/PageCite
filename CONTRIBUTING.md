# Contributing

Thanks for helping improve PageCite.

## Setup

- .NET SDK 10.0.101 or later (see `global.json`).
- Docker, for the Postgres and Qdrant store tests. Without Docker those tests are skipped locally.

```bash
dotnet build
dotnet test
```

## Rules

- Keep the layers clean: `Domain` has no dependencies, `Application` depends only on `Domain` and
  `Microsoft.Extensions.AI` abstractions, `Infrastructure.*` implement Application ports, `Web` composes.
- A new vector store must pass the shared contract suite: add a subclass of `VectorStoreContract`
  in `tests/PageCite.IntegrationTests`.
- Warnings are errors. Public APIs need XML docs.
- One change per pull request, with tests.
