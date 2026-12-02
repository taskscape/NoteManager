using System.Text.RegularExpressions;

namespace NoteManager.App.Services;

public readonly record struct MarkdownCodeRange(int Start, int End, bool IsBlock);

/// <summary>Finds code in the original Markdown without changing its source offsets.</summary>
public static partial class MarkdownCodeRanges
{
    public static IReadOnlyList<MarkdownCodeRange> Find(string markdown)
        => Find(markdown, out _);

    public static IReadOnlyList<MarkdownCodeRange> Find(string markdown, out int? unclosedFenceStart)
    {
        var blocks = FindBlocks(markdown, out unclosedFenceStart);
        var ranges = new List<MarkdownCodeRange>(blocks.Count);
        var position = 0;
        foreach (var block in blocks)
        {
            FindInlineSpans(markdown, position, block.Start, ranges);
            ranges.Add(block);
            position = block.End;
        }

        FindInlineSpans(markdown, position, markdown.Length, ranges);
        return ranges;
    }

    internal static List<MarkdownCodeRange> FindBlocks(string markdown, out int? unclosedFenceStart, int startOffset = 0)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var blocks = new List<MarkdownCodeRange>();
        unclosedFenceStart = null;
        var fenceMarker = '\0';
        var fenceLength = 0;
        var fenceListIndent = 0;
        var fenceQuoteDepth = 0;
        var previousQuoteDepth = 0;
        var canStartIndentedCode = true;
        var position = startOffset;
        while (position < markdown.Length)
        {
            var start = position;
            var line = ReadLine(markdown, ref position);
            var content = SkipQuotePrefix(line, out var quoteDepth);
            var trimmed = content.TrimStart();
            if (quoteDepth != previousQuoteDepth)
            {
                canStartIndentedCode = true;
                previousQuoteDepth = quoteDepth;
            }

            if (unclosedFenceStart is { } fenceStart
                && (quoteDepth < fenceQuoteDepth
                    || (!trimmed.IsEmpty && content.Length - trimmed.Length < fenceListIndent)))
            {
                blocks.Add(new(fenceStart, start, IsBlock: true));
                unclosedFenceStart = null;
                canStartIndentedCode = true;
            }

            // Indentation can start a code block between paragraphs, but cannot interrupt a paragraph.
            if (unclosedFenceStart is null && canStartIndentedCode && IsIndentedCode(content))
            {
                var end = position;
                var scan = position;
                while (scan < markdown.Length)
                {
                    var continuation = SkipQuotePrefix(ReadLine(markdown, ref scan), out var depth);
                    if (depth != quoteDepth
                        || (!continuation.Trim().IsEmpty && !IsIndentedCode(continuation)))
                    {
                        break;
                    }

                    if (!continuation.Trim().IsEmpty)
                    {
                        end = scan;
                    }
                }

                blocks.Add(new(start, end, IsBlock: true));
                position = end;
                continue;
            }

            var listIndent = 0;
            if (unclosedFenceStart is null && !trimmed.IsEmpty
                && trimmed[0] is '-' or '+' or '*' or >= '0' and <= '9')
            {
                var listPrefix = ListFencePrefixRegex().EnumerateMatches(content);
                if (listPrefix.MoveNext())
                {
                    listIndent = listPrefix.Current.Length;
                    trimmed = content[listIndent..];
                }
            }

            if (!trimmed.IsEmpty && trimmed[0] is '`' or '~')
            {
                var marker = trimmed[0];
                var length = trimmed.Length - trimmed.TrimStart(marker).Length;
                var suffix = trimmed[length..];
                if (unclosedFenceStart is { } openedAt)
                {
                    if (quoteDepth == fenceQuoteDepth && marker == fenceMarker
                        && length >= fenceLength && suffix.Trim().IsEmpty)
                    {
                        blocks.Add(new(openedAt, position, IsBlock: true));
                        unclosedFenceStart = null;
                        canStartIndentedCode = true;
                    }

                    continue;
                }

                if (length >= 3 && (marker == '~' || !suffix.Contains('`')))
                {
                    unclosedFenceStart = start;
                    fenceMarker = marker;
                    fenceLength = length;
                    fenceListIndent = listIndent;
                    fenceQuoteDepth = quoteDepth;
                    continue;
                }
            }

            canStartIndentedCode = trimmed.IsEmpty || StandaloneBlockRegex().IsMatch(content.TrimEnd());
        }

        if (unclosedFenceStart is { } unclosedAt)
        {
            blocks.Add(new(unclosedAt, position, IsBlock: true));
        }

        return blocks;
    }

    private static bool IsIndentedCode(ReadOnlySpan<char> line)
    {
        var indentation = 0;
        foreach (var character in line)
        {
            if (character == '\t')
            {
                return true;
            }

            if (character != ' ')
            {
                return false;
            }

            if (++indentation == 4)
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> SkipQuotePrefix(ReadOnlySpan<char> line, out int depth)
    {
        depth = 0;
        while (!line.IsEmpty)
        {
            var offset = 0;
            while (offset < line.Length && offset < 3 && line[offset] == ' ')
            {
                offset++;
            }

            if (offset >= line.Length || line[offset] != '>')
            {
                break;
            }

            line = line[(offset + 1)..];
            if (!line.IsEmpty && line[0] is ' ' or '\t')
            {
                line = line[1..];
            }

            depth++;
        }

        return line;
    }

    private static void FindInlineSpans(
        string markdown,
        int start,
        int end,
        List<MarkdownCodeRange> ranges)
    {
        var position = start;
        var paragraphStart = start;
        while (position < end)
        {
            var lineStart = position;
            if (SkipQuotePrefix(ReadLine(markdown, ref position), out _).Trim().IsEmpty)
            {
                FindParagraphSpans(markdown.AsSpan(paragraphStart, lineStart - paragraphStart), paragraphStart, ranges);
                paragraphStart = position;
            }
        }

        FindParagraphSpans(markdown.AsSpan(paragraphStart, end - paragraphStart), paragraphStart, ranges);
    }

    private static void FindParagraphSpans(
        ReadOnlySpan<char> paragraph,
        int offset,
        List<MarkdownCodeRange> ranges)
    {
        var start = paragraph.IndexOf('`');
        if (start < 0)
        {
            return;
        }

        var delimiters = new List<(int Start, int Length, bool Escaped)>();
        for (var index = start; index < paragraph.Length;)
        {
            if (paragraph[index] != '`')
            {
                index++;
                continue;
            }

            var length = paragraph[index..].Length - paragraph[index..].TrimStart('`').Length;
            var escapeStart = index;
            while (escapeStart > 0 && paragraph[escapeStart - 1] == '\\')
            {
                escapeStart--;
            }

            delimiters.Add((index, length, (index - escapeStart) % 2 != 0));
            index += length;
        }

        // Every matching-length run can close a span, even after a backslash inside that span.
        var nextByLength = new Dictionary<int, int>();
        var closingIndexes = new int[delimiters.Count];
        for (var index = delimiters.Count - 1; index >= 0; index--)
        {
            var (_, length, escaped) = delimiters[index];
            var openingLength = escaped ? length - 1 : length;
            closingIndexes[index] = nextByLength.TryGetValue(openingLength, out var closingIndex)
                ? closingIndex
                : -1;
            nextByLength[length] = index;
        }

        for (var index = 0; index < delimiters.Count; index++)
        {
            var closingIndex = closingIndexes[index];
            if (closingIndex < 0)
            {
                continue;
            }

            var opener = delimiters[index];
            var closer = delimiters[closingIndex];
            ranges.Add(new(
                offset + opener.Start + (opener.Escaped ? 1 : 0),
                offset + closer.Start + closer.Length,
                IsBlock: false));
            index = closingIndex;
        }
    }

    internal static ReadOnlySpan<char> ReadLine(string markdown, ref int position)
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

    [GeneratedRegex(@"^ *(?:[-+*]|[0-9]{1,9}[.)]) {1,4}(?=[`~]{3})")]
    private static partial Regex ListFencePrefixRegex();

    [GeneratedRegex(@"^ {0,3}(?:#{1,6}(?:[ \t]+.*)?|(?:-[ \t]*){3,}|(?:\*[ \t]*){3,}|(?:_[ \t]*){3,}|=+|-+)$")]
    private static partial Regex StandaloneBlockRegex();
}
