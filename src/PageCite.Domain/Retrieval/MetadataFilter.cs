namespace PageCite.Domain.Retrieval;

/// <summary>Exact-match metadata filter helper for stores that filter in memory.</summary>
public static class MetadataFilter
{
    /// <summary>True when every filter pair is present on the chunk.</summary>
    public static bool Matches(RagChunk chunk, IReadOnlyDictionary<string, string>? filter) =>
        filter is null || filter.All(kv => chunk.Metadata.TryGetValue(kv.Key, out var v) && v == kv.Value);
}
