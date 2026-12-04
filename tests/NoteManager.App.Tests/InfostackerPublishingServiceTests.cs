using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using NoteManager.App.Models;
using NoteManager.App.Services;
using NoteManager.App.ViewModels;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Unit")]
public sealed class InfostackerPublishingServiceTests
{
    // These valid JSON values violate the publishing response contract in distinct ways and must remain recoverable.
    public static TheoryData<string> InvalidPublishingResponses => new()
    {
        "[]",
        "null",
        "\"not-an-object\"",
        "42",
        "true",
        "{}",
        "{\"id\":42}",
        "{\"id\":\"\"}",
        "{"
    };

    [Fact]
    public async Task PublishReviewedAsync_AppendsOnlyTheApprovedSiblingPdf()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "# Current edited Markdown");
        var chosen = vault.Write("Report.pdf", "original pdf");
        vault.Write("Report.md.pdf", "declined candidate");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        var publicUrl = await PublishWithSuggestionsAsync(service, notePath, vault.Path, chosen);

        Assert.Equal("https://example.test/sharing/public-note", publicUrl);
        Assert.NotNull(handler.RequestBody);
        Assert.Contains("# Current edited Markdown", handler.RequestBody);
        Assert.Contains("![[Report.pdf]]", handler.RequestBody);
        Assert.Contains("filename=Report.pdf", handler.RequestBody);
        Assert.DoesNotContain("declined candidate", handler.RequestBody);
        Assert.DoesNotContain("![[Report.md.pdf]]", handler.RequestBody);
    }

    [Fact]
    public async Task PublishAsync_LeavesTheExplicitPdfEmbedInItsAuthoredPosition()
    {
        using var vault = new TestVault();
        const string source = "# Current Markdown\n\n![[Report.pdf]]\n\n## Later edits\n\nThese notes came later.";
        var notePath = vault.Write("Report.md", source);
        vault.Write("Report.pdf", "original pdf");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        await service.PublishAsync(CreateNote(notePath), vault.Path);

        var published = Assert.IsType<string>(handler.RequestBody);
        var laterEditsIndex = published.IndexOf("These notes came later.", StringComparison.Ordinal);
        var originalEmbedIndex = published.IndexOf("![[Report.pdf]]", StringComparison.Ordinal);
        Assert.True(laterEditsIndex >= 0);
        Assert.InRange(originalEmbedIndex, 0, laterEditsIndex - 1);
        Assert.Equal(1, published.Split("![[Report.pdf]]", StringSplitOptions.None).Length - 1);
        Assert.Equal(source, File.ReadAllText(notePath));
    }

    [Fact]
    public async Task PublishAsync_MissingExplicitPdf_BlocksBeforeSendingTheRequest()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "# Note\n\n![[missing.pdf]]");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        var exception = await Assert.ThrowsAsync<InfostackerPublishingException>(
            () => service.PublishAsync(CreateNote(notePath), vault.Path));

        Assert.Contains("missing.pdf", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.RequestCount);
    }

    [Theory]
    [InlineData("Report.pdf")]
    [InlineData("'Report.pdf")]
    public async Task LegacyConversionEmbedDoesNotFallBackToAReplacementPdfOutsideTheNoteFolder(string filename)
    {
        using var vault = new TestVault();
        var markdown = $"# Converted\n\n<!-- notemanager-conversion-source: {Uri.EscapeDataString(filename)} -->\n\n![[{filename}]]";
        var notePath = vault.Write("nested/Note.md", markdown);
        var originalPdf = vault.Write($"nested/{filename}", "original bytes");
        vault.Write(filename, "unrelated bytes");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        var preview = Assert.Single(service.PreviewAttachments(CreateNote(notePath), vault.Path, markdown));
        Assert.Equal(originalPdf, preview.ResolvedPath);
        File.Delete(originalPdf);

        var loadedNote = Assert.Single(MarkdownFolderService.LoadFolder(vault.Path).Notes);
        Assert.Null(Assert.Single(loadedNote.EmbeddedMediaReferences).ResolvedPath);
        var error = await Assert.ThrowsAsync<InfostackerPublishingException>(() => service.PublishAsync(loadedNote, vault.Path));
        Assert.Contains(filename, error.Message);
        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(markdown, File.ReadAllText(notePath));
    }

    [Theory]
    [InlineData("```markdown\n![[missing.pdf]]\n![[Report.pdf]]  \n```")]
    [InlineData("    ![[missing.pdf]]\n    ![[Report.pdf]]  ")]
    [InlineData("Write `![[missing.pdf]]` or ``![[Report.pdf]]`` here.")]
    [InlineData("<!-- Text ![[missing.pdf]] and ![[Report.pdf]] -->")]
    [InlineData("A comment <!-- ![[missing.pdf]] --> can appear inline.")]
    [InlineData("[link](https://example.test/![[missing.pdf]])")]
    [InlineData("[link](https://example.test/ \"![[missing.pdf]]\")")]
    [InlineData("[link]: https://example.test/![[missing.pdf]]\n\n[link]")]
    [InlineData("![image](https://example.test/![[missing.pdf]])")]
    public async Task PublishReviewedAsync_KeepsPdfExamplesAndUploadsAnApprovedCompanion(string example)
    {
        using var vault = new TestVault();
        var source = $"# Examples\n\n{example}\n\nEnd of examples.";
        var notePath = vault.Write("Report.md", source);
        var companionPath = vault.Write("Report.pdf", "original pdf");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));
        var note = CreateNote(notePath);

        var attachment = Assert.Single(service.PreviewAttachments(note, vault.Path, source));
        Assert.Equal(companionPath, attachment.ResolvedPath);
        Assert.True(attachment.IsImplicit);

        await PublishWithSuggestionsAsync(service, notePath, vault.Path, companionPath);
        var published = Assert.IsType<string>(handler.RequestBody);
        Assert.Contains(example, published);
        Assert.Contains("End of examples.\n\n![[Report.pdf]]", published);
        Assert.Contains("filename=Report.pdf", published);
        Assert.Equal(source, File.ReadAllText(notePath));
    }

    [Fact]
    public async Task PublishReviewedAsync_ReviewsRequiredFileAndSkipsOversizedOrDeclinedOptionalFiles()
    {
        using var vault = new TestVault();
        const string markdown = "![[Oversized.docx]]\n\n![[Declined.docx]]\n\n![[Required.pdf]]";
        var note = vault.Write("Note.md", markdown);
        var oversized = vault.Write("Oversized.docx", "");
        using (var stream = File.OpenWrite(oversized))
        {
            stream.SetLength(100L * 1024 * 1024 + 1);
        }
        var declined = vault.Write("Declined.docx", "optional content");
        var required = vault.Write("Required.pdf", "required content");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        var review = await service.ReviewAttachmentsAsync(note, vault.Path, markdown, CancellationToken.None);
        Assert.False(review.Single(item => item.Attachment.ResolvedPath == oversized).Attachment.IsAvailable);
        Assert.True(review.Single(item => item.Attachment.ResolvedPath == required).Attachment.IsAvailable);
        Assert.True(review.Single(item => item.Attachment.ResolvedPath == declined).Attachment.IncludedByDefault);

        await service.PublishReviewedAsync(note, vault.Path, markdown, review, new HashSet<string>(),
            CancellationToken.None, new HashSet<string> { declined });
        Assert.Contains("filename=Required.pdf", handler.RequestBody);
        Assert.DoesNotContain("filename=Oversized.docx", handler.RequestBody);
        Assert.DoesNotContain("filename=Declined.docx", handler.RequestBody);
    }

    [Fact]
    public async Task PublishReviewedAsync_ReportsOversizedRequiredPdfInReview()
    {
        using var vault = new TestVault();
        const string markdown = "![[Required.pdf]]";
        var note = vault.Write("Note.md", markdown);
        using (var stream = File.OpenWrite(vault.Write("Required.pdf", "")))
        {
            stream.SetLength(100L * 1024 * 1024 + 1);
        }
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        var review = await service.ReviewAttachmentsAsync(note, vault.Path, markdown, CancellationToken.None);
        var attachment = Assert.Single(review).Attachment;
        Assert.False(attachment.IsAvailable);
        Assert.True(attachment.IsRequired);
        var failure = await Assert.ThrowsAsync<InfostackerPublishingException>(() => service.PublishReviewedAsync(
            note, vault.Path, markdown, review, new HashSet<string>(), CancellationToken.None));
        Assert.Contains("Required.pdf", failure.Message);
        Assert.Contains("100 MB", failure.Message);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task PublishReviewedAsync_PutsTheApprovedCompanionBeforeATrailingUnclosedFence()
    {
        using var vault = new TestVault();
        const string example = "```markdown\n![[missing.pdf]]  ";
        var notePath = vault.Write("Report.md", "# Example\n\n" + example);
        var chosen = vault.Write("Report.pdf", "original pdf");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        await PublishWithSuggestionsAsync(service, notePath, vault.Path, chosen);

        Assert.Contains("![[Report.pdf]]\n\n" + example, handler.RequestBody);
    }

    [Fact]
    public async Task PublishAsync_ExcludesCommentOnlyLinksAndUnapprovedSuggestions()
    {
        using var vault = new TestVault();
        const string markdown = "<!-- ![[Hidden.pdf]] -->\n\n<!-- notemanager-conversion-source: Conversion.docx -->\n\n![[Visible.pdf]]";
        var notePath = vault.Write("Report.md", markdown);
        vault.Write("Hidden.pdf", "hidden bytes");
        vault.Write("Report.pdf", "matching bytes");
        vault.Write("Conversion.docx", "conversion bytes");
        vault.Write("Visible.pdf", "visible bytes");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));
        var note = CreateNote(notePath);

        var preview = service.PreviewAttachments(note, vault.Path, markdown);
        Assert.Equal(["Visible.pdf", "Conversion.docx", "Report.pdf"], preview.Select(item => item.FileName));
        Assert.True(preview[1].IsConversionSource);
        await service.PublishAsync(note, vault.Path);

        Assert.Contains("visible bytes", handler.RequestBody);
        Assert.DoesNotContain("hidden bytes", handler.RequestBody);
        Assert.DoesNotContain("matching bytes", handler.RequestBody);
        Assert.DoesNotContain("conversion bytes", handler.RequestBody);
        Assert.Contains("<!-- ![[Hidden.pdf]] -->", handler.RequestBody);
    }

    [Fact]
    public async Task PublishAsync_UsesDifferentUploadNamesForFilesWhoseBasenamesCollide()
    {
        using var vault = new TestVault();
        const string markdown = "![[assets/Rules.pdf]]\n\n![[archive/rules.pdf#page=2|Second rulebook]]";
        var notePath = vault.Write("Note.md", markdown);
        vault.Write("assets/Rules.pdf", "first version");
        vault.Write("archive/rules.pdf", "second version");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        await service.PublishAsync(CreateNote(notePath), vault.Path);

        Assert.Contains("![[Rules.pdf]]", handler.RequestBody);
        Assert.Contains("![[rules (2).pdf#page=2|Second rulebook]]", handler.RequestBody);
        Assert.Contains("filename=Rules.pdf", handler.RequestBody);
        Assert.Contains("filename=\"rules (2).pdf\"", handler.RequestBody);
        Assert.Contains("first version", handler.RequestBody);
        Assert.Contains("second version", handler.RequestBody);
        Assert.Equal(markdown, File.ReadAllText(notePath));
    }

    [Fact]
    public async Task PublishReviewedAsync_ReportsMalformedTargetAndKeepsTheNextAttachment()
    {
        using var vault = new TestVault();
        const string markdown = "![[%20]] ![[Valid.pdf]]";
        var notePath = vault.Write("Note.md", markdown);
        var validPath = vault.Write("Valid.pdf", "valid PDF bytes");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        var review = await service.ReviewAttachmentsAsync(notePath, vault.Path, markdown, CancellationToken.None);
        Assert.Equal(2, review.Count);
        Assert.False(review[0].Attachment.IsAvailable);
        Assert.Equal("%20", review[0].Attachment.FileName);
        Assert.Equal(validPath, review[1].Attachment.ResolvedPath);

        await service.PublishReviewedAsync(notePath, vault.Path, markdown, review,
            new HashSet<string>(), CancellationToken.None);
        Assert.Contains("valid PDF bytes", handler.RequestBody);
    }

    [Fact]
    public void PreviewAttachments_UnclosedEmbedDoesNotConsumeTheNextEmbedOnTheSameLine()
    {
        using var vault = new TestVault();
        const string markdown = "![[unclosed syntax before ![[Valid.pdf]]";
        var notePath = vault.Write("Note.md", markdown);
        var file = vault.Write("Valid.pdf", "openable PDF");
        var service = new InfostackerPublishingService();

        Assert.Equal(file, Assert.Single(service.PreviewAttachments(CreateNote(notePath), vault.Path, markdown)).ResolvedPath);
    }

    [Theory]
    [InlineData("Proposal.docx", false)]
    [InlineData("Proposal.pdf", true)]
    public async Task PublishReviewedAsync_FreezesReadFailuresIdentifiedByReview(string filename, bool required)
    {
        using var vault = new TestVault();
        var markdown = $"![[{filename}]]\n\n![[Included.pdf]]";
        var notePath = vault.Write("Note.md", markdown);
        var lockedPath = vault.Write(filename, "locked bytes");
        vault.Write("Included.pdf", "included bytes");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        IReadOnlyList<InfostackerPublishingService.ReviewedAttachment> review;
        using (File.Open(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            review = await service.ReviewAttachmentsAsync(notePath, vault.Path, markdown, CancellationToken.None);
        }

        Assert.False(review[0].Attachment.IsAvailable);
        Assert.True(review[1].Attachment.IsAvailable);
        var send = () => service.PublishReviewedAsync(notePath, vault.Path, markdown, review,
            new HashSet<string>(), CancellationToken.None);
        if (required)
        {
            var failure = await Assert.ThrowsAsync<InfostackerPublishingException>(send);
            Assert.Contains(filename, failure.Message);
            Assert.Equal(0, handler.RequestCount);
        }
        else
        {
            await send();
            Assert.Contains("included bytes", handler.RequestBody);
            Assert.DoesNotContain("locked bytes", handler.RequestBody);
        }
    }

    [Fact]
    public async Task PublishAsync_BarePdfWithUniqueVaultWideMatch_UploadsThePreviewedFile()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("notes/Report.md", "![[appendix.pdf]]");
        var expectedPath = vault.Write("assets/appendix.pdf", "the uniquely matched document");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        // A unique nested basename follows the same shared policy in the editor, preview, and final upload.
        var editorReference = Assert.Single(MarkdownFolderService.LoadFolder(vault.Path).Notes
            .Single(note => note.SourceFilePath == notePath)
            .EmbeddedMediaReferences);
        var previewAttachment = Assert.Single(service.PreviewAttachments(
            CreateNote(notePath),
            vault.Path,
            File.ReadAllText(notePath)));
        await service.PublishAsync(CreateNote(notePath), vault.Path);

        Assert.Equal(expectedPath, editorReference.ResolvedPath);
        Assert.Equal(expectedPath, previewAttachment.ResolvedPath);
        Assert.True(previewAttachment.IsAvailable);
        Assert.Equal(1, handler.RequestCount);
        Assert.Contains("the uniquely matched document", handler.RequestBody);
    }

    /// <summary>
    /// Confirms root-qualified and note-qualified links retain their authored
    /// precedence while using the same resolver in preview and publication.
    /// </summary>
    [Theory]
    [InlineData("notes/Report.md", "assets/root.pdf", "assets/root.pdf")]
    [InlineData("notes/Report.md", "./note.pdf", "notes/note.pdf")]
    public async Task PublishAsync_QualifiedPdfLink_UploadsTheFileSelectedByEditorAndPreview(
        string noteRelativePath,
        string target,
        string attachmentRelativePath)
    {
        using var vault = new TestVault();
        var notePath = vault.Write(noteRelativePath, $"![[{target}]]");
        var expectedPath = vault.Write(attachmentRelativePath, $"contents of {attachmentRelativePath}");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        var editorReference = Assert.Single(MarkdownFolderService.LoadFolder(vault.Path).Notes
            .Single(note => note.SourceFilePath == notePath)
            .EmbeddedMediaReferences);
        var previewAttachment = Assert.Single(service.PreviewAttachments(
            CreateNote(notePath),
            vault.Path,
            File.ReadAllText(notePath)));
        await service.PublishAsync(CreateNote(notePath), vault.Path);

        Assert.Equal(expectedPath, editorReference.ResolvedPath);
        Assert.Equal(expectedPath, previewAttachment.ResolvedPath);
        Assert.True(previewAttachment.IsAvailable);
        Assert.Equal(1, handler.RequestCount);
        Assert.Contains($"contents of {attachmentRelativePath}", handler.RequestBody);
    }

    /// <summary>
    /// Ensures ambiguous bare basenames remain unavailable on every surface and
    /// give the author an explicit path correction instead of selecting a file.
    /// </summary>
    [Fact]
    public async Task PublishAsync_AmbiguousBarePdf_RejectsItWithAnExplicitPathCorrection()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "![[duplicate.pdf]]");
        vault.Write("assets/duplicate.pdf", "first");
        vault.Write("archive/duplicate.pdf", "second");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        var editorReference = Assert.Single(MarkdownFolderService.LoadFolder(vault.Path).Notes
            .Single(note => note.SourceFilePath == notePath)
            .EmbeddedMediaReferences);
        var previewAttachment = Assert.Single(service.PreviewAttachments(
            CreateNote(notePath),
            vault.Path,
            File.ReadAllText(notePath)));
        var exception = await Assert.ThrowsAsync<InfostackerPublishingException>(
            () => service.PublishAsync(CreateNote(notePath), vault.Path));

        Assert.Null(editorReference.ResolvedPath);
        Assert.Equal(previewAttachment.Issue, editorReference.Issue);
        Assert.False(previewAttachment.IsAvailable);
        Assert.Contains("ambiguous", previewAttachment.Issue, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("explicit vault-relative or note-relative path", exception.Message);
        Assert.Equal(0, handler.RequestCount);
    }

    /// <summary>
    /// Prevents a relative traversal from previewing or publishing a PDF that
    /// lives outside the selected vault, with a correction shown to the author.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishAsync_OutsideVaultPdf_RejectsItWithAVaultBoundedCorrection(bool absolute)
    {
        using var vault = new TestVault();
        var outsideFileName = $"outside-{Guid.NewGuid():N}.pdf";
        var outsidePath = Path.Combine(Path.GetDirectoryName(vault.Path)!, outsideFileName);
        File.WriteAllText(outsidePath, "external document");
        try
        {
            var target = absolute ? outsidePath : $"../{outsideFileName}";
            var notePath = vault.Write("Report.md", $"![[{target}]]");
            var handler = new CapturingHandler();
            using var client = new HttpClient(handler);
            var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

            var editorReference = Assert.Single(MarkdownFolderService.LoadFolder(vault.Path).Notes
                .Single(note => note.SourceFilePath == notePath)
                .EmbeddedMediaReferences);
            var previewAttachment = Assert.Single(service.PreviewAttachments(
                CreateNote(notePath),
                vault.Path,
                File.ReadAllText(notePath)));
            var exception = await Assert.ThrowsAsync<InfostackerPublishingException>(
                () => service.PublishAsync(CreateNote(notePath), vault.Path));

            Assert.Null(editorReference.ResolvedPath);
            Assert.Equal(target, editorReference.Target);
            Assert.Equal(previewAttachment.Issue, editorReference.Issue);
            Assert.False(previewAttachment.IsAvailable);
            Assert.Contains("outside the current folder", previewAttachment.Issue);
            Assert.Contains("move it into the folder", exception.Message);
            Assert.Equal(0, handler.RequestCount);
        }
        finally
        {
            // The external fixture is deliberately separate from the vault, so clean it up explicitly after verification.
            File.Delete(outsidePath);
        }
    }

    [Fact]
    public void PreviewAttachments_ShowsImplicitOriginalPdfBeforePublishing()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "# Draft");
        vault.Write("Report.pdf", "original pdf");
        var service = new InfostackerPublishingService();

        var attachments = service.PreviewAttachments(
            CreateNote(notePath),
            vault.Path,
            "# Draft");

        var attachment = Assert.Single(attachments);
        Assert.True(attachment.IsAvailable);
        Assert.True(attachment.IsPdf);
        Assert.True(attachment.IsImplicit);
        Assert.Equal("Report.pdf", attachment.FileName);
    }

    [Fact]
    public async Task PublishAsync_EncodedPdfFilenameWithFragmentAndAlias_UploadsTheLiteralPdf()
    {
        using var vault = new TestVault();
        const string pdfFileName = "report#[draft]%1.pdf";
        const string pdfContents = "the exact PDF content";
        var notePath = vault.Write(
            "Report.md",
            "![[report%23%5Bdraft%5D%251.pdf#page=3|Reader copy]]");
        vault.Write(pdfFileName, pdfContents);
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        var attachments = service.PreviewAttachments(
            CreateNote(notePath),
            vault.Path,
            File.ReadAllText(notePath));
        await service.PublishAsync(CreateNote(notePath), vault.Path);

        // Splitting markup before decode keeps the encoded # and brackets in the required PDF's filename.
        var attachment = Assert.Single(attachments);
        Assert.True(attachment.IsAvailable);
        Assert.True(attachment.IsPdf);
        Assert.Equal(pdfFileName, attachment.FileName);
        var requestBody = Assert.IsType<string>(handler.RequestBody);
        Assert.Contains(pdfFileName, requestBody);
        Assert.Contains(pdfContents, requestBody);
    }

    [Theory]
    [MemberData(nameof(InvalidPublishingResponses))]
    public async Task PublishAsync_InvalidPublishingResponse_ThrowsHandledPublishingException(string responseBody)
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "# Draft");
        var handler = new CapturingHandler(responseBody);
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        // Each malformed protocol payload must be converted to the recoverable exception consumed by the UI.
        var exception = await Assert.ThrowsAsync<InfostackerPublishingException>(
            () => service.PublishAsync(CreateNote(notePath), vault.Path));

        Assert.NotNull(exception);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task PublishAsync_StalledResponseBody_TimesOutAfterHeaders()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "# Draft");
        var handler = new StallingResponseHandler();
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var service = new InfostackerPublishingService(
            client,
            new Uri("https://example.test/"),
            TimeSpan.FromMilliseconds(50));

        // Headers are already available, so only the service-wide deadline can release this blocked body read.
        var exception = await Assert.ThrowsAsync<InfostackerPublishingException>(
            () => service.PublishAsync(CreateNote(notePath), vault.Path)
                .WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.Contains("timed out", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task PublishAsync_GrowingResponseBody_RejectsBodyLargerThanLimit()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "# Draft");
        var handler = new GrowingResponseHandler();
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        // The stream never ends and omits Content-Length, so byte counting must enforce the response limit.
        var exception = await Assert.ThrowsAsync<InfostackerPublishingException>(
            () => service.PublishAsync(CreateNote(notePath), vault.Path)
                .WaitAsync(TimeSpan.FromSeconds(2)));

        Assert.Contains("exceeds the 1 MB limit", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishSelectedNoteAsync_InvalidPublishingResponse_IsHandledAndRetainsEditorContent()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "# Initial draft");
        var handler = new CapturingHandler("[]");
        using var client = new HttpClient(handler);
        var publishingService = new InfostackerPublishingService(client, new Uri("https://example.test/"));
        var activityLog = new ApplicationActivityLog(vault.Path);
        using var viewModel = new MainViewModel(publishingService, activityLog);
        await viewModel.LoadMarkdownFolderAsync(vault.Path, notePath);
        await WaitForIndexAsync(viewModel);
        const string expectedContent = "# Updated draft\n\nContent that must remain available.";
        viewModel.SelectedNote!.PlainTextContent = expectedContent;

        // A bad response must surface as a normal publishing failure, not discard the in-memory editor content.
        var publicUrl = await viewModel.PublishSelectedNoteAsync();

        Assert.Null(publicUrl);
        Assert.Equal(expectedContent, viewModel.SelectedNote.PlainTextContent);
        Assert.Equal(expectedContent, File.ReadAllText(notePath));
        Assert.Contains("invalid publishing response", viewModel.ShareStatusText, StringComparison.OrdinalIgnoreCase);
        Assert.False(viewModel.IsPublishing);
        // The view model must retain the protocol failure details for support without escalating it to the dispatcher.
        var logPath = Path.Combine(
            vault.Path,
            $"{ApplicationActivityLog.LogFilePrefix}{DateTime.Today:yyyy-MM-dd}.log");
        var logContents = File.ReadAllText(logPath);
        Assert.Contains("Operation failed (Publishing a public link):", logContents);
        Assert.Contains(nameof(InfostackerPublishingException), logContents);
    }

    [Fact]
    public async Task PublishSelectedNoteAsync_StalledResponseBody_TimesOutAndRetainsEditorContent()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "# Initial draft");
        var handler = new StallingResponseHandler();
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var publishingService = new InfostackerPublishingService(
            client,
            new Uri("https://example.test/"),
            TimeSpan.FromMilliseconds(50));
        using var viewModel = new MainViewModel(publishingService, new ApplicationActivityLog(vault.Path));
        await viewModel.LoadMarkdownFolderAsync(vault.Path, notePath);
        await WaitForIndexAsync(viewModel);
        const string expectedContent = "# Updated draft\n\nContent that must remain available.";
        viewModel.SelectedNote!.PlainTextContent = expectedContent;

        // A bounded completion restores IsPublishing so the dialog can be closed without losing the editor draft.
        var publicUrl = await viewModel.PublishSelectedNoteAsync()
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Null(publicUrl);
        Assert.False(viewModel.IsPublishing);
        Assert.Equal(expectedContent, viewModel.SelectedNote.PlainTextContent);
        Assert.Equal(expectedContent, File.ReadAllText(notePath));
        Assert.Contains("timed out", viewModel.ShareStatusText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublishSelectedNoteAsync_UserCancellation_IsNotReportedAsATimeout()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "# Draft");
        var handler = new StallingResponseHandler();
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var publishingService = new InfostackerPublishingService(
            client,
            new Uri("https://example.test/"),
            TimeSpan.FromSeconds(10));
        using var viewModel = new MainViewModel(publishingService, new ApplicationActivityLog(vault.Path));
        await viewModel.LoadMarkdownFolderAsync(vault.Path, notePath);
        await WaitForIndexAsync(viewModel);

        var publishTask = viewModel.PublishSelectedNoteAsync();
        await handler.WaitForRequestAsync();
        // The dialog's Cancel action calls this method, so explicit cancellation must retain its distinct status.
        viewModel.CancelPublishing();
        var publicUrl = await publishTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Null(publicUrl);
        Assert.False(viewModel.IsPublishing);
        Assert.Contains("cancelled after the upload started", viewModel.ShareStatusText);
        Assert.Contains("may already have published", viewModel.ShareStatusText);
        Assert.False(viewModel.CanSubmitPublication);
        Assert.Null(await viewModel.PublishSelectedNoteAsync());
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task PublishReviewedNoteAsync_RefreshSelectsAnotherNote_RequiresNewReview()
    {
        using var vault = new TestVault();
        var originalPath = vault.Write("A.md", "![[A.pdf]]");
        vault.Write("A.pdf", "original attachment");
        var fallbackPath = vault.Write("B.md", "replacement note content");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        using var viewModel = new MainViewModel(
            new InfostackerPublishingService(client, new Uri("https://example.test/")),
            new ApplicationActivityLog(vault.Path));
        await viewModel.LoadMarkdownFolderAsync(vault.Path, originalPath);
        await WaitForIndexAsync(viewModel);
        var originalReview = Assert.IsType<MainViewModel.PublicationReview>(await viewModel.CreatePublicationReviewAsync());
        Assert.Equal("A.md", originalReview.NotePath);
        Assert.Equal("A.pdf", Assert.Single(viewModel.PublishAttachments).FileName);

        File.Delete(originalPath);
        await viewModel.RefreshMarkdownFolderAsync();
        Assert.Equal(fallbackPath, viewModel.SelectedNote!.SourceFilePath);
        Assert.Null(await viewModel.PublishReviewedNoteAsync(originalReview));
        Assert.Equal(0, handler.RequestCount);
        Assert.Contains("review the note again", viewModel.ShareStatusText);

        var fallbackReview = Assert.IsType<MainViewModel.PublicationReview>(await viewModel.CreatePublicationReviewAsync());
        Assert.Equal("B.md", fallbackReview.NotePath);
        Assert.Empty(viewModel.PublishAttachments);
        Assert.NotNull(await viewModel.PublishReviewedNoteAsync(fallbackReview));
        Assert.Equal(1, handler.RequestCount);
        Assert.Contains("replacement note content", handler.RequestBody);
        await WaitForIndexAsync(viewModel);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishReviewedNoteAsync_InFlightRefresh_CancelsOnlyForAChangedRevision(bool changeRevision)
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "Reviewed text");
        var handler = new PausingUploadHandler();
        using var client = new HttpClient(handler);
        using var viewModel = new MainViewModel(
            new InfostackerPublishingService(client, new Uri("https://example.test/")),
            new ApplicationActivityLog(vault.Path));
        await viewModel.LoadMarkdownFolderAsync(vault.Path, notePath);
        await WaitForIndexAsync(viewModel);
        var selectedBeforeRefresh = viewModel.SelectedNote;
        var review = Assert.IsType<MainViewModel.PublicationReview>(await viewModel.CreatePublicationReviewAsync());

        var pending = viewModel.PublishReviewedNoteAsync(review);
        await handler.Started.WaitAsync(TimeSpan.FromSeconds(5));
        if (changeRevision)
        {
            File.WriteAllText(notePath, "Changed text");
        }

        // A two-way selection binding can report deselection during list replacement.
        var changes = (System.Collections.Specialized.INotifyCollectionChanged)viewModel.NotesView;
        void ClearSelection(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
            => viewModel.SelectedNote = null;
        changes.CollectionChanged += ClearSelection;
        try
        {
            await viewModel.RefreshMarkdownFolderAsync();
        }
        finally
        {
            changes.CollectionChanged -= ClearSelection;
        }

        Assert.NotSame(selectedBeforeRefresh, viewModel.SelectedNote);
        handler.Complete();
        var publicUrl = await pending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(changeRevision ? null : "https://example.test/sharing/public-note", publicUrl);
        if (changeRevision)
        {
            Assert.Contains("cancelled after the upload started", viewModel.ShareStatusText);
        }

        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task PublishReviewedNoteAsync_ResponseLostAfterAcceptance_BlocksRetryAcrossReviewsAndRestarts()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "# Reviewed");
        var attemptDirectory = Path.Combine(vault.Path, "pending-attempts");
        var handler = new SimulatedPublishingHandler(loseResponse: true);
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"), null, attemptDirectory);
        using var viewModel = new MainViewModel(service, new ApplicationActivityLog(vault.Path));
        await viewModel.LoadMarkdownFolderAsync(vault.Path, notePath);
        await WaitForIndexAsync(viewModel);
        var review = Assert.IsType<MainViewModel.PublicationReview>(await viewModel.CreatePublicationReviewAsync());

        Assert.Null(await viewModel.PublishReviewedNoteAsync(review));
        Assert.False(viewModel.CanSubmitPublication);
        Assert.Contains("may already have published", viewModel.ShareStatusText);
        Assert.Null(await viewModel.PublishReviewedNoteAsync(review));
        Assert.Null(await viewModel.PublishSelectedNoteAsync());

        var restarted = new InfostackerPublishingService(client, new Uri("https://example.test/"), null, attemptDirectory);
        var held = await Assert.ThrowsAsync<InfostackerPublishingException>(() => restarted.PublishAsync(CreateNote(notePath), vault.Path));
        Assert.True(held.OutcomeUnknown);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task PublishAsync_DefinitiveRejection_AllowsAnotherAttempt()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "# Reviewed");
        var handler = new SimulatedPublishingHandler(loseResponse: false);
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"), null, Path.Combine(vault.Path, "pending"));

        var rejected = await Assert.ThrowsAsync<InfostackerPublishingException>(() => service.PublishAsync(CreateNote(notePath), vault.Path));
        Assert.False(rejected.OutcomeUnknown);
        Assert.Equal("https://example.test/sharing/retry", await service.PublishAsync(CreateNote(notePath), vault.Path));
        Assert.Equal(2, handler.RequestCount);
    }

    [Theory]
    [InlineData(false, HttpRequestError.NameResolutionError)]
    [InlineData(true, HttpRequestError.NameResolutionError)]
    [InlineData(false, HttpRequestError.ConnectionError)]
    [InlineData(true, HttpRequestError.ConnectionError)]
    public async Task PublishAsync_ProvenConnectionFailureClearsMarkerOnlyBeforeTheBodyStarts(
        bool sentBody, HttpRequestError error)
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Note.md", "note");
        var handler = new SimulatedConnectionFailureHandler(sentBody, error);
        using var client = new HttpClient(handler);
        var pendingDirectory = Path.Combine(vault.Path, "pending");
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"), null, pendingDirectory);
        var note = CreateNote(notePath);

        var firstFailure = await Assert.ThrowsAsync<InfostackerPublishingException>(() => service.PublishAsync(note, vault.Path));
        Assert.Equal(sentBody, firstFailure.OutcomeUnknown);

        var restarted = new InfostackerPublishingService(client, new Uri("https://example.test/"), null, pendingDirectory);
        if (sentBody)
        {
            var failure = await Assert.ThrowsAsync<InfostackerPublishingException>(() => restarted.PublishAsync(note, vault.Path));
            Assert.True(failure.OutcomeUnknown);
            Assert.Equal(1, handler.RequestCount);
        }
        else
        {
            Assert.Equal("https://example.test/sharing/retry", await restarted.PublishAsync(note, vault.Path));
            Assert.Equal(2, handler.RequestCount);
        }
    }

    [Fact]
    public async Task PublishReviewedNoteAsync_SameLengthAttachmentReplacement_RequiresNewReview()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "![[appendix.pdf]]");
        var attachmentPath = vault.Write("appendix.pdf", "reviewed attachment");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        using var viewModel = new MainViewModel(
            new InfostackerPublishingService(client, new Uri("https://example.test/")),
            new ApplicationActivityLog(vault.Path));
        await viewModel.LoadMarkdownFolderAsync(vault.Path, notePath);
        await WaitForIndexAsync(viewModel);
        var review = Assert.IsType<MainViewModel.PublicationReview>(await viewModel.CreatePublicationReviewAsync());

        var timestamp = File.GetLastWriteTimeUtc(attachmentPath);
        var replacementPath = vault.Write("replacement.tmp", "replaced attachment");
        File.Move(replacementPath, attachmentPath, overwrite: true);
        File.SetLastWriteTimeUtc(attachmentPath, timestamp);

        Assert.Null(await viewModel.PublishReviewedNoteAsync(review));
        Assert.Equal(0, handler.RequestCount);
        Assert.Contains("attachments changed", viewModel.ShareStatusText);
    }

    [Fact]
    public async Task PublishReviewedNoteAsync_AttachmentChangesDuringSend_UploadsVerifiedSnapshot()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "![[appendix.pdf]]");
        var attachmentPath = vault.Write("appendix.pdf", "reviewed attachment");
        var handler = new CapturingHandler(beforeRead: () => File.WriteAllText(attachmentPath, "replaced attachment"));
        using var client = new HttpClient(handler);
        using var viewModel = new MainViewModel(
            new InfostackerPublishingService(client, new Uri("https://example.test/")),
            new ApplicationActivityLog(vault.Path));
        await viewModel.LoadMarkdownFolderAsync(vault.Path, notePath);
        await WaitForIndexAsync(viewModel);
        var review = Assert.IsType<MainViewModel.PublicationReview>(await viewModel.CreatePublicationReviewAsync());

        Assert.NotNull(await viewModel.PublishReviewedNoteAsync(review));
        Assert.Contains("reviewed attachment", handler.RequestBody);
        Assert.DoesNotContain("replaced attachment", handler.RequestBody);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishReviewedNoteAsync_SavedTextOrAttachmentsChange_RequiresNewReview(bool changeText)
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "Reviewed");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        using var viewModel = new MainViewModel(
            new InfostackerPublishingService(client, new Uri("https://example.test/")),
            new ApplicationActivityLog(vault.Path));
        await viewModel.LoadMarkdownFolderAsync(vault.Path, notePath);
        await WaitForIndexAsync(viewModel);
        var review = Assert.IsType<MainViewModel.PublicationReview>(await viewModel.CreatePublicationReviewAsync());

        if (changeText)
        {
            File.WriteAllText(notePath, "Externally updated");
        }
        else
        {
            vault.Write("Report.pdf", "An attachment that was never reviewed");
        }

        Assert.Null(await viewModel.PublishReviewedNoteAsync(review));
        Assert.Equal(0, handler.RequestCount);
        Assert.Contains("review the note again", viewModel.ShareStatusText);
    }

    [Fact]
    public async Task CopyPublishedPublicLinkAsync_KeepsTheLinkAfterClipboardFailureAndDoesNotUploadAgain()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "Contents");
        var handler = new CapturingHandler();
        using var client = new HttpClient(handler);
        using var viewModel = new MainViewModel(
            new InfostackerPublishingService(client, new Uri("https://example.test/")),
            new ApplicationActivityLog(vault.Path));
        await viewModel.LoadMarkdownFolderAsync(vault.Path, notePath);
        await WaitForIndexAsync(viewModel);
        var review = Assert.IsType<MainViewModel.PublicationReview>(await viewModel.CreatePublicationReviewAsync());
        var publicUrl = Assert.IsType<string>(await viewModel.PublishReviewedNoteAsync(review));

        await viewModel.CopyPublishedPublicLinkAsync(review, copyToClipboard: null);
        Assert.Contains("clipboard is unavailable", viewModel.ShareStatusText);
        Assert.Equal(publicUrl, viewModel.PublishedPublicUrl);
        Assert.True(viewModel.HasPublishedPublicUrl);

        await viewModel.CopyPublishedPublicLinkAsync(
            review, _ => Task.FromException(new InvalidOperationException("Clipboard busy")));
        Assert.Contains("Clipboard busy", viewModel.ShareStatusText);
        Assert.Equal(publicUrl, viewModel.PublishedPublicUrl);
        Assert.Contains(publicUrl, viewModel.StatusText);

        await viewModel.CopyPublishedPublicLinkAsync(review, copiedUrl =>
        {
            Assert.Equal(publicUrl, copiedUrl);
            return Task.CompletedTask;
        });
        Assert.Contains("copied to the clipboard", viewModel.ShareStatusText);
        Assert.Null(await viewModel.PublishReviewedNoteAsync(review));
        Assert.Equal(1, handler.RequestCount);
    }

    private static async Task<string> PublishWithSuggestionsAsync(
        InfostackerPublishingService service, string notePath, string vaultRoot, params string[] included)
    {
        var markdown = File.ReadAllText(notePath);
        var review = await service.ReviewAttachmentsAsync(notePath, vaultRoot, markdown, CancellationToken.None);
        return await service.PublishReviewedAsync(notePath, vaultRoot, markdown, review,
            included.ToHashSet(StringComparer.Ordinal), CancellationToken.None);
    }

    private static NoteItem CreateNote(string path) => new()
    {
        Title = Path.GetFileName(path),
        Subtitle = "Markdown note",
        FileName = Path.GetFileName(path),
        Size = "0 B",
        Date = "01.01.2026",
        Notebook = "Test",
        ThumbnailKind = ThumbnailKind.Markdown,
        DocumentHeading = "Report",
        DocumentSubheading = path,
        Paragraphs = [],
        Tags = [],
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow,
        SizeBytes = 0,
        ModifiedAt = "01.01.2026 00:00",
        IsMarkdownFile = true,
        SourceFilePath = path
    };

    private static async Task WaitForIndexAsync(MainViewModel viewModel)
    {
        // Publishing schedules indexing after saving, so wait before the temporary vault is deleted.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (viewModel.IsIndexing && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.False(viewModel.IsIndexing);
    }

    private sealed class CapturingHandler(
        string responseBody = "{\"id\":\"public-note\"}", Action? beforeRead = null) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string? RequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            beforeRead?.Invoke();
            RequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                // A configurable response body makes protocol-shape regressions testable without a live service.
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class PausingUploadHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _continue = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void Complete() => _continue.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            await _continue.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"public-note\"}", Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class SimulatedPublishingHandler(bool loseResponse) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await request.Content!.CopyToAsync(Stream.Null, cancellationToken);
            if (++RequestCount == 1)
            {
                if (loseResponse)
                {
                    throw new HttpRequestException("Simulated lost response after publication.");
                }

                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"retry\"}") };
        }
    }

    private sealed class SimulatedConnectionFailureHandler(bool sentBody, HttpRequestError error) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (++RequestCount == 1)
            {
                if (sentBody)
                {
                    await request.Content!.CopyToAsync(Stream.Null, cancellationToken);
                }

                throw new HttpRequestException(error, "Simulated connection failure.", error == HttpRequestError.ConnectionError
                    ? new SocketException((int)SocketError.ConnectionRefused)
                    : null);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"retry\"}") };
        }
    }

    private sealed class StallingResponseHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _requestStarted = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public int RequestCount { get; private set; }

        public Task WaitForRequestAsync() => _requestStarted.Task;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            // Return successful headers immediately while the stream waits for the service's linked cancellation token.
            _requestStarted.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream())
            });
        }
    }

    private sealed class GrowingResponseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            // No Content-Length models a peer that keeps appending data after valid response headers.
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new GrowingStream())
            });
        }
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) => WaitForCancellationAsync(cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) => WaitForCancellationAsync(cancellationToken);

        private static async ValueTask<int> WaitForCancellationAsync(CancellationToken cancellationToken)
        {
            // The artificial body produces no bytes and completes only when the linked operation deadline cancels it.
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class GrowingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => WriteChunk(buffer.AsSpan(offset, count));
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) => Task.FromResult(WriteChunk(buffer.AsSpan(offset, count)));

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) => ValueTask.FromResult(WriteChunk(buffer.Span));

        private static int WriteChunk(Span<byte> buffer)
        {
            // Repeated non-JSON bytes model an indefinitely growing response without predeclaring its size.
            buffer.Fill((byte)'x');
            return buffer.Length;
        }
    }

    private sealed class TestVault : IDisposable
    {
        public TestVault()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"NoteManager.InfostackerTests.{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string Write(string relativePath, string contents)
        {
            var path = System.IO.Path.Combine(
                Path,
                relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
            return path;
        }

        public void Dispose()
        {
            // Folder indexing can release SQLite's file handle just after the view model reports completion on Windows.
            for (var attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    Directory.Delete(Path, recursive: true);
                    return;
                }
                catch (IOException) when (attempt < 19)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }
}
