// PageCite quick start: index a folder into SQLite, then answer questions with citations.
//
//   OpenAI (default):  export OPENAI_API_KEY=sk-...
//                      dotnet run --project samples/QuickStart -- docs
//   Ollama:            export OPENAI_BASE_URL=http://localhost:11434/v1 CHAT_MODEL=llama3.2 EMBEDDING_MODEL=nomic-embed-text
//
// Usage: QuickStart <folder-or-file> [question]
using PageCite.Application;
using PageCite.Application.Services;
using PageCite.Domain;
using PageCite.Infrastructure;
using PageCite.Infrastructure.Documents;
using PageCite.Infrastructure.Loading;
using PageCite.Infrastructure.OpenAI;
using PageCite.Infrastructure.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var path = args.ElementAtOrDefault(0) ?? "docs";
string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

var services = new ServiceCollection().AddLogging(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning));
services.AddPageCite(o => o.Mode = SearchMode.Hybrid)
    .AddDocumentLoaders() // text, markdown, HTML, PDF and Word
    .UseSqlite("quickstart.db")
    .UseOpenAICompatible(o =>
    {
        o.BaseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL"); // empty: api.openai.com
        o.ApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        o.ChatModel = Env("CHAT_MODEL", "gpt-4.1-mini");
        o.EmbeddingModel = Env("EMBEDDING_MODEL", "text-embedding-3-small");
    });

await using var sp = services.BuildServiceProvider();

var ingest = sp.GetRequiredService<IngestionService>();
var results = await ingest.IngestManyAsync(sp.GetRequiredService<CompositeDocumentLoader>().LoadAsync(path));
Console.WriteLine($"Indexed {results.Count} documents, {results.Sum(r => r.Chunks)} chunks.\n");

var answers = sp.GetRequiredService<AnswerService>();
foreach (var question in args.Length > 1 ? args.Skip(1) : Questions())
{
    var stream = await answers.AskStreamingAsync(question);
    Console.ForegroundColor = ConsoleColor.Cyan;
    Console.WriteLine($"Q: {question}");
    Console.ResetColor();
    await foreach (var token in stream.Text)
    {
        Console.Write(token);
    }

    Console.WriteLine();
    foreach (var s in stream.Sources)
    {
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine($"  [{s.Number}] {s.Title ?? s.DocumentId} ({s.Source})");
        Console.ResetColor();
    }

    Console.WriteLine();
}

static IEnumerable<string> Questions()
{
    while (true)
    {
        Console.Write("Ask (empty to quit): ");
        var line = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(line))
        {
            yield break;
        }

        yield return line;
    }
}
