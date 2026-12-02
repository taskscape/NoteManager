using NoteManager.App.Services;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Unit")]
public sealed class NoteSearchQueryParserTests
{
    [Theory]
    [InlineData("alpha beta", NoteSearchMode.Strict)]
    [InlineData("all: alpha beta", NoteSearchMode.Strict)]
    [InlineData("=alpha beta", NoteSearchMode.Strict)]
    [InlineData("best: alpha beta", NoteSearchMode.BestMatch)]
    [InlineData("~alpha beta", NoteSearchMode.BestMatch)]
    public void Parse_ModeSelectors_AreRecognized(
        string text,
        NoteSearchMode expectedMode)
    {
        var result = NoteSearchQueryParser.Parse(text);

        Assert.True(result.IsValid);
        Assert.Equal(expectedMode, result.Query!.Mode);
        Assert.False(result.Query.IsEmpty);
    }

    [Fact]
    public void Parse_StrictAndBestModesUseDifferentImplicitOperators()
    {
        var strict = NoteSearchQueryParser.Parse("alpha beta");
        var best = NoteSearchQueryParser.Parse("~ alpha beta");

        Assert.IsType<NoteSearchAnd>(strict.Query!.Root);
        Assert.IsType<NoteSearchOr>(best.Query!.Root);
    }

    [Theory]
    [InlineData("all:")]
    [InlineData("=")]
    [InlineData("best:")]
    [InlineData("~")]
    public void Parse_ModeOnlyInput_IsAnEmptyValidSearch(string text)
    {
        var result = NoteSearchQueryParser.Parse(text);

        Assert.True(result.IsValid);
        Assert.True(result.Query!.IsEmpty);
    }

    [Fact]
    public void Parse_RequiredExcludedPhraseAndFields_AreRepresented()
    {
        var result = NoteSearchQueryParser.Parse(
            "~ +tag:Active \"Project Plan\" -path:Archive/");

        Assert.True(result.IsValid);
        Assert.Single(result.Query!.RequiredExpressions);
        var terms = NoteSearchQueryParser
            .EnumerateTerms(result.Query.Root)
            .ToArray();
        Assert.Contains(
            terms,
            term => term.Field == NoteSearchField.Tag
                    && term.Text == "active");
        Assert.Contains(
            terms,
            term => term.IsPhrase
                    && term.Text == "project plan");
        Assert.Contains(
            terms,
            term => term.Field == NoteSearchField.Path
                    && term.Text == "archive/");
    }

    [Theory]
    [InlineData(@"docs/search.md")]
    [InlineData(@"C:\Projects\NoteManager")]
    [InlineData("customer@example.com")]
    [InlineData("release-1.2")]
    public void Parse_PunctuationRemainsPartOfBareTerms(string text)
    {
        var result = NoteSearchQueryParser.Parse(text);

        var term = Assert.IsType<NoteSearchTerm>(result.Query!.Root);
        Assert.Equal(
            NoteSearchQueryParser.NormalizeLiteral(text),
            term.Text);
    }

    [Theory]
    [InlineData("groups")]
    [InlineData("unary")]
    [InlineData("implicit operators")]
    [InlineData("fields")]
    public void Parse_OversizedExpression_ReturnsAnErrorBeforeBuildingTheTree(string shape)
    {
        var expression = shape switch
        {
            "groups" => new string('(', 300) + "note" + new string(')', 300),
            "unary" => new string('-', 300) + "note",
            "fields" => string.Concat(Enumerable.Repeat("tag:", 300)) + "note",
            _ => string.Join(' ', Enumerable.Repeat("note", 300))
        };

        var result = NoteSearchQueryParser.Parse(expression);

        Assert.False(result.IsValid);
        Assert.Contains("too many terms or operators", result.Error);
        Assert.InRange(result.ErrorPosition, 0, expression.Length - 1);
    }

    [Fact]
    public void Parse_LongLiteral_ReportsTheLengthLimit()
    {
        var result = NoteSearchQueryParser.Parse(new string('a', 8_193));

        Assert.False(result.IsValid);
        Assert.Contains("characters", result.Error);
        Assert.Equal(8_192, result.ErrorPosition);
    }

    [Theory]
    [InlineData("\"unfinished", "Incomplete quoted phrase")]
    [InlineData("alpha OR", "incomplete")]
    [InlineData("()", "cannot be empty")]
    [InlineData("body:", "requires a term")]
    public void Parse_InvalidExpressions_ReturnReadableErrors(
        string text,
        string expectedError)
    {
        var result = NoteSearchQueryParser.Parse(text);

        Assert.False(result.IsValid);
        Assert.Contains(
            expectedError,
            result.Error!,
            StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("\u0301", 0)]
    [InlineData("\"\u0301\"", 0)]
    [InlineData("body:\"\u0301\"", 5)]
    [InlineData("  all: NOT body:\"\u0301\"", 16)]
    public void Parse_TermContainingOnlyAnUnsearchableMark_ReportsItsPosition(string query, int position)
    {
        var result = NoteSearchQueryParser.Parse(query);

        Assert.False(result.IsValid);
        Assert.Equal(position, result.ErrorPosition);
        Assert.Contains("must contain a searchable character", result.Error);
    }
}
