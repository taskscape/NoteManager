using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace NoteManager.App.Services;

internal static partial class MarkdownTagBlocks
{
    internal sealed record Block(
        int Start, int End, IReadOnlyList<string> Tags, string Indent = "", string Comments = "", bool IsYaml = false);

    public static List<Block> Find(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var blocks = new List<Block>();
        var position = FindFrontMatterEnd(markdown, blocks);
        if (!markdown.AsSpan(position).Contains("tags", StringComparison.OrdinalIgnoreCase))
        {
            return blocks;
        }

        var literal = MarkdownSourceRanges.FindLiteralRanges(markdown);
        var rangeIndex = 0;

        while (position < markdown.Length)
        {
            var start = position;
            while (rangeIndex < literal.Length && literal[rangeIndex].End <= start)
            {
                rangeIndex++;
            }

            var line = MarkdownCodeRanges.ReadLine(markdown, ref position);
            if ((rangeIndex < literal.Length && literal[rangeIndex].Start < start + line.Length)
                || !TagHeaderRegex().IsMatch(line))
            {
                continue;
            }

            var tags = new List<string>();
            var comments = new StringBuilder();
            AppendComment(comments, markdown, line, start, position, line.IndexOf(':') + 1);
            var blockEnd = position;
            var scan = position;
            int? itemIndent = null;
            while (scan < markdown.Length)
            {
                var itemStart = scan;
                var itemLine = MarkdownCodeRanges.ReadLine(markdown, ref scan);
                if (itemLine.Trim().IsEmpty && tags.Count == 0)
                {
                    continue;
                }

                var item = TagItemRegex().Match(itemLine.ToString());
                var indentation = itemLine.Length - itemLine.TrimStart().Length;
                if (!item.Success || itemIndent is { } firstIndent && indentation != firstIndent)
                {
                    break;
                }

                // A code or comment span that begins on another line cannot be part of a body tag value.
                while (rangeIndex < literal.Length && literal[rangeIndex].End <= itemStart)
                {
                    rangeIndex++;
                }

                if (rangeIndex < literal.Length && literal[rangeIndex].Start < itemStart + itemLine.Length
                    && !IsQuotedBodyTag(item.Groups["tag"], itemStart, literal[rangeIndex]))
                {
                    break;
                }

                var tag = item.Groups["tag"];
                var commentIndex = FindBodyComment(tag.Value);
                if (commentIndex >= 0)
                {
                    AppendComment(comments, markdown, itemLine, itemStart, scan, tag.Index + commentIndex);
                }

                itemIndent ??= indentation;
                tags.Add(NormalizeTag(tag.Value));
                blockEnd = scan;
            }

            blocks.Add(new Block(start, blockEnd, tags, line[..(line.Length - line.TrimStart().Length)].ToString(),
                comments.ToString()));
            position = blockEnd;
        }

        return blocks;
    }

    private static int FindFrontMatterEnd(string markdown, List<Block> blocks)
    {
        var position = 0;
        if (!MarkdownCodeRanges.ReadLine(markdown, ref position).TrimEnd().SequenceEqual("---"))
        {
            return 0;
        }

        var start = position;
        while (position < markdown.Length)
        {
            var lineStart = position;
            var line = MarkdownCodeRanges.ReadLine(markdown, ref position);
            if (line.TrimEnd().SequenceEqual("---") || line.TrimEnd().SequenceEqual("..."))
            {
                ReadYamlTags(markdown, start, lineStart, blocks);
                return position;
            }
        }

        return 0;
    }

    private static void ReadYamlTags(string markdown, int start, int end, List<Block> blocks)
    {
        // Use event positions to edit just the source lines belonging to direct root
        // tags. Parsing and re-emitting the entire document would reformat unrelated YAML.
        using var source = new StringReader(markdown[start..end]);
        var parser = new Parser(source);
        var yamlBlocks = new List<Block>();
        try
        {
            parser.Consume<StreamStart>();
            if (!parser.TryConsume<DocumentStart>(out _) || !parser.TryConsume<MappingStart>(out var mapping)
                || mapping.Style != MappingStyle.Block)
            {
                return;
            }

            while (!parser.TryConsume<MappingEnd>(out _))
            {
                if (!parser.TryConsume<Scalar>(out var key))
                {
                    parser.SkipThisAndNestedEvents();
                    parser.SkipThisAndNestedEvents();
                    continue;
                }

                if (!key.Value.Equals("tags", StringComparison.OrdinalIgnoreCase) || !key.Anchor.IsEmpty || !key.Tag.IsEmpty)
                {
                    parser.SkipThisAndNestedEvents();
                    continue;
                }

                var indent = (int)key.Start.Column - 1;
                var lineStart = start + (int)key.Start.Index - indent;
                var position = lineStart;
                var header = MarkdownCodeRanges.ReadLine(markdown, ref position);
                if (!YamlTagHeaderRegex().IsMatch(header.TrimStart(' ')) || header.Length - header.TrimStart(' ').Length != indent)
                {
                    parser.SkipThisAndNestedEvents();
                    continue;
                }

                var tags = new List<string>();
                var comments = new StringBuilder();
                AppendComment(comments, markdown, header, lineStart, position, (int)key.End.Index + start - lineStart);
                if (parser.Accept<Scalar>(out var empty) && empty.Value.Length == 0
                    && empty.Style == ScalarStyle.Plain && empty.Tag.IsEmpty && empty.Anchor.IsEmpty)
                {
                    parser.Consume<Scalar>();
                }
                else if (parser.Accept<SequenceStart>(out var sequence) && sequence.Style == SequenceStyle.Block
                         && sequence.Tag.IsEmpty && sequence.Anchor.IsEmpty)
                {
                    parser.Consume<SequenceStart>();
                    if (!ReadYamlTagItems(parser, markdown, start, ref position, tags, comments))
                    {
                        continue;
                    }
                }
                else
                {
                    parser.SkipThisAndNestedEvents();
                    continue;
                }

                yamlBlocks.Add(new Block(lineStart, position, tags, new string(' ', indent), comments.ToString(), IsYaml: true));
            }

            parser.Consume<DocumentEnd>();
            parser.Consume<StreamEnd>();
            blocks.AddRange(yamlBlocks);
        }
        catch (Exception exception) when (exception is YamlException or EndOfStreamException or InvalidOperationException)
        {
            // Invalid or incomplete front matter remains byte-for-byte unchanged.
        }
    }

    private static bool ReadYamlTagItems(
        Parser parser, string markdown, int start, ref int position, List<string> tags, StringBuilder comments)
    {
        var valid = true;
        while (!parser.TryConsume<SequenceEnd>(out _))
        {
            if (!parser.TryConsume<Scalar>(out var item))
            {
                parser.SkipThisAndNestedEvents();
                valid = false;
                continue;
            }

            if (!valid || item.Value.Length == 0 || !item.Tag.IsEmpty || !item.Anchor.IsEmpty || item.Start.Line != item.End.Line
                || item.Style is not (ScalarStyle.Plain or ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted))
            {
                valid = false;
                continue;
            }

            var itemLineStart = start + (int)(item.Start.Index - item.Start.Column + 1);
            if (itemLineStart < position)
            {
                valid = false;
                continue;
            }

            comments.Append(markdown, position, itemLineStart - position);
            position = itemLineStart;
            var itemLine = MarkdownCodeRanges.ReadLine(markdown, ref position);
            AppendComment(comments, markdown, itemLine, itemLineStart, position, start + (int)item.End.Index - itemLineStart);
            tags.Add(item.Value.Trim().ToLowerInvariant());
        }

        return valid;
    }

    private static void AppendComment(
        StringBuilder comments, string markdown, ReadOnlySpan<char> line, int start, int end, int afterValue)
    {
        if ((uint)afterValue > line.Length)
        {
            return;
        }

        var suffix = line[afterValue..];
        var hash = suffix.IndexOf('#');
        if (hash < 0)
        {
            return;
        }

        comments.Append(line[..(line.Length - line.TrimStart().Length)]);
        comments.Append(suffix[hash..]);
        comments.Append(markdown.AsSpan(start + line.Length, end - start - line.Length));
    }

    private static string NormalizeTag(string value)
    {
        var tag = value.Trim();
        var commentIndex = FindBodyComment(tag);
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

    private static int FindBodyComment(string value)
    {
        for (var index = 1; index < value.Length; index++)
        {
            if (value[index] == '#' && value[index - 1] is ' ' or '\t')
            {
                return index;
            }
        }

        return -1;
    }

    private static bool IsQuotedBodyTag(Group tag, int lineStart, MarkdownSourceRanges.LiteralRange range)
    {
        var value = tag.Value;
        var comment = FindBodyComment(value);
        var literal = (comment >= 0 ? value.AsSpan(0, comment) : value.AsSpan()).TrimEnd();
        return literal.Length >= 2 && literal[0] == '`' && literal[^1] == '`'
               && range.Start == lineStart + tag.Index && range.End == range.Start + literal.Length;
    }

    [GeneratedRegex(@"^[\t ]*tags[\t ]*:[\t ]*(?:#.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex TagHeaderRegex();

    [GeneratedRegex("""^(?:tags|'tags'|"tags") *: *(?:#.*)?$""", RegexOptions.IgnoreCase)]
    private static partial Regex YamlTagHeaderRegex();

    [GeneratedRegex(@"^[\t ]*-[\t ]+(?<tag>.+?)[\t ]*$")]
    private static partial Regex TagItemRegex();

}
