using System.Text.RegularExpressions;

namespace NoteManager.App.Services;

internal static partial class MarkdownTagBlocks
{
    internal sealed record Block(int Start, int End, IReadOnlyList<string> Tags);

    public static List<Block> Find(string markdown, out int? unclosedFenceStart)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var blocks = new List<Block>();
        var code = MarkdownCodeRanges.FindBlocks(markdown, out unclosedFenceStart);
        var codeIndex = 0;
        var position = 0;

        while (position < markdown.Length)
        {
            var start = position;
            while (codeIndex < code.Count && code[codeIndex].End <= start)
            {
                codeIndex++;
            }

            if (codeIndex < code.Count && start >= code[codeIndex].Start)
            {
                position = code[codeIndex].End;
                continue;
            }

            var line = MarkdownCodeRanges.ReadLine(markdown, ref position);
            if (!TagHeaderRegex().IsMatch(line))
            {
                continue;
            }

            var tags = new List<string>();
            var blockEnd = position;
            var scan = position;
            var scanEnd = codeIndex < code.Count ? code[codeIndex].Start : markdown.Length;
            while (scan < scanEnd)
            {
                var itemLine = MarkdownCodeRanges.ReadLine(markdown, ref scan);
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

}
