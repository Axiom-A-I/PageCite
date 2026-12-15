using PageCite.Application;
using PageCite.Application.Abstractions;
using PageCite.Infrastructure.Loading;
using PageCite.Infrastructure.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PageCite.Infrastructure;

/// <summary>Registers built-in infrastructure.</summary>
public static class DependencyInjection
{
    /// <summary>Uses the in-memory vector store (data is lost on restart).</summary>
    public static PageCiteBuilder UseInMemoryStore(this PageCiteBuilder builder) =>
        builder.UseVectorStore<InMemoryVectorStore>();

    /// <summary>Registers text, markdown and HTML file loaders plus <see cref="CompositeDocumentLoader"/>.</summary>
    public static PageCiteBuilder AddFileLoaders(this PageCiteBuilder builder)
    {
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IDocumentLoader, TextFileLoader>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IDocumentLoader, HtmlFileLoader>());
        builder.Services.TryAddSingleton<CompositeDocumentLoader>();
        return builder;
    }
}
