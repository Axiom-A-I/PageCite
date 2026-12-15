using PageCite.Application.Chunking;
using PageCite.Infrastructure.Documents;

namespace PageCite.UnitTests.Infrastructure;

public class DocumentLoaderTests
{
    private DirectoryInfo _dir = null!;

    [SetUp]
    public void SetUp() => _dir = Directory.CreateTempSubdirectory("pagecite-loaders-");

    [TearDown]
    public void TearDown() => _dir.Delete(recursive: true);

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir.FullName, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Test]
    public async Task Pdf_pages_become_sections_that_chunks_and_citations_can_name()
    {
        var path = Write("contract.pdf", SampleFiles.Pdf("Supply contract",
            ["Payment is due within 30 days of invoice."],
            ["Either party may terminate with 90 days notice."]));

        var loader = new PdfDocumentLoader();
        loader.CanLoad(path).ShouldBeTrue();
        var doc = await loader.LoadAsync(path);

        doc.Title.ShouldBe("Supply contract");
        doc.Metadata!["pages"].ShouldBe("2");
        doc.Content.ShouldContain("## Page 1");
        doc.Content.ShouldContain("Payment is due within 30 days of invoice.");

        var chunks = new MarkdownChunker().Chunk(doc);
        chunks.Single(c => c.Text.Contains("terminate", StringComparison.Ordinal)).Text.ShouldContain("Supply contract › Page 2");
    }

    [Test]
    public async Task Pdf_title_falls_back_to_the_file_name()
    {
        var path = Write("notes.pdf", SampleFiles.Pdf(null, ["Hello"]));
        (await new PdfDocumentLoader().LoadAsync(path)).Title.ShouldBe("notes");
    }

    [Test]
    public async Task Pdf_without_text_is_rejected_with_a_clear_message()
    {
        var path = Write("scan.pdf", SampleFiles.Pdf("Scan", []));
        var ex = await Should.ThrowAsync<InvalidDataException>(() => new PdfDocumentLoader().LoadAsync(path));
        ex.Message.ShouldContain("OCR");
    }

    [Test]
    public async Task Docx_headings_lists_and_tables_become_markdown()
    {
        var path = Write("policy.docx", SampleFiles.Docx("Expense handbook"));

        var loader = new WordDocumentLoader();
        loader.CanLoad(path).ShouldBeTrue();
        loader.CanLoad("old.doc").ShouldBeFalse();
        var doc = await loader.LoadAsync(path);

        doc.Title.ShouldBe("Expense handbook");
        doc.Content.ShouldContain("## Travel policy");   // localized style id resolved by name
        doc.Content.ShouldContain("### Hotels");
        doc.Content.ShouldContain("- Stay within 150 EUR per night.");
        doc.Content.ShouldContain("| City | Limit |");
        doc.Content.ShouldContain("| Berlin | 140 EUR |");

        var chunks = new MarkdownChunker().Chunk(doc);
        chunks.Single(c => c.Text.Contains("Breakfast", StringComparison.Ordinal)).Text.ShouldContain("Travel policy › Hotels");
    }

    [Test]
    public async Task Corrupt_docx_throws()
    {
        var path = Write("broken.docx", "not a zip"u8.ToArray());
        await Should.ThrowAsync<Exception>(() => new WordDocumentLoader().LoadAsync(path));
    }
}

public class PdfOcrTests
{
    private DirectoryInfo _dir = null!;
    private string _path = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Directory.CreateTempSubdirectory("pagecite-ocr-");
        _path = Path.Combine(_dir.FullName, "workpack.pdf");
        File.WriteAllBytes(_path, SampleFiles.PdfWithScannedPages("Job 1804 cover page", scannedPages: 3));
    }

    [TearDown]
    public void TearDown() => _dir.Delete(recursive: true);

    private static Microsoft.Extensions.Options.IOptions<DocumentLoaderOptions> Options(bool ocr) =>
        Microsoft.Extensions.Options.Options.Create(new DocumentLoaderOptions { Ocr = ocr, OcrMinImageSize = 1 });

    private sealed class FakeReader(Func<int, string> reply) : IImageTextReader
    {
        private int _calls;
        public List<string> MediaTypes { get; } = [];

        public Task<string> ReadAsync(ReadOnlyMemory<byte> image, string mediaType, CancellationToken cancellationToken = default)
        {
            lock (MediaTypes)
            {
                MediaTypes.Add(mediaType);
            }

            return Task.FromResult(reply(Interlocked.Increment(ref _calls)));
        }
    }

    [Test]
    public async Task Without_ocr_image_pages_are_listed_as_skipped_and_text_pages_still_load()
    {
        var doc = await new PdfDocumentLoader(new FakeReader(_ => "unused"), Options(ocr: false)).LoadAsync(_path);

        doc.Content.ShouldContain("Job 1804 cover page");
        doc.Metadata![PdfDocumentLoader.SkippedPagesKey].ShouldBe("2-4");
        doc.Metadata.ContainsKey(PdfDocumentLoader.OcrPagesKey).ShouldBeFalse();
    }

    [Test]
    public async Task With_ocr_image_pages_are_read_and_marked()
    {
        var reader = new FakeReader(_ => "# RADIO STATION LICENCE\nRegistration: C9-LNP");
        var doc = await new PdfDocumentLoader(reader, Options(ocr: true)).LoadAsync(_path);

        reader.MediaTypes.Count.ShouldBe(3);
        reader.MediaTypes.ShouldAllBe(t => t == "image/png");
        doc.Metadata![PdfDocumentLoader.OcrPagesKey].ShouldBe("2-4");
        doc.Metadata.ContainsKey(PdfDocumentLoader.SkippedPagesKey).ShouldBeFalse();
        doc.Content.ShouldContain("## Page 3 (OCR)");
        doc.Content.ShouldContain("**RADIO STATION LICENCE**"); // OCR headings are demoted so pages stay the sections
        doc.Content.ShouldNotContain("\n# RADIO");

        var chunk = new PageCite.Application.Chunking.MarkdownChunker().Chunk(doc).First(c => c.Text.Contains("C9-LNP", StringComparison.Ordinal));
        chunk.Text.ShouldContain("› Page 2 (OCR)");
    }

    [Test]
    public async Task Pages_where_ocr_fails_or_finds_nothing_are_skipped()
    {
        var reader = new FakeReader(call => call switch
        {
            1 => throw new HttpRequestException("rate limited"),
            2 => "",
            _ => "Weight and balance: 1470.45 lbs",
        });

        var doc = await new PdfDocumentLoader(reader, Options(ocr: true)).LoadAsync(_path);

        doc.Metadata![PdfDocumentLoader.OcrPagesKey].Split(", ").Length.ShouldBe(1);
        doc.Metadata[PdfDocumentLoader.SkippedPagesKey].Split(", ", StringSplitOptions.None).Length.ShouldBeGreaterThanOrEqualTo(1);
        doc.Content.ShouldContain("1470.45 lbs");
    }

    [TestCase(new[] { 1 }, "1")]
    [TestCase(new[] { 1, 2, 3 }, "1-3")]
    [TestCase(new[] { 2, 5, 6, 7, 18, 19, 36 }, "2, 5-7, 18-19, 36")]
    public void Page_ranges_are_compact(int[] pages, string expected) =>
        PdfDocumentLoader.PageRanges(pages).ShouldBe(expected);
}
