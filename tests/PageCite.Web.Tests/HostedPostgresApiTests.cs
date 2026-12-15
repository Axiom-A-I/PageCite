using System.Net.Http.Json;
using System.Text.Json;
using PageCite.UnitTests.Fakes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PageCite.Web.Tests;

/// <summary>
/// End to end through the real web host and the real Postgres wiring (Store=Auto + DATABASE_URL from
/// .env.local), with fake models. Skipped when no DATABASE_URL is available.
/// </summary>
public class HostedPostgresApiTests
{
    private readonly string _table = $"rag_e2e_{Guid.NewGuid():N}"[..30];
    private readonly string _docId = $"e2e-{Guid.NewGuid():N}";
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _http = null!;

    [OneTimeSetUp]
    public void Start()
    {
        // Check before the host starts: without a URL the Postgres store cannot be created.
        var config = new ConfigurationBuilder().AddEnvironmentVariables().AddDotEnvFiles().Build();
        if (string.IsNullOrWhiteSpace(config["DATABASE_URL"]))
        {
            Assert.Ignore("DATABASE_URL not set; skipping hosted Postgres end-to-end tests.");
        }

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("PageCite:Store", "Auto");
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IChatClient>();
                s.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
                s.AddSingleton<IChatClient>(new ScriptedChatClient(_ => "Neon hosts the pgvector index [1]."));
                s.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new HashingEmbedder());

                // Same Postgres wiring the app chose, but on a throwaway table.
                s.RemoveAll<PageCite.Application.Abstractions.IVectorStore>();
                s.AddSingleton<PageCite.Application.Abstractions.IVectorStore>(sp =>
                {
                    var url = sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["DATABASE_URL"];
                    return new PageCite.Infrastructure.Postgres.PostgresVectorStore(url!, new() { Table = _table });
                });
            });
        });

        _http = _factory.CreateClient();
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        if (_http is not null)
        {
            var url = _factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["DATABASE_URL"]!;
            await using var conn = new Npgsql.NpgsqlConnection(PageCite.Infrastructure.Postgres.PostgresConnectionString.Normalize(url));
            await conn.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand($"DROP TABLE IF EXISTS {_table}", conn);
            await cmd.ExecuteNonQueryAsync();
            _http.Dispose();
        }

        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    [Test]
    public async Task Ingest_search_ask_and_delete_round_trip_through_postgres()
    {
        var ingest = await _http.PostAsJsonAsync("/api/documents", new
        {
            id = _docId,
            title = "Neon setup",
            content = "# Neon\n\nThe pgvector extension powers dense search.\n\n## Branching\n\nEvery preview gets its own branch.",
        });
        ingest.EnsureSuccessStatusCode();
        (await ingest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("chunks").GetInt32().ShouldBeGreaterThan(0);

        (await _http.GetFromJsonAsync<string[]>("/api/documents"))!.ShouldContain(_docId);

        var hits = await (await _http.PostAsJsonAsync("/api/search", new { query = "preview branch", mode = "Hybrid" })).Content.ReadFromJsonAsync<JsonElement>();
        hits[0].GetProperty("documentId").GetString().ShouldBe(_docId);
        hits[0].GetProperty("text").GetString()!.ShouldContain("Branching");

        var answer = await (await _http.PostAsJsonAsync("/api/ask", new { query = "What powers dense search?" })).Content.ReadFromJsonAsync<JsonElement>();
        answer.GetProperty("citations")[0].GetProperty("documentId").GetString().ShouldBe(_docId);

        (await _http.DeleteAsync($"/api/documents/{_docId}")).EnsureSuccessStatusCode();
        (await _http.GetFromJsonAsync<string[]>("/api/documents"))!.ShouldNotContain(_docId);
    }
}
