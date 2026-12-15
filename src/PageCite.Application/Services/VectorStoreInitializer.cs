using PageCite.Application.Abstractions;
using Microsoft.Extensions.AI;

namespace PageCite.Application.Services;

/// <summary>Calls <see cref="IVectorStore.EnsureCreatedAsync"/> once, with the embedding dimensions.</summary>
public sealed class VectorStoreInitializer(IVectorStore store, IEmbeddingGenerator<string, Embedding<float>> embedder) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _ready;

    /// <summary>Ensures the store exists. Pass known dimensions to skip the probe embedding.</summary>
    public async Task EnsureAsync(int? dimensions = null, CancellationToken cancellationToken = default)
    {
        if (_ready)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ready)
            {
                return;
            }

            var dims = dimensions ?? (await embedder.GenerateVectorAsync("dimension probe", cancellationToken: cancellationToken).ConfigureAwait(false)).Length;
            await store.EnsureCreatedAsync(dims, cancellationToken).ConfigureAwait(false);
            _ready = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();
}
