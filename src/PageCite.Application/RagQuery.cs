using PageCite.Domain;

namespace PageCite.Application;

/// <summary>A search or question request. Unset values fall back to <see cref="RagOptions"/>.</summary>
public sealed record RagQuery
{
    /// <summary>The user query or question.</summary>
    public required string Text { get; init; }

    /// <summary>Number of results to return or chunks to give the model.</summary>
    public int? TopK { get; init; }

    /// <summary>Retrieval mode.</summary>
    public SearchMode? Mode { get; init; }

    /// <summary>Rerank candidates before returning them.</summary>
    public bool? Rerank { get; init; }

    /// <summary>Exact-match metadata filter.</summary>
    public IReadOnlyDictionary<string, string>? Filter { get; init; }

    /// <summary>Creates a query from text only.</summary>
    public static implicit operator RagQuery(string text) => new() { Text = text };
}

/// <summary>Result of ingesting one document.</summary>
/// <param name="DocumentId">Document id.</param>
/// <param name="Chunks">Number of chunks stored.</param>
/// <param name="Contextualized">True if chunks got LLM-generated context.</param>
public sealed record IngestResult(string DocumentId, int Chunks, bool Contextualized);

/// <summary>A streamed answer. Sources are known before the first token arrives.</summary>
/// <param name="Hits">Chunks given to the model, in rank order.</param>
/// <param name="Sources">Numbered sources the answer may cite.</param>
/// <param name="Text">Answer text deltas.</param>
public sealed record RagAnswerStream(IReadOnlyList<SearchHit> Hits, IReadOnlyList<Citation> Sources, IAsyncEnumerable<string> Text);
