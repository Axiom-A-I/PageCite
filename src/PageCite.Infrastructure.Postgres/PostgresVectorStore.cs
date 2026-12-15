using System.Text.Json;
using System.Text.RegularExpressions;
using PageCite.Application;
using PageCite.Application.Abstractions;
using PageCite.Domain;
using PageCite.Domain.Retrieval;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Pgvector;
using Pgvector.Npgsql;

namespace PageCite.Infrastructure.Postgres;

/// <summary>Postgres store settings.</summary>
public sealed class PostgresVectorStoreOptions
{
    /// <summary>Table name. Letters, digits and <c>_</c> only.</summary>
    public string Table { get; set; } = "rag_chunks";

    /// <summary>Text search configuration used for keyword search, e.g. <c>english</c> or <c>simple</c>.</summary>
    public string TextSearchConfig { get; set; } = "english";

    /// <summary>RRF constant used for in-database fusion.</summary>
    public int RrfK { get; set; } = 60;

    /// <summary>HNSW <c>ef_search</c>. Higher is more accurate and slower.</summary>
    public int EfSearch { get; set; } = 100;
}

/// <summary>
/// PostgreSQL store. Dense search uses a pgvector HNSW index (cosine); keyword search uses a
/// generated <c>tsvector</c> column with a GIN index. Hybrid search runs both and fuses them
/// with RRF in a single SQL round trip.
/// </summary>
public sealed partial class PostgresVectorStore : IVectorStore, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly PostgresVectorStoreOptions _options;
    private readonly string _table;
    private readonly string _ts;
    private volatile bool _iterativeScan;

    /// <summary>Creates a store from an Npgsql connection string or a <c>postgres://</c> URL.</summary>
    public PostgresVectorStore(string connectionString, PostgresVectorStoreOptions? options = null)
    {
        var builder = new NpgsqlDataSourceBuilder(PostgresConnectionString.Normalize(connectionString));
        builder.UseVector();
        _dataSource = builder.Build();
        _options = options ?? new PostgresVectorStoreOptions();
        _table = Identifier(_options.Table);
        _ts = Identifier(_options.TextSearchConfig);
    }

    /// <inheritdoc />
    public bool SupportsNativeHybrid => true;

    /// <inheritdoc />
    public async Task EnsureCreatedAsync(int dimensions, CancellationToken cancellationToken = default)
    {
        await using (var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var ext = new NpgsqlCommand("CREATE EXTENSION IF NOT EXISTS vector", connection);
            await ext.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await connection.ReloadTypesAsync(cancellationToken).ConfigureAwait(false);

            // Iterative index scans arrived in pgvector 0.8.
            await using var version = new NpgsqlCommand("SELECT extversion FROM pg_extension WHERE extname = 'vector'", connection);
            _iterativeScan = Version.TryParse(await version.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string, out var v) && v >= new Version(0, 8);
        }

        await using var cmd = _dataSource.CreateCommand($"""
            CREATE TABLE IF NOT EXISTS {_table} (
                id text PRIMARY KEY,
                document_id text NOT NULL,
                idx integer NOT NULL,
                text text NOT NULL,
                context text NULL,
                title text NULL,
                source text NULL,
                metadata jsonb NOT NULL,
                embedding vector({dimensions}) NOT NULL,
                tsv tsvector GENERATED ALWAYS AS (to_tsvector('{_ts}', coalesce(context, '') || ' ' || text)) STORED
            );
            CREATE INDEX IF NOT EXISTS {_table}_document_idx ON {_table} (document_id);
            CREATE INDEX IF NOT EXISTS {_table}_embedding_idx ON {_table} USING hnsw (embedding vector_cosine_ops);
            CREATE INDEX IF NOT EXISTS {_table}_tsv_idx ON {_table} USING gin (tsv);
            CREATE INDEX IF NOT EXISTS {_table}_metadata_idx ON {_table} USING gin (metadata jsonb_path_ops);
            """);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // An existing table keeps its vector size. Fail clearly when the embedding model changed.
        await using var check = _dataSource.CreateCommand(
            "SELECT atttypmod FROM pg_attribute WHERE attrelid = to_regclass(@table) AND attname = 'embedding'");
        check.Parameters.AddWithValue("table", _table);
        if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int existing && existing > 0 && existing != dimensions)
        {
            throw new InvalidOperationException(
                $"Table '{_table}' stores {existing}-dimension vectors, but the embedding model returns {dimensions}. " +
                "Use a new table (PostgresVectorStoreOptions.Table) or drop the old one and re-ingest.");
        }
    }

    /// <inheritdoc />
    public async Task UpsertAsync(IReadOnlyCollection<RagChunk> chunks, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection);
        AddUpserts(batch, chunks);
        await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReplaceDocumentAsync(string documentId, IReadOnlyCollection<RagChunk> chunks, CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var batch = new NpgsqlBatch(connection, tx);

        // Serialize writers of the same document, so two concurrent replaces cannot leave a mix of both.
        var guard = new NpgsqlBatchCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))");
        guard.Parameters.Add(new NpgsqlParameter { Value = $"{_table}/{documentId}" });
        batch.BatchCommands.Add(guard);

        var delete = new NpgsqlBatchCommand($"DELETE FROM {_table} WHERE document_id = $1");
        delete.Parameters.Add(new NpgsqlParameter { Value = documentId });
        batch.BatchCommands.Add(delete);

        AddUpserts(batch, chunks);
        await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void AddUpserts(NpgsqlBatch batch, IReadOnlyCollection<RagChunk> chunks)
    {
        foreach (var c in chunks)
        {
            var command = new NpgsqlBatchCommand($"""
                INSERT INTO {_table} (id, document_id, idx, text, context, title, source, metadata, embedding)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
                ON CONFLICT (id) DO UPDATE SET
                    document_id = excluded.document_id, idx = excluded.idx, text = excluded.text,
                    context = excluded.context, title = excluded.title, source = excluded.source,
                    metadata = excluded.metadata, embedding = excluded.embedding
                """);
            command.Parameters.Add(new NpgsqlParameter { Value = c.Id });
            command.Parameters.Add(new NpgsqlParameter { Value = c.DocumentId });
            command.Parameters.Add(new NpgsqlParameter { Value = c.Index });
            command.Parameters.Add(new NpgsqlParameter { Value = c.Text });
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)c.Context ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)c.Title ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            command.Parameters.Add(new NpgsqlParameter { Value = (object?)c.Source ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            command.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(c.Metadata), NpgsqlDbType = NpgsqlDbType.Jsonb });
            command.Parameters.Add(new NpgsqlParameter { Value = new Vector(c.Embedding) });
            batch.BatchCommands.Add(command);
        }
    }

    /// <inheritdoc />
    public async Task DeleteDocumentAsync(string documentId, CancellationToken cancellationToken = default)
    {
        await using var cmd = _dataSource.CreateCommand($"DELETE FROM {_table} WHERE document_id = $1");
        cmd.Parameters.Add(new NpgsqlParameter { Value = documentId });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListDocumentIdsAsync(CancellationToken cancellationToken = default)
    {
        await using var cmd = _dataSource.CreateCommand($"SELECT DISTINCT document_id FROM {_table} ORDER BY document_id");
        var ids = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default)
    {
        var terms = TextTokenizer.Tokenize(request.Query).Distinct().ToList();
        var useDense = request.Mode != SearchMode.Keyword && !request.Vector.IsEmpty;
        var useKeyword = request.Mode != SearchMode.Dense && terms.Count > 0;
        if (!useDense && !useKeyword)
        {
            return [];
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // pgvector rejects ef_search above 1000.
        var settings = $"SET LOCAL hnsw.ef_search = {Math.Clamp(Math.Max(request.TopK * 2L, _options.EfSearch), 1, 1000)}";
        if (_iterativeScan && request.Filter is { Count: > 0 })
        {
            // The filter runs after the index scan. Keep scanning until enough rows match, instead of
            // returning only the matches among the first ef_search neighbours.
            settings += "; SET LOCAL hnsw.iterative_scan = strict_order";
        }

        await using (var set = new NpgsqlCommand(settings, connection, tx))
        {
            await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var cmd = new NpgsqlCommand { Connection = connection, Transaction = tx };
        var filter = FilterSql(cmd, request.Filter);

        // Over-fetch each list for fusion; a single list just returns TopK.
        var perList = useDense && useKeyword ? request.TopK * 2 : request.TopK;
        cmd.Parameters.Add(new NpgsqlParameter("vec", useDense ? new Vector(request.Vector) : DBNull.Value) { DataTypeName = "vector" });
        cmd.Parameters.Add(new NpgsqlParameter("q", string.Join(" | ", terms)));
        cmd.Parameters.Add(new NpgsqlParameter("n", perList));
        cmd.Parameters.Add(new NpgsqlParameter("k", _options.RrfK));
        cmd.Parameters.Add(new NpgsqlParameter("top", request.TopK));

        var dense = useDense
            ? $"SELECT id, row_number() OVER (ORDER BY embedding <=> @vec) AS rn, 1 - (embedding <=> @vec) AS s FROM {_table} WHERE true {filter} ORDER BY embedding <=> @vec LIMIT @n"
            : "SELECT NULL::text AS id, NULL::bigint AS rn, NULL::float8 AS s WHERE false";
        var keyword = useKeyword
            ? $"SELECT id, row_number() OVER (ORDER BY ts_rank_cd(tsv, query) DESC) AS rn, ts_rank_cd(tsv, query)::float8 AS s FROM {_table}, to_tsquery('{_ts}', @q) query WHERE tsv @@ query {filter} ORDER BY ts_rank_cd(tsv, query) DESC LIMIT @n"
            : "SELECT NULL::text AS id, NULL::bigint AS rn, NULL::float8 AS s WHERE false";

        // Single list: keep its native score. Both lists: reciprocal rank fusion.
        var score = (useDense, useKeyword) switch
        {
            (true, true) => "coalesce(1.0 / (@k + d.rn), 0) + coalesce(1.0 / (@k + kw.rn), 0)",
            (true, false) => "d.s",
            _ => "kw.s",
        };

        cmd.CommandText = $"""
            WITH d AS ({dense}), kw AS ({keyword}),
            fused AS (
                SELECT coalesce(d.id, kw.id) AS id, ({score})::float8 AS score
                FROM d FULL OUTER JOIN kw ON d.id = kw.id
            )
            SELECT c.id, c.document_id, c.idx, c.text, c.context, c.title, c.source, c.metadata::text, c.embedding, f.score
            FROM fused f JOIN {_table} c ON c.id = f.id
            ORDER BY f.score DESC, c.id
            LIMIT @top
            """;

        var hits = new List<SearchHit>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                hits.Add(new SearchHit(
                    new RagChunk
                    {
                        Id = reader.GetString(0),
                        DocumentId = reader.GetString(1),
                        Index = reader.GetInt32(2),
                        Text = reader.GetString(3),
                        Context = reader.IsDBNull(4) ? null : reader.GetString(4),
                        Title = reader.IsDBNull(5) ? null : reader.GetString(5),
                        Source = reader.IsDBNull(6) ? null : reader.GetString(6),
                        Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(7)) ?? [],
                        Embedding = reader.GetFieldValue<Vector>(8).Memory,
                    },
                    reader.GetDouble(9)));
            }
        }

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return hits;
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    private static string FilterSql(NpgsqlCommand cmd, IReadOnlyDictionary<string, string>? filter)
    {
        if (filter is null || filter.Count == 0)
        {
            return string.Empty;
        }

        cmd.Parameters.Add(new NpgsqlParameter("filter", JsonSerializer.Serialize(
            filter.ToDictionary(kv => MetadataKeys.Validate(kv.Key), kv => kv.Value))) { NpgsqlDbType = NpgsqlDbType.Jsonb });
        return "AND metadata @> @filter";
    }

    private static string Identifier(string name) =>
        IdentifierRegex().IsMatch(name) ? name : throw new ArgumentException($"Invalid SQL identifier '{name}'.", nameof(name));

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,62}$")]
    private static partial Regex IdentifierRegex();
}

/// <summary>Registers the Postgres store.</summary>
public static class DependencyInjection
{
    /// <summary>Stores chunks in PostgreSQL with pgvector. Accepts a keyword connection string or a <c>postgres://</c> URL (e.g. Neon's <c>DATABASE_URL</c>).</summary>
    public static PageCiteBuilder UsePostgres(this PageCiteBuilder builder, string connectionString, Action<PostgresVectorStoreOptions>? configure = null)
    {
        var options = new PostgresVectorStoreOptions();
        configure?.Invoke(options);
        return builder.UseVectorStore(_ => new PostgresVectorStore(connectionString, options));
    }
}
