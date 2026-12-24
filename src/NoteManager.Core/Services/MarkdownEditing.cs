namespace NoteManager.App.Services;

internal static class MarkdownEditing
{
    // A Markdown link destination containing spaces needs angle brackets.
    internal const string LinkTemplate = "[link text](<linked file>)";

    internal static string Emphasize(string selection, string marker)
    {
        // Whitespace inside the delimiters would prevent Markdown from recognizing emphasis.
        var content = selection.AsSpan().Trim();
        if (content.IsEmpty)
        {
            return selection;
        }

        var start = selection.Length - selection.AsSpan().TrimStart().Length;
        return selection.Insert(start + content.Length, marker).Insert(start, marker);
    }

    internal static string TableAt(string text, int caret, string newLine)
    {
        var table = string.Join(newLine,
            "| column 1 | column 2 |",
            "| -------- | -------- |",
            "|          |          |");
        return WithBlockSpacing(text.AsSpan(0, caret), table, text.AsSpan(caret), newLine);
    }

    // Keep adjacent paragraphs out of the block without duplicating existing blank lines.
    internal static string WithBlockSpacing(
        ReadOnlySpan<char> prefix, string block, ReadOnlySpan<char> suffix, string newLine)
    {
        var blankLine = newLine + newLine;
        var before = prefix.IsEmpty || prefix.EndsWith(blankLine, StringComparison.Ordinal) ? ""
            : prefix[^1] is '\r' or '\n' ? newLine : blankLine;
        var after = suffix.IsEmpty || suffix.StartsWith(blankLine, StringComparison.Ordinal) ? ""
            : suffix[0] is '\r' or '\n' ? newLine : blankLine;
        return string.Concat(before, block, after);
    }
}
