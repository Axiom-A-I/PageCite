using PageCite.Application.Abstractions;
using PageCite.Domain;
using PageCite.Domain.Retrieval;
using Microsoft.Extensions.Options;

namespace PageCite.Application.Chunking;

/// <summary>
/// Splits text on the coarsest separator that fits (paragraph, line, sentence, word),
/// then packs pieces into chunks of about <see cref="RagOptions.ChunkSize"/> tokens with overlap.
/// </summary>
public class RecursiveTextChunker : IChunker
{
    private static readonly string[] Separators = ["\n\n", "\n", ". ", "? ", "! ", "; ", ", ", " "];

    private readonly int _maxChars;
    private readonly int _overlapChars;

    /// <summary>Creates a chunker from options.</summary>
    public RecursiveTextChunker(IOptions<RagOptions> options)
        : this(options.Value.ChunkSize, options.Value.ChunkOverlap)
    {
    }

    /// <summary>Creates a chunker with explicit sizes in approximate tokens.</summary>
    public RecursiveTextChunker(int chunkSizeTokens = 400, int overlapTokens = 60)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSizeTokens, 16);
        ArgumentOutOfRangeException.ThrowIfNegative(overlapTokens);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(overlapTokens, chunkSizeTokens);
        _maxChars = chunkSizeTokens * 4;
        _overlapChars = overlapTokens * 4;
    }

    /// <inheritdoc />
    public virtual IReadOnlyList<RagChunk> Chunk(RagDocument document) =>
        ToChunks(document, SplitText(document.Content));

    /// <summary>Splits text into chunk strings.</summary>
    public IReadOnlyList<string> SplitText(string text)
    {
        var pieces = new List<string>();
        Split(text.Replace("\r\n", "\n"), 0, pieces);
        return Pack(pieces);
    }

    /// <summary>Builds chunk records for a document from chunk strings.</summary>
    protected static IReadOnlyList<RagChunk> ToChunks(RagDocument document, IEnumerable<string> texts) =>
        texts
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select((t, i) => new RagChunk
            {
                Id = $"{document.Id}#{i}",
                DocumentId = document.Id,
                Index = i,
                Text = t.Trim(),
                Title = document.Title,
                Source = document.Source,
                Metadata = document.Metadata ?? new Dictionary<string, string>(),
            })
            .ToList();

    private void Split(string text, int level, List<string> output)
    {
        if (text.Length <= _maxChars)
        {
            output.Add(text);
            return;
        }

        if (level >= Separators.Length)
        {
            for (var i = 0; i < text.Length; i += _maxChars)
            {
                output.Add(text.Substring(i, Math.Min(_maxChars, text.Length - i)));
            }

            return;
        }

        var separator = Separators[level];
        var parts = text.Split(separator);
        if (parts.Length == 1)
        {
            Split(text, level + 1, output);
            return;
        }

        for (var i = 0; i < parts.Length; i++)
        {
            // Keep the separator attached so packing restores the original text.
            var part = i < parts.Length - 1 ? parts[i] + separator : parts[i];
            if (part.Length > _maxChars)
            {
                Split(part, level + 1, output);
            }
            else if (part.Length > 0)
            {
                output.Add(part);
            }
        }
    }

    private List<string> Pack(List<string> pieces)
    {
        var chunks = new List<string>();
        var current = new System.Text.StringBuilder();

        foreach (var piece in pieces)
        {
            if (current.Length > 0 && current.Length + piece.Length > _maxChars)
            {
                var done = current.ToString();
                chunks.Add(done);
                current.Clear();
                current.Append(Tail(done));
            }

            current.Append(piece);
        }

        if (current.ToString().Trim().Length > 0)
        {
            chunks.Add(current.ToString());
        }

        return chunks;
    }

    private string Tail(string text)
    {
        if (_overlapChars == 0 || text.Length <= _overlapChars)
        {
            return _overlapChars == 0 ? string.Empty : text;
        }

        // Start the overlap at a word boundary.
        var start = text.Length - _overlapChars;
        var space = text.IndexOf(' ', start);
        return space < 0 ? text[start..] : text[(space + 1)..];
    }

    /// <summary>Approximate token count of a string.</summary>
    protected static int Tokens(string text) => TextTokenizer.EstimateTokens(text);
}
