using System.Text.RegularExpressions;
using NoteManager.App.Models;

namespace NoteManager.App.Services;

public static partial class MarkdownMetadataParser
{
    public static string[] ParseTags(string markdown)
        => MarkdownTagBlocks.Find(markdown, out _)
            .SelectMany(block => block.Tags)
            .Where(tag => tag.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static string[] ParseInlineEmbeddedMediaEmbeds(string markdown)
    {
        var embeds = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match match in InlineEmbeddedMediaEmbedRegex().Matches(markdown))
        {
            var target = match.Groups["target"].Value.Trim();
            if ((AttachmentDropImportService.IsSupportedPath(target) || EmbeddedMediaReference.TryGetKind(target, out _))
                && seen.Add(target))
            {
                embeds.Add(target);
            }
        }

        return embeds.ToArray();
    }

    /// <summary>
    /// Reads the durable source marker written by Document Conversion so a note
    /// can retain its original document after the Markdown filename changes.
    /// </summary>
    public static string[] ParseDocumentConversionSourceReferences(string markdown)
    {
        var matches = DocumentConversionSourceRegex().Matches(markdown);
        if (matches.Count == 0)
        {
            return [];
        }

        var code = MarkdownCodeRanges.Find(markdown);
        var sources = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match match in matches)
        {
            if (code.Any(range => match.Index >= range.Start && match.Index < range.End))
            {
                continue;
            }

            var target = match.Groups["target"].Value;
            if (target.Length > 0 && seen.Add(target))
            {
                sources.Add(target);
            }
        }

        return sources.ToArray();
    }

    internal static string DecodeDocumentConversionSourceReference(string reference)
        => Uri.UnescapeDataString(reference);

    [GeneratedRegex(@"!\[\[\s*(?<target>[^\]\r\n|#]+?\.[a-z0-9]+)(?:[|#][^\]\r\n]*)?\s*\]\]", RegexOptions.IgnoreCase)]
    private static partial Regex InlineEmbeddedMediaEmbedRegex();

    // The converter URI-escapes the target, keeping this single-line metadata marker safe for filenames with Markdown syntax.
    [GeneratedRegex(@"^ {0,3}<!--[ \t]*notemanager-conversion-source:[ \t]*(?<target>[^\r\n]*?)[ \t]*-->[ \t]*\r?$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex DocumentConversionSourceRegex();
}
