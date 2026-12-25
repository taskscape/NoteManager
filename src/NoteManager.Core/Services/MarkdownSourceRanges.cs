using Markdig;
using Markdig.Extensions.Yaml;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace NoteManager.App.Services;

internal static class MarkdownSourceRanges
{
    internal readonly record struct LiteralRange(int Start, int End);

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseYamlFrontMatter()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .UsePreciseSourceLocation()
        .Build();

    internal static MarkdownDocument Parse(string markdown) => Markdown.Parse(markdown, Pipeline);

    internal static int? FindTrailingUnfinishedLiteralStart(string markdown, MarkdownDocument document)
    {
        if (document.Count == 0)
        {
            return null;
        }

        // An open Obsidian comment hides every subsequent tag or generated marker.
        // Check before merging ranges so an adjacent closed comment stays intact.
        if (markdown.Contains("%%", StringComparison.Ordinal))
        {
            var protectedRanges = FindLiteralRanges(markdown, includeComments: false).ToList();
            _ = FindObsidianComments(markdown, protectedRanges, out var unfinishedComment);
            if (unfinishedComment is { } start)
            {
                var blockStart = document.FirstOrDefault(item => item.Span.Start <= start && item.Span.End >= start)
                    ?.Span.Start ?? start;
                return markdown.AsSpan(0, blockStart).LastIndexOfAny('\r', '\n') + 1;
            }
        }

        var topLevel = document[^1];
        var block = topLevel;
        while (block is ContainerBlock { Count: > 0 } container)
        {
            block = container[^1];
        }

        var unfinished = block is FencedCodeBlock { ClosingFencedCharCount: 0 }
                         || block is HtmlBlock html && IsUnfinishedHtml(markdown, html);
        return unfinished ? markdown.AsSpan(0, topLevel.Span.Start).LastIndexOfAny('\r', '\n') + 1 : null;
    }

    private static bool IsUnfinishedHtml(string markdown, HtmlBlock block)
    {
        var source = markdown.AsSpan(block.Span.Start, block.Span.Length);
        var terminator = block.Type switch
        {
            HtmlBlockType.Comment => "-->",
            HtmlBlockType.CData => "]]>",
            HtmlBlockType.DocumentType => ">",
            HtmlBlockType.ProcessingInstruction => "?>",
            HtmlBlockType.ScriptPreOrStyle when source.StartsWith("<script", StringComparison.OrdinalIgnoreCase) => "</script>",
            HtmlBlockType.ScriptPreOrStyle when source.StartsWith("<pre", StringComparison.OrdinalIgnoreCase) => "</pre>",
            HtmlBlockType.ScriptPreOrStyle when source.StartsWith("<style", StringComparison.OrdinalIgnoreCase) => "</style>",
            HtmlBlockType.ScriptPreOrStyle => "</textarea>",
            _ => null
        };
        return terminator is not null && !source.Contains(terminator, StringComparison.OrdinalIgnoreCase);
    }

    internal static List<LiteralRange> FindObsidianComments(string markdown, List<LiteralRange> protectedRanges)
        => FindObsidianComments(markdown, protectedRanges, out _);

    private static List<LiteralRange> FindObsidianComments(string markdown, List<LiteralRange> protectedRanges,
        out int? unfinished)
    {
        unfinished = null;
        var comments = new List<LiteralRange>();
        if (!markdown.Contains("%%", StringComparison.Ordinal))
        {
            return comments;
        }

        var ordered = protectedRanges.OrderBy(range => range.Start).ToArray();
        var index = 0;
        var start = -1;
        var position = 0;
        while ((position = markdown.IndexOf("%%", position, StringComparison.Ordinal)) >= 0)
        {
            while (index < ordered.Length && ordered[index].End <= position)
            {
                index++;
            }

            var escaped = position;
            while (escaped > 0 && markdown[escaped - 1] == '\\')
            {
                escaped--;
            }

            if ((position - escaped) % 2 == 0 &&
                (start >= 0 || index == ordered.Length || ordered[index].Start > position))
            {
                if (start < 0)
                {
                    start = position;
                }
                else
                {
                    comments.Add(new(start, position + 2));
                    start = -1;
                }
            }

            position += 2;
        }

        if (start >= 0)
        {
            unfinished = start;
            comments.Add(new(start, markdown.Length));
        }

        return comments;
    }

    internal static LiteralRange[] FindLiteralRanges(string markdown, bool includeComments = true)
    {
        var ranges = new List<LiteralRange>();
        char[]? masked = null;
        foreach (var node in Parse(markdown).Descendants())
        {
            switch (node)
            {
                case CodeBlock or CodeInline:
                    AddRange(node.Span, maskForCodeScan: false);
                    break;
                case HtmlBlock or HtmlInline or YamlFrontMatterBlock or AutolinkInline or LinkReferenceDefinition:
                    AddRange(node.Span, maskForCodeScan: true);
                    break;
                case LinkInline { Reference: null } link:
                    if (!string.IsNullOrEmpty(link.Url))
                    {
                        AddRange(link.UrlSpan, maskForCodeScan: true);
                    }
                    if (!string.IsNullOrEmpty(link.Title))
                    {
                        AddRange(link.TitleSpan, maskForCodeScan: true);
                    }
                    break;
            }
        }

        foreach (var codeRange in MarkdownCodeRanges.Find(masked is null ? markdown : new string(masked)))
        {
            ranges.Add(new LiteralRange(codeRange.Start, codeRange.End));
        }

        // Obsidian comments are invisible to Markdig. Delimiters in code and HTML
        // samples cannot open a comment that hides the remainder of the note.
        if (includeComments)
        {
            ranges.AddRange(FindObsidianComments(markdown, ranges));
        }
        var merged = new List<LiteralRange>();
        foreach (var range in ranges.OrderBy(item => item.Start).ThenBy(item => item.End))
        {
            if (merged.Count > 0 && range.Start <= merged[^1].End)
            {
                merged[^1] = merged[^1] with { End = Math.Max(merged[^1].End, range.End) };
            }
            else
            {
                merged.Add(range);
            }
        }

        return merged.ToArray();

        void AddRange(SourceSpan span, bool maskForCodeScan)
        {
            var start = span.Start;
            var end = Math.Min(span.End + 1, markdown.Length);
            if (start < 0 || start >= end)
            {
                return;
            }

            ranges.Add(new LiteralRange(start, end));
            if (!maskForCodeScan)
            {
                return;
            }

            // Preserve offsets and keep hidden markup from extending a compatibility code range.
            masked ??= markdown.ToCharArray();
            for (var index = start; index < end; index++)
            {
                if (masked[index] is not ('\r' or '\n'))
                {
                    masked[index] = ' ';
                }
            }
        }
    }
}
