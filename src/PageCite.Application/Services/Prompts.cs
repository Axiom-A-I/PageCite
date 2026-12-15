namespace PageCite.Application.Services;

/// <summary>Default prompts. Override the answer prompt with <see cref="RagOptions.SystemPrompt"/>.</summary>
public static class Prompts
{
    /// <summary>Returned when retrieval finds nothing.</summary>
    public const string NoContextAnswer = "I could not find anything in the indexed documents that answers this question.";

    /// <summary>System prompt for grounded answering.</summary>
    public const string AnswerSystem = """
        You answer questions using only the numbered sources provided.
        Rules:
        - Cite every claim with the source number in square brackets, e.g. [1] or [2, 3].
        - If the sources do not contain the answer, say so plainly. Do not use outside knowledge.
        - Be concise. Prefer short paragraphs or bullet points.
        """;

    /// <summary>
    /// Contextual retrieval prompt. The document comes first so providers with prompt caching
    /// can reuse it across every chunk of the same document.
    /// </summary>
    public const string ContextualizeDocument = """
        <document>
        {0}
        </document>
        """;

    /// <summary>Chunk half of the contextual retrieval prompt.</summary>
    public const string ContextualizeChunk = """
        Here is the chunk we want to situate within the whole document:
        <chunk>
        {0}
        </chunk>
        Give a short, succinct context (1-2 sentences) that situates this chunk within the overall document, to improve search retrieval of the chunk. Answer only with the context and nothing else.
        """;

    /// <summary>Listwise reranking prompt.</summary>
    public const string Rerank = """
        You rank passages by how well they help answer a query.
        Return only a JSON array of passage numbers, most relevant first, e.g. [3, 1, 2].
        Leave out passages that are irrelevant.
        """;
}
