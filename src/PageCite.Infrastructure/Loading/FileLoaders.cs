using PageCite.Application.Abstractions;
using PageCite.Domain;
using System.Net;
using System.Text.RegularExpressions;

namespace PageCite.Infrastructure.Loading;

/// <summary>Loads <c>.txt</c>, <c>.md</c> and <c>.markdown</c> files. Title is the first markdown heading or the file name.</summary>
public sealed class TextFileLoader : IDocumentLoader
{
    private static readonly string[] Extensions = [".txt", ".md", ".markdown", ".rst", ".csv", ".json", ".log"];

    /// <inheritdoc />
    public bool CanLoad(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task<RagDocument> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        var content = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        var heading = content.Split('\n').FirstOrDefault(l => l.StartsWith("# ", StringComparison.Ordinal));
        var title = heading?[2..].Trim() ?? Path.GetFileNameWithoutExtension(path);
        return new RagDocument(DocumentIds.FromPath(path), content, title, path);
    }
}

/// <summary>Loads <c>.html</c> files as plain text. Scripts, styles and tags are removed.</summary>
public sealed partial class HtmlFileLoader : IDocumentLoader
{
    /// <inheritdoc />
    public bool CanLoad(string path) =>
        Path.GetExtension(path).Equals(".html", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(path).Equals(".htm", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task<RagDocument> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        var html = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        var title = TitleRegex().Match(html) is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value.Trim()) : Path.GetFileNameWithoutExtension(path);
        return new RagDocument(DocumentIds.FromPath(path), HtmlToText(html), title, path);
    }

    /// <summary>Converts HTML to readable text, keeping block boundaries as blank lines.</summary>
    public static string HtmlToText(string html)
    {
        var text = DropRegex().Replace(html, " ");
        text = BlockRegex().Replace(text, "\n\n");
        text = TagRegex().Replace(text, " ");
        text = WebUtility.HtmlDecode(text);
        text = SpacesRegex().Replace(text, " ");
        text = BlankLinesRegex().Replace(text, "\n\n");
        return text.Trim();
    }

    [GeneratedRegex(@"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleRegex();

    [GeneratedRegex(@"<(script|style|noscript|svg|head)[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex DropRegex();

    [GeneratedRegex(@"</?(p|div|br|li|ul|ol|h[1-6]|tr|table|section|article|pre|blockquote)[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"[ \t\f\v]+")]
    private static partial Regex SpacesRegex();

    [GeneratedRegex(@"\s*\n\s*\n\s*")]
    private static partial Regex BlankLinesRegex();
}

/// <summary>Picks the first loader that can load a path and loads directories recursively.</summary>
public sealed class CompositeDocumentLoader
{
    private readonly IReadOnlyList<IDocumentLoader> _loaders;

    /// <summary>Creates the loader from the registered loaders.</summary>
    public CompositeDocumentLoader(IEnumerable<IDocumentLoader> loaders) => _loaders = loaders.ToList();

    /// <summary>Loads a file, or every supported file under a directory.</summary>
    public async IAsyncEnumerable<RagDocument> LoadAsync(
        string path,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var files = Directory.Exists(path)
            ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            : (IEnumerable<string>)[path];

        foreach (var file in files)
        {
            var loader = _loaders.FirstOrDefault(l => l.CanLoad(file));
            if (loader is not null)
            {
                yield return await loader.LoadAsync(file, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>Document id helpers.</summary>
public static class DocumentIds
{
    /// <summary>Stable id from a path: the path relative to the current directory, with forward slashes.</summary>
    public static string FromPath(string path) =>
        Path.GetRelativePath(Environment.CurrentDirectory, Path.GetFullPath(path)).Replace('\\', '/');
}
