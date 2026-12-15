using System.Text.Json;
using PageCite.Application;
using PageCite.Application.Abstractions;
using PageCite.Domain;
using PageCite.Domain.Retrieval;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace PageCite.Infrastructure.Sqlite;

/// <summary>
/// Zero-infrastructure store in a single SQLite file. Keyword search uses FTS5 with BM25;
/// dense search is exact (brute-force cosine), which stays fast up to roughly 100k chunks.
/// </summary>
public sealed class SqliteVectorStore(string connectionString) : IVectorStore
{
    /// <inheritdoc />
    public bool SupportsNativeHybrid => false;

    /// <inheritdoc />
    public async Task EnsureCreatedAsync(int dimensions, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await ExecuteAsync(connection, """
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS rag_chunks (
                id TEXT PRIMARY KEY,
                document_id TEXT NOT NULL,
                idx INTEGER NOT NULL,
                text TEXT NOT NULL,
                context TEXT NULL,
                title TEXT NULL,
                source TEXT NULL,
                metadata TEXT NOT NULL,
                embedding BLOB NOT NULL
            );
            CREATE INDEX IF NOT EXISTS rag_chunks_document ON rag_chunks(document_id);
            CREATE VIRTUAL TABLE IF NOT EXISTS rag_chunks_fts USING fts5(chunk_id UNINDEXED, body, tokenize = 'porter unicode61');
            """, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpsertAsync(IReadOnlyCollection<RagChunk> chunks, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await UpsertAsync(connection, tx, chunks, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReplaceDocumentAsync(string documentId, IReadOnlyCollection<RagChunk> chunks, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DeleteAsync(connection, tx, documentId, cancellationToken).ConfigureAwait(false);
        await UpsertAsync(connection, tx, chunks, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteDocumentAsync(string documentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await DeleteAsync(connection, tx, documentId, cancellationToken).ConfigureAwait(false);
        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListDocumentIdsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT document_id FROM rag_chunks ORDER BY document_id";
        var ids = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken = default) =>
        request.Mode switch
        {
            SearchMode.Dense => DenseAsync(request, cancellationToken),
            SearchMode.Keyword => KeywordAsync(request, cancellationToken),
            _ => throw new NotSupportedException("Hybrid search is fused by the application layer for this store."),
        };

    private static async Task UpsertAsync(SqliteConnection connection, SqliteTransaction tx, IReadOnlyCollection<RagChunk> chunks, CancellationToken cancellationToken)
    {
        foreach (var c in chunks)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO rag_chunks (id, document_id, idx, text, context, title, source, metadata, embedding)
                VALUES ($id, $doc, $idx, $text, $context, $title, $source, $metadata, $embedding);
                DELETE FROM rag_chunks_fts WHERE chunk_id = $id;
                INSERT INTO rag_chunks_fts (chunk_id, body) VALUES ($id, $body);
                """;
            cmd.Parameters.AddWithValue("$id", c.Id);
            cmd.Parameters.AddWithValue("$doc", c.DocumentId);
            cmd.Parameters.AddWithValue("$idx", c.Index);
            cmd.Parameters.AddWithValue("$text", c.Text);
            cmd.Parameters.AddWithValue("$context", (object?)c.Context ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$title", (object?)c.Title ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$source", (object?)c.Source ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$metadata", JsonSerializer.Serialize(c.Metadata));
            cmd.Parameters.AddWithValue("$embedding", VectorMath.ToBytes(c.Embedding.Span));
            cmd.Parameters.AddWithValue("$body", c.IndexText);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task DeleteAsync(SqliteConnection connection, SqliteTransaction tx, string documentId, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM rag_chunks_fts WHERE chunk_id IN (SELECT id FROM rag_chunks WHERE document_id = $doc);
            DELETE FROM rag_chunks WHERE document_id = $doc;
            """;
        cmd.Parameters.AddWithValue("$doc", documentId);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SearchHit>> DenseAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        if (request.Vector.IsEmpty)
        {
            return [];
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {Columns} FROM rag_chunks c WHERE 1 = 1 {FilterSql(cmd, request.Filter)}";

        // Keep only the best TopK while streaming rows, so memory stays flat.
        var best = new PriorityQueue<SearchHit, double>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var chunk = Read(reader);
            var score = VectorMath.Cosine(chunk.Embedding.Span, request.Vector.Span);
            best.Enqueue(new SearchHit(chunk, score), score);
            if (best.Count > request.TopK)
            {
                best.Dequeue();
            }
        }

        var hits = new List<SearchHit>(best.Count);
        while (best.TryDequeue(out var hit, out _))
        {
            hits.Add(hit);
        }

        hits.Reverse();
        return hits;
    }

    private async Task<IReadOnlyList<SearchHit>> KeywordAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        var terms = TextTokenizer.Tokenize(request.Query).Distinct().ToList();
        if (terms.Count == 0)
        {
            return [];
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {Columns}, bm25(rag_chunks_fts) AS rank
            FROM rag_chunks_fts f JOIN rag_chunks c ON c.id = f.chunk_id
            WHERE rag_chunks_fts MATCH $match {FilterSql(cmd, request.Filter)}
            ORDER BY rank
            LIMIT $k
            """;

        // Quote every term so user input can never be parsed as FTS5 syntax.
        cmd.Parameters.AddWithValue("$match", string.Join(" OR ", terms.Select(t => $"\"{t}\"")));
        cmd.Parameters.AddWithValue("$k", request.TopK);

        var hits = new List<SearchHit>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            hits.Add(new SearchHit(Read(reader), -reader.GetDouble(9)));
        }

        return hits;
    }

    private const string Columns = "c.id, c.document_id, c.idx, c.text, c.context, c.title, c.source, c.metadata, c.embedding";

    private static string FilterSql(SqliteCommand cmd, IReadOnlyDictionary<string, string>? filter)
    {
        if (filter is null || filter.Count == 0)
        {
            return string.Empty;
        }

        var sql = new System.Text.StringBuilder();
        var i = 0;
        foreach (var (key, value) in filter)
        {
            sql.Append($" AND json_extract(c.metadata, $fk{i}) = $fv{i}");
            cmd.Parameters.AddWithValue($"$fk{i}", "$.\"" + MetadataKeys.Validate(key) + "\"");
            cmd.Parameters.AddWithValue($"$fv{i}", value);
            i++;
        }

        return sql.ToString();
    }

    private static RagChunk Read(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        DocumentId = r.GetString(1),
        Index = r.GetInt32(2),
        Text = r.GetString(3),
        Context = r.IsDBNull(4) ? null : r.GetString(4),
        Title = r.IsDBNull(5) ? null : r.GetString(5),
        Source = r.IsDBNull(6) ? null : r.GetString(6),
        Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(r.GetString(7)) ?? [],
        Embedding = VectorMath.FromBytes((byte[])r.GetValue(8)),
    };

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Registers the SQLite store.</summary>
public static class DependencyInjection
{
    /// <summary>Stores chunks in a SQLite file, e.g. <c>rag.db</c>.</summary>
    public static PageCiteBuilder UseSqlite(this PageCiteBuilder builder, string pathOrConnectionString)
    {
        var connectionString = pathOrConnectionString.Contains('=', StringComparison.Ordinal)
            ? pathOrConnectionString
            : new SqliteConnectionStringBuilder { DataSource = pathOrConnectionString, Pooling = true }.ToString();
        return builder.UseVectorStore(_ => new SqliteVectorStore(connectionString));
    }
}
