using System.Text.RegularExpressions;

namespace NoteManager.App.Services;

internal static partial class MarkdownTagBlocks
{
    internal sealed record Block(int Start, int End, IReadOnlyList<string> Tags);

    public static List<Block> Find(string markdown, out int? unclosedFenceStart)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var blocks = new List<Block>();
        unclosedFenceStart = null;
        var fenceMarker = '\0';
        var fenceLength = 0;
        var fenceListIndent = 0;
        var position = 0;

        while (position < markdown.Length)
        {
            var start = position;
            var line = ReadLine(markdown, ref position);
            var trimmed = line.TrimStart();
            if (unclosedFenceStart is not null && !trimmed.IsEmpty
                && line.Length - trimmed.Length < fenceListIndent)
            {
                unclosedFenceStart = null;
            }

            var listIndent = 0;
            if (unclosedFenceStart is null && !trimmed.IsEmpty
                && trimmed[0] is '-' or '+' or '*' or >= '0' and <= '9')
            {
                var listPrefix = ListFencePrefixRegex().EnumerateMatches(line);
                if (listPrefix.MoveNext())
                {
                    listIndent = listPrefix.Current.Length;
                    trimmed = line[listIndent..];
                }
            }

            if (!trimmed.IsEmpty && trimmed[0] is '`' or '~')
            {
                var marker = trimmed[0];
                var length = trimmed.Length - trimmed.TrimStart(marker).Length;
                var suffix = trimmed[length..];
                if (unclosedFenceStart is not null)
                {
                    if (marker == fenceMarker && length >= fenceLength && suffix.Trim().IsEmpty)
                    {
                        unclosedFenceStart = null;
                    }

                    continue;
                }

                if (length >= 3 && (marker == '~' || !suffix.Contains('`')))
                {
                    unclosedFenceStart = start;
                    fenceMarker = marker;
                    fenceLength = length;
                    fenceListIndent = listIndent;
                    continue;
                }
            }

            if (unclosedFenceStart is not null || !TagHeaderRegex().IsMatch(line))
            {
                continue;
            }

            var tags = new List<string>();
            var blockEnd = position;
            var scan = position;
            while (scan < markdown.Length)
            {
                var itemLine = ReadLine(markdown, ref scan);
                if (itemLine.Trim().IsEmpty && tags.Count == 0)
                {
                    continue;
                }

                var item = TagItemRegex().Match(itemLine.ToString());
                if (!item.Success)
                {
                    break;
                }

                tags.Add(NormalizeTag(item.Groups["tag"].Value));
                blockEnd = scan;
            }

            blocks.Add(new Block(start, blockEnd, tags));
            position = blockEnd;
        }

        return blocks;
    }

    private static ReadOnlySpan<char> ReadLine(string markdown, ref int position)
    {
        var remaining = markdown.AsSpan(position);
        var length = remaining.IndexOfAny('\r', '\n');
        if (length < 0)
        {
            position = markdown.Length;
            return remaining;
        }

        position += length + 1;
        if (remaining[length] == '\r' && position < markdown.Length && markdown[position] == '\n')
        {
            position++;
        }

        return remaining[..length];
    }

    private static string NormalizeTag(string value)
    {
        var tag = value.Trim();
        var commentIndex = tag.IndexOf(" #", StringComparison.Ordinal);
        if (commentIndex >= 0)
        {
            tag = tag[..commentIndex].TrimEnd();
        }

        if (tag.Length >= 2 && tag[0] == tag[^1] && tag[0] is '"' or '\'' or '`')
        {
            tag = tag[1..^1].Trim();
        }

        return tag.ToLowerInvariant();
    }

    [GeneratedRegex(@"^[\t ]*tags[\t ]*:[\t ]*(?:#.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex TagHeaderRegex();

    [GeneratedRegex(@"^[\t ]*-[\t ]+(?<tag>.+?)[\t ]*$")]
    private static partial Regex TagItemRegex();

    [GeneratedRegex(@"^ *(?:[-+*]|[0-9]{1,9}[.)]) {1,4}(?=[`~]{3})")]
    private static partial Regex ListFencePrefixRegex();
}
