namespace PageCite.Domain.Retrieval;

/// <summary>
/// Reciprocal rank fusion (Cormack et al., 2009): score = Σ weight / (k + rank).
/// Rank-based, so it needs no score normalisation between dense and keyword results.
/// </summary>
public static class ReciprocalRankFusion
{
    /// <summary>Fuses ranked lists into one list of at most <paramref name="topK"/> hits.</summary>
    /// <param name="rankings">Each ranking with its weight. Lists must be ordered best first.</param>
    /// <param name="topK">Max hits to return.</param>
    /// <param name="k">RRF constant.</param>
    public static IReadOnlyList<SearchHit> Fuse(
        IEnumerable<(IReadOnlyList<SearchHit> Hits, double Weight)> rankings,
        int topK,
        int k = 60)
    {
        var scores = new Dictionary<string, (RagChunk Chunk, double Score)>(StringComparer.Ordinal);

        foreach (var (hits, weight) in rankings)
        {
            for (var rank = 0; rank < hits.Count; rank++)
            {
                var chunk = hits[rank].Chunk;
                var add = weight / (k + rank + 1);
                scores[chunk.Id] = scores.TryGetValue(chunk.Id, out var existing)
                    ? (existing.Chunk, existing.Score + add)
                    : (chunk, add);
            }
        }

        return scores.Values
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Chunk.Id, StringComparer.Ordinal)
            .Take(topK)
            .Select(x => new SearchHit(x.Chunk, x.Score))
            .ToList();
    }
}
