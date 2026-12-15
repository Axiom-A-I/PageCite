using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using PageCite.UnitTests.Fakes;
using PageCite.UnitTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PageCite.Web.Tests;

/// <summary>POST /api/documents/upload with real PDF, Word and text files, in memory with fake models.</summary>
public class UploadTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    [OneTimeSetUp]
    public void Start()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("PageCite:Store", "InMemory");
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IChatClient>();
                s.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                s.AddSingleton<IChatClient>(new ScriptedChatClient(_ => "See [1]."));
                s.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new HashingEmbedder());
            });
        });
        _http = _factory.CreateClient();
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        _http.Dispose();
        await _factory.DisposeAsync();
    }

    private Task<HttpResponseMessage> Upload(params (string Name, byte[] Bytes)[] files) => Upload(false, files);

    private Task<HttpResponseMessage> Upload(bool replace, params (string Name, byte[] Bytes)[] files)
    {
        var form = new MultipartFormDataContent();
        foreach (var (name, bytes) in files)
        {
            var part = new ByteArrayContent(bytes);
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(part, "files", name);
        }

        return _http.PostAsync("/api/documents/upload" + (replace ? "?replace=true" : ""), form);
    }

    private async Task<JsonElement> Search(string query) =>
        await (await _http.PostAsJsonAsync("/api/search", new { query, mode = "Keyword", topK = 1 })).Content.ReadFromJsonAsync<JsonElement>();

    [Test]
    public async Task Pdf_word_and_markdown_upload_together_and_are_searchable()
    {
        var response = await Upload(
            ("contract.pdf", SampleFiles.Pdf("Supply contract", ["Payment is due within 30 days."], ["Termination needs 90 days notice."])),
            ("policy.docx", SampleFiles.Docx("Expense handbook")),
            ("notes.md", "# Notes\n\nThe kickoff is on Monday."u8.ToArray()));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var results = await response.Content.ReadFromJsonAsync<JsonElement>();
        results.EnumerateArray().Select(r => r.GetProperty("documentId").GetString()).ShouldBe(["contract.pdf", "policy.docx", "notes.md"]);
        results.EnumerateArray().ShouldAllBe(r => r.GetProperty("chunks").GetInt32() > 0);

        var termination = (await Search("termination notice"))[0];
        termination.GetProperty("documentId").GetString().ShouldBe("contract.pdf");
        termination.GetProperty("text").GetString()!.ShouldContain("Page 2");

        var hotel = (await Search("breakfast included"))[0];
        hotel.GetProperty("documentId").GetString().ShouldBe("policy.docx");
        hotel.GetProperty("text").GetString()!.ShouldContain("Travel policy › Hotels");
    }

    [Test]
    public async Task Pages_without_text_are_reported_instead_of_silently_dropped()
    {
        // The 1x1 test image is below OcrMinImageSize, so these pages cannot be read even with OCR on.
        var response = await Upload(("workpack.pdf", SampleFiles.PdfWithScannedPages("Job 1804 cover page", scannedPages: 2)));
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var result = (await response.Content.ReadFromJsonAsync<JsonElement>())[0];
        result.GetProperty("pages").GetInt32().ShouldBe(3);
        result.GetProperty("warnings")[0].GetString()!.ShouldStartWith("Pages 2-3 have no readable text");
    }

    [Test]
    public async Task Unsupported_type_is_rejected_before_anything_is_stored()
    {
        var response = await Upload(("ok.md", "# Fine"u8.ToArray()), ("setup.exe", [1, 2, 3]));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).ShouldContain("Unsupported file type: setup.exe");
        (await _http.GetFromJsonAsync<string[]>("/api/documents"))!.ShouldNotContain("ok.md");
    }

    [Test]
    public async Task Existing_name_is_refused_unless_replace_is_set()
    {
        (await Upload(("lease.md", "Original zebra clause."u8.ToArray()))).EnsureSuccessStatusCode();

        var clash = await Upload(("lease.md", "Different walrus clause."u8.ToArray()), ("other-lease.md", "Other."u8.ToArray()));
        clash.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await clash.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("existing")[0].GetString().ShouldBe("lease.md");
        (await Search("zebra"))[0].GetProperty("documentId").GetString().ShouldBe("lease.md");
        (await _http.GetFromJsonAsync<string[]>("/api/documents"))!.ShouldNotContain("other-lease.md");

        (await Upload(true, ("lease.md", "Different walrus clause."u8.ToArray()))).EnsureSuccessStatusCode();
        (await Search("walrus"))[0].GetProperty("documentId").GetString().ShouldBe("lease.md");
        (await Search("zebra")).GetArrayLength().ShouldBe(0);
    }

    [Test]
    public async Task Two_files_with_the_same_name_are_refused_even_with_replace()
    {
        var response = await Upload(true, ("twin.md", "One."u8.ToArray()), ("twin.md", "Two."u8.ToArray()));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await _http.GetFromJsonAsync<string[]>("/api/documents"))!.ShouldNotContain("twin.md");
    }

    [Test]
    public async Task Scanned_or_corrupt_files_return_a_readable_error()
    {
        var scanned = await Upload(("scan.pdf", SampleFiles.Pdf("Scan", [])));
        scanned.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await scanned.Content.ReadAsStringAsync()).ShouldContain("OCR");

        var corrupt = await Upload(("broken.docx", "not a zip"u8.ToArray()));
        corrupt.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await corrupt.Content.ReadAsStringAsync()).ShouldContain("Could not read 'broken.docx'");
    }
}
