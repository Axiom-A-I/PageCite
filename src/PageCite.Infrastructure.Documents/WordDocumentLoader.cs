using System.Text;
using PageCite.Application.Abstractions;
using PageCite.Domain;
using PageCite.Infrastructure.Loading;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace PageCite.Infrastructure.Documents;

/// <summary>
/// Loads Word <c>.docx</c> files with the Open XML SDK and converts them to markdown: heading styles
/// become <c>#</c> headings (so chunks keep their section path), list items become bullets and tables
/// become markdown tables. Legacy binary <c>.doc</c> files are not supported.
/// </summary>
public sealed class WordDocumentLoader : IDocumentLoader
{
    /// <inheritdoc />
    public bool CanLoad(string path) => Path.GetExtension(path).Equals(".docx", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public Task<RagDocument> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        using var doc = WordprocessingDocument.Open(path, isEditable: false);
        var body = doc.MainDocumentPart?.Document?.Body
            ?? throw new InvalidDataException($"'{Path.GetFileName(path)}' has no document body.");

        var styles = StyleNames(doc.MainDocumentPart!);
        var markdown = new StringBuilder();
        string? firstHeading = null;

        foreach (var element in body.ChildElements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (element)
            {
                case Paragraph p:
                    var text = ParagraphText(p).Trim();
                    if (text.Length == 0)
                    {
                        continue;
                    }

                    var level = HeadingLevel(p, styles);
                    if (level > 0)
                    {
                        firstHeading ??= text;
                        markdown.Append('\n').Append('#', level).Append(' ').Append(text).Append("\n\n");
                    }
                    else if (p.ParagraphProperties?.NumberingProperties is not null)
                    {
                        markdown.Append("- ").Append(text).Append('\n');
                    }
                    else
                    {
                        markdown.Append(Escape(text)).Append("\n\n");
                    }

                    break;
                case Table table:
                    AppendTable(markdown, table);
                    break;
            }
        }

        var content = markdown.ToString().Trim();
        if (content.Length == 0)
        {
            throw new InvalidDataException($"'{Path.GetFileName(path)}' contains no text.");
        }

        var title = doc.PackageProperties.Title is { Length: > 0 } t ? t.Trim() : firstHeading ?? Path.GetFileNameWithoutExtension(path);
        var metadata = new Dictionary<string, string> { ["format"] = "docx" };
        return Task.FromResult(new RagDocument(DocumentIds.FromPath(path), content, title, path, metadata));
    }

    /// <summary>Maps style ids to style names. Ids are localized in some documents ("Kop1"); names are not ("heading 1").</summary>
    private static Dictionary<string, string> StyleNames(MainDocumentPart part) =>
        part.StyleDefinitionsPart?.Styles?.Elements<Style>()
            .Where(s => s.StyleId?.Value is not null && s.StyleName?.Val?.Value is not null)
            .GroupBy(s => s.StyleId!.Value!)
            .ToDictionary(g => g.Key, g => g.First().StyleName!.Val!.Value!, StringComparer.OrdinalIgnoreCase)
        ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>1-6 for Title and Heading 1-5 (or an explicit outline level), 0 for body text.</summary>
    private static int HeadingLevel(Paragraph p, Dictionary<string, string> styles)
    {
        if (p.ParagraphProperties?.OutlineLevel?.Val?.Value is int outline && outline < 9)
        {
            return Math.Min(outline + 2, 6);
        }

        var id = p.ParagraphProperties?.ParagraphStyleId?.Val?.Value;
        if (id is null)
        {
            return 0;
        }

        var name = (styles.TryGetValue(id, out var n) ? n : id).Replace(" ", "", StringComparison.Ordinal).ToLowerInvariant();
        if (name == "title")
        {
            return 1;
        }

        // "heading 1" is the document's top section level, one below the title.
        return name.StartsWith("heading", StringComparison.Ordinal) && int.TryParse(name["heading".Length..], out var h) && h is >= 1 and <= 9
            ? Math.Min(h + 1, 6)
            : 0;
    }

    private static string ParagraphText(OpenXmlElement element)
    {
        var sb = new StringBuilder();
        foreach (var node in element.Descendants())
        {
            switch (node)
            {
                case Text t:
                    sb.Append(t.Text);
                    break;
                case TabChar:
                    sb.Append(' ');
                    break;
                case Break or CarriageReturn:
                    sb.Append(' ');
                    break;
            }
        }

        return sb.ToString();
    }

    private static void AppendTable(StringBuilder markdown, Table table)
    {
        var rows = table.Elements<TableRow>()
            .Select(r => r.Elements<TableCell>().Select(c => ParagraphText(c).Trim().Replace("|", "\\|", StringComparison.Ordinal)).ToList())
            .Where(r => r.Count > 0)
            .ToList();
        if (rows.Count == 0)
        {
            return;
        }

        var columns = rows.Max(r => r.Count);
        markdown.Append('\n');
        for (var i = 0; i < rows.Count; i++)
        {
            var cells = rows[i].Concat(Enumerable.Repeat("", columns - rows[i].Count));
            markdown.Append("| ").AppendJoin(" | ", cells).Append(" |\n");
            if (i == 0)
            {
                markdown.Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", columns))).Append('\n');
            }
        }

        markdown.Append('\n');
    }

    /// <summary>Keeps body text that starts with '#' from being read as a heading.</summary>
    private static string Escape(string text) => text.StartsWith('#') ? "\\" + text : text;
}
