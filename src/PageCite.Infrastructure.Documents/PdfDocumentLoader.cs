using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PageCite.Application.Abstractions;
using PageCite.Domain;
using PageCite.Infrastructure.Loading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace PageCite.Infrastructure.Documents;

/// <summary>
/// Loads <c>.pdf</c> files with PdfPig. Each page becomes a <c>## Page N</c> section, so chunks and
/// citations say which page they came from. Pages without a text layer (scans, photos) are read with
/// <see cref="IImageTextReader"/> when <see cref="DocumentLoaderOptions.Ocr"/> is on, and are otherwise
/// skipped and listed in the <c>skipped_pages</c> metadata.
/// </summary>
public sealed partial class PdfDocumentLoader(
    IImageTextReader? ocr = null,
    IOptions<DocumentLoaderOptions>? options = null,
    ILogger<PdfDocumentLoader>? logger = null) : IDocumentLoader
{
    /// <summary>Metadata key: total page count.</summary>
    public const string PagesKey = "pages";

    /// <summary>Metadata key: pages read with OCR, e.g. <c>18-36</c>.</summary>
    public const string OcrPagesKey = "ocr_pages";

    /// <summary>Metadata key: pages without text that were not read, e.g. <c>18-36</c>.</summary>
    public const string SkippedPagesKey = "skipped_pages";

    private readonly DocumentLoaderOptions _options = options?.Value ?? new();
    private readonly ILogger _logger = logger ?? NullLogger<PdfDocumentLoader>.Instance;

    private bool OcrEnabled => _options.Ocr && ocr is not null;

    /// <inheritdoc />
    public bool CanLoad(string path) => Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task<RagDocument> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        var name = Path.GetFileName(path);
        string title;
        int pageCount;
        var pageText = new SortedDictionary<int, string>();
        var imagePages = new List<(int Page, byte[] Bytes, string MediaType)>();
        var skipped = new SortedSet<int>();

        // PdfPig is not thread-safe: extract everything first, then OCR in parallel.
        using (var pdf = PdfDocument.Open(path))
        {
            title = string.IsNullOrWhiteSpace(pdf.Information.Title) ? Path.GetFileNameWithoutExtension(path) : pdf.Information.Title.Trim();
            pageCount = pdf.NumberOfPages;
            foreach (var page in pdf.GetPages())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var text = Clean(ContentOrderTextExtractor.GetText(page));
                if (text.Length > 0)
                {
                    pageText[page.Number] = text;
                }
                else if (OcrEnabled && LargestImage(page) is { } image)
                {
                    imagePages.Add((page.Number, image.Bytes, image.MediaType));
                }
                else
                {
                    skipped.Add(page.Number);
                }
            }
        }

        var ocrPages = new SortedSet<int>();
        if (imagePages.Count > 0)
        {
            await Parallel.ForEachAsync(
                imagePages,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _options.OcrMaxConcurrency), CancellationToken = cancellationToken },
                async (item, ct) =>
                {
                    string text;
                    try
                    {
                        text = DemoteHeadings(Clean(await ocr!.ReadAsync(item.Bytes, item.MediaType, ct).ConfigureAwait(false)));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "OCR failed for page {Page} of {File}", item.Page, name);
                        text = "";
                    }

                    lock (pageText)
                    {
                        if (text.Length > 0)
                        {
                            pageText[item.Page] = text;
                            ocrPages.Add(item.Page);
                        }
                        else
                        {
                            skipped.Add(item.Page);
                        }
                    }
                }).ConfigureAwait(false);
        }

        if (pageText.Count == 0)
        {
            throw new InvalidDataException(OcrEnabled
                ? $"'{name}' contains no text, and OCR found none either."
                : $"'{name}' contains no extractable text. Scanned PDFs need OCR: set PageCite:Documents:Ocr to true.");
        }

        var markdown = new StringBuilder($"# {title}\n");
        foreach (var (number, text) in pageText)
        {
            markdown.Append(CultureInfo.InvariantCulture, $"\n## Page {number}{(ocrPages.Contains(number) ? " (OCR)" : "")}\n\n").Append(text).Append('\n');
        }

        var metadata = new Dictionary<string, string>
        {
            ["format"] = "pdf",
            [PagesKey] = pageCount.ToString(CultureInfo.InvariantCulture),
        };
        if (ocrPages.Count > 0)
        {
            metadata[OcrPagesKey] = PageRanges(ocrPages);
        }

        if (skipped.Count > 0)
        {
            metadata[SkippedPagesKey] = PageRanges(skipped);
        }

        _logger.LogInformation("Loaded {File}: {Pages} pages, {Text} with text, {Ocr} by OCR, {Skipped} skipped",
            name, pageCount, pageText.Count - ocrPages.Count, ocrPages.Count, skipped.Count);
        return new RagDocument(DocumentIds.FromPath(path), markdown.ToString(), title, path, metadata);
    }

    /// <summary>The biggest image on the page in a format a vision model accepts, or null.</summary>
    private (byte[] Bytes, string MediaType)? LargestImage(UglyToad.PdfPig.Content.Page page)
    {
        foreach (var image in page.GetImages().OrderByDescending(i => (long)i.WidthInSamples * i.HeightInSamples))
        {
            if (Math.Max(image.WidthInSamples, image.HeightInSamples) < _options.OcrMinImageSize)
            {
                break;
            }

            var raw = image.RawBytes.ToArray();
            (byte[] Bytes, string MediaType)? candidate =
                raw.Length > 2 && raw[0] == 0xFF && raw[1] == 0xD8 ? (raw, "image/jpeg")
                : image.TryGetPng(out var png) ? (png, "image/png")
                : null;

            if (candidate is { } c && c.Bytes.Length <= _options.OcrMaxImageBytes)
            {
                return c;
            }
        }

        return null;
    }

    /// <summary>Formats page numbers as ranges: <c>2, 5-7, 18-36</c>.</summary>
    internal static string PageRanges(IEnumerable<int> pages)
    {
        var parts = new List<string>();
        int? start = null, prev = null;
        foreach (var p in pages.Order())
        {
            if (prev is { } q && p == q + 1)
            {
                prev = p;
                continue;
            }

            if (start is { } s)
            {
                parts.Add(s == prev ? $"{s}" : $"{s}-{prev}");
            }

            start = prev = p;
        }

        if (start is { } last)
        {
            parts.Add(last == prev ? $"{last}" : $"{last}-{prev}");
        }

        return string.Join(", ", parts);
    }

    /// <summary>Joins words hyphenated across lines, escapes lines that would read as markdown headings, and trims blank lines.</summary>
    internal static string Clean(string text)
    {
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\0", "", StringComparison.Ordinal);
        text = HyphenRegex().Replace(text, "$1$2");
        text = HeadingLikeRegex().Replace(text, @"\#");
        text = TrailingSpaceRegex().Replace(text, "\n");
        text = BlankLinesRegex().Replace(text, "\n\n");
        return text.Trim();
    }

    /// <summary>Keeps OCR output from adding headings that would break the page structure.</summary>
    private static string DemoteHeadings(string text) => EscapedHeadingRegex().Replace(text, "**$1**");

    [GeneratedRegex(@"(\p{Ll})-\n(\p{Ll})")]
    private static partial Regex HyphenRegex();

    [GeneratedRegex(@"(?m)^#")]
    private static partial Regex HeadingLikeRegex();

    [GeneratedRegex(@"(?m)^\\#+\s+(.+?)\s*$")]
    private static partial Regex EscapedHeadingRegex();

    [GeneratedRegex(@"[ \t]+\n")]
    private static partial Regex TrailingSpaceRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLinesRegex();
}
