using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using NoteManager.App.Models;
using NoteManager.App.Services;
using NoteManager.App.ViewModels;
using NoteManager.Plugin.Infostacker;
using NoteManager.Plugins;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Unit")]
public sealed class InfostackerPublishingServiceTests
{
    private const string Id = "86f9d16d-489a-40c8-8133-ea7885acbb9e";
    private const string Url = "https://example.test/sharing/" + Id;
    private const string SuccessJson = "{\"id\":\"" + Id + "\"}";

    [Fact]
    public async Task PluginDiscoveryAndLifecycleControlAccessToSharing()
    {
        using var vault = new TestVault();
        var note = vault.Write("Note.md", "Draft");
        var catalog = new PluginCatalog();
        Assert.Empty(catalog.Discover(vault.Path));
        var folder = Directory.CreateDirectory(Path.Combine(vault.Path, "Plugins", "Infostacker"));
        var assembly = typeof(InfostackerPlugin).Assembly.Location;
        File.Copy(assembly, Path.Combine(folder.FullName, Path.GetFileName(assembly)));
        var entry = Assert.Single(catalog.Discover(vault.Path));
        Assert.Null(entry.LoadError);
        await using var plugin = Assert.IsAssignableFrom<INoteSharingPlugin>(entry.Instance);
        Assert.True(plugin.Metadata.EnabledByDefault);
        Assert.Equal("infostacker", plugin.Metadata.Id);
        Assert.Null(plugin.Publisher);

        using var model = new MainViewModel();
        await model.LoadMarkdownFolderAsync(vault.Path, note);
        await WaitForIndexAsync(model);
        Assert.False(model.IsSharingAvailable);
        Assert.False(model.CanPublishSelectedNote);
        Assert.False(model.ShareCommand.CanExecute(null));
        Assert.Null(await model.CreatePublicationReviewAsync());

        var context = new PluginHostContext(vault.Path, folder.FullName, _ => Task.FromResult(true), _ => { })
            { InfostackerBaseUri = new Uri("https://example.test/tenant/") };
        await plugin.StartAsync(context);
        var first = Assert.IsAssignableFrom<INotePublisher>(plugin.Publisher);
        Assert.Equal($"https://example.test/tenant/sharing/{Id}", first.NoteUri(Guid.Parse(Id)).AbsoluteUri);
        model.SetPublisher(first);
        Assert.True(model.IsSharingAvailable);
        Assert.True(model.CanPublishSelectedNote);
        var review = Assert.IsType<MainViewModel.PublicationReview>(await model.CreatePublicationReviewAsync());
        model.IsSharePanelOpen = true;
        await plugin.StopAsync();
        model.SetPublisher(plugin.Publisher);
        Assert.Null(plugin.Publisher);
        Assert.False(model.IsSharePanelOpen);
        Assert.False(model.CanSubmitPublication);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            first.ReviewAttachmentsAsync(note, vault.Path, "Draft", CancellationToken.None));

        await plugin.StartAsync(context);
        Assert.NotSame(first, plugin.Publisher);
        model.SetPublisher(plugin.Publisher);
        Assert.Null(await model.PublishReviewedNoteAsync(review));
    }

    [Fact]
    public async Task DisablingSharingCancelsAnUploadAndClearsTheOldReview()
    {
        using var vault = new TestVault();
        var file = vault.Write("Plan.md", "![[picture.png]]");
        vault.Write("picture.png", "photo");
        var handler = new PausingUploadHandler();
        using var client = new HttpClient(handler);
        using var model = new MainViewModel(new InfostackerPublishingService(client, new Uri("https://example.test/")),
            new ApplicationActivityLog(vault.Path));
        await model.LoadMarkdownFolderAsync(vault.Path, file);
        await WaitForIndexAsync(model);
        var task = model.PublishSelectedNoteAsync();
        await handler.Started.WaitAsync(TimeSpan.FromSeconds(5));

        model.SetPublisher(null);

        Assert.Null(await task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(model.IsPublishing);
        Assert.False(model.IsSharingAvailable);
        Assert.Empty(model.PublishAttachments);
        Assert.Null(model.PublishedPublicUrl);
        Assert.Empty(model.ShareStatusText);
    }

    // Invalid responses must remain recoverable.
    public static TheoryData<string> InvalidPublishingResponses => new()
    {
        "[]",
        "null",
        "\"not-an-object\"",
        "42",
        "true",
        "{\"id\":\"not-a-guid\"}",
        "{\"id\":\"00000000-0000-0000-0000-000000000000\"}",
        "{}",
        "{\"id\":42}",
        "{\"id\":\"\"}",
        "{"
    };

    [Fact]
    public async Task GuardedPublishMatchesPluginFingerprintAndKeepsPrivateMetadataOffTheWire()
    {
        using var vault = new TestVault();
        const string body = "Cafe\u0301\r\n<>&+ ✨🚀\t\"\\\u001b\r![[picture.jpg]]";
        const string key = "1234567890abcdef1234567890abcdef";
        var file = vault.Write("Re\u0301sume\u0301/Plan.md", body + $"\r\n\r\n%% infostacker:pending {key} %%");
        vault.Write("picture.jpg", "photo");
        var handler = new ProtocolHandler(Success());
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/tenant"));

        Assert.Equal($"https://example.test/tenant/sharing/{Id}", await service.PublishAsync(CreateNote(file), vault.Path));

        var post = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal("/tenant/sharing/publish", post.Path);
        Assert.Equal(key, post.Key);
        // Computed with the plugin's UTF-8 JSON.stringify([NFC(path), NFC(LF(body))]).
        Assert.Equal("38d7a5c0da3992ff8a8ad66e6f14aba842800b4456281afe7cf83ac726f58d0a", post.Fingerprint);
        Assert.Null(post.IfMatch);
        Assert.Contains("Plan\n\n" + body, post.Body);
        Assert.Contains("name=markdown", post.Body);
        Assert.Contains("name=files", post.Body);
        Assert.DoesNotContain("infostacker:", post.Body);
        Assert.DoesNotContain(key, post.Body);
        Assert.DoesNotContain(vault.Path, post.Body);
    }

    [Fact]
    public async Task SavedPublicationUsesConditionalPutAcrossRestartsAndRotatesTheTag()
    {
        using var vault = new TestVault();
        var note = CreateNote(vault.Write("Plan.md", "one"));
        var storage = Path.Combine(vault.Path, "receipts");
        var handler = new ProtocolHandler(Success(), Success(version: "\"v2\""), Success(version: "\"v3\""));
        using var client = new HttpClient(handler);
        InfostackerPublishingService Restart() => new(client, new Uri("https://example.test/"), null, storage);

        Assert.Equal(Url, await Restart().PublishAsync(note, vault.Path));
        SaveThroughEditor(Restart(), note.SourceFilePath, "two");
        Assert.Equal(Url, await Restart().PublishAsync(note, vault.Path));
        SaveThroughEditor(Restart(), note.SourceFilePath, "three");
        Assert.Equal(Url, await Restart().PublishAsync(note, vault.Path));

        Assert.Matches("^[a-f0-9]{32}$", handler.Requests[0].Key);
        Assert.Equal(["\"v1\"", "\"v2\""], handler.Requests.Skip(1).Select(request => request.IfMatch));
        Assert.All(handler.Requests.Skip(1), request =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            Assert.Equal($"/sharing/{Id}", request.Path);
            Assert.Null(request.Key);
            Assert.Null(request.Fingerprint);
        });
        Assert.Contains("Plan\n\nthree", handler.Requests[2].Body);
    }

    [Fact]
    public async Task StaleEditRequiresReviewAndNeverRetriesAutomatically()
    {
        using var vault = new TestVault();
        var file = vault.Write("Plan.md", $"My draft\n\n%% infostacker:published {Id} %%");
        var handler = new ProtocolHandler(Success("<html>remote</html>"),
            new HttpResponseMessage(HttpStatusCode.PreconditionFailed),
            Success("<html>other edit</html>", "\"v2\""), Success(version: "\"v3\""));
        using var client = new HttpClient(handler);
        using var model = new MainViewModel(new InfostackerPublishingService(client, new Uri("https://example.test/")),
            new ApplicationActivityLog(vault.Path));
        await model.LoadMarkdownFolderAsync(vault.Path, file);
        await WaitForIndexAsync(model);

        var connect = Assert.IsType<MainViewModel.PublicationReview>(await model.CreatePublicationReviewAsync());
        Assert.Empty(handler.Requests);
        Assert.Contains("Verify", model.ShareActionText);
        Assert.Equal(Url, await model.PublishReviewedNoteAsync(connect));
        var verify = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, verify.Method);
        Assert.True(verify.NoCache);
        Assert.Null(verify.Body);
        Assert.False(model.CanSavePublicLinkInNote);

        var update = Assert.IsType<MainViewModel.PublicationReview>(await model.CreatePublicationReviewAsync());
        Assert.Contains("Update", model.ShareActionText);
        Assert.Null(await model.PublishReviewedNoteAsync(update));
        Assert.Equal(Url, model.CurrentPublicVersionUrl);
        Assert.True(model.RequiresVersionReview);
        Assert.False(model.CanSubmitPublication);
        Assert.Null(await model.PublishReviewedNoteAsync(update));
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal("\"v1\"", handler.Requests[1].IfMatch);
        Assert.Equal(HttpMethod.Get, handler.Requests[2].Method);

        model.HasReviewedPublicVersion = true;
        Assert.Equal(Url, await model.PublishReviewedNoteAsync(update));
        Assert.False(model.RequiresVersionReview);
        Assert.Equal("\"v2\"", handler.Requests[3].IfMatch);
        Assert.DoesNotContain(Id, handler.Requests[3].Body);
        Assert.DoesNotContain("infostacker:", handler.Requests[3].Body);
    }

    [Fact]
    public async Task SavingAMarkerIsExplicitAndASecondDeviceCanVerifyItWithoutAttachments()
    {
        using var vault = new TestVault();
        const string source = "# Original\r\n\r\n![[Required.pdf]]";
        var file = vault.Write("Plan.md", source);
        var pdf = vault.Write("Required.pdf", "PDF");
        var handler = new ProtocolHandler(Success(), Success("<html>remote</html>"));
        using var client = new HttpClient(handler);
        using var model = new MainViewModel(new InfostackerPublishingService(client, new Uri("https://example.test/")),
            new ApplicationActivityLog(vault.Path));
        await model.LoadMarkdownFolderAsync(vault.Path, file);
        await WaitForIndexAsync(model);
        var review = Assert.IsType<MainViewModel.PublicationReview>(await model.CreatePublicationReviewAsync());

        Assert.Equal(Url, await model.PublishReviewedNoteAsync(review));
        Assert.Equal(source, File.ReadAllText(file));
        Assert.True(model.CanSavePublicLinkInNote);
        model.SavePublicLinkInNote(review);
        await WaitForIndexAsync(model);

        Assert.Equal($"{source}\r\n\r\n%% infostacker:published {Id} %%", File.ReadAllText(file));
        Assert.Equal(File.ReadAllText(file), model.SelectedNote!.PlainTextContent);
        Assert.False(model.SelectedNote.IsDirty);
        Assert.False(model.CanSavePublicLinkInNote);
        File.Delete(pdf);
        var device = new InfostackerPublishingService(client, new Uri("https://example.test/"));
        Assert.Equal(Url, await device.PublishAsync(CreateNote(file), vault.Path));
        Assert.Equal([HttpMethod.Post, HttpMethod.Get], handler.Requests.Select(request => request.Method));
    }

    [Theory]
    [InlineData("%% infostacker:pending private %%")]
    [InlineData("%% infostacker:published " + Id + " %%\n\n%% infostacker:published " + Id + " %%")]
    public async Task InvalidOrConflictingMarkersAreNeverUploaded(string text)
    {
        using var vault = new TestVault();
        var handler = new ProtocolHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));
        var note = CreateNote(vault.Write("Note.md", text));

        await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(note, vault.Path));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("W/\"weak\"")]
    [InlineData("*")]
    [InlineData("unquoted")]
    public async Task PublicationNeedsASpecificStrongVersion(string? tag)
    {
        using var vault = new TestVault();
        var response = Success();
        response.Headers.Remove("ETag");
        if (tag is not null)
        {
            response.Headers.TryAddWithoutValidation("ETag", tag);
        }
        var handler = new ProtocolHandler(response, Success());
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));
        var note = CreateNote(vault.Write("Note.md", "Draft"));

        var error = await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(note, vault.Path));
        Assert.Contains("ETag", error.Message);
        Assert.True(error.OutcomeUnknown);
        Assert.Equal(Url, await service.PublishAsync(note, vault.Path));
        Assert.Equal(handler.Requests[0].Key, handler.Requests[1].Key);
    }

    [Theory]
    [InlineData(409, "note_already_published", "Sync the note")]
    [InlineData(409, null, "different content")]
    [InlineData(404, "note_not_found", "removed")]
    [InlineData(404, null, "HTTP 404")]
    [InlineData(410, null, "removed")]
    [InlineData(428, null, "If-Match")]
    [InlineData(429, null, "after 7 seconds")]
    [InlineData(503, null, "after 7 seconds")]
    [InlineData(413, null, "100 MB")]
    public async Task PublicationErrorsProvideRecoveryGuidanceWithoutFallingBack(int status, string? code, string expected)
    {
        using var vault = new TestVault();
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent($"{{\"code\":\"{code}\",\"detail\":\"secret\"}}", Encoding.UTF8, "application/problem+json"),
            Headers = { RetryAfter = new(TimeSpan.FromSeconds(7)) }
        };
        var handler = new ProtocolHandler(response);
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));
        var note = CreateNote(vault.Write("Note.md", "Draft"));

        var error = await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(note, vault.Path));
        Assert.False(error.OutcomeUnknown);
        Assert.Contains(expected, error.Message);
        Assert.DoesNotContain("secret", error.Message);
        Assert.Equal("/sharing/publish", Assert.Single(handler.Requests).Path);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task BusyResponseKeepsTheSameKeyAndReviewedUpload(HttpStatusCode status)
    {
        using var vault = new TestVault();
        var note = CreateNote(vault.Write("Note.md", "![[chart.png]]"));
        vault.Write("chart.png", "chart");
        var handler = new ProtocolHandler(new HttpResponseMessage(status), Success());
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(note, vault.Path));
        vault.Write("chart.png", "other");
        await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(note, vault.Path));
        Assert.Single(handler.Requests);
        vault.Write("chart.png", "chart");
        Assert.Equal(Url, await service.PublishAsync(note, vault.Path));
        Assert.Equal(handler.Requests[0].Key, handler.Requests[1].Key);
        Assert.Equal(handler.Requests[0].Fingerprint, handler.Requests[1].Fingerprint);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAnExplicitMissingNoteAllowsANewPublicationOnTheNextReview(bool confirmed)
    {
        using var vault = new TestVault();
        var note = CreateNote(vault.Write("Note.md", "one"));
        var missing = new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("{\"code\":\"note_not_found\"}", Encoding.UTF8,
                confirmed ? "application/problem+json" : "text/html")
        };
        var handler = new ProtocolHandler(Success(), missing, Success());
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        Assert.Equal(Url, await service.PublishAsync(note, vault.Path));
        SaveThroughEditor(service, note.SourceFilePath, "two");
        var error = await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(note, vault.Path));
        Assert.Equal(confirmed, error.PublicationRemoved);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(Url, await service.PublishAsync(note, vault.Path));
        Assert.Equal(confirmed ? HttpMethod.Post : HttpMethod.Put, handler.Requests[2].Method);
        Assert.Equal(confirmed ? null : "\"v1\"", handler.Requests[2].IfMatch);
    }

    [Fact]
    public async Task ConcurrentServiceInstancesCannotRaceTheSamePublication()
    {
        using var vault = new TestVault();
        var note = CreateNote(vault.Write("Note.md", "Draft"));
        var handler = new PausingUploadHandler();
        using var client = new HttpClient(handler);
        InfostackerPublishingService NewService() =>
            new(client, new Uri("https://example.test/"), null, Path.Combine(vault.Path, "receipts"));

        var active = NewService().PublishAsync(note, vault.Path);
        await handler.Started.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var failure = await Assert.ThrowsAsync<PublishingException>(() =>
                NewService().PublishAsync(note, vault.Path).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("lock", failure.Message);
        }
        finally
        {
            handler.Complete();
        }
        Assert.Equal(Url, await active);
    }

    [Fact]
    public async Task ServiceNormalizationAndSupportedFormatsApplyToReviewedAndUploadedFiles()
    {
        using var vault = new TestVault();
        const string text = "![[a+1.png]] ![[A_1.png|Second]] ![[a_1 (2).png]] ![[a+1.png]] ![[Book.xlsx]] ![[clip.MP4]]";
        var note = CreateNote(vault.Write("Note.md", text));
        foreach (var name in new[] { "a+1.png", "A_1.png", "a_1 (2).png", "Book.xlsx", "clip.MP4" })
        {
            vault.Write(name, $"Contents of {name}");
        }
        var handler = new ProtocolHandler(Success());
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        var preview = service.PreviewAttachments(note, vault.Path, text);
        Assert.False(preview.Single(file => file.FileName == "Book.xlsx").IsAvailable);
        await service.PublishAsync(note, vault.Path);
        var body = Assert.Single(handler.Requests).Body!;
        Assert.Contains("![[a_1.png]] ![[A_1 (3).png|Second]] ![[a_1 (2).png]] ![[a_1.png]]", body);
        Assert.Contains("filename=\"A_1 (3).png\"", body);
        Assert.DoesNotContain("Contents of Book.xlsx", body);
        Assert.Contains("Contents of clip.MP4", body);
        Assert.Equal(4, body.Split("name=files").Length - 1);
    }

    [Fact]
    public async Task ServiceLimitsPrioritizeRequiredPdfsAndRejectOversizedMarkdownBeforeSending()
    {
        using var vault = new TestVault();
        var text = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"![[img{i}.jpg]]")) + "\n![[Required.pdf]]";
        var file = vault.Write("Note.md", text);
        for (var i = 1; i <= 20; i++)
        {
            vault.Write($"img{i}.jpg", "data");
        }
        vault.Write("Required.pdf", "PDF");
        var handler = new ProtocolHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));

        var review = await service.ReviewAttachmentsAsync(file, vault.Path, text, CancellationToken.None);
        Assert.Equal(20, review.Count(item => item.Attachment.IncludedByDefault));
        Assert.False(review[19].Attachment.IncludedByDefault);
        Assert.True(review[20].Attachment.IncludedByDefault);
        var limit = await Assert.ThrowsAsync<PublishingException>(() => service.PublishReviewedAsync(
            file, vault.Path, text, review, new HashSet<string>(), CancellationToken.None, new HashSet<string>()));
        Assert.Contains("20 attachments", limit.Message);
        vault.Write("Note.md", new string('a', 1_000_000));
        var length = await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(CreateNote(file), vault.Path));
        Assert.Contains("1,000,000", length.Message);
        Assert.Empty(handler.Requests);
    }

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

        Assert.Equal(Url, publicUrl);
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

        var exception = await Assert.ThrowsAsync<PublishingException>(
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
        var error = await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(loadedNote, vault.Path));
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
        const string markdown = "![[Oversized.docx]]\n\nBefore ![[private/Declined.docx|Secret alias]] after"
            + "\n\n![[Required.pdf]]\n\n![[Declined.docx]]";
        var note = vault.Write("Note.md", markdown);
        var oversized = vault.Write("Oversized.docx", "");
        using (var stream = File.OpenWrite(oversized))
        {
            stream.SetLength(100L * 1024 * 1024 + 1);
        }
        var declined = vault.Write("private/Declined.docx", "optional content");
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
        Assert.DoesNotContain("Declined.docx", handler.RequestBody);
        Assert.DoesNotContain("Secret alias", handler.RequestBody);
        Assert.Contains("Before  after", handler.RequestBody);
        Assert.Contains("![[Required.pdf]]", handler.RequestBody);
        Assert.Equal(markdown, File.ReadAllText(note));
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
        var failure = await Assert.ThrowsAsync<PublishingException>(() => service.PublishReviewedAsync(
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
        Assert.Contains("![[rules (2).pdf|Second rulebook]]", handler.RequestBody);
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

        IReadOnlyList<ReviewedAttachment> review;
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
            var failure = await Assert.ThrowsAsync<PublishingException>(send);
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
        var exception = await Assert.ThrowsAsync<PublishingException>(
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
            var exception = await Assert.ThrowsAsync<PublishingException>(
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
        Assert.Contains("![[report__draft__1.pdf|Reader copy]]", requestBody);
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
        var exception = await Assert.ThrowsAsync<PublishingException>(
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
        var exception = await Assert.ThrowsAsync<PublishingException>(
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
        var exception = await Assert.ThrowsAsync<PublishingException>(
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
        Assert.Contains(nameof(PublishingException), logContents);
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

        Assert.Equal(changeRevision ? null : Url, publicUrl);
        if (changeRevision)
        {
            Assert.Contains("cancelled after the upload started", viewModel.ShareStatusText);
        }

        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task PublishReviewedNoteAsync_ResponseLostAfterAcceptance_ReusesKeyAcrossReviewsAndRestarts()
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
        Assert.Equal(1, handler.RequestCount);

        var restarted = new InfostackerPublishingService(client, new Uri("https://example.test/"), null, attemptDirectory);
        File.WriteAllText(notePath, "Changed note");
        var held = await Assert.ThrowsAsync<PublishingException>(() => restarted.PublishAsync(CreateNote(notePath), vault.Path));
        Assert.Contains("original text", held.Message);
        Assert.Equal(1, handler.RequestCount);
        File.WriteAllText(notePath, "# Reviewed");
        Assert.Equal(Url, await restarted.PublishAsync(CreateNote(notePath), vault.Path));
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(handler.Keys[0], handler.Keys[1]);
    }


    [Fact]
    public async Task PublishAsync_DefinitiveRejection_AllowsAnotherAttempt()
    {
        using var vault = new TestVault();
        var notePath = vault.Write("Report.md", "# Reviewed");
        var handler = new SimulatedPublishingHandler(loseResponse: false);
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"), null, Path.Combine(vault.Path, "pending"));

        var rejected = await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(CreateNote(notePath), vault.Path));
        Assert.False(rejected.OutcomeUnknown);
        Assert.Equal(Url, await service.PublishAsync(CreateNote(notePath), vault.Path));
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

        var firstFailure = await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(note, vault.Path));
        Assert.Equal(sentBody, firstFailure.OutcomeUnknown);

        var restarted = new InfostackerPublishingService(client, new Uri("https://example.test/"), null, pendingDirectory);
        Assert.Equal(Url, await restarted.PublishAsync(note, vault.Path));
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(sentBody, handler.Keys[0] == handler.Keys[1]);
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

    private static void SaveThroughEditor(InfostackerPublishingService service, string path, string content)
    {
        var previous = MarkdownFileRevision.Read(path);
        var identity = service.GetSaveIdentity(path);
        var saved = AtomicNoteFile.Replace(path, content, previous);
        service.RecordSave(path, previous, saved, identity);
    }

    [Fact]
    public async Task ReusedPathRequiresExplicitReviewAndVerifiedRenameRetainsTheLink()
    {
        using var vault = new TestVault();
        var path = vault.Write("Plan.md", "original");
        var handler = new ProtocolHandler(Success(), Success(version: "\"v2\""), Success());
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"), null,
            Path.Combine(vault.Path, "receipts"));
        using var model = new MainViewModel(service, new ApplicationActivityLog(vault.Path));
        await model.LoadMarkdownFolderAsync(vault.Path, path);
        await WaitForIndexAsync(model);
        Assert.Equal(Url, await model.PublishSelectedNoteAsync());
        Assert.True(model.TryRenameNote(model.SelectedNote!, "renamed.md"));
        await WaitForIndexAsync(model);
        model.SelectedNote!.PlainTextContent = "verified edit";
        Assert.Equal(Url, await model.PublishSelectedNoteAsync());
        Assert.Equal(HttpMethod.Put, handler.Requests[1].Method);
        await WaitForIndexAsync(model);
        vault.Write("Plan.md", "new note");
        await model.LoadMarkdownFolderAsync(vault.Path, path);
        await WaitForIndexAsync(model);
        Assert.Equal(Url, await model.PublishSelectedNoteAsync());
        Assert.Equal(HttpMethod.Post, handler.Requests[2].Method);

        File.Move(path, Path.Combine(vault.Path, "external.md"));
        vault.Write("Plan.md", "replacement");
        await model.LoadMarkdownFolderAsync(vault.Path, path);
        await WaitForIndexAsync(model);
        var review = Assert.IsType<MainViewModel.PublicationReview>(await model.CreatePublicationReviewAsync());
        Assert.True(model.RequiresVersionReview);
        Assert.Equal(Url, model.CurrentPublicVersionUrl);
        Assert.Null(await model.PublishReviewedNoteAsync(review));
        Assert.Equal(3, handler.Requests.Count);
        Assert.True(model.RetirePublication(review));
    }

    [Fact]
    public async Task BusyUploadCanBeReplayedAfterEditsWithoutChangingTheNewDraft()
    {
        using var vault = new TestVault();
        var path = vault.Write("Plan.md", "original ![[chart.png]]");
        vault.Write("chart.png", "chart");
        var storage = Path.Combine(vault.Path, "receipts");
        var handler = new ProtocolHandler(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), Success());
        using var client = new HttpClient(handler);
        InfostackerPublishingService Restart() => new(client, new Uri("https://example.test/"), null, storage);
        await Assert.ThrowsAsync<PublishingException>(() => Restart().PublishAsync(CreateNote(path), vault.Path));
        vault.Write("Plan.md", "edited");
        using var model = new MainViewModel(Restart(), new ApplicationActivityLog(vault.Path));
        await model.LoadMarkdownFolderAsync(vault.Path, path);
        await WaitForIndexAsync(model);
        var review = Assert.IsType<MainViewModel.PublicationReview>(await model.CreatePublicationReviewAsync());
        Assert.True(model.CanRecoverPublication);
        Assert.Equal(Url, await model.RetryOriginalPublicationAsync(review));
        Assert.Equal("edited", File.ReadAllText(path));
        Assert.Equal(handler.Requests[0].Key, handler.Requests[1].Key);
        Assert.Equal(handler.Requests[0].Fingerprint, handler.Requests[1].Fingerprint);
        Assert.Contains("original", handler.Requests[1].Body);
        Assert.Contains("chart.png", handler.Requests[1].Body);
        Assert.DoesNotContain("edited", handler.Requests[1].Body);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemovedLinkCannotReuseItsMarkerAfterRestart(bool reconnect)
    {
        using var vault = new TestVault();
        const string key = "1234567890abcdef1234567890abcdef";
        var marker = reconnect ? $"%% infostacker:published {Id} %%" : $"%% infostacker:pending {key} %%";
        var path = vault.Write("Plan.md", "body\n\n" + marker);
        var storage = Path.Combine(vault.Path, "receipts");
        var gone = new HttpResponseMessage(HttpStatusCode.Gone);
        var handler = reconnect ? new ProtocolHandler(gone, Success()) : new ProtocolHandler(Success(), gone, Success());
        using var client = new HttpClient(handler);
        InfostackerPublishingService Restart() => new(client, new Uri("https://example.test/"), null, storage);
        var note = CreateNote(path);
        if (!reconnect)
        {
            await Restart().PublishAsync(note, vault.Path);
        }
        var error = await Assert.ThrowsAsync<PublishingException>(() => Restart().PublishAsync(note, vault.Path));
        Assert.True(error.PublicationRemoved);
        var count = handler.Requests.Count;
        await Assert.ThrowsAsync<PublishingException>(() => Restart().PublishAsync(note, vault.Path));
        Assert.Equal(count, handler.Requests.Count);
        vault.Write("Plan.md", "body");
        Assert.Equal(Url, await Restart().PublishAsync(note, vault.Path));
        Assert.Equal(HttpMethod.Post, handler.Requests[^1].Method);
        Assert.NotEqual(key, handler.Requests[^1].Key);
    }

    [Fact]
    public async Task BusyResponseWithAnAbsoluteRetryTimeDefersReplayAcrossRestarts()
    {
        using var vault = new TestVault();
        var path = vault.Write("Plan.md", "body");
        var date = DateTimeOffset.UtcNow.AddMinutes(10);
        var handler = new ProtocolHandler(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Headers = { RetryAfter = new(date) }
        });
        using var client = new HttpClient(handler);
        InfostackerPublishingService Restart() => new(client, new Uri("https://example.test/"), null,
            Path.Combine(vault.Path, "receipts"));
        var note = CreateNote(path);
        await Assert.ThrowsAsync<PublishingException>(() => Restart().PublishAsync(note, vault.Path));
        var state = Restart().GetPublication(path, "body").State;
        Assert.Equal(date.ToUnixTimeSeconds(), state.RetryAfter!.Value.ToUnixTimeSeconds());
        await Assert.ThrowsAsync<PublishingException>(() => Restart().PublishAsync(note, vault.Path));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ReusedFileWithTheSameBytesRequiresReviewAndCaseAliasesKeepTheSameLink()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var vault = new TestVault();
        var path = vault.Write("Plan.md", "same bytes");
        var handler = new ProtocolHandler(Success());
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));
        await service.PublishAsync(CreateNote(path), vault.Path);
        var alias = Path.Combine(vault.Path, "PLAN.md");
        Assert.Equal(Id, service.GetPublication(alias, "same bytes").State.Id?.ToString());
        File.Move(path, Path.Combine(vault.Path, "previous.md"));
        vault.Write("Plan.md", "same bytes");
        var review = service.GetPublication(path, "same bytes").State;
        Assert.True(review.RequiresConfirmation);
        await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(CreateNote(path), vault.Path));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task InvalidRecordDirectoryReportsStorageFailureBeforeSending()
    {
        using var vault = new TestVault();
        var note = CreateNote(vault.Write("Plan.md", "body"));
        var occupied = vault.Write("receipts", "occupied");
        var handler = new ProtocolHandler();
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"), null, occupied);
        var error = await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(note, vault.Path));
        Assert.Contains("local publication record", error.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryOriginalSurvivesPendingMarkerOrVerifiedRename(bool marked)
    {
        using var vault = new TestVault();
        var body = marked ? "body\n\n%% infostacker:pending 1234567890abcdef1234567890abcdef %%" : "body";
        var path = vault.Write("Plan.md", body);
        var handler = new ProtocolHandler(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), Success());
        using var client = new HttpClient(handler);
        InfostackerPublishingService Restart() => new(client, new Uri("https://example.test/"), null, Path.Combine(vault.Path, "receipts"));
        var service = Restart();
        await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(CreateNote(path), vault.Path));
        if (!marked)
        {
            var destination = Path.Combine(vault.Path, "New.md");
            service.MoveNote(path, destination, MarkdownFileRevision.Read(path), () => File.Move(path, destination));
            path = destination;
        }
        var state = Restart().GetPublication(path, body).State;
        Assert.NotNull(state.Original);
        Assert.Equal(Url, await Restart().RetryOriginalAsync(path, vault.Path, state, default));
        Assert.Equal(handler.Requests[0].Key, handler.Requests[1].Key);
        Assert.Equal(handler.Requests[0].Fingerprint, handler.Requests[1].Fingerprint);
        // Multipart boundaries are random. Compare the previously reviewed text.
        Assert.Contains("Plan\n\nbody", handler.Requests[0].Body);
        Assert.Contains("Plan\n\nbody", handler.Requests[1].Body);
        Assert.Equal(Guid.Parse(Id), Restart().GetPublication(path, body).State.Id);
    }

    [Fact]
    public async Task RenameWithALockedReceiptLeavesTheOriginalUploadRecoverable()
    {
        using var vault = new TestVault();
        var path = vault.Write("Plan.md", "body");
        var destination = Path.Combine(vault.Path, "New.md");
        var storage = Path.Combine(vault.Path, "receipts");
        var handler = new ProtocolHandler(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), Success());
        using var client = new HttpClient(handler);
        InfostackerPublishingService Restart() => new(client, new Uri("https://example.test/"), null, storage);
        var service = Restart();
        await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(CreateNote(path), vault.Path));
        var receipt = Directory.GetFiles(storage, "*.json").Single();
        var revision = MarkdownFileRevision.Read(path);
        using (File.Open(receipt, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<PublishingException>(() =>
                service.MoveNote(path, destination, revision, () => File.Move(path, destination)));
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(destination));
        }
        // A filesystem collision must roll back only the reservation.
        Assert.Throws<IOException>(() => service.MoveNote(path, destination, revision, () => throw new IOException()));
        Assert.Equal(receipt, Assert.Single(Directory.GetFiles(storage, "*.json")));
        service.MoveNote(path, destination, revision, () => File.Move(path, destination));
        var saved = Restart().GetPublication(destination, "body").State;
        Assert.Equal(handler.Requests[0].Key, saved.Key);
        Assert.Equal(Url, await Restart().RetryOriginalAsync(destination, vault.Path, saved, default));
        Assert.Equal(handler.Requests[0].Key, handler.Requests[1].Key);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task ConditionalUpdateHonorsTheBusyDeadlineAcrossRestarts(HttpStatusCode status)
    {
        using var vault = new TestVault();
        var path = vault.Write("Plan.md", "body");
        var handler = new ProtocolHandler(Success(), new HttpResponseMessage(status)
        {
            Headers = { RetryAfter = new(TimeSpan.FromMinutes(5)) }
        });
        using var client = new HttpClient(handler);
        InfostackerPublishingService Restart() => new(client, new Uri("https://example.test/"), null, Path.Combine(vault.Path, "receipts"));
        var note = CreateNote(path);
        await Restart().PublishAsync(note, vault.Path);
        await Assert.ThrowsAsync<PublishingException>(() => Restart().PublishAsync(note, vault.Path));
        var state = Restart().GetPublication(path, "body").State;
        Assert.NotNull(state.RetryAfter);
        Assert.Equal("\"v1\"", state.ETag);
        await Assert.ThrowsAsync<PublishingException>(() => Restart().PublishAsync(note, vault.Path));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task TimedOutOriginalReplayKeepsTheKeyForTheNextAttempt()
    {
        using var vault = new TestVault();
        var path = vault.Write("Plan.md", "body");
        var storage = Path.Combine(vault.Path, "receipts");
        var endpoint = new Uri("https://example.test/");
        var handler = new ProtocolHandler(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), Success());
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, endpoint, null, storage);
        await Assert.ThrowsAsync<PublishingException>(() => service.PublishAsync(CreateNote(path), vault.Path));
        var pending = service.GetPublication(path, "body").State;
        using var stalled = new HttpClient(new StallingResponseHandler());
        var timeout = new InfostackerPublishingService(stalled, endpoint, TimeSpan.FromMilliseconds(150), storage);
        var error = await Assert.ThrowsAsync<PublishingException>(() =>
            timeout.RetryOriginalAsync(path, vault.Path, pending, default));
        Assert.Contains("timed out", error.Message, StringComparison.OrdinalIgnoreCase);
        var recovered = service.GetPublication(path, "body").State;
        Assert.Equal(pending.Key, recovered.Key);
        Assert.Equal(pending.PendingHash, recovered.PendingHash);
        Assert.Equal(Url, await service.RetryOriginalAsync(path, vault.Path, recovered, default));
        Assert.Equal(handler.Requests[0].Key, handler.Requests[1].Key);
    }

    [Fact]
    public async Task VerificationRetriesOnlyTheIdempotentGet()
    {
        using var vault = new TestVault();
        var path = vault.Write("Plan.md", $"body\n\n%% infostacker:published {Id} %%");
        var handler = new ProtocolHandler(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), Success());
        using var client = new HttpClient(handler);
        var service = new InfostackerPublishingService(client, new Uri("https://example.test/"));
        Assert.Equal(Url, await service.PublishAsync(CreateNote(path), vault.Path));
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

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

    private static HttpResponseMessage Success(string body = SuccessJson, string version = "\"v1\"")
        => new(HttpStatusCode.OK)
        {
            Headers = { ETag = new(version) },
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private sealed record SentRequest(HttpMethod Method, string Path, string? Key, string? Fingerprint,
        string? IfMatch, bool NoCache, string? Body);

    private sealed class ProtocolHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? Assert.Single(values) : null;
            Requests.Add(new(request.Method, request.RequestUri!.AbsolutePath, Header("Idempotency-Key"),
                Header("Infostacker-Note-Fingerprint"), Header("If-Match"), request.Headers.CacheControl?.NoCache == true,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(token)));
            return responses[Requests.Count - 1];
        }
    }

    private sealed class CapturingHandler(
        string responseBody = SuccessJson, Action? beforeRead = null) : HttpMessageHandler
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
            return Success(responseBody);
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
            return Success();
        }
    }


    private sealed class SimulatedPublishingHandler(bool loseResponse) : HttpMessageHandler
    {
        public List<string> Keys { get; } = [];
        public int RequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Keys.Add(Assert.Single(request.Headers.GetValues("Idempotency-Key")));
            await request.Content!.CopyToAsync(Stream.Null, cancellationToken);
            if (++RequestCount == 1)
            {
                if (loseResponse)
                {
                    throw new HttpRequestException("Simulated lost response after publication.");
                }

                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }

            return Success();
        }
    }

    private sealed class SimulatedConnectionFailureHandler(bool sentBody, HttpRequestError error) : HttpMessageHandler
    {
        public List<string> Keys { get; } = [];
        public int RequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Keys.Add(Assert.Single(request.Headers.GetValues("Idempotency-Key")));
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

            return Success();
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
