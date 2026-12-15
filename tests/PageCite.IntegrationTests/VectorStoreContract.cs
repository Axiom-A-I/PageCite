using PageCite.Application.Abstractions;
using PageCite.Domain;
using PageCite.Domain.Retrieval;
using PageCite.Infrastructure.Postgres;
using PageCite.Infrastructure.Qdrant;
using PageCite.Infrastructure.Sqlite;
using PageCite.Infrastructure.Stores;
using DotNet.Testcontainers.Builders;
using Qdrant.Client;
using Testcontainers.PostgreSql;
using Testcontainers.Qdrant;

namespace PageCite.IntegrationTests;

/// <summary>
/// Behaviour every <see cref="IVectorStore"/> must have. Each store gets a subclass.
/// Store-specific hybrid fusion is checked only where the store fuses natively.
/// </summary>
public abstract class VectorStoreContract
{
    private const int Dims = 4;

    protected IVectorStore Store { get; private set; } = null!;

    protected abstract Task<IVectorStore> CreateStoreAsync();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    [OneTimeSetUp]
    public async Task SetUpStore()
    {
        Store = await CreateStoreAsync();
        await Store.EnsureCreatedAsync(Dims);
        await Store.EnsureCreatedAsync(Dims); // idempotent
    }

    [OneTimeTearDown]
    public Task TearDownStore() => CleanupAsync();

    [SetUp]
    public async Task Seed()
    {
        foreach (var id in await Store.ListDocumentIdsAsync())
        {
            await Store.DeleteDocumentAsync(id);
        }

        await Store.UpsertAsync(
        [
            Chunk("pg", 0, "pgvector adds HNSW indexes to postgres", [1, 0, 0, 0], ("lang", "sql")),
            Chunk("pg", 1, "tune ef_search for recall", [0.9f, 0.1f, 0, 0], ("lang", "sql")),
            Chunk("qd", 0, "qdrant sparse vectors and fusion", [0, 1, 0, 0], ("lang", "rust")),
            Chunk("food", 0, "boil pasta in salted water", [0, 0, 0, 1], ("lang", "none")) with { Context = "From a cooking blog." },
        ]);
    }

    [Test]
    public async Task Lists_documents()
    {
        (await Store.ListDocumentIdsAsync()).ShouldBe(["food", "pg", "qd"]);
    }

    [Test]
    public async Task Dense_search_orders_by_similarity_and_round_trips_fields()
    {
        var hits = await Store.SearchAsync(new SearchRequest { Query = "", Vector = new float[] { 1, 0, 0, 0 }, TopK = 2, Mode = SearchMode.Dense });

        hits.Select(h => h.Chunk.Id).ShouldBe(["pg#0", "pg#1"]);
        var c = hits[0].Chunk;
        c.DocumentId.ShouldBe("pg");
        c.Index.ShouldBe(0);
        c.Title.ShouldBe("Title pg");
        c.Source.ShouldBe("pg.md");
        c.Metadata["lang"].ShouldBe("sql");
        c.Embedding.Length.ShouldBe(Dims);
        hits[0].Score.ShouldBeGreaterThan(hits[1].Score);
    }

    [Test]
    public async Task Keyword_search_matches_terms_and_context()
    {
        (await Keyword("HNSW indexes")).First().Chunk.Id.ShouldBe("pg#0");
        (await Keyword("cooking")).Single().Chunk.Id.ShouldBe("food#0");
        (await Keyword("the of and")).ShouldBeEmpty();
    }

    [Test]
    public async Task Keyword_search_is_safe_with_special_characters()
    {
        await Should.NotThrowAsync(() => Keyword("\"pgvector\" OR (DROP TABLE x; -- ' NEAR/2 *"));
    }

    [Test]
    public async Task Metadata_filter_applies_to_dense_and_keyword()
    {
        var filter = new Dictionary<string, string> { ["lang"] = "rust" };

        var dense = await Store.SearchAsync(new SearchRequest { Query = "", Vector = new float[] { 1, 0, 0, 0 }, TopK = 5, Mode = SearchMode.Dense, Filter = filter });
        dense.Select(h => h.Chunk.DocumentId).Distinct().ShouldBe(["qd"]);

        var keyword = await Store.SearchAsync(new SearchRequest { Query = "pgvector qdrant", TopK = 5, Mode = SearchMode.Keyword, Filter = filter });
        keyword.Select(h => h.Chunk.DocumentId).Distinct().ShouldBe(["qd"]);
    }

    [Test]
    public async Task Native_hybrid_combines_both_signals()
    {
        if (!Store.SupportsNativeHybrid)
        {
            Assert.Ignore("Store relies on application-level RRF.");
        }

        // Dense points at "qd", keyword points at "food": both must appear.
        var hits = await Store.SearchAsync(new SearchRequest { Query = "pasta", Vector = new float[] { 0, 1, 0, 0 }, TopK = 4, Mode = SearchMode.Hybrid });
        hits.Select(h => h.Chunk.DocumentId).ShouldContain("qd");
        hits.Select(h => h.Chunk.DocumentId).ShouldContain("food");
    }

    [Test]
    public async Task Upsert_replaces_and_delete_removes()
    {
        await Store.UpsertAsync([Chunk("pg", 0, "replaced text about kubernetes", [1, 0, 0, 0], ("lang", "sql"))]);
        (await Keyword("kubernetes")).Single().Chunk.Id.ShouldBe("pg#0");
        (await Keyword("HNSW")).ShouldBeEmpty();

        await Store.DeleteDocumentAsync("pg");
        (await Store.ListDocumentIdsAsync()).ShouldBe(["food", "qd"]);
    }

    [Test]
    public async Task Replace_swaps_all_chunks_of_one_document_only()
    {
        await Store.ReplaceDocumentAsync("pg", [Chunk("pg", 0, "now about kubernetes", [1, 0, 0, 0], ("lang", "sql"))]);

        (await Keyword("kubernetes")).Single().Chunk.Id.ShouldBe("pg#0");
        (await Keyword("HNSW ef_search recall")).ShouldBeEmpty();
        (await Store.ListDocumentIdsAsync()).ShouldBe(["food", "pg", "qd"]);
    }

    /// <summary>A chunk the store fails to write, or null when the store has no way to fail.</summary>
    protected virtual RagChunk? UnwritableChunk => Chunk("pg", 1, null!, [1, 0, 0, 0], ("lang", "sql"));

    [Test]
    public async Task Failed_replace_keeps_the_old_version()
    {
        if (UnwritableChunk is not { } bad)
        {
            Assert.Ignore("Writes to this store cannot fail.");
            return;
        }

        await Should.ThrowAsync<Exception>(() => Store.ReplaceDocumentAsync("pg", [Chunk("pg", 0, "kubernetes", [1, 0, 0, 0], ("lang", "sql")), bad]));

        (await Keyword("HNSW")).Single().Chunk.Id.ShouldBe("pg#0");
        (await Keyword("recall")).Single().Chunk.Id.ShouldBe("pg#1");
        (await Keyword("kubernetes")).ShouldBeEmpty();
    }

    [Test]
    public async Task Filtered_dense_search_finds_matches_behind_many_closer_neighbours()
    {
        await Store.UpsertAsync(Enumerable.Range(0, 600)
            .Select(i => Chunk("near", i, "filler", [1, 0.0001f * i, 0, 0], ("lang", "filler"))).ToList());

        var hits = await Store.SearchAsync(new SearchRequest
        {
            Query = "",
            Vector = new float[] { 1, 0, 0, 0 },
            TopK = 5,
            Mode = SearchMode.Dense,
            Filter = new Dictionary<string, string> { ["lang"] = "rust" },
        });

        hits.Single().Chunk.Id.ShouldBe("qd#0");
    }

    [Test]
    public async Task Very_large_top_k_is_accepted()
    {
        var hits = await Store.SearchAsync(new SearchRequest { Query = "", Vector = new float[] { 1, 0, 0, 0 }, TopK = 600, Mode = SearchMode.Dense });
        hits.Count.ShouldBe(4);
    }

    [Test]
    public async Task Single_character_terms_are_searchable()
    {
        await Store.UpsertAsync([Chunk("cs", 0, "Interop between C# and R", [0, 0, 1, 0], ("lang", "cs"))]);
        (await Keyword("C#")).Single().Chunk.Id.ShouldBe("cs#0");
        (await Keyword("R")).Single().Chunk.Id.ShouldBe("cs#0");
    }

    private Task<IReadOnlyList<SearchHit>> Keyword(string q) =>
        Store.SearchAsync(new SearchRequest { Query = q, TopK = 5, Mode = SearchMode.Keyword });

    protected static RagChunk Chunk(string doc, int i, string text, float[] v, (string K, string V) meta) => new()
    {
        Id = $"{doc}#{i}",
        DocumentId = doc,
        Index = i,
        Text = text,
        Title = $"Title {doc}",
        Source = $"{doc}.md",
        Metadata = new Dictionary<string, string> { [meta.K] = meta.V },
        Embedding = v,
    };
}

public sealed class InMemoryStoreTests : VectorStoreContract
{
    protected override Task<IVectorStore> CreateStoreAsync() => Task.FromResult<IVectorStore>(new InMemoryVectorStore());

    protected override RagChunk? UnwritableChunk => null;
}

public sealed class SqliteStoreTests : VectorStoreContract
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"pagecite-{Guid.NewGuid():N}.db");

    protected override Task<IVectorStore> CreateStoreAsync() => Task.FromResult<IVectorStore>(new SqliteVectorStore($"Data Source={_path}"));

    protected override Task CleanupAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            File.Delete(f);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Contract plus pgvector behaviour, for a container or a hosted database.</summary>
public abstract class PostgresContract : VectorStoreContract
{
    protected abstract string ConnectionString { get; }

    protected virtual string Table => "rag_chunks";

    // Rejected by the server (wrong vector size), after the delete has run.
    protected override RagChunk? UnwritableChunk => Chunk("pg", 1, "bad", [1], ("lang", "sql"));

    [Test]
    public async Task Filtered_search_through_the_vector_index_looks_past_closer_non_matches()
    {
        // 600 spread-out neighbours that do not match the filter, and 5 matches further away.
        var random = new Random(1);
        float Next(double scale) => (float)(random.NextDouble() * scale);
        await Store.UpsertAsync(
        [
            .. Enumerable.Range(0, 600).Select(i => Chunk("near", i, "filler", [1, Next(0.8), Next(0.8), Next(0.8)], ("lang", "filler"))),
            .. Enumerable.Range(0, 5).Select(i => Chunk("far", i, "match", [0.4f, 1, Next(0.8), Next(0.8)], ("lang", "go"))),
        ]);

        // On a table this small the planner prefers an exact scan. Leave it only the HNSW index, as on a large table.
        var forced = new Npgsql.NpgsqlConnectionStringBuilder(PostgresConnectionString.Normalize(ConnectionString))
        {
            Options = "-c enable_seqscan=off -c enable_bitmapscan=off",
            Pooling = false,
        };
        await using var store = new PostgresVectorStore(forced.ConnectionString, new PostgresVectorStoreOptions { Table = Table });
        await store.EnsureCreatedAsync(4);

        var hits = await store.SearchAsync(new SearchRequest
        {
            Query = "",
            Vector = new float[] { 1, 0, 0, 0 },
            TopK = 5,
            Mode = SearchMode.Dense,
            Filter = new Dictionary<string, string> { ["lang"] = "go" },
        });

        // The index is approximate, so allow one miss. Without iterative scans nothing is found.
        hits.Count.ShouldBeGreaterThanOrEqualTo(4);
        hits.ShouldAllBe(h => h.Chunk.DocumentId == "far");
    }
}

public sealed class PostgresStoreTests : PostgresContract
{
    private PostgreSqlContainer? _container;

    protected override string ConnectionString => _container!.GetConnectionString();

    protected override async Task<IVectorStore> CreateStoreAsync()
    {
        _container = await Docker.StartOrIgnoreAsync(() => new PostgreSqlBuilder("pgvector/pgvector:0.8.7-pg18").Build());
        return new PostgresVectorStore(_container.GetConnectionString());
    }

    protected override async Task CleanupAsync()
    {
        if (Store is IAsyncDisposable d)
        {
            await d.DisposeAsync();
        }

        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

public sealed class QdrantStoreTests : VectorStoreContract
{
    private QdrantContainer? _container;

    protected override async Task<IVectorStore> CreateStoreAsync()
    {
        _container = await Docker.StartOrIgnoreAsync(() => new QdrantBuilder("qdrant/qdrant:v1.20.3").Build());
        var client = new QdrantClient(_container.Hostname, _container.GetMappedPublicPort(QdrantBuilder.QdrantGrpcPort));
        return new QdrantVectorStore(client, "contract_tests");
    }

    protected override async Task CleanupAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}

internal static class Docker
{
    /// <summary>
    /// Starts a container. Without Docker the fixture is ignored locally, but fails in CI
    /// (CI=true) so a broken runner never hides store regressions.
    /// </summary>
    public static async Task<T> StartOrIgnoreAsync<T>(Func<T> build)
        where T : DotNet.Testcontainers.Containers.IContainer
    {
        try
        {
            var container = build();
            await container.StartAsync();
            return container;
        }
        catch (Exception ex) when (Environment.GetEnvironmentVariable("CI") != "true" && IsDockerMissing(ex))
        {
            Assert.Ignore($"Docker is not available; skipping container-backed store tests. ({ex.GetType().Name})");
            throw; // unreachable
        }
    }

    private static bool IsDockerMissing(Exception ex) =>
        ex is DockerUnavailableException || ex.InnerException is DockerUnavailableException || ex.Message.Contains("Docker", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Runs the contract against a real hosted Postgres (e.g. Neon) when <c>DATABASE_URL</c> is set in the
/// environment or in a <c>.env.local</c> / <c>.env</c> file above the test directory. Uses a throwaway table.
/// </summary>
public sealed class HostedPostgresStoreTests : PostgresContract
{
    private readonly string _table = $"rag_test_{Guid.NewGuid():N}"[..30];
    private string? _url;

    // Planner settings need a direct connection; Neon's pooler host rejects them.
    protected override string ConnectionString => _url!.Replace("-pooler.", ".", StringComparison.Ordinal);

    protected override string Table => _table;

    protected override Task<IVectorStore> CreateStoreAsync()
    {
        _url = HostedDatabase.Url();
        if (_url is null)
        {
            Assert.Ignore("DATABASE_URL not set; skipping hosted Postgres tests.");
        }

        return Task.FromResult<IVectorStore>(new PostgresVectorStore(_url!, new PostgresVectorStoreOptions { Table = _table }));
    }

    [Test]
    public async Task Ensure_created_rejects_a_different_embedding_size()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Store.EnsureCreatedAsync(1536));
        ex.Message.ShouldContain("4-dimension");
    }

    protected override async Task CleanupAsync()
    {
        if (Store is IAsyncDisposable d)
        {
            await d.DisposeAsync();
        }

        if (_url is not null)
        {
            await using var conn = new Npgsql.NpgsqlConnection(PostgresConnectionString.Normalize(_url));
            await conn.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand($"DROP TABLE IF EXISTS {_table}", conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}

internal static class HostedDatabase
{
    public static string? Url()
    {
        if (Environment.GetEnvironmentVariable("DATABASE_URL") is { Length: > 0 } fromEnv)
        {
            return fromEnv;
        }

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            foreach (var name in new[] { ".env.local", ".env" })
            {
                var path = Path.Combine(dir.FullName, name);
                if (!File.Exists(path))
                {
                    continue;
                }

                var line = File.ReadLines(path).FirstOrDefault(l => l.TrimStart().StartsWith("DATABASE_URL=", StringComparison.Ordinal));
                if (line is not null)
                {
                    return line[(line.IndexOf('=') + 1)..].Trim().Trim('"', '\'');
                }
            }
        }

        return null;
    }
}
