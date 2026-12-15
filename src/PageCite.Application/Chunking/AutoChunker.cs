using PageCite.Application.Abstractions;
using PageCite.Domain;
using Microsoft.Extensions.Options;

namespace PageCite.Application.Chunking;

/// <summary>Uses <see cref="MarkdownChunker"/> for markdown sources and <see cref="RecursiveTextChunker"/> otherwise.</summary>
public sealed class AutoChunker : IChunker
{
    private readonly MarkdownChunker _markdown;
    private readonly RecursiveTextChunker _text;

    /// <summary>Creates the chunker from options.</summary>
    public AutoChunker(IOptions<RagOptions> options)
    {
        _markdown = new MarkdownChunker(options);
        _text = new RecursiveTextChunker(options);
    }

    /// <inheritdoc />
    public IReadOnlyList<RagChunk> Chunk(RagDocument document) =>
        IsMarkdown(document) ? _markdown.Chunk(document) : _text.Chunk(document);

    private static bool IsMarkdown(RagDocument document)
    {
        if (document.Source is { } source &&
            (source.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
             source.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return document.Content.Split('\n').Any(l => l.StartsWith("# ", StringComparison.Ordinal) || l.StartsWith("## ", StringComparison.Ordinal));
    }
}
