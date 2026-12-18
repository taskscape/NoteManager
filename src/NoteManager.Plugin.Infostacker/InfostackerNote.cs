using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using NoteManager.App.Services;

namespace NoteManager.Plugin.Infostacker;

internal sealed partial record InfostackerNote(string Body, string? PendingKey, Guid? PublishedId)
{
    // The Obsidian plugin includes the two separating newlines in the marker.
    [GeneratedRegex(@"(?:\r?\n\r?\n|^)%% infostacker:(?:pending ([0-9a-f]{32})|published ([0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12})) %%[ \t]*(?=\r?$)",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Marker();

    [GeneratedRegex(@"%%\s*infostacker:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Reserved();

    public static InfostackerNote Parse(string source)
    {
        var marker = Marker().Match(source);
        var body = marker.Success ? source.Remove(marker.Index, marker.Length) : source;
        Guid? publishedId = marker.Groups[2].Success ? Guid.Parse(marker.Groups[2].Value) : null;
        if (publishedId == Guid.Empty || Reserved().IsMatch(body))
        {
            throw new PublishingException(
                "The note has an invalid or duplicate Infostacker marker. Check the synced note before sharing.");
        }

        return new(body, marker.Groups[1].Success ? marker.Groups[1].Value : null, publishedId);
    }

    public string Fingerprint(string rootPath, string notePath)
    {
        var relativePath = Path.GetRelativePath(rootPath, notePath).Replace(Path.DirectorySeparatorChar, '/');
        var normalizedBody = Body.Replace("\r\n", "\n").Replace('\r', '\n').Normalize();
        var json = new StringBuilder("[\"");
        AppendString(json, relativePath.Normalize());
        json.Append("\",\"");
        AppendString(json, normalizedBody);
        json.Append("\"]");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json.ToString())));
    }

    // Match JSON.stringify exactly, including lowercase control escapes and literal
    // supplementary characters that System.Text.Json would escape as surrogate pairs.
    private static void AppendString(StringBuilder json, string value)
    {
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': json.Append("\\\""); break;
                case '\\': json.Append("\\\\"); break;
                case '\b': json.Append("\\b"); break;
                case '\f': json.Append("\\f"); break;
                case '\n': json.Append("\\n"); break;
                case '\t': json.Append("\\t"); break;
                case '\r': json.Append("\\r"); break;
                case < ' ': json.Append("\\u").Append(((int)character).ToString("x4")); break;
                default: json.Append(character); break;
            }
        }
    }
}
