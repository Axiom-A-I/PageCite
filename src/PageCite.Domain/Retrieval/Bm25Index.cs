namespace PageCite.Domain.Retrieval;

/// <summary>In-memory Okapi BM25 index. Not thread-safe; callers lock.</summary>
public sealed class Bm25Index
{
    private readonly double _k1;
    private readonly double _b;
    private readonly Dictionary<string, Dictionary<string, int>> _termFreqs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _docLengths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _docFreqs = new(StringComparer.Ordinal);
    private long _totalLength;

    /// <summary>Creates an index with the usual BM25 parameters.</summary>
    public Bm25Index(double k1 = 1.2, double b = 0.75)
    {
        _k1 = k1;
        _b = b;
    }

    /// <summary>Number of indexed entries.</summary>
    public int Count => _docLengths.Count;

    /// <summary>Adds or replaces an entry.</summary>
    public void Upsert(string id, string text)
    {
        Remove(id);

        var terms = TextTokenizer.Tokenize(text);
        var tf = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var term in terms)
        {
            tf[term] = tf.GetValueOrDefault(term) + 1;
        }

        foreach (var term in tf.Keys)
        {
            _docFreqs[term] = _docFreqs.GetValueOrDefault(term) + 1;
        }

        _termFreqs[id] = tf;
        _docLengths[id] = terms.Count;
        _totalLength += terms.Count;
    }

    /// <summary>Removes an entry if present.</summary>
    public void Remove(string id)
    {
        if (!_termFreqs.Remove(id, out var tf))
        {
            return;
        }

        foreach (var term in tf.Keys)
        {
            var df = _docFreqs[term] - 1;
            if (df == 0)
            {
                _docFreqs.Remove(term);
            }
            else
            {
                _docFreqs[term] = df;
            }
        }

        _totalLength -= _docLengths[id];
        _docLengths.Remove(id);
    }

    /// <summary>Scores entries against the query. Only entries with a positive score are returned.</summary>
    public IEnumerable<(string Id, double Score)> Score(string query, Func<string, bool>? include = null)
    {
        var queryTerms = TextTokenizer.Tokenize(query).Distinct(StringComparer.Ordinal).ToList();
        if (queryTerms.Count == 0 || Count == 0)
        {
            yield break;
        }

        var avgLength = (double)_totalLength / Count;
        var idf = queryTerms.ToDictionary(
            t => t,
            t =>
            {
                var df = _docFreqs.GetValueOrDefault(t);
                return Math.Log(1 + ((Count - df + 0.5) / (df + 0.5)));
            },
            StringComparer.Ordinal);

        foreach (var (id, tf) in _termFreqs)
        {
            if (include is not null && !include(id))
            {
                continue;
            }

            double score = 0;
            var length = _docLengths[id];
            foreach (var term in queryTerms)
            {
                if (!tf.TryGetValue(term, out var freq))
                {
                    continue;
                }

                score += idf[term] * (freq * (_k1 + 1)) / (freq + (_k1 * (1 - _b + (_b * length / avgLength))));
            }

            if (score > 0)
            {
                yield return (id, score);
            }
        }
    }
}
