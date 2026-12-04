using NoteManager.App.Models;
using NoteManager.App.Services;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Unit")]
public sealed class MarkdownTagEditorServiceTests
{
    [Fact]
    public void RewriteTagBlocks_MergesEveryBlockIntoFirstAndLowercasesTags()
    {
        const string markdown =
            "# Note\r\n\r\n"
            + "tags:\r\n"
            + "  - FIRST\r\n"
            + "  - old\r\n\r\n"
            + "Body between blocks.\r\n\r\n"
            + "TAGS:\r\n"
            + "  - second\r\n"
            + "  - third\r\n\r\n"
            + "Closing text.";

        var updated = MarkdownTagEditorService.RewriteTagBlocks(
            markdown,
            ["FIRST", "release.2026", "new-tag", "first"]);

        Assert.Equal(
            "# Note\r\n\r\n"
            + "tags:\r\n"
            + "  - first\r\n"
            + "  - release.2026\r\n"
            + "  - new-tag\r\n\r\n"
            + "Body between blocks.\r\n\r\n"
            + "\r\n"
            + "Closing text.",
            updated);
        Assert.Equal(
            1,
            CountOccurrences(updated, "tags:", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RewriteTagBlocks_NoBlock_AppendsAfterExactlyOneBlankLine()
    {
        const string markdown = "# Note\n\nBody.\n\n\n";

        var updated = MarkdownTagEditorService.RewriteTagBlocks(
            markdown,
            ["Product.Design", "quick-start"]);

        Assert.Equal(
            "# Note\n\nBody.\n\n"
            + "tags:\n"
            + "  - product.design\n"
            + "  - quick-start",
            updated);
    }

    [Fact]
    public void RewriteTagBlocks_NoSelectedTags_RemovesAllTagBlocks()
    {
        const string markdown =
            "tags:\n"
            + "  - first\n\n"
            + "Body.\n\n"
            + "tags:\n"
            + "  - second\n";

        var updated = MarkdownTagEditorService.RewriteTagBlocks(markdown, []);

        Assert.DoesNotContain("tags:", updated, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Body.", updated);
    }

    [Theory]
    [InlineData("```")]
    [InlineData("~~~~")]
    public void RewriteTagBlocks_PreservesMetadataExamplesInFences(string fence)
    {
        var example = $"{fence}yaml\r\ntags:\r\n  - sample\r\n{fence}\r\n";
        var markdown = $"{example}\r\ntags:\r\n  - actual\r\n";

        Assert.Equal(["actual"], MarkdownMetadataParser.ParseTags(markdown));

        var updated = MarkdownTagEditorService.RewriteTagBlocks(markdown, ["personal"]);
        Assert.Equal($"{example}\r\ntags:\r\n  - personal\r\n", updated);
        Assert.Equal(["personal"], MarkdownMetadataParser.ParseTags(updated));
    }

    [Fact]
    public void RewriteTagBlocks_CreatesMetadataBeforeAnUnclosedFence()
    {
        const string example = "````yaml\n```\ntags:\n  - example";
        const string markdown = "# Note\n\n" + example;

        var updated = MarkdownTagEditorService.RewriteTagBlocks(markdown, ["personal"]);

        Assert.Contains(example, updated, StringComparison.Ordinal);
        Assert.Equal(["personal"], MarkdownMetadataParser.ParseTags(updated));
    }

    [Fact]
    public void RewriteTagBlocks_PreservesFencedExampleInsideListItem()
    {
        const string example = "1. ~~~yaml\n   tags:\n     - sample\n   ~~~\n";
        const string markdown = example + "\ntags:\n  - actual";

        var updated = MarkdownTagEditorService.RewriteTagBlocks(markdown, ["personal"]);

        Assert.Equal(["actual"], MarkdownMetadataParser.ParseTags(markdown));
        Assert.Equal(example + "\ntags:\n  - personal", updated);
    }

    [Fact]
    public void RewriteTagBlocks_PreservesLiteralExamplesAndBodyComments()
    {
        const string examples = "<!--\ntags:\n  - example\nHidden prose.\n-->\n\nAn inline `example\ntags:\n- pretend\nend` here.\n\n";
        const string body = "tags: # header comment\n  - actual # item comment\n\nUnrelated text.";

        Assert.Equal(["actual"], MarkdownMetadataParser.ParseTags(examples + body));
        Assert.Equal(examples + "tags:\n  - new-tag\n# header comment\n  # item comment\n\nUnrelated text.",
            MarkdownTagEditorService.RewriteTagBlocks(examples + body, ["new-tag"]));
    }

    [Fact]
    public void RewriteTagBlocks_RetainsExistingLegacyTagsWhileRejectingInvalidAdditions()
    {
        const string markdown = "---\ntags:\n  - work/client\n  - c++\n---\n\nText.";
        var updated = MarkdownTagEditorService.RewriteTagBlocks(markdown, ["work/client", "c++", "new-tag", "not/allowed"]);

        Assert.Equal(["work/client", "c++", "new-tag"], MarkdownMetadataParser.ParseTags(updated));
    }

    [Fact]
    public void RewriteTagBlocks_PreservesYamlScalarsNestedMappingsAndComments()
    {
        const string prefix =
            "---\n"
            + "description: |\n"
            + "  tags:\n"
            + "    - literal\n"
            + "  Keep this text.\n"
            + "summary: >-\n"
            + "  tags:\n"
            + "    - folded\n"
            + "settings:\n"
            + "  tags:\n"
            + "    - nested\n";
        const string comment = "  # Keep the note's tag documentation.\n";
        const string suffix = "title: Test\n---\n\n# Body\n";
        var source = prefix + "tags:\n  - active\n" + comment + "  - work\n" + suffix;

        Assert.Equal(["active", "work"], MarkdownMetadataParser.ParseTags(source));
        var rewritten = MarkdownTagEditorService.RewriteTagBlocks(source, ["reviewed"]);

        Assert.Equal(prefix + "tags:\n  - reviewed\n" + comment + suffix, rewritten);
        Assert.Equal(["reviewed"], MarkdownMetadataParser.ParseTags(rewritten));
    }

    [Fact]
    public void RewriteTagBlocks_LeavesYamlWithoutRootTagsIntact()
    {
        const string source = "---\r\ndescription: |\r\n  tags:\r\n    - literal\r\n---\r\n\r\n# Body";

        Assert.Empty(MarkdownMetadataParser.ParseTags(source));
        Assert.Equal(source, MarkdownTagEditorService.RewriteTagBlocks(source, []));
        Assert.Equal(source + "\r\n\r\ntags:\r\n  - real", MarkdownTagEditorService.RewriteTagBlocks(source, ["real"]));
    }

    [Theory]
    [InlineData("description: &example \"Some\n  tags:\n  - example\n  end\"\n")]
    [InlineData("description: 'Some\ntags:\n- example\nend'\n")]
    [InlineData("description: {\n  tags:\n    example\n  }\n")]
    public void RewriteTagBlocks_OnlyEditsRootPropertiesAroundMultilineYaml(string unrelatedYaml)
    {
        var prefix = "---\n" + unrelatedYaml;
        const string suffix = "---\n\n# Body\n";
        var source = prefix + "tags:\n  - active\n" + suffix;

        Assert.Equal(["active"], MarkdownMetadataParser.ParseTags(source));
        Assert.Equal(prefix + "tags:\n  - reviewed\n" + suffix,
            MarkdownTagEditorService.RewriteTagBlocks(source, ["reviewed"]));
    }

    [Fact]
    public void RewriteTagBlocks_DecodesYamlStringsAndKeepsScalarLikeTagsQuoted()
    {
        const string source = "---\ntags:\n  - \"foo\\u0062ar\" # Keep this comment\n  - \"false\"\n---";

        Assert.Equal(["foobar", "false"], MarkdownMetadataParser.ParseTags(source));
        Assert.Equal("---\ntags:\n  - foobar\n  - \"false\"\n  # Keep this comment\n---",
            MarkdownTagEditorService.RewriteTagBlocks(source, ["foobar", "false"]));
    }

    [Theory]
    [InlineData("description: &example \"Some\ntags:\n- example\nend\"\n")]
    [InlineData("description: {\ntags:\nexample\n}\n")]
    public void RewriteTagBlocks_LeavesUnparseableFrontMatterUntouched(string yaml)
    {
        var source = "---\n" + yaml + "tags:\n  - active\n---";
        Assert.Empty(MarkdownMetadataParser.ParseTags(source));
        Assert.Equal(source + "\n\ntags:\n  - reviewed",
            MarkdownTagEditorService.RewriteTagBlocks(source, ["reviewed"]));
    }

    [Fact]
    public void ParseTagInput_AcceptsMultipleNamesAndRejectsSpecialCharacters()
    {
        var result = MarkdownTagEditorService.ParseTagInput(
            "Alpha, beta-tag release.2026;naïve bad_tag @invalid alpha");

        Assert.Equal(
            ["alpha", "beta-tag", "release.2026", "naïve"],
            result.Tags);
        Assert.Equal(["bad_tag", "@invalid"], result.InvalidTags);
    }

    [Fact]
    public void CreateContext_ReturnsLowercaseRecentFiftyAndEveryRepositoryTag()
    {
        var notes = Enumerable
            .Range(0, 55)
            .Select(index => CreateNote($"Tag-{index:00}"))
            .ToArray();
        notes[0].ReplaceTags(["Tag-00", "CURRENT"]);

        var context = TagAssignmentService.CreateContext(notes, notes[0]);

        Assert.Equal(["tag-00", "current"], context.SelectedTags);
        Assert.Equal(50, context.RecentTags.Length);
        Assert.Equal("tag-00", context.RecentTags[0]);
        Assert.Equal("current", context.RecentTags[1]);
        Assert.Equal(56, context.AllTags.Length);
        Assert.Contains("tag-54", context.AllTags);
        Assert.All(
            context.AllTags,
            tag => Assert.Equal(tag.ToLowerInvariant(), tag));
    }

    private static NoteItem CreateNote(string tag)
        => new()
        {
            Title = $"{tag}.md",
            Subtitle = tag,
            FileName = $"{tag}.md",
            Size = "1 KB",
            Date = "27.07.2026",
            Notebook = "vault",
            ThumbnailKind = ThumbnailKind.Markdown,
            DocumentHeading = tag,
            DocumentSubheading = tag,
            Paragraphs = [],
            Tags = [tag]
        };

    private static int CountOccurrences(
        string source,
        string value,
        StringComparison comparison)
    {
        var count = 0;
        var index = 0;
        while ((index = source.IndexOf(value, index, comparison)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
