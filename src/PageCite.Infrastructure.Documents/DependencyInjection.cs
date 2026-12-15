using PageCite.Application;
using PageCite.Application.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PageCite.Infrastructure.Documents;

/// <summary>Registers the PDF and Word loaders.</summary>
public static class DependencyInjection
{
    /// <summary>
    /// Adds loaders for <c>.pdf</c> and <c>.docx</c>, alongside text, markdown and HTML. Set
    /// <see cref="DocumentLoaderOptions.Ocr"/> to read scanned pages with the registered chat model.
    /// </summary>
    public static PageCiteBuilder AddDocumentLoaders(this PageCiteBuilder builder, Action<DocumentLoaderOptions>? configure = null)
    {
        builder.AddFileLoaders();
        var options = builder.Services.AddOptions<DocumentLoaderOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        builder.Services.TryAddSingleton<IImageTextReader, ChatClientImageTextReader>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IDocumentLoader, PdfDocumentLoader>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IDocumentLoader, WordDocumentLoader>());
        return builder;
    }
}
