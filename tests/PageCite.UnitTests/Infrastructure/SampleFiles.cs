using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace PageCite.UnitTests.Infrastructure;

/// <summary>Builds small real PDF and Word files for loader and upload tests.</summary>
public static class SampleFiles
{
    /// <summary>A PDF with one page per entry; each entry is a list of text lines.</summary>
    public static byte[] Pdf(string? title, params string[][] pages)
    {
        var builder = new PdfDocumentBuilder();
        if (title is not null)
        {
            builder.DocumentInformation.Title = title;
        }

        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var lines in pages)
        {
            var page = builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
            var y = 780.0;
            foreach (var line in lines)
            {
                page.AddText(line, 12, new PdfPoint(40, y), font);
                y -= 18;
            }
        }

        return builder.Build();
    }

    /// <summary>A 1x1 PNG, enough for a page that has an image and no text layer.</summary>
    public static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8/5+hHgAHggJ/PchI7wAAAABJRU5ErkJggg==");

    /// <summary>A PDF whose first page has text and whose other pages only hold an image, like a scan.</summary>
    public static byte[] PdfWithScannedPages(string firstPageText, int scannedPages)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4).AddText(firstPageText, 12, new PdfPoint(40, 780), font);
        for (var i = 0; i < scannedPages; i++)
        {
            builder.AddPage(UglyToad.PdfPig.Content.PageSize.A4).AddPng(TinyPng, new PdfRectangle(0, 0, 595, 842));
        }

        return builder.Build();
    }

    /// <summary>
    /// A .docx with a title, a localized heading style ("Kop1", named "heading 1"), a built-in Heading2,
    /// body text, a bulleted list and a table.
    /// </summary>
    public static byte[] Docx(string title)
    {
        using var stream = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            doc.PackageProperties.Title = title;
            var main = doc.AddMainDocumentPart();
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(
                new Style(new StyleName { Val = "heading 1" }) { StyleId = "Kop1", Type = StyleValues.Paragraph });

            main.Document = new Document(new Body(
                Para("Kop1", "Travel policy"),
                Para(null, "Book trains for trips under 500 km."),
                Para("Heading2", "Hotels"),
                Bullet("Stay within 150 EUR per night."),
                Bullet("Breakfast is included."),
                new Table(
                    Row("City", "Limit"),
                    Row("Berlin", "140 EUR"),
                    Row("London", "190 GBP"))));
        }

        return stream.ToArray();
    }

    private static Paragraph Para(string? style, string text) =>
        style is null
            ? new Paragraph(new Run(new Text(text)))
            : new Paragraph(new ParagraphProperties(new ParagraphStyleId { Val = style }), new Run(new Text(text)));

    private static Paragraph Bullet(string text) =>
        new(new ParagraphProperties(new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = 1 })), new Run(new Text(text)));

    private static TableRow Row(params string[] cells) =>
        new(cells.Select(c => (OpenXmlElement)new TableCell(new Paragraph(new Run(new Text(c))))));
}
