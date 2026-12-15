using PageCite.Application.Abstractions;
using PageCite.Domain;
using System.Text;
using Microsoft.Extensions.Options;

namespace PageCite.Application.Chunking;

/// <summary>
/// Splits markdown on headings first, then splits large sections recursively.
/// Each chunk starts with its heading path (e.g. <c>Setup › Docker</c>) so it keeps its meaning out of context.
/// Code fences are never split on headings inside them.
/// </summary>
public sealed class MarkdownChunker : RecursiveTextChunker
{
    /// <summary>Creates a chunker from options.</summary>
    public MarkdownChunker(IOptions<RagOptions> options)
        : base(options)
    {
    }

    /// <summary>Creates a chunker with explicit sizes in approximate tokens.</summary>
    public MarkdownChunker(int chunkSizeTokens = 400, int overlapTokens = 60)
        : base(chunkSizeTokens, overlapTokens)
    {
    }

    /// <inheritdoc />
    public override IReadOnlyList<RagChunk> Chunk(RagDocument document)
    {
        var texts = new List<string>();
        foreach (var (path, body) in Sections(document.Content))
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                continue;
            }

            var prefix = path.Count == 0 ? string.Empty : string.Join(" › ", path) + "\n\n";
            texts.AddRange(SplitText(body).Select(t => prefix + t.Trim()));
        }

        return ToChunks(document, texts);
    }

    private static IEnumerable<(List<string> Path, string Body)> Sections(string markdown)
    {
        var path = new List<(int Level, string Title)>();
        var body = new StringBuilder();
        var inFence = false;

        foreach (var rawLine in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
            }

            var level = inFence ? 0 : HeadingLevel(line);
            if (level == 0)
            {
                body.AppendLine(rawLine);
                continue;
            }

            yield return (path.Select(p => p.Title).ToList(), body.ToString());
            body.Clear();

            path.RemoveAll(p => p.Level >= level);
            path.Add((level, line[level..].Trim()));
        }

        yield return (path.Select(p => p.Title).ToList(), body.ToString());
    }

    private static int HeadingLevel(string line)
    {
        var level = 0;
        while (level < line.Length && line[level] == '#')
        {
            level++;
        }

        return level is >= 1 and <= 6 && line.Length > level && line[level] == ' ' ? level : 0;
    }
}
