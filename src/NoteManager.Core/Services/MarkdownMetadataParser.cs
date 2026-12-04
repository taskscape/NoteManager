using System.Text.RegularExpressions;
using Markdig.Syntax;
using NoteManager.App.Models;

namespace NoteManager.App.Services;

public static partial class MarkdownMetadataParser
{
    internal readonly record struct ActiveEmbed(string Target, int Start, int Length, bool IsLegacyConversionEmbed = false)
    {
        internal string ResolutionTarget => IsLegacyConversionEmbed ? $"./{Target}" : Target;
    }

    public static string[] ParseTags(string markdown)
        => MarkdownTagBlocks.Find(markdown)
            .SelectMany(block => block.Tags)
            .Where(tag => tag.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public static string[] ParseInlineEmbeddedMediaEmbeds(string markdown)
    {
        var embeds = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var embed in ParseActiveEmbeds(markdown))
        {
            var literalPath = ObsidianEmbedTarget.GetLiteralPath(embed.ResolutionTarget);
            var rawPath = ObsidianEmbedTarget.GetRawPath(embed.ResolutionTarget);
            if ((AttachmentDropImportService.IsSupportedPath(literalPath)
                 || EmbeddedMediaReference.TryGetKind(literalPath, out _)) && seen.Add(rawPath))
            {
                embeds.Add(rawPath);
            }
        }

        return embeds.ToArray();
    }

    internal static IReadOnlyList<ActiveEmbed> ParseActiveEmbeds(string markdown)
    {
        var matches = InlineEmbeddedMediaEmbedRegex().Matches(markdown);
        if (matches.Count == 0)
        {
            return [];
        }

        var literalRanges = MarkdownSourceRanges.FindLiteralRanges(markdown);
        var conversionSources = FindConversionSourceMarkers(markdown)
            .ToDictionary(marker => FirstNonWhitespace(markdown, marker.Index + marker.Length),
                marker => DecodeDocumentConversionSourceReference(marker.Groups["target"].Value));
        var embeds = new List<ActiveEmbed>();
        var nextRange = 0;
        foreach (Match match in matches)
        {
            while (nextRange < literalRanges.Length && literalRanges[nextRange].End <= match.Index)
            {
                nextRange++;
            }

            if (nextRange < literalRanges.Length && literalRanges[nextRange].Start < match.Index + match.Length)
            {
                continue;
            }

            var preceding = match.Index;
            while (preceding > 0 && markdown[preceding - 1] == '\\')
            {
                preceding--;
            }

            if ((match.Index - preceding) % 2 == 0)
            {
                var target = match.Groups["target"].Value;
                // Older conversions emitted the escaped basename directly below this durable marker.
                var isLegacyConversion = conversionSources.TryGetValue(match.Index, out var source)
                    && source.IndexOfAny(['/', '\\']) < 0
                    && Path.GetExtension(source).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                    && ObsidianEmbedTarget.GetRawPath(target).Equals(target, StringComparison.Ordinal)
                    && ObsidianEmbedTarget.GetLiteralPath(target).Equals(source, StringComparison.Ordinal);
                embeds.Add(new ActiveEmbed(target, match.Index, match.Length, isLegacyConversion));
            }
        }

        return embeds;
    }

    /// <summary>
    /// Reads the durable source marker written by Document Conversion so a note
    /// can retain its original document after the Markdown filename changes.
    /// </summary>
    public static string[] ParseDocumentConversionSourceReferences(string markdown)
        => FindConversionSourceMarkers(markdown)
            .Select(match => match.Groups["target"].Value)
            .Where(target => target.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static IReadOnlyList<Match> FindConversionSourceMarkers(string markdown)
    {
        var matches = DocumentConversionSourceRegex().Matches(markdown);
        if (matches.Count == 0)
        {
            return [];
        }

        var commentStarts = MarkdownSourceRanges.Parse(markdown).Descendants<HtmlBlock>()
            .Where(block => block.Type == HtmlBlockType.Comment)
            .Select(block => block.Span.Start)
            .ToHashSet();
        return matches.Where(match =>
            commentStarts.Contains(match.Index + match.Value.IndexOf("<!--", StringComparison.Ordinal))).ToArray();
    }

    private static int FirstNonWhitespace(string markdown, int position)
    {
        while (position < markdown.Length && char.IsWhiteSpace(markdown[position]))
        {
            position++;
        }

        return position;
    }

    internal static string DecodeDocumentConversionSourceReference(string reference)
        => Uri.UnescapeDataString(reference);

    [GeneratedRegex(@"!\[\[(?<target>(?:(?!!\[\[)[^\]\r\n])*)\]\]")]
    private static partial Regex InlineEmbeddedMediaEmbedRegex();

    // The converter URI-escapes the target, keeping this single-line metadata marker safe for filenames with Markdown syntax.
    [GeneratedRegex(@"^ {0,3}<!--[ \t]*notemanager-conversion-source:[ \t]*(?<target>[^\r\n]*?)[ \t]*-->[ \t]*\r?$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex DocumentConversionSourceRegex();
}
