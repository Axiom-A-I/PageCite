using PageCite.Application;
using PageCite.Application.Services;
using PageCite.Domain;
using PageCite.Infrastructure;
using PageCite.UnitTests.Fakes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace PageCite.UnitTests.Application;

public class PipelineTests
{
    private static readonly RagDocument[] Corpus =
    [
        new("pg", "PostgreSQL with pgvector stores embeddings. Create an HNSW index for fast approximate nearest neighbour search.", "Postgres guide"),
        new("qd", "Qdrant is a vector database. Collections hold dense and sparse vectors and support server side fusion.", "Qdrant guide"),
        new("pasta", "Boil water, add salt, cook the pasta for nine minutes and drain.", "Recipes", Metadata: new Dictionary<string, string> { ["topic"] = "food" }),
    ];

    private static ServiceProvider Build(ScriptedChatClient chat, Action<RagOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IChatClient>(chat);
        services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(new HashingEmbedder());
        services.AddPageCite(o =>
        {
            o.ChunkSize = 64;
            o.ChunkOverlap = 8;
            configure?.Invoke(o);
        }).UseInMemoryStore();
        return services.BuildServiceProvider();
    }

    private static async Task Ingest(ServiceProvider sp)
    {
        foreach (var doc in Corpus)
        {
            await sp.GetRequiredService<IngestionService>().IngestAsync(doc);
        }
    }

    [TestCase(SearchMode.Dense)]
    [TestCase(SearchMode.Keyword)]
    [TestCase(SearchMode.Hybrid)]
    public async Task Search_finds_the_relevant_document_in_every_mode(SearchMode mode)
    {
        using var sp = Build(new ScriptedChatClient(_ => ""));
        await Ingest(sp);

        var hits = await sp.GetRequiredService<SearchService>().SearchAsync(new RagQuery { Text = "pgvector HNSW index", Mode = mode, TopK = 2 });

        hits[0].Chunk.DocumentId.ShouldBe("pg");
    }

    [Test]
    public async Task Ingest_removes_nul_characters_and_expands_ligatures()
    {
        using var sp = Build(new ScriptedChatClient(_ => ""));
        await sp.GetRequiredService<IngestionService>().IngestAsync(new RagDocument("wp", "Iden\0tifica\0on: oil \uFB01lter re\uFB01lled, \uFB02ushed.", "Work \uFB01le"));

        var hits = await sp.GetRequiredService<SearchService>().SearchAsync(new RagQuery { Text = "filter refilled flushed", Mode = SearchMode.Keyword });

        hits.ShouldNotBeEmpty();
        hits[0].Chunk.Text.ShouldNotContain("\0");
        hits[0].Chunk.Text.ShouldContain("oil filter refilled, flushed.");
        hits[0].Chunk.Title.ShouldBe("Work file");
    }

    [Test]
    public async Task Metadata_filter_limits_results()
    {
        using var sp = Build(new ScriptedChatClient(_ => ""));
        await Ingest(sp);

        var hits = await sp.GetRequiredService<SearchService>().SearchAsync(new RagQuery
        {
            Text = "vector database",
            Filter = new Dictionary<string, string> { ["topic"] = "food" },
        });

        hits.ShouldAllBe(h => h.Chunk.DocumentId == "pasta");
    }

    [Test]
    public async Task Reingesting_replaces_chunks_and_delete_removes_them()
    {
        using var sp = Build(new ScriptedChatClient(_ => ""));
        var ingest = sp.GetRequiredService<IngestionService>();
        var search = sp.GetRequiredService<SearchService>();
        await Ingest(sp);

        await ingest.IngestAsync(new RagDocument("pg", "Totally new content about kubernetes operators."));
        (await search.SearchAsync(new RagQuery { Text = "HNSW", Mode = SearchMode.Keyword })).ShouldBeEmpty();

        await ingest.DeleteAsync("pg");
        (await ingest.ListAsync()).ShouldBe(["pasta", "qd"]);
    }

    [Test]
    public async Task Ask_returns_answer_with_only_the_cited_sources()
    {
        var chat = new ScriptedChatClient(_ => "Use an HNSW index [1].");
        using var sp = Build(chat);
        await Ingest(sp);

        var answer = await sp.GetRequiredService<AnswerService>().AskAsync(new RagQuery { Text = "How do I speed up pgvector?", TopK = 3 });

        answer.Answer.ShouldBe("Use an HNSW index [1].");
        answer.Citations.Count.ShouldBe(1);
        answer.Citations[0].DocumentId.ShouldBe(answer.Hits[0].Chunk.DocumentId);
        answer.Hits.Count.ShouldBe(3);

        var prompt = chat.Calls.Single()[1].Text;
        prompt.ShouldContain("<source id=\"1\"");
        prompt.ShouldContain("Question: How do I speed up pgvector?");
    }

    [Test]
    public async Task Ask_without_hits_does_not_call_the_model()
    {
        var chat = new ScriptedChatClient(_ => "should not be used");
        using var sp = Build(chat, o => o.Mode = SearchMode.Keyword);

        var answer = await sp.GetRequiredService<AnswerService>().AskAsync("anything");

        answer.Answer.ShouldBe(Prompts.NoContextAnswer);
        chat.Calls.ShouldBeEmpty();
    }

    [Test]
    public async Task Streaming_returns_sources_first_then_text()
    {
        using var sp = Build(new ScriptedChatClient(_ => "Qdrant fuses results [1]."));
        await Ingest(sp);

        var stream = await sp.GetRequiredService<AnswerService>().AskStreamingAsync("qdrant fusion");
        stream.Sources.ShouldNotBeEmpty();

        var text = string.Concat(await stream.Text.ToListAsync());
        text.Trim().ShouldBe("Qdrant fuses results [1].");
    }

    [Test]
    public async Task Contextualizer_adds_context_that_becomes_searchable()
    {
        var chat = new ScriptedChatClient(_ => "From the ACME annual report.");
        using var sp = Build(chat, o => o.Contextualize = true);

        var result = await sp.GetRequiredService<IngestionService>().IngestAsync(new RagDocument("r", "Revenue grew three percent."));

        result.Contextualized.ShouldBeTrue();
        chat.Calls.Count.ShouldBe(result.Chunks);
        chat.Calls[0][0].Text.ShouldContain("<document>");

        var hits = await sp.GetRequiredService<SearchService>().SearchAsync(new RagQuery { Text = "ACME", Mode = SearchMode.Keyword });
        hits.Single().Chunk.Context.ShouldBe("From the ACME annual report.");
    }

    [Test]
    public async Task Contextualizer_shows_the_part_of_a_long_document_around_each_chunk()
    {
        var chat = new ScriptedChatClient(_ => "ctx");
        using var sp = Build(chat, o => (o.Contextualize, o.ChunkSize, o.ChunkOverlap) = (true, 400, 60));
        var content = "ACME annual report.\n\n" + string.Join("\n\n", Enumerable.Range(0, 3000).Select(i => $"Paragraph number {i} describes item {i * 7}."));
        content.Length.ShouldBeGreaterThan(LlmContextualizer.MaxDocumentChars * 2);

        await sp.GetRequiredService<IngestionService>().IngestAsync(new RagDocument("long", content));

        foreach (var call in chat.Calls)
        {
            var document = call[0].Text;
            document.ShouldContain("ACME annual report.");
            document.Length.ShouldBeLessThan(LlmContextualizer.MaxDocumentChars + 100);

            var lines = call[1].Text.Split('\n').Where(l => l.StartsWith("Paragraph number", StringComparison.Ordinal) && l.EndsWith('.')).ToList();
            lines.ShouldNotBeEmpty();
            lines.ShouldAllBe(l => document.Contains(l));
        }

        // Chunks share a few excerpts, so prompt caching still helps.
        chat.Calls.Select(c => c[0].Text).Distinct().Count().ShouldBeLessThan(10);
    }

    [Test]
    public async Task Search_rejects_a_non_positive_top_k()
    {
        using var sp = Build(new ScriptedChatClient(_ => ""));
        await Should.ThrowAsync<ArgumentOutOfRangeException>(() => sp.GetRequiredService<SearchService>().SearchAsync(new RagQuery { Text = "x", TopK = 0 }));
    }

    [Test]
    public async Task Reranker_reorders_candidates_by_model_reply()
    {
        var chat = new ScriptedChatClient(m => m[1].Text.Contains("[3]") ? "[3, 1]" : "[1]");
        using var sp = Build(chat, o => o.Rerank = true);
        await Ingest(sp);

        var hits = await sp.GetRequiredService<SearchService>().SearchAsync(new RagQuery { Text = "vector index pasta", TopK = 2 });

        hits.Count.ShouldBeLessThanOrEqualTo(2);
        chat.Calls.Count.ShouldBe(1);
        hits[0].Score.ShouldBe(1.0);
    }

    [Test]
    public void Cited_sources_parse_grouped_markers()
    {
        var sources = Enumerable.Range(1, 4).Select(n => new Citation(n, $"c{n}", "d", null, null, "")).ToList();

        AnswerService.CitedSources("A [1]. B [2, 4]. C [9].", sources).Select(c => c.Number).ShouldBe([1, 2, 4]);
    }

    [Test]
    public void Reranker_order_parser_ignores_out_of_range_and_duplicates()
    {
        LlmReranker.ParseOrder("Ranking: [2, 2, 7, 1]", 3).ShouldBe([1, 0]);
    }
}
