using PageCite.Application;
using PageCite.Infrastructure;
using PageCite.Infrastructure.Documents;
using PageCite.Infrastructure.OpenAI;
using PageCite.Infrastructure.Postgres;
using PageCite.Infrastructure.Qdrant;
using PageCite.Infrastructure.Sqlite;

namespace PageCite.Web;

/// <summary>Composition root: picks the vector store and model provider from configuration.</summary>
public static class Composition
{
    /// <summary>
    /// Registers PageCite with the store named in <c>PageCite:Store</c>. <c>Auto</c> (the default) uses
    /// Postgres when <c>DATABASE_URL</c> is set, and SQLite otherwise. For Postgres, <c>DATABASE_URL</c>
    /// takes precedence over <c>PageCite:ConnectionStrings:Postgres</c>.
    /// </summary>
    public static PageCiteBuilder AddPageCiteFromConfiguration(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(RagOptions.SectionName);
        var builder = services.AddPageCite(configuration).AddDocumentLoaders(o => configuration.GetSection(DocumentLoaderOptions.SectionName).Bind(o));

        // DATABASE_URL is the convention used by Neon (`neon deploy` writes it to .env.local) and most hosts.
        var databaseUrl = configuration["DATABASE_URL"];
        var store = section["Store"] ?? "Auto";
        if (store.Equals("Auto", StringComparison.OrdinalIgnoreCase))
        {
            store = string.IsNullOrWhiteSpace(databaseUrl) ? "Sqlite" : "Postgres";
        }

        string Conn(string name) =>
            (name == "Postgres" && !string.IsNullOrWhiteSpace(databaseUrl) ? databaseUrl : null)
            ?? section[$"ConnectionStrings:{name}"]
            ?? configuration.GetConnectionString(name)
            ?? throw new InvalidOperationException($"Missing PageCite:ConnectionStrings:{name}.");

        switch (store.ToLowerInvariant())
        {
            case "inmemory":
                builder.UseInMemoryStore();
                break;
            case "sqlite":
                builder.UseSqlite(Conn("Sqlite"));
                break;
            case "postgres":
                builder.UsePostgres(Conn("Postgres"));
                break;
            case "qdrant":
                var uri = new Uri(Conn("Qdrant"));
                builder.UseQdrant(uri.Host, uri.Port, uri.Scheme == Uri.UriSchemeHttps, section["QdrantApiKey"]);
                break;
            default:
                throw new InvalidOperationException($"Unknown PageCite:Store '{store}'. Use InMemory, Sqlite, Postgres or Qdrant.");
        }

        return builder.UseOpenAICompatible(OpenAIOptions(configuration));
    }

    /// <summary>
    /// Reads <c>PageCite:OpenAI</c>. When no key is configured, the conventional <c>OPENAI_API_KEY</c>
    /// variable (environment or <c>.env.local</c>) is used for chat, and for embeddings unless they have their own key.
    /// </summary>
    public static OpenAICompatibleOptions OpenAIOptions(IConfiguration configuration)
    {
        var options = configuration.GetSection(OpenAICompatibleOptions.SectionName).Get<OpenAICompatibleOptions>() ?? new();
        if (string.IsNullOrWhiteSpace(options.ApiKey) && configuration["OPENAI_API_KEY"] is { Length: > 0 } key)
        {
            options.ApiKey = key;
        }

        return options;
    }
}
