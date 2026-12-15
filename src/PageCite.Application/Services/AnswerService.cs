using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using PageCite.Domain;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace PageCite.Application.Services;

/// <summary>Ask use case: retrieve, then generate a grounded answer with numbered citations.</summary>
public sealed partial class AnswerService(SearchService search, IChatClient chat, IOptions<RagOptions> options)
{
    private readonly RagOptions _options = options.Value;

    /// <summary>Answers the question from retrieved chunks.</summary>
    public async Task<RagAnswer> AskAsync(RagQuery query, CancellationToken cancellationToken = default)
    {
        var hits = await search.SearchAsync(query, cancellationToken).ConfigureAwait(false);
        var sources = ToSources(hits);
        if (hits.Count == 0)
        {
            return new RagAnswer(Prompts.NoContextAnswer, [], hits);
        }

        var response = await chat.GetResponseAsync(BuildMessages(query.Text, sources), cancellationToken: cancellationToken).ConfigureAwait(false);
        return new RagAnswer(response.Text, CitedSources(response.Text, sources), hits);
    }

    /// <summary>Answers the question, streaming text. Sources are returned before generation starts.</summary>
    public async Task<RagAnswerStream> AskStreamingAsync(RagQuery query, CancellationToken cancellationToken = default)
    {
        var hits = await search.SearchAsync(query, cancellationToken).ConfigureAwait(false);
        var sources = ToSources(hits);
        return new RagAnswerStream(hits, sources, Stream(query.Text, sources, cancellationToken));
    }

    /// <summary>Returns only the sources whose <c>[n]</c> marker appears in the answer.</summary>
    public static IReadOnlyList<Citation> CitedSources(string answer, IReadOnlyList<Citation> sources)
    {
        var cited = CitationRegex().Matches(answer)
            .SelectMany(m => m.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Select(v => int.TryParse(v, out var n) ? n : -1)
            .ToHashSet();
        return sources.Where(s => cited.Contains(s.Number)).ToList();
    }

    private async IAsyncEnumerable<string> Stream(string question, IReadOnlyList<Citation> sources, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (sources.Count == 0)
        {
            yield return Prompts.NoContextAnswer;
            yield break;
        }

        await foreach (var update in chat.GetStreamingResponseAsync(BuildMessages(question, sources), cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(update.Text))
            {
                yield return update.Text;
            }
        }
    }

    private List<ChatMessage> BuildMessages(string question, IReadOnlyList<Citation> sources)
    {
        var context = new StringBuilder();
        foreach (var source in sources)
        {
            context.Append("<source id=\"").Append(source.Number).Append('"');
            if (source.Title is not null)
            {
                context.Append(" title=\"").Append(source.Title).Append('"');
            }

            context.Append(">\n").Append(source.Snippet).Append("\n</source>\n");
        }

        return
        [
            new(ChatRole.System, _options.SystemPrompt ?? Prompts.AnswerSystem),
            new(ChatRole.User, $"<sources>\n{context}</sources>\n\nQuestion: {question}"),
        ];
    }

    private static List<Citation> ToSources(IReadOnlyList<SearchHit> hits) =>
        hits.Select((h, i) => new Citation(i + 1, h.Chunk.Id, h.Chunk.DocumentId, h.Chunk.Title, h.Chunk.Source, h.Chunk.IndexText)).ToList();

    [GeneratedRegex(@"\[(\d+(?:\s*,\s*\d+)*)\]")]
    private static partial Regex CitationRegex();
}
