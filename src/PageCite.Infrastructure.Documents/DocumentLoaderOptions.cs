namespace PageCite.Infrastructure.Documents;

/// <summary>Settings for the PDF and Word loaders. Bind from <c>PageCite:Documents</c>.</summary>
public sealed class DocumentLoaderOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "PageCite:Documents";

    /// <summary>
    /// Read PDF pages that have no text layer (scans, phone photos) with the chat model's vision
    /// support. One model call per page. Off by default.
    /// </summary>
    public bool Ocr { get; set; }

    /// <summary>How many pages are sent to the model at the same time.</summary>
    public int OcrMaxConcurrency { get; set; } = 4;

    /// <summary>Images whose longer side is smaller than this many pixels (logos, icons) are not read.</summary>
    public int OcrMinImageSize { get; set; } = 200;

    /// <summary>Images larger than this are skipped; OpenAI accepts up to 20 MB per image.</summary>
    public int OcrMaxImageBytes { get; set; } = 20 * 1024 * 1024;
}
