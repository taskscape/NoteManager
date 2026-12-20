using System.Diagnostics;
using NoteManager.App.Models;
using NoteManager.App.Services;
using NoteManager.Plugin.Infostacker;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Unit")]
public sealed class EmbeddedMediaReferenceTests
{
    [Fact]
    public void ParseInlineEmbeddedMediaEmbeds_SupportsSupportedImageFormatsAndPdf()
    {
        const string markdown =
            "![[first.PNG]]\n![[second.jpg|A photo]]\n![[third.JPEG#details]]\n![[fourth.bmp]]\n![[fifth.pdf]]";

        var references = MarkdownMetadataParser.ParseInlineEmbeddedMediaEmbeds(markdown);

        Assert.Equal(
            ["first.PNG", "second.jpg", "third.JPEG", "fourth.bmp", "fifth.pdf"],
            references);
    }

    [Fact]
    public void ParseInlineEmbeddedMediaEmbeds_KeepsCaseDistinctTargets()
    {
        var references = MarkdownMetadataParser.ParseInlineEmbeddedMediaEmbeds(
            "![[Report.pdf]]\n![[report.pdf]]\n![[Report.pdf]]");

        Assert.Equal(["Report.pdf", "report.pdf"], references);
    }

    [Fact]
    public void ParseInlineEmbeddedMediaEmbeds_IgnoresLiteralMarkdownAndPreservesAnActiveDuplicate()
    {
        const string markdown = "---\ntitle: '![[yaml.pdf]]'\n---\n\n<!--\n```\n![[comment.pdf]]\n-->"
            + "\n\n```\n![[chapter.pdf]]\n```\n\n`![[inline.pdf]]`\n\n    ![[indented.pdf]]"
            + "\n\n\\![[escaped.pdf]]\n\n![[chapter.pdf]]";

        Assert.Equal(["chapter.pdf"], MarkdownMetadataParser.ParseInlineEmbeddedMediaEmbeds(markdown));
    }

    [Fact]
    public void LoadFolder_EquivalentEmbedPathsShowOnePreview()
    {
        var root = Directory.CreateTempSubdirectory("NoteManager.PdfPreview").FullName;
        try
        {
            var pdf = Path.Combine(root, "Report.pdf");
            File.WriteAllText(pdf, "PDF");
            File.WriteAllText(Path.Combine(root, "note.md"), "![[Report.pdf]]\n![[./Report.pdf]]");

            var note = Assert.Single(MarkdownFolderService.LoadFolder(root).Notes);
            Assert.Equal(pdf, Assert.Single(note.EmbeddedMediaReferences).ResolvedPath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LoadFolder_MixedMediaEmbeds_AreResolvedInMarkdownOrder()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"NoteManager.App.Tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "assets"));
        try
        {
            File.WriteAllText(Path.Combine(root, "assets", "first.png"), "png");
            File.WriteAllText(Path.Combine(root, "assets", "second.jpg"), "jpg");
            File.WriteAllText(Path.Combine(root, "third.bmp"), "bmp");
            File.WriteAllText(Path.Combine(root, "appendix.pdf"), "pdf");
            File.WriteAllText(
                Path.Combine(root, "note.md"),
                "![[assets/first.png]]\n![[appendix.pdf]]\n![[assets/second.jpg]]\n![[third.bmp]]");

            var result = MarkdownFolderService.LoadFolder(root);
            var note = Assert.Single(result.Notes);

            Assert.Equal(
                [
                    EmbeddedMediaKind.Image,
                    EmbeddedMediaKind.Pdf,
                    EmbeddedMediaKind.Image,
                    EmbeddedMediaKind.Image
                ],
                note.EmbeddedMediaReferences.Select(reference => reference.Kind));
            Assert.Equal(
                ["first.png", "appendix.pdf", "second.jpg", "third.bmp"],
                note.EmbeddedMediaReferences.Select(reference => reference.FileName));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LoadFolder_OfficeDocumentEmbeds_AreResolvedInMarkdownOrder()
    {
        var root = Directory.CreateTempSubdirectory("NoteManager.DocumentEmbeds").FullName;
        try
        {
            var assetsFolder = Directory.CreateDirectory(Path.Combine(root, "assets")).FullName;
            string[] fileNames =
                ["Proposal.docx", "Budget.XLSX", "Brief.DOC", "Forecast.xls", "Slides.pptx", "Agenda.PpT"];
            var documentPaths = fileNames.Select(fileName => Path.Combine(assetsFolder, fileName)).ToArray();
            foreach (var path in documentPaths)
            {
                File.WriteAllText(path, "document");
            }

            File.WriteAllText(
                Path.Combine(root, "overview.md"),
                "![[assets/Proposal.docx]]\n![[Budget.XLSX]]\n![[Brief.DOC]]\n" +
                "![[Forecast.xls]]\n![[Slides.pptx]]\n![[Agenda.PpT]]");

            var note = Assert.Single(MarkdownFolderService.LoadFolder(root).Notes);

            Assert.Equal(
                documentPaths,
                note.EmbeddedMediaReferences.Select(reference => reference.ResolvedPath));
            Assert.All(
                note.EmbeddedMediaReferences,
                reference => Assert.Equal(EmbeddedMediaKind.Document, reference.Kind));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Protects automatic attachment discovery for both supported PDF naming
    /// conventions and non-previewable related-document formats.
    /// </summary>
    [Fact]
    public void LoadFolder_CorrespondingSiblingDocuments_AreAppendedAsAttachments()
    {
        // Arrange: only exact sibling basenames should correspond to note.md.
        var root = Path.Combine(
            Path.GetTempPath(),
            $"NoteManager.App.Tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "nested"));
        try
        {
            File.WriteAllText(Path.Combine(root, "note.md"), "# Note");
            File.WriteAllText(Path.Combine(root, "note.docx"), "docx");
            File.WriteAllText(Path.Combine(root, "note.pdf"), "pdf");
            File.WriteAllText(Path.Combine(root, "note.md.docx"), "docx");
            File.WriteAllText(Path.Combine(root, "note.md.pdf"), "pdf");
            File.WriteAllText(Path.Combine(root, "note-backup.pdf"), "unrelated");
            File.WriteAllText(Path.Combine(root, "nested", "note.pdf"), "not a sibling");

            // Act.
            var result = MarkdownFolderService.LoadFolder(root);
            var note = Assert.Single(result.Notes);

            // Assert: PDFs remain inline-capable while other documents receive cards.
            Assert.Equal(
                ["note.docx", "note.pdf", "note.md.docx", "note.md.pdf"],
                note.EmbeddedMediaReferences.Select(reference => reference.FileName));
            Assert.Equal(
                [
                    EmbeddedMediaKind.Document,
                    EmbeddedMediaKind.Pdf,
                    EmbeddedMediaKind.Document,
                    EmbeddedMediaKind.Pdf
                ],
                note.EmbeddedMediaReferences.Select(reference => reference.Kind));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void LoadFolder_CorrespondingPdfAndPdfMarkdown_AreAttachedInOrder(
        bool includePdf,
        bool includePdfMarkdown)
    {
        var root = Directory.CreateTempSubdirectory("NoteManager.RelatedPdf").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "note.md"), "# Note");
            File.WriteAllText(Path.Combine(root, "note.md.md"), "# Other note");
            File.WriteAllText(Path.Combine(root, "note.docx.md"), "# Converted Word document");
            File.WriteAllText(Path.Combine(root, "note-backup.pdf.md"), "# Backup note");
            var nested = Directory.CreateDirectory(Path.Combine(root, "nested"));
            File.WriteAllText(Path.Combine(nested.FullName, "note.pdf.md"), "# Other folder");

            var expected = new List<(string FileName, EmbeddedMediaKind Kind)>();
            if (includePdf)
            {
                File.WriteAllText(Path.Combine(root, "note.pdf"), "PDF");
                expected.Add(("note.pdf", EmbeddedMediaKind.Pdf));
            }

            if (includePdfMarkdown)
            {
                File.WriteAllText(Path.Combine(root, "note.pdf.md"), "# Converted PDF");
                expected.Add(("note.pdf.md", EmbeddedMediaKind.Document));
            }

            var note = MarkdownFolderService.LoadFolder(root).Notes.Single(note => note.FileName == "note.md");

            Assert.Equal(expected, note.EmbeddedMediaReferences.Select(reference => (reference.FileName, reference.Kind)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoadFolder_PdfMarkdownNote_FindsPdfAndPreservesExistingMatches(bool explicitEmbed)
    {
        var root = Directory.CreateTempSubdirectory("NoteManager.PdfMarkdown").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "note.pdf"), "PDF");
            File.WriteAllText(Path.Combine(root, "note.pdf.pdf"), "second PDF");
            File.WriteAllText(Path.Combine(root, "note.pdf.md.pdf"), "third PDF");
            File.WriteAllText(Path.Combine(root, "note.docx"), "unrelated document");
            File.WriteAllText(Path.Combine(root, "note.pdf.md"),
                explicitEmbed ? "![[./note.pdf]]" : "# Extracted text");
            File.WriteAllText(Path.Combine(root, "ordinary.md"), "# Ordinary note");
            File.WriteAllText(Path.Combine(root, "ordinary.pdf"), "PDF");

            var notes = MarkdownFolderService.LoadFolder(root).Notes;
            var companion = notes.Single(note => note.FileName == "note.pdf.md");
            Assert.Equal(3, companion.EmbeddedMediaReferences.Length);
            Assert.Equal(1, companion.EmbeddedMediaReferences.Count(reference => reference.FileName == "note.pdf"));
            Assert.Contains(companion.EmbeddedMediaReferences, reference => reference.FileName == "note.pdf.pdf");
            Assert.Contains(companion.EmbeddedMediaReferences, reference => reference.FileName == "note.pdf.md.pdf");
            Assert.All(companion.EmbeddedMediaReferences, reference => Assert.Equal(EmbeddedMediaKind.Pdf, reference.Kind));
            var ordinary = notes.Single(note => note.FileName == "ordinary.md");
            Assert.Equal("ordinary.pdf", Assert.Single(ordinary.EmbeddedMediaReferences).FileName);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Ensures a related PDF already authored as an inline embed is rendered
    /// once rather than repeated by automatic sibling discovery.
    /// </summary>
    [Fact]
    public void LoadFolder_EmbeddedCorrespondingPdf_DoesNotDuplicateAttachment()
    {
        // Arrange.
        var root = Path.Combine(
            Path.GetTempPath(),
            $"NoteManager.App.Tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "note.pdf"), "pdf");
            File.WriteAllText(Path.Combine(root, "note.md.pdf"), "second pdf");
            File.WriteAllText(Path.Combine(root, "note.md"), "![[note.pdf]]");

            // Act.
            var result = MarkdownFolderService.LoadFolder(root);
            var note = Assert.Single(result.Notes);

            // Assert: the explicit embed stays first and the second related PDF follows.
            Assert.Equal(
                ["note.pdf", "note.md.pdf"],
                note.EmbeddedMediaReferences.Select(reference => reference.FileName));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("invoice.docx", EmbeddedMediaKind.Document)]
    [InlineData("invoice.pdf", EmbeddedMediaKind.Pdf)]
    [InlineData(" invoice.docx", EmbeddedMediaKind.Document)]
    [InlineData(" invoice.pdf", EmbeddedMediaKind.Pdf)]
    [InlineData("%20invoice.docx", EmbeddedMediaKind.Document)]
    public void LoadFolder_ConversionSourceMetadata_ResolvesRenamedNoteAttachment(
        string sourceFileName,
        EmbeddedMediaKind expectedKind)
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            $"NoteManager.App.Tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, sourceFileName), "source");
            if (sourceFileName.StartsWith(' '))
            {
                File.WriteAllText(Path.Combine(root, sourceFileName.TrimStart()), "different source");
            }
            // The durable marker represents a converted note after it has been renamed from invoice.md to paid.md.
            var sourceMarker = $"<!-- notemanager-conversion-source: {Uri.EscapeDataString(sourceFileName)} -->";
            var inlineEmbed = expectedKind == EmbeddedMediaKind.Pdf
                ? $"\n\n![[{ObsidianEmbedTarget.EscapeLiteralPath(sourceFileName)}]]"
                : string.Empty;
            File.WriteAllText(Path.Combine(root, "paid.md"), sourceMarker + inlineEmbed);

            var note = Assert.Single(MarkdownFolderService.LoadFolder(root).Notes);

            var attachment = Assert.Single(note.EmbeddedMediaReferences);
            Assert.Equal(sourceFileName, attachment.FileName);
            Assert.Equal(expectedKind, attachment.Kind);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LoadFolder_InfersAttachmentsUsingEachNotesDirectoryIdentity()
    {
        var root = Directory.CreateTempSubdirectory("NoteManager.MixedCaseMedia").FullName;
        try
        {
            var mixed = Directory.CreateDirectory(Path.Combine(root, "mixed")).FullName;
            if (OperatingSystem.IsWindows())
            {
                using var enableCaseSensitive = Process.Start(new ProcessStartInfo
                {
                    FileName = "fsutil.exe",
                    ArgumentList = { "file", "SetCaseSensitiveInfo", mixed, "enable" },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                if (enableCaseSensitive is null || !enableCaseSensitive.WaitForExit(5000)
                    || enableCaseSensitive.ExitCode != 0)
                {
                    return;
                }
            }

            File.WriteAllText(Path.Combine(mixed, "Report.md"), "Uppercase note");
            var lowerNote = Path.Combine(mixed, "report.md");
            if (File.Exists(lowerNote))
            {
                return; // The test requires a directory capable of storing both names.
            }

            File.WriteAllText(lowerNote, "Lowercase note");
            var upperPdf = Path.Combine(mixed, "Report.pdf");
            var lowerPdf = Path.Combine(mixed, "report.pdf");
            File.WriteAllText(upperPdf, "Uppercase attachment");
            File.WriteAllText(lowerPdf, "Lowercase attachment");

            var upperFolder = Directory.CreateDirectory(Path.Combine(mixed, "Case")).FullName;
            var lowerFolder = Directory.CreateDirectory(Path.Combine(mixed, "case")).FullName;
            File.WriteAllText(Path.Combine(upperFolder, "Other.md"), "Unattached note");
            File.WriteAllText(Path.Combine(lowerFolder, "Other.pdf"), "Unrelated attachment");

            var rootUsesCaseAliases = FileSystemPathIdentity.GetComparer(root) == StringComparer.OrdinalIgnoreCase;
            if (rootUsesCaseAliases)
            {
                File.WriteAllText(Path.Combine(root, "Cover.md"), "Case-insensitive note");
                File.WriteAllText(Path.Combine(root, "cover.pdf"), "Case-insensitive attachment");
            }

            var notes = MarkdownFolderService.LoadFolder(root).Notes;
            Assert.Equal(upperPdf, ResolveOnlyAttachment("Report.md"));
            Assert.Equal(lowerPdf, ResolveOnlyAttachment("report.md"));
            const string shareMarkdown = "![[./Report.pdf]]\n\n![[./report.pdf]]";
            var sharing = new InfostackerPublishingService();
            var upperCase = notes.Single(note => note.FileName == "Report.md");
            Assert.Equal([upperPdf, lowerPdf], sharing.PreviewAttachments(upperCase, root, shareMarkdown)
                .Select(attachment => attachment.ResolvedPath));
            Assert.Empty(notes.Single(note => note.FileName == "Other.md").EmbeddedMediaReferences);
            if (rootUsesCaseAliases)
            {
                Assert.Equal(Path.Combine(root, "cover.pdf"), ResolveOnlyAttachment("Cover.md"));
            }

            string ResolveOnlyAttachment(string noteName) => Assert.Single(
                notes.Single(note => note.FileName == noteName).EmbeddedMediaReferences).ResolvedPath!;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Verifies that only PDFs gain an automatic inline preview; a related
    /// image without an explicit Markdown embed remains a document attachment.
    /// </summary>
    [Fact]
    public void LoadFolder_CorrespondingImage_IsShownAsDocumentAttachment()
    {
        // Arrange.
        var root = Path.Combine(
            Path.GetTempPath(),
            $"NoteManager.App.Tests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "note.md"), "# Note");
            File.WriteAllText(Path.Combine(root, "note.png"), "png");

            // Act.
            var result = MarkdownFolderService.LoadFolder(root);
            var note = Assert.Single(result.Notes);

            // Assert.
            var attachment = Assert.Single(note.EmbeddedMediaReferences);
            Assert.Equal("note.png", attachment.FileName);
            Assert.Equal(EmbeddedMediaKind.Document, attachment.Kind);
            Assert.Equal("1 related document", note.AttachmentDescription);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
