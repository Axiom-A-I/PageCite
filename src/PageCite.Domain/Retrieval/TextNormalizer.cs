using System.Text;

namespace PageCite.Domain.Retrieval;

/// <summary>Cleans text before it is chunked, embedded and stored.</summary>
public static class TextNormalizer
{
    /// <summary>
    /// Applies Unicode NFKC normalization, which turns typographic ligatures such as <c>ﬁ</c> and <c>ﬂ</c>
    /// into plain letters so keyword search matches them, and removes control characters other than
    /// line breaks and tabs. PDF text often contains NUL characters, which Postgres cannot store.
    /// </summary>
    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        var normalized = text.IsNormalized(NormalizationForm.FormKC) ? text : text.Normalize(NormalizationForm.FormKC);
        if (!normalized.Any(IsUnwantedControl))
        {
            return normalized;
        }

        var sb = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            if (!IsUnwantedControl(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static bool IsUnwantedControl(char c) => char.IsControl(c) && c is not ('\n' or '\r' or '\t');
}
