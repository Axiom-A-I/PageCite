using System.Globalization;
using PageCite.Application.Abstractions;
using PageCite.Domain;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace PageCite.Application.Services;

/// <summary>
/// Contextual retrieval: asks the chat model for a 1-2 sentence context per chunk.
/// The context is embedded and keyword-indexed with the chunk, which helps chunks like
/// "Revenue grew 3%" match queries that name the company or period.
/// </summary>
public sealed class LlmContextualizer(IChatClient chat, IOptions<RagOptions> options, ILogger<LlmContextualizer> logger) : IContextualizer
{
    /// <summary>
    /// Max document characters in the prompt. For longer documents the model sees the opening
    /// (which usually names the subject) and the part around the chunk.
    /// </summary>
    public const int MaxDocumentChars = 48_000;

    private const int OpeningChars = 2_000;
    private const string Gap = "\n\n[...]\n\n";
    private const int ExcerptChars = MaxDocumentChars - OpeningChars - 9; // 9 = Gap.Length

    /// <inheritdoc />
    public async Task<IReadOnlyList<RagChunk>> ContextualizeAsync(RagDocument document, IReadOnlyList<RagChunk> chunks, CancellationToken cancellationToken = default)
    {
        var docMessages = DocumentMessages(document.Content, chunks);
        var result = new RagChunk[chunks.Count];

        await Parallel.ForAsync(
            0,
            chunks.Count,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Value.MaxConcurrency), CancellationToken = cancellationToken },
            async (i, ct) =>
            {
                var chunk = chunks[i];
                try
                {
                    var response = await chat.GetResponseAsync(
                        [docMessages[i], new ChatMessage(ChatRole.User, string.Format(CultureInfo.InvariantCulture, Prompts.ContextualizeChunk, chunk.Text))],
                        new ChatOptions { Temperature = 0, MaxOutputTokens = 150 },
                        ct).ConfigureAwait(false);
                    result[i] = chunk with { Context = response.Text.Trim() };
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One failed call should not fail the whole document.
                    logger.LogWarning(ex, "Contextualizing chunk {ChunkId} failed; storing it without context", chunk.Id);
                    result[i] = chunk;
                }
            }).ConfigureAwait(false);

        return result;
    }

    /// <summary>One document message per chunk. Neighbouring chunks share the same text, so prompt caching still works.</summary>
    private static ChatMessage[] DocumentMessages(string content, IReadOnlyList<RagChunk> chunks)
    {
        var byStart = new Dictionary<int, ChatMessage>();
        var messages = new ChatMessage[chunks.Count];
        var position = 0;
        for (var i = 0; i < chunks.Count; i++)
        {
            var start = 0;
            if (content.Length > MaxDocumentChars)
            {
                position = Locate(content, chunks[i].Text, position) ?? (int)((long)content.Length * i / chunks.Count);
                start = ExcerptStart(content.Length, position);
            }

            if (!byStart.TryGetValue(start, out var message))
            {
                var text = start == 0
                    ? content[..Math.Min(content.Length, MaxDocumentChars)]
                    : string.Concat(content.AsSpan(0, OpeningChars), Gap, content.AsSpan(start, ExcerptChars));
                message = new ChatMessage(ChatRole.User, string.Format(CultureInfo.InvariantCulture, Prompts.ContextualizeDocument, text));
                byStart[start] = message;
            }

            messages[i] = message;
        }

        return messages;
    }

    /// <summary>
    /// Excerpts start at multiples of half their length, and the chosen one has the chunk in its middle half.
    /// </summary>
    private static int ExcerptStart(int contentLength, int position)
    {
        const int Step = ExcerptChars / 2;
        return position < MaxDocumentChars * 3 / 4
            ? 0
            : Math.Min((position - (ExcerptChars / 4)) / Step * Step, contentLength - ExcerptChars);
    }

    /// <summary>
    /// Finds a chunk by its longest line that occurs in the document, because chunkers may add heading paths.
    /// Looks after the previous chunk first, so repeated lines resolve to the right place.
    /// </summary>
    private static int? Locate(string content, string chunk, int from)
    {
        var lines = chunk.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).OrderByDescending(l => l.Length).ToList();
        foreach (var start in new[] { from, 0 })
        {
            foreach (var line in lines)
            {
                var found = content.IndexOf(line, start, StringComparison.Ordinal);
                if (found >= 0)
                {
                    return found;
                }
            }
        }

        return null;
    }
}
