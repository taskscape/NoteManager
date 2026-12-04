namespace NoteManager.App.Services;

/// <summary>
/// Keeps literal attachment paths distinct from Obsidian's alias and fragment syntax.
/// </summary>
public static class ObsidianEmbedTarget
{
    /// <summary>
    /// Removes unescaped Obsidian syntax before decoding the literal path once.
    /// This ordering preserves percent-escaped filename characters such as <c>%23</c> and <c>%7C</c>.
    /// </summary>
    public static string GetLiteralPath(string target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var value = GetRawPath(target);
        if (value.Length >= 2 && (value[0], value[^1]) is ('<', '>') or ('"', '"') or ('\'', '\''))
        {
            value = value[1..^1];
        }

        return Uri.UnescapeDataString(value);
    }

    internal static string GetRawPath(string target)
    {
        var syntaxIndex = target.IndexOfAny(['|', '#']);
        if (syntaxIndex >= 0)
        {
            // Only unescaped delimiters introduce markup; encoded delimiters remain part of the filename.
            target = target[..syntaxIndex];
        }

        return target.Trim();
    }

    /// <summary>
    /// Escapes filename characters that Obsidian would otherwise treat as embed syntax.
    /// </summary>
    public static string EscapeLiteralPath(string relativePath)
    {
        var target = relativePath
            .Replace(Path.DirectorySeparatorChar, '/')
            // Escape percent first so a literal percent-encoded-looking filename is decoded only once.
            .Replace("%", "%25", StringComparison.Ordinal)
            .Replace("#", "%23", StringComparison.Ordinal)
            .Replace("|", "%7C", StringComparison.Ordinal)
            .Replace("[", "%5B", StringComparison.Ordinal)
            .Replace("]", "%5D", StringComparison.Ordinal)
            .Replace("'", "%27", StringComparison.Ordinal)
            .Replace("\"", "%22", StringComparison.Ordinal)
            .Replace("<", "%3C", StringComparison.Ordinal)
            .Replace(">", "%3E", StringComparison.Ordinal)
            .Replace("\r", "%0D", StringComparison.Ordinal)
            .Replace("\n", "%0A", StringComparison.Ordinal);
        var trimmedStart = target.TrimStart();
        var trimmed = trimmedStart.TrimEnd();
        var leadingLength = target.Length - trimmedStart.Length;
        return Uri.EscapeDataString(target[..leadingLength]) + trimmed
               + Uri.EscapeDataString(target[(leadingLength + trimmed.Length)..]);
    }
}
