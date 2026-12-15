using System.ComponentModel;
using System.Text;
using PageCite.Application;
using PageCite.Application.Services;
using PageCite.Domain;
using ModelContextProtocol.Server;

namespace PageCite.Web.Mcp;

/// <summary>MCP tools that let agents (Claude, Cursor, etc.) use the index directly.</summary>
[McpServerToolType]
public sealed class RagTools(IngestionService ingest, SearchService search, AnswerService answers)
{
    /// <summary>Search tool.</summary>
    [McpServerTool(Name = "search", ReadOnly = true), Description("Search the knowledge base. Returns the most relevant passages with their source. Prefer this over 'ask' when you will reason over the passages yourself.")]
    public async Task<string> SearchAsync(
        [Description("Natural-language query or keywords.")] string query,
        [Description("Max passages to return (1-20).")] int topK = 5,
        [Description("Retrieval mode: Hybrid (default), Dense or Keyword.")] SearchMode mode = SearchMode.Hybrid,
        CancellationToken cancellationToken = default)
    {
        var hits = await search.SearchAsync(new RagQuery { Text = query, TopK = Math.Clamp(topK, 1, 20), Mode = mode }, cancellationToken);
        if (hits.Count == 0)
        {
            return "No matching passages.";
        }

        var sb = new StringBuilder();
        for (var i = 0; i < hits.Count; i++)
        {
            var c = hits[i].Chunk;
            sb.Append('[').Append(i + 1).Append("] ").Append(c.Title ?? c.DocumentId);
            if (c.Source is not null)
            {
                sb.Append(" (").Append(c.Source).Append(')');
            }

            sb.Append(" score=").Append(hits[i].Score.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).AppendLine().AppendLine(c.Text).AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>Ask tool.</summary>
    [McpServerTool(Name = "ask", ReadOnly = true), Description("Answer a question from the knowledge base with numbered citations.")]
    public async Task<string> AskAsync([Description("The question.")] string question, CancellationToken cancellationToken = default)
    {
        var answer = await answers.AskAsync(question, cancellationToken);
        var sb = new StringBuilder(answer.Answer).AppendLine().AppendLine();
        foreach (var c in answer.Citations)
        {
            sb.Append('[').Append(c.Number).Append("] ").Append(c.Title ?? c.DocumentId).Append(c.Source is null ? "" : $" ({c.Source})").AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>Ingest tool.</summary>
    [McpServerTool(Name = "ingest_document", Idempotent = true), Description("Add or replace a document in the knowledge base.")]
    public async Task<string> IngestAsync(
        [Description("Stable id; re-using it replaces the document.")] string id,
        [Description("Plain text or markdown content.")] string content,
        [Description("Optional title.")] string? title = null,
        [Description("Optional source URL or path.")] string? source = null,
        CancellationToken cancellationToken = default)
    {
        var result = await ingest.IngestAsync(new RagDocument(id, content, title, source), cancellationToken);
        return $"Ingested '{result.DocumentId}' as {result.Chunks} chunks.";
    }

    /// <summary>List tool.</summary>
    [McpServerTool(Name = "list_documents", ReadOnly = true), Description("List the ids of all documents in the knowledge base.")]
    public async Task<string> ListAsync(CancellationToken cancellationToken = default)
    {
        var ids = await ingest.ListAsync(cancellationToken);
        return ids.Count == 0 ? "The knowledge base is empty." : string.Join('\n', ids);
    }

    /// <summary>Delete tool.</summary>
    [McpServerTool(Name = "delete_document", Destructive = true, Idempotent = true), Description("Delete a document and all its chunks.")]
    public async Task<string> DeleteAsync([Description("Document id.")] string id, CancellationToken cancellationToken = default)
    {
        await ingest.DeleteAsync(id, cancellationToken);
        return $"Deleted '{id}'.";
    }
}
