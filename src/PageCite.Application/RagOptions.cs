using PageCite.Application.Abstractions;
using PageCite.Domain;

namespace PageCite.Application;

/// <summary>Pipeline settings. Bind from the <c>PageCite</c> configuration section.</summary>
public sealed class RagOptions
{
    /// <summary>Default configuration section name.</summary>
    public const string SectionName = "PageCite";

    /// <summary>Target chunk size in approximate tokens (1 token ≈ 4 characters).</summary>
    public int ChunkSize { get; set; } = 400;

    /// <summary>Overlap between neighbouring chunks in approximate tokens.</summary>
    public int ChunkOverlap { get; set; } = 60;

    /// <summary>Number of chunks given to the model when answering.</summary>
    public int TopK { get; set; } = 6;

    /// <summary>Number of candidates retrieved before reranking. Ignored when reranking is off.</summary>
    public int CandidateK { get; set; } = 30;

    /// <summary>Default retrieval mode.</summary>
    public SearchMode Mode { get; set; } = SearchMode.Hybrid;

    /// <summary>RRF constant <c>k</c>. 60 is the value from the original paper.</summary>
    public int RrfK { get; set; } = 60;

    /// <summary>Weight of the dense ranking in RRF.</summary>
    public double DenseWeight { get; set; } = 1.0;

    /// <summary>Weight of the keyword ranking in RRF.</summary>
    public double KeywordWeight { get; set; } = 1.0;

    /// <summary>Rerank candidates with the registered <see cref="IReranker"/>.</summary>
    public bool Rerank { get; set; }

    /// <summary>Generate situating context for each chunk during ingestion. Costs one LLM call per chunk.</summary>
    public bool Contextualize { get; set; }

    /// <summary>Number of chunks embedded per request.</summary>
    public int EmbeddingBatchSize { get; set; } = 64;

    /// <summary>Max concurrent LLM calls for contextualization.</summary>
    public int MaxConcurrency { get; set; } = 4;

    /// <summary>Overrides the default system prompt used for answering.</summary>
    public string? SystemPrompt { get; set; }
}
