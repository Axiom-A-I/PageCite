using System.ClientModel;
using PageCite.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenAI;

namespace PageCite.Infrastructure.OpenAI;

/// <summary>Settings for an OpenAI-compatible endpoint. Bind from <c>PageCite:OpenAI</c>.</summary>
public sealed class OpenAICompatibleOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "PageCite:OpenAI";

    /// <summary>
    /// API base URL. Leave empty for api.openai.com. Examples:
    /// <c>http://localhost:11434/v1</c> (Ollama), <c>http://localhost:1234/v1</c> (LM Studio),
    /// <c>https://api.groq.com/openai/v1</c>, <c>https://openrouter.ai/api/v1</c>.
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>API key. Local servers usually accept any value.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Chat model, e.g. <c>gpt-4.1-mini</c> or <c>llama3.2</c>.</summary>
    public string ChatModel { get; set; } = "gpt-4.1-mini";

    /// <summary>Embedding model, e.g. <c>text-embedding-3-small</c> or <c>nomic-embed-text</c>.</summary>
    public string EmbeddingModel { get; set; } = "text-embedding-3-small";

    /// <summary>Separate base URL for embeddings, when chat and embeddings come from different servers.</summary>
    public string? EmbeddingBaseUrl { get; set; }

    /// <summary>API key for <see cref="EmbeddingBaseUrl"/>. Defaults to <see cref="ApiKey"/>.</summary>
    public string? EmbeddingApiKey { get; set; }
}

/// <summary>Registers chat and embedding clients for any OpenAI-compatible API.</summary>
public static class DependencyInjection
{
    /// <summary>Uses an OpenAI-compatible API for chat and embeddings.</summary>
    public static PageCiteBuilder UseOpenAICompatible(this PageCiteBuilder builder, Action<OpenAICompatibleOptions> configure)
    {
        var options = new OpenAICompatibleOptions();
        configure(options);
        return builder.UseOpenAICompatible(options);
    }

    /// <summary>Uses an OpenAI-compatible API configured in the <c>PageCite:OpenAI</c> section.</summary>
    public static PageCiteBuilder UseOpenAICompatible(this PageCiteBuilder builder, IConfiguration configuration)
    {
        var options = configuration.GetSection(OpenAICompatibleOptions.SectionName).Get<OpenAICompatibleOptions>() ?? new OpenAICompatibleOptions();
        return builder.UseOpenAICompatible(options);
    }

    /// <summary>Uses an OpenAI-compatible API for chat and embeddings.</summary>
    public static PageCiteBuilder UseOpenAICompatible(this PageCiteBuilder builder, OpenAICompatibleOptions options)
    {
        var chatClient = CreateClient(options.BaseUrl, options.ApiKey);
        var embeddingClient = options.EmbeddingBaseUrl is null
            ? chatClient
            : CreateClient(options.EmbeddingBaseUrl, options.EmbeddingApiKey ?? options.ApiKey);

        builder.Services.TryAddSingleton<IChatClient>(_ =>
            chatClient.GetChatClient(options.ChatModel).AsIChatClient());
        builder.Services.TryAddSingleton<IEmbeddingGenerator<string, Embedding<float>>>(_ =>
            embeddingClient.GetEmbeddingClient(options.EmbeddingModel).AsIEmbeddingGenerator());
        return builder;
    }

    private static OpenAIClient CreateClient(string? baseUrl, string? apiKey)
    {
        var clientOptions = new OpenAIClientOptions();
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            clientOptions.Endpoint = new Uri(baseUrl);
        }

        // Local servers ignore the key, but the SDK requires a non-empty one.
        var key = string.IsNullOrWhiteSpace(apiKey) ? "not-needed" : apiKey;
        return new OpenAIClient(new ApiKeyCredential(key), clientOptions);
    }
}
