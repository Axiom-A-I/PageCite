using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PageCite.UnitTests.Fakes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Client;

namespace PageCite.Web.Tests;

public class ApiTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    [OneTimeSetUp]
    public async Task Start()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("PageCite:Store", "InMemory");
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IChatClient>();
                s.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                s.AddSingleton<IChatClient>(new ScriptedChatClient(_ => "Use an HNSW index [1]."));
                s.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new HashingEmbedder());
            });
        });
        _http = _factory.CreateClient();

        (await _http.PostAsJsonAsync("/api/documents", new { id = "pg", content = "pgvector supports HNSW indexes for fast search.", title = "Postgres" })).EnsureSuccessStatusCode();
        (await _http.PostAsJsonAsync("/api/documents", new { id = "food", content = "Boil the pasta for nine minutes.", title = "Pasta" })).EnsureSuccessStatusCode();
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        _http.Dispose();
        await _factory.DisposeAsync();
    }

    [Test]
    public async Task Lists_documents()
    {
        (await _http.GetFromJsonAsync<string[]>("/api/documents")).ShouldBe(["food", "pg"]);
    }

    [Test]
    public async Task Rejects_empty_documents()
    {
        var response = await _http.PostAsJsonAsync("/api/documents", new { id = "", content = "" });
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Bad_queries_return_400_with_the_field([Values("search", "ask", "ask/stream")] string endpoint)
    {
        var cases = new (string Json, string Field)[]
        {
            ("""{"query":" "}""", "query"),
            ("{}", "query"),
            ("""{"query":"x","topK":0}""", "topK"),
            ("""{"query":"x","topK":101}""", "topK"),
            ("""{"query":"x","filter":{"bad key!":"v"}}""", "filter"),
        };
        foreach (var (json, field) in cases)
        {
            var response = await _http.PostAsync($"/api/{endpoint}", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, json);
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue(json);
        }
    }

    [Test]
    public async Task Deleting_from_a_new_database_succeeds()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pagecite-{Guid.NewGuid():N}.db");
        try
        {
            await using var factory = _factory.WithWebHostBuilder(b =>
            {
                b.UseSetting("PageCite:Store", "Sqlite");
                b.UseSetting("PageCite:ConnectionStrings:Sqlite", $"Data Source={path};Pooling=False");
            });
            using var http = factory.CreateClient();

            (await http.DeleteAsync("/api/documents/missing")).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task Search_accepts_mode_as_string()
    {
        var hits = await (await _http.PostAsJsonAsync("/api/search", new { query = "HNSW", mode = "Keyword" })).Content.ReadFromJsonAsync<JsonElement>();
        hits[0].GetProperty("documentId").GetString().ShouldBe("pg");
    }

    [Test]
    public async Task Ask_returns_answer_and_citations()
    {
        var body = await (await _http.PostAsJsonAsync("/api/ask", new { query = "how to index pgvector?" })).Content.ReadFromJsonAsync<JsonElement>();

        body.GetProperty("answer").GetString().ShouldBe("Use an HNSW index [1].");
        body.GetProperty("citations").GetArrayLength().ShouldBe(1);
    }

    [Test]
    public async Task Ask_stream_emits_sources_tokens_and_done()
    {
        var response = await _http.PostAsJsonAsync("/api/ask/stream", new { query = "pgvector index" });
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/event-stream");

        var text = await response.Content.ReadAsStringAsync();
        text.ShouldStartWith("event: sources\n");
        text.ShouldContain("event: token\n");
        text.TrimEnd().ShouldEndWith("event: done\ndata: {}");
    }

    [Test]
    public async Task Mcp_endpoint_exposes_tools_that_work()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(_http.BaseAddress!, "/mcp") }, _http, ownsHttpClient: false);
        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        tools.Select(t => t.Name).Order().ShouldBe(["ask", "delete_document", "ingest_document", "list_documents", "search"]);

        var result = await client.CallToolAsync("search", new Dictionary<string, object?> { ["query"] = "pasta", ["mode"] = "Keyword" });
        var text = string.Concat(result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(c => c.Text));
        text.ShouldContain("Pasta");
    }
}
