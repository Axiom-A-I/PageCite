using System.Text;

namespace PageCite.Domain.Retrieval;

/// <summary>Lowercasing word tokenizer with English stop words, used for BM25.</summary>
public static class TextTokenizer
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "but", "by", "for", "from", "has", "have", "how",
        "i", "if", "in", "into", "is", "it", "its", "of", "on", "or", "our", "so", "such", "that",
        "the", "their", "then", "there", "these", "they", "this", "to", "was", "we", "what", "when",
        "where", "which", "who", "why", "will", "with", "you", "your", "do", "does", "can",
    };

    /// <summary>Splits text into lowercase alphanumeric terms, dropping stop words.</summary>
    /// <remarks>
    /// Single characters are kept, so "C#", "R" and "Section 5" stay searchable. The letter after an
    /// apostrophe ("it's", "don't") is dropped.
    /// </remarks>
    public static List<string> Tokenize(string text)
    {
        var terms = new List<string>();
        var current = new StringBuilder();
        var afterApostrophe = false;

        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(char.ToLowerInvariant(c));
            }
            else
            {
                Flush();
                afterApostrophe = c is '\'' or '\u2019';
            }
        }

        Flush();
        return terms;

        void Flush()
        {
            if (current.Length > 1 || (current.Length == 1 && !afterApostrophe))
            {
                var term = current.ToString();
                if (!StopWords.Contains(term))
                {
                    terms.Add(term);
                }
            }

            current.Clear();
        }
    }

    /// <summary>Approximate token count (1 token ≈ 4 characters).</summary>
    public static int EstimateTokens(string text) => (text.Length + 3) / 4;
}
