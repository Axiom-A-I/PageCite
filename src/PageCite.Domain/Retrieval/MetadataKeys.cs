namespace PageCite.Domain.Retrieval;

/// <summary>Validates metadata keys used in filters, so stores can safely use them in paths and field names.</summary>
public static class MetadataKeys
{
    /// <summary>Returns the key if it only contains letters, digits, <c>_</c>, <c>-</c> or <c>.</c>; throws otherwise.</summary>
    public static string Validate(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 64 || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
        {
            throw new ArgumentException($"Invalid metadata key '{key}'. Use 1-64 ASCII letters, digits, '_', '-' or '.'.", nameof(key));
        }

        return key;
    }
}
