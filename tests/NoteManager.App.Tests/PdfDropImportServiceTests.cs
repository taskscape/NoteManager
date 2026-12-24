using NoteManager.App.Services;
using NoteManager.Plugin.Infostacker;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Unit")]
public sealed class PdfDropImportServiceTests
{
    [Fact]
    public void Import_ExternalPdfWithExistingName_CopiesUsingSequenceNumber()
    {
        var testRoot = CreateTestRoot();
        try
        {
            var vaultRoot = Directory.CreateDirectory(
                Path.Combine(testRoot, "vault")).FullName;
            var outsideRoot = Directory.CreateDirectory(
                Path.Combine(testRoot, "outside")).FullName;
            File.WriteAllText(Path.Combine(vaultRoot, "file.pdf"), "existing");
            var sourcePath = Path.Combine(outsideRoot, "file.pdf");
            File.WriteAllText(sourcePath, "dropped");

            var firstImport = PdfDropImportService.Import(sourcePath, vaultRoot);
            var secondImport = PdfDropImportService.Import(sourcePath, vaultRoot);

            Assert.True(firstImport.WasCopied);
            Assert.Equal(
                Path.Combine(vaultRoot, "file (1).pdf"),
                firstImport.DestinationPath);
            Assert.Equal("![[file (1).pdf]]", firstImport.MarkdownEmbed);
            Assert.Equal("dropped", File.ReadAllText(firstImport.DestinationPath));
            Assert.Equal(
                Path.Combine(vaultRoot, "file (2).pdf"),
                secondImport.DestinationPath);
            Assert.Equal("![[file (2).pdf]]", secondImport.MarkdownEmbed);
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void Import_PdfAlreadyInsideVault_UsesVaultRelativeEmbedWithoutCopying()
    {
        var testRoot = CreateTestRoot();
        try
        {
            var vaultRoot = Directory.CreateDirectory(
                Path.Combine(testRoot, "vault")).FullName;
            var documentsRoot = Directory.CreateDirectory(
                Path.Combine(vaultRoot, "Documents")).FullName;
            var sourcePath = Path.Combine(documentsRoot, "Report.pdf");
            File.WriteAllText(sourcePath, "report");

            var imported = PdfDropImportService.Import(sourcePath, vaultRoot);

            Assert.False(imported.WasCopied);
            Assert.Equal(sourcePath, imported.DestinationPath);
            Assert.Equal("![[Documents/Report.pdf]]", imported.MarkdownEmbed);
            Assert.Single(Directory.EnumerateFiles(
                vaultRoot,
                "*.pdf",
                SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void Import_NestedPdfResolvesTheSameFileInThePreviewAndPublication()
    {
        var vault = CreateTestRoot();
        try
        {
            var noteFolder = Directory.CreateDirectory(Path.Combine(vault, "notes")).FullName;
            var notePath = Path.Combine(noteFolder, "note.md");
            var intendedFolder = Directory.CreateDirectory(Path.Combine(noteFolder, "files")).FullName;
            var competingFolder = Directory.CreateDirectory(Path.Combine(vault, "files")).FullName;
            var intendedPath = Path.Combine(intendedFolder, "report.pdf");
            File.WriteAllText(intendedPath, "intended file");
            File.WriteAllText(Path.Combine(competingFolder, "report.pdf"), "other file");
            var imported = PdfDropImportService.Import(intendedPath, vault, notePath);
            File.WriteAllText(notePath, imported.MarkdownEmbed);

            var note = Assert.Single(MarkdownFolderService.LoadFolder(vault).Notes);
            var publication = new InfostackerPublishingService();
            Assert.Equal("![[./files/report.pdf]]", imported.MarkdownEmbed);
            Assert.Equal(intendedPath, Assert.Single(note.EmbeddedMediaReferences).ResolvedPath);
            Assert.Equal(intendedPath, Assert.Single(publication.PreviewAttachments(note, vault, imported.MarkdownEmbed)).ResolvedPath);
        }
        finally
        {
            Directory.Delete(vault, recursive: true);
        }
    }

    [Fact]
    public void Import_BindsSameFolderPdfAndEscapesApostropheInItsName()
    {
        var vault = CreateTestRoot();
        try
        {
            var noteFolder = Directory.CreateDirectory(Path.Combine(vault, "notes")).FullName;
            var notePath = Path.Combine(noteFolder, "note.md");
            var intended = Path.Combine(noteFolder, "'report.pdf");
            File.WriteAllText(intended, "the intended file");
            File.WriteAllText(Path.Combine(vault, "'report.pdf"), "an unrelated file");
            var imported = PdfDropImportService.Import(intended, vault, notePath);
            File.WriteAllText(notePath, imported.MarkdownEmbed);
            Assert.Equal("![[./%27report.pdf]]", imported.MarkdownEmbed);
            var sharing = new InfostackerPublishingService();
            var note = Assert.Single(MarkdownFolderService.LoadFolder(vault).Notes);
            Assert.Equal(intended, Assert.Single(note.EmbeddedMediaReferences).ResolvedPath);
            Assert.Equal(intended, Assert.Single(sharing.PreviewAttachments(note, vault, imported.MarkdownEmbed)).ResolvedPath);

            File.Delete(intended);

            var refreshed = Assert.Single(MarkdownFolderService.LoadFolder(vault).Notes);
            Assert.Null(Assert.Single(refreshed.EmbeddedMediaReferences).ResolvedPath);
            Assert.False(Assert.Single(sharing.PreviewAttachments(note, vault, imported.MarkdownEmbed)).IsAvailable);
        }
        finally
        {
            Directory.Delete(vault, recursive: true);
        }
    }

    [Fact]
    public void Import_ReservedFilename_EscapesLiteralCharactersForEmbed()
    {
        var testRoot = CreateTestRoot();
        try
        {
            var vaultRoot = Directory.CreateDirectory(
                Path.Combine(testRoot, "vault")).FullName;
            var outsideRoot = Directory.CreateDirectory(
                Path.Combine(testRoot, "outside")).FullName;
            var pipeIsSupported = !Path.GetInvalidFileNameChars().Contains('|');
            var fileName = pipeIsSupported
                ? "report#[draft]%1|pipe.pdf"
                : "report#[draft]%1.pdf";
            var sourcePath = Path.Combine(outsideRoot, fileName);
            File.WriteAllText(sourcePath, "report");

            var imported = PdfDropImportService.Import(sourcePath, vaultRoot);

            // The embed must preserve filename delimiters while leaving any platform-invalid delimiter out of the fixture.
            Assert.Equal(
                pipeIsSupported
                    ? "![[report%23%5Bdraft%5D%251%7Cpipe.pdf]]"
                    : "![[report%23%5Bdraft%5D%251.pdf]]",
                imported.MarkdownEmbed);
            Assert.True(File.Exists(imported.DestinationPath));
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void GetLiteralPath_EncodedDelimitersWithFragmentAndAlias_PreservesTheFilename()
    {
        const string target = "report%23%5Bdraft%5D%251%7Cpipe.pdf#page=3|Reader copy";

        var literalPath = ObsidianEmbedTarget.GetLiteralPath(target);

        // Encoded delimiters are filename data, while only the later unescaped delimiters start Obsidian markup.
        Assert.Equal("report#[draft]%1|pipe.pdf", literalPath);
    }

    [Fact]
    public void Import_ExternalPdfForNestedNote_UsesUnambiguousNoteRelativeEmbed()
    {
        var testRoot = CreateTestRoot();
        try
        {
            var vaultRoot = Directory.CreateDirectory(
                Path.Combine(testRoot, "vault")).FullName;
            var noteRoot = Directory.CreateDirectory(
                Path.Combine(vaultRoot, "projects")).FullName;
            var outsideRoot = Directory.CreateDirectory(
                Path.Combine(testRoot, "outside")).FullName;
            var notePath = Path.Combine(noteRoot, "plan.md");
            File.WriteAllText(notePath, "# Plan");
            File.WriteAllText(Path.Combine(noteRoot, "file.pdf"), "shadow");
            var sourcePath = Path.Combine(outsideRoot, "file.pdf");
            File.WriteAllText(sourcePath, "dropped");

            var imported = PdfDropImportService.Import(
                sourcePath,
                vaultRoot,
                notePath);

            Assert.True(imported.WasCopied);
            Assert.Equal(
                Path.Combine(vaultRoot, "file.pdf"),
                imported.DestinationPath);
            Assert.Equal("![[../file.pdf]]", imported.MarkdownEmbed);
        }
        finally
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }

    [Fact]
    public void InsertMarkdownEmbeds_AtCaret_CreatesASeparateMarkdownBlock()
    {
        var markdown = "BeforeAfter";

        var updated = PdfDropImportService.InsertMarkdownEmbeds(
            markdown,
            ["![[file.pdf]]", "![[file (1).pdf]]"],
            insertionIndex: 6);

        Assert.Equal(
            $"BeforeAfter{Environment.NewLine}{Environment.NewLine}"
            + $"![[file.pdf]]{Environment.NewLine}![[file (1).pdf]]",
            updated);
    }

    [Fact]
    public void InsertMarkdownEmbeds_PreservesLfLineEndings()
    {
        var updated = PdfDropImportService.InsertMarkdownEmbeds(
            "First\nSecond",
            ["![[file.pdf]]"],
            insertionIndex: 5);

        Assert.Equal("First\nSecond\n\n![[file.pdf]]", updated);
        Assert.DoesNotContain('\r', updated);
    }

    [Theory]
    [InlineData("---\ntitle: Original title\n---\n\n# Body", "Original", "---\ntitle: Original title\n---\n\n![[file.pdf]]\n\n# Body")]
    [InlineData("```text\nsource code\n```\n", "source", "```text\nsource code\n```\n\n![[file.pdf]]")]
    [InlineData("# Body\n\n```text\nsource code", "source", "# Body\n\n![[file.pdf]]\n\n```text\nsource code")]
    [InlineData("# Body\n\ntags:\n  - actual\n\n# Next", "tags", "# Body\n\ntags:\n  - actual\n\n![[file.pdf]]\n\n# Next")]
    public void InsertMarkdownEmbeds_PreservesWholeMetadataAndCodeBlocks(string markdown, string caretText, string expected)
    {
        var index = markdown.IndexOf(caretText, StringComparison.Ordinal) + 2;
        Assert.Equal(expected, PdfDropImportService.InsertMarkdownEmbeds(markdown, ["![[file.pdf]]"], index));
    }

    [Fact]
    public void InsertMarkdownEmbeds_AppendsOutsideAnUnclosedHtmlComment()
    {
        const string markdown = "# Body\n\n<!-- temporary notes\n";

        var updated = PdfDropImportService.InsertMarkdownEmbeds(markdown, ["![[file.pdf]]"]);

        Assert.Equal("# Body\n\n![[file.pdf]]\n\n<!-- temporary notes\n", updated);
    }

    [Theory]
    [InlineData("---\ntitle: sample\n---\n\nBody", "title: sample")]
    [InlineData("Body\n\ntags:\n  - sample", "tags:\n  - sample")]
    [InlineData("Body\n\n```\nsample\n```", "```\nsample\n```")]
    [InlineData("Body\n\n```\nsample", "```\nsample")]
    [InlineData("Before `sample` after", "`sample`")]
    [InlineData("Before [sample](https://example.org) after", "[sample](https://example.org)")]
    [InlineData("Before ![[./sample.png]] after", "![[./sample.png]]")]
    public void EditorDropPreservesProtectedMarkdown(string markdown, string protectedText)
    {
        var caret = markdown.IndexOf("sample", StringComparison.Ordinal) + 2;
        var updated = AttachmentDropImportService.InsertMarkdownEmbeds(markdown, ["![[./new.GIF]]"], caret, atCaret: true);

        Assert.Contains(protectedText, updated);
        Assert.Contains("./new.GIF", MarkdownMetadataParser.ParseInlineEmbeddedMediaEmbeds(updated));
    }

    [Theory]
    [InlineData("**bold words**")]
    [InlineData("~~strike words~~")]
    [InlineData("A **bold text** paragraph")]
    [InlineData("# heading")]
    [InlineData("- list text")]
    [InlineData("> quoted text")]
    [InlineData("%% hidden ![[private.pdf]] %%")]
    [InlineData("%% hidden ![[private.pdf]]")]
    public void EditorDrop_PreservesFormattedBlocksAndComments(string markdown)
    {
        var result = AttachmentDropImportService.InsertMarkdownEmbeds(markdown, ["![[./new.pdf]]"], 4, atCaret: true);
        Assert.Contains(markdown, result);
        Assert.Equal(["./new.pdf"], MarkdownMetadataParser.ParseInlineEmbeddedMediaEmbeds(result));
    }

    private static string CreateTestRoot()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"NoteManager.App.Tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
