using PageCite.Application.Abstractions;
using PageCite.Application.Chunking;
using PageCite.Application.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PageCite.Application;

/// <summary>Fluent builder returned by <see cref="DependencyInjection.AddPageCite(IServiceCollection, Action{RagOptions}?)"/>.</summary>
/// <param name="Services">The service collection.</param>
public sealed record PageCiteBuilder(IServiceCollection Services)
{
    /// <summary>Uses a custom vector store.</summary>
    public PageCiteBuilder UseVectorStore<TStore>()
        where TStore : class, IVectorStore
    {
        Services.Replace(ServiceDescriptor.Singleton<IVectorStore, TStore>());
        return this;
    }

    /// <summary>Uses a vector store instance or factory.</summary>
    public PageCiteBuilder UseVectorStore(Func<IServiceProvider, IVectorStore> factory)
    {
        Services.Replace(ServiceDescriptor.Singleton(factory));
        return this;
    }

    /// <summary>Uses a custom chunker.</summary>
    public PageCiteBuilder UseChunker<TChunker>()
        where TChunker : class, IChunker
    {
        Services.Replace(ServiceDescriptor.Singleton<IChunker, TChunker>());
        return this;
    }

    /// <summary>Uses a custom reranker. Reranking still has to be turned on in <see cref="RagOptions.Rerank"/>.</summary>
    public PageCiteBuilder UseReranker<TReranker>()
        where TReranker : class, IReranker
    {
        Services.Replace(ServiceDescriptor.Singleton<IReranker, TReranker>());
        return this;
    }

    /// <summary>Uses a custom contextualizer. Contextualizing still has to be turned on in <see cref="RagOptions.Contextualize"/>.</summary>
    public PageCiteBuilder UseContextualizer<TContextualizer>()
        where TContextualizer : class, IContextualizer
    {
        Services.Replace(ServiceDescriptor.Singleton<IContextualizer, TContextualizer>());
        return this;
    }
}

/// <summary>Registers the application layer.</summary>
public static class DependencyInjection
{
    /// <summary>
    /// Registers PageCite use cases. You must also register an <see cref="Microsoft.Extensions.AI.IChatClient"/>,
    /// an <c>IEmbeddingGenerator&lt;string, Embedding&lt;float&gt;&gt;</c> and an <see cref="IVectorStore"/>
    /// (e.g. via an Infrastructure package).
    /// </summary>
    public static PageCiteBuilder AddPageCite(this IServiceCollection services, Action<RagOptions>? configure = null)
    {
        var options = services.AddOptions<RagOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        options.Validate(o => o.TopK > 0 && o.CandidateK > 0 && o.ChunkSize > o.ChunkOverlap, "PageCite: TopK and CandidateK must be > 0 and ChunkSize > ChunkOverlap.");

        services.TryAddSingleton<IChunker, AutoChunker>();
        services.TryAddSingleton<IReranker, LlmReranker>();
        services.TryAddSingleton<IContextualizer, LlmContextualizer>();
        services.TryAddSingleton<VectorStoreInitializer>();
        services.TryAddSingleton<IngestionService>();
        services.TryAddSingleton<SearchService>();
        services.TryAddSingleton<AnswerService>();

        return new PageCiteBuilder(services);
    }

    /// <summary>Registers PageCite use cases with options bound from <c>PageCite</c> in configuration.</summary>
    public static PageCiteBuilder AddPageCite(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RagOptions>().Bind(configuration.GetSection(RagOptions.SectionName));
        return services.AddPageCite();
    }
}
