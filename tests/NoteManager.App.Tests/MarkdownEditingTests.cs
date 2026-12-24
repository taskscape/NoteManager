using Markdig;
using Markdig.Extensions.Tables;
using NoteManager.App.Services;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Unit")]
public sealed class MarkdownEditingTests
{
    [Theory]
    [InlineData("two words", "**", "**two words**")]
    [InlineData("  two words \r\n", "*", "  *two words* \r\n")]
    [InlineData("\t \n", "**", "\t \n")]
    [InlineData("", "*", "")]
    public void EmphasisKeepsOuterWhitespaceOutsideTheMarkers(string text, string marker, string expected)
        => Assert.Equal(expected, MarkdownEditing.Emphasize(text, marker));

    [Fact]
    public void LinkTemplateParsesAsALinkWithASpaceInTheFileName()
        => Assert.Contains("<a href=\"linked%20file\">link text</a>", Markdown.ToHtml(MarkdownEditing.LinkTemplate));

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void TableHasTwoHeadersAndOneEmptyRowAndUsesTheNotesLineEndings(string newLine)
    {
        var table = MarkdownEditing.TableAt("", 0, newLine);
        Assert.Equal(3, table.Split(newLine).Length);
        var pipeline = new MarkdownPipelineBuilder().UsePipeTables().Build();
        var parsed = Assert.IsType<Table>(Assert.Single(Markdown.Parse(table, pipeline)));
        Assert.Equal(2, parsed.Count);
        Assert.True(((TableRow)parsed[0]).IsHeader);
        Assert.Equal(2, ((TableRow)parsed[1]).Count);
        var html = Markdown.ToHtml(table, pipeline);
        Assert.Contains("<th>column 1</th>", html);
        Assert.Contains("<th>column 2</th>", html);
        Assert.Equal(2, html.Split("<td></td>").Length - 1);
    }

    [Theory]
    [InlineData("before", "after")]
    [InlineData("before\n", "\nafter")]
    [InlineData("before\n\n", "\n\nafter")]
    public void InsertingATableSeparatesItFromAdjacentParagraphs(string before, string after)
    {
        var table = MarkdownEditing.TableAt("", 0, "\n");
        var text = before + after;
        var insertion = MarkdownEditing.TableAt(text, before.Length, "\n");
        Assert.Equal($"before\n\n{table}\n\nafter", text.Insert(before.Length, insertion));
    }
}
