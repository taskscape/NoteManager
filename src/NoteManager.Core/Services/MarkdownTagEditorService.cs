using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NoteManager.App.Services;

public sealed record TagInputResult(
    string[] Tags,
    string[] InvalidTags);

public static partial class MarkdownTagEditorService
{
    public static bool IsValidTag(string tag)
        => !string.IsNullOrWhiteSpace(tag)
           && ValidTagRegex().IsMatch(tag);

    public static TagInputResult ParseTagInput(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new TagInputResult([], []);
        }

        var tags = new List<string>();
        var invalidTags = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var token in TagInputSeparatorRegex()
                     .Split(input)
                     .Where(token => token.Length > 0))
        {
            var normalized = token.Trim().ToLowerInvariant();
            if (!seen.Add(normalized))
            {
                continue;
            }

            if (IsValidTag(normalized))
            {
                tags.Add(normalized);
            }
            else
            {
                invalidTags.Add(token.Trim());
            }
        }

        return new TagInputResult(tags.ToArray(), invalidTags.ToArray());
    }

    public static string[] NormalizeTags(IEnumerable<string> tags)
        => NormalizeTags(tags, []);

    internal static string[] NormalizeTags(IEnumerable<string> tags, IEnumerable<string> existingTags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        var retained = existingTags.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return tags
            .Select(tag => tag.Trim().ToLowerInvariant())
            .Where(tag => IsValidTag(tag) || retained.Contains(tag))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    public static string RewriteTagBlocks(
        string markdown,
        IEnumerable<string> selectedTags)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var blocks = MarkdownTagBlocks.Find(markdown);
        var tags = NormalizeTags(selectedTags, blocks.SelectMany(block => block.Tags));
        var newLine = DetectNewLine(markdown);

        if (blocks.Count == 0)
        {
            if (tags.Length == 0)
            {
                return markdown;
            }

            var formattedBlock = FormatTagBlock(tags, newLine);
            if (MarkdownSourceRanges.FindTrailingUnfinishedLiteralStart(markdown, MarkdownSourceRanges.Parse(markdown))
                is { } literalStart)
            {
                var separator = literalStart > 0 && !markdown.AsSpan(0, literalStart).EndsWith(newLine + newLine)
                    ? newLine
                    : string.Empty;
                return markdown.Insert(literalStart, separator + formattedBlock + newLine + newLine);
            }

            var content = markdown.TrimEnd('\r', '\n');
            return content.Length == 0
                ? formattedBlock
                : $"{content}{newLine}{newLine}{formattedBlock}";
        }

        var builder = new StringBuilder(markdown);
        for (var blockIndex = blocks.Count - 1; blockIndex >= 0; blockIndex--)
        {
            var block = blocks[blockIndex];
            var replacement = string.Empty;
            if (blockIndex == 0 && tags.Length > 0)
            {
                replacement = FormatTagBlock(tags, newLine, block.Indent, block.IsYaml);
                if (markdown[block.End - 1] is '\r' or '\n')
                {
                    replacement += newLine;
                }
            }

            builder.Remove(block.Start, block.End - block.Start);
            builder.Insert(block.Start, replacement + block.Comments);
        }

        return builder.ToString();
    }

    private static string FormatTagBlock(
        IEnumerable<string> tags,
        string newLine,
        string indent = "",
        bool isYaml = false)
        => $"{indent}tags:{newLine}"
           + string.Join(
               newLine,
               tags.Select(tag => $"{indent}  - {(isYaml && NeedsYamlQuotes(tag) ? JsonSerializer.Serialize(tag) : tag)}"));

    private static bool NeedsYamlQuotes(string tag)
        => !IsValidTag(tag) || char.IsAsciiDigit(tag[0]) || tag[0] is '-' or '.'
           || tag is "null" or "true" or "false" or "yes" or "no" or "y" or "n" or "on" or "off";

    private static string DetectNewLine(string markdown)
        => markdown.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : markdown.Contains('\n')
                ? "\n"
                : Environment.NewLine;

    [GeneratedRegex(@"^[\p{L}\p{N}.-]+$")]
    private static partial Regex ValidTagRegex();

    [GeneratedRegex(@"[\s,;]+")]
    private static partial Regex TagInputSeparatorRegex();
}
