using System.Text;
using System.Text.RegularExpressions;
using PageCite.Application.Abstractions;
using PageCite.Domain;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace PageCite.Application.Services;

/// <summary>
/// Listwise reranker: one chat call ranks all candidates.
/// Hits the model leaves out are dropped; if the reply cannot be parsed, the original order is kept.
/// </summary>
public sealed partial class LlmReranker(IChatClient chat, ILogger<LlmReranker> logger) : IReranker
{
    /// <summary>Max characters per passage in the prompt.</summary>
    public const int MaxPassageChars = 700;

    /// <inheritdoc />
    public async Task<IReadOnlyList<SearchHit>> RerankAsync(string query, IReadOnlyList<SearchHit> candidates, int topK, CancellationToken cancellationToken = default)
    {
        if (candidates.Count <= 1)
        {
            return candidates.Take(topK).ToList();
        }

        var prompt = new StringBuilder().Append("Query: ").AppendLine(query).AppendLine();
        for (var i = 0; i < candidates.Count; i++)
        {
            var text = candidates[i].Chunk.IndexText;
            prompt.Append('[').Append(i + 1).Append("] ").AppendLine(text.Length > MaxPassageChars ? text[..MaxPassageChars] + "…" : text).AppendLine();
        }

        try
        {
            var response = await chat.GetResponseAsync(
                [new(ChatRole.System, Prompts.Rerank), new(ChatRole.User, prompt.ToString())],
                new ChatOptions { Temperature = 0 },
                cancellationToken).ConfigureAwait(false);

            var order = ParseOrder(response.Text, candidates.Count);
            if (order.Count > 0)
            {
                return order.Take(topK).Select((idx, rank) => candidates[idx] with { Score = 1.0 / (rank + 1) }).ToList();
            }

            logger.LogWarning("Reranker reply could not be parsed; keeping retrieval order");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Reranking failed; keeping retrieval order");
        }

        return candidates.Take(topK).ToList();
    }

    /// <summary>Parses passage numbers (1-based) into distinct 0-based indexes.</summary>
    public static List<int> ParseOrder(string reply, int count) =>
        NumberRegex().Matches(reply)
            .Select(m => int.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture) - 1)
            .Where(i => i >= 0 && i < count)
            .Distinct()
            .ToList();

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();
}
