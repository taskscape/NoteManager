using System.Net;
using FlaUI.Core.AutomationElements;
using NoteManager.Desktop.UiTests.Infrastructure;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[Category("EndToEnd")]
[NonParallelizable]
internal sealed class InfostackerReliabilityUiTests : InfostackerUiTestBase
{
    private const string Invoice = "03 Invoice.md";
    private const string Original = "Invoice submitted";
    private readonly HashSet<(Uri Endpoint, string Path)> _receipts = [];
    private InfostackerTestServer _server = null!;
    private HttpClient _reader = null!;
    private string NotePath => Path.Combine(Vault.RootPath, Invoice);
    private string ServiceNotes => Path.Combine(Vault.WorkspacePath, "notes");
    private static byte[] Pdf => File.ReadAllBytes(Path.Combine(UiTestPaths.RepositoryRoot,
        "spikes", "AvaloniaPdfSpike", "Assets", "orbital-guide.pdf"));

    [SetUp]
    public async Task StartService()
    {
        _server = await InfostackerTestServer.StartAsync(Vault.WorkspacePath);
        _reader = CreateReader(_server.Address);
    }

    [TearDown]
    public void StopService()
    {
        _reader.Dispose();
        _server.Dispose();
        foreach (var (endpoint, path) in _receipts)
        {
            RemoveReceipt(endpoint, path);
        }
        _receipts.Clear();
    }

    [Test]
    public async Task StaleClientMustReviewThePublicVersionBeforeReplacingIt()
    {
        var first = OpenInvoice(Original);
        var link = SavePortableLink(first);
        var original = await ReadPageAsync(_reader, link, Original);
        using var second = OpenCopiedNote(Invoice);
        VerifyLink(second, link);

        // Distinct local files keep the clients' ETags independent. Open both reviews at the same version.
        Edit(second, "Revision from second client");
        var (dialog, replace) = OpenShare(second, link);
        Edit(first, "Revision from first client");
        Assert.That(Submit(first, link), Is.EqualTo(link));
        var newer = await ReadPageAsync(_reader, link, "Revision from first client");
        Assert.That(newer.ETag, Is.Not.EqualTo(original.ETag));

        replace.Invoke();
        WaitForStatus(dialog, "public version changed");
        var review = UiWait.UntilNotNull(
            () => dialog.FindFirstDescendant(cf => cf.ByAutomationId("ReviewPublicVersion"))?.AsCheckBox(),
            "the required review checkbox");
        Assert.That(review.IsChecked, Is.False);
        Assert.That(replace.IsEnabled, Is.False);
        Assert.That(dialog.FindFirstDescendant(cf => cf.ByName("Current public version"))?.AsTextBox().Text,
            Is.EqualTo(link));
        Assert.That(await ReadPageAsync(_reader, link, "Revision from first client"), Is.EqualTo(newer));
        AssertOnlyPublication(link);

        review.Toggle();
        UiWait.Until(() => replace.IsEnabled, "explicit review to enable replacement");
        Assert.That(Publish(dialog, replace), Is.EqualTo(link));
        CloseShare(second, dialog);
        var replaced = await ReadPageAsync(_reader, link, "Revision from second client");
        Assert.That(replaced.ETag, Is.Not.EqualTo(newer.ETag));
        Assert.That(replaced.Html, Does.Not.Contain("Revision from first client"));
        AssertOnlyPublication(link);
    }

    [Test]
    public async Task LostResponseAfterCommitRecoversTheSameLinkOnRetryAfterRestart()
    {
        await using var relay = new LostPublishResponse(_reader);
        await relay.StartAsync();
        using var reader = CreateReader(relay.Address);
        var app = OpenInvoice(Original, relay.Address);
        var (dialog, publish) = OpenShare(app);
        publish.Invoke();
        WaitForStatus(dialog, "may already have published");
        Assert.That(publish.IsEnabled, Is.False);
        Assert.That(relay.Accepted, Has.Length.EqualTo(1));
        var accepted = relay.Accepted.Single();
        Assert.That(accepted.Key, Is.Not.Empty);
        var link = new Uri(relay.Address, $"sharing/{accepted.Id:D}").AbsoluteUri;
        var first = await ReadPageAsync(reader, link, Original);
        AssertOnlyPublication(link);
        CloseShare(app, dialog);
        app.MainWindow.Close();
        app.WaitForExit();
        app.Dispose();

        app = Launch(infostackerBaseUri: relay.Address);
        app.SelectNote(Invoice);
        (dialog, publish) = OpenShare(app, action: "Retry and copy public link");
        Assert.That(Publish(dialog, publish), Is.EqualTo(link));
        CloseShare(app, dialog);
        Assert.That(relay.Accepted, Is.EqualTo(new[] { accepted, accepted }), "Retry must reuse the key and ID.");
        Assert.That(await ReadPageAsync(reader, link, Original), Is.EqualTo(first));
        AssertOnlyPublication(link);
        CloseShare(app, OpenShare(app, link).Dialog);
    }

    [Test]
    public async Task OnlyApprovedAttachmentsArePublicAndRemovedFilesStopResolving()
    {
        var red = Image(0xff);
        var blue = Image(0x00);
        File.WriteAllBytes(Path.Combine(Vault.RootPath, "red.gif"), red);
        File.WriteAllBytes(Path.Combine(Vault.RootPath, "blue.gif"), blue);
        File.WriteAllBytes(Path.ChangeExtension(NotePath, ".pdf"), Pdf);
        const string markdown = Original + "\n\n![[red.gif]]\n\n![[blue.gif]]";
        var app = OpenInvoice(markdown);
        var (dialog, publish) = OpenShare(app);
        SelectOnly(dialog, "red.gif", "blue.gif");
        var link = Publish(dialog, publish);
        CloseShare(app, dialog);
        var oldUrl = await CheckPublicImageAsync(link, "red.gif", red, "blue.gif");

        (dialog, publish) = OpenShare(app, link);
        SelectOnly(dialog, "blue.gif", "red.gif");
        Assert.That(Publish(dialog, publish), Is.EqualTo(link));
        CloseShare(app, dialog);
        var newUrl = await CheckPublicImageAsync(link, "blue.gif", blue, "red.gif");
        Assert.That(newUrl, Is.Not.EqualTo(oldUrl));
        using var removed = await _reader.GetAsync(oldUrl);
        Assert.That(removed.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(File.ReadAllText(NotePath), Is.EqualTo(markdown));

        static void SelectOnly(Window dialog, string keep, string omit)
        {
            Assert.That(Choice(dialog, keep).IsChecked, Is.True);
            Assert.That(Choice(dialog, "03 Invoice.pdf (matching PDF)").IsChecked, Is.False);
            var declined = Choice(dialog, omit);
            Assert.That(declined.IsChecked, Is.True);
            declined.Toggle();
            UiWait.Until(() => declined.IsChecked == false, "the optional image to be unchecked");
        }
    }

    [Test]
    public async Task SameSizeAttachmentReplacementRequiresANewReview()
    {
        var path = Path.Combine(Vault.RootPath, "stamp.gif");
        File.WriteAllBytes(path, Image(0x00));
        var timestamp = File.GetLastWriteTimeUtc(path);
        var app = OpenInvoice(Original + "\n\n![[stamp.gif]]");
        var (dialog, publish) = OpenShare(app);
        Assert.That(Choice(dialog, "stamp.gif").IsChecked, Is.True);
        var replacement = Image(0xff);
        var temporary = Path.Combine(Vault.WorkspacePath, "replacement.gif");
        File.WriteAllBytes(temporary, replacement);
        File.Move(temporary, path, overwrite: true);
        File.SetLastWriteTimeUtc(path, timestamp);
        publish.Invoke();
        WaitForStatus(dialog, "attachments changed");
        Assert.That(Publications(), Is.Empty);
        CloseShare(app, dialog);

        var link = Submit(app);
        var page = await ReadPageAsync(_reader, link, Original);
        Assert.That(await _reader.GetByteArrayAsync(AttachmentUrl(link, page.Html, "image")), Is.EqualTo(replacement));
        AssertOnlyPublication(link);
    }

    [Test]
    public async Task MissingRequiredPdfBlocksPublishingUntilRestored()
    {
        var app = OpenInvoice(Original + "\n\n![[missing.pdf]]");
        var (dialog, publish) = OpenShare(app);
        WaitForStatus(dialog, "PDF needs attention");
        Assert.That(dialog.FindFirstDescendant(cf => cf.ByName("1 referenced PDF must be restored before publishing.")),
            Is.Not.Null);
        publish.Invoke();
        var error = WaitForStatus(dialog, "Cannot publish");
        Assert.That(error, Does.Contain("missing.pdf").And.Contain("not found"));
        Assert.That(Publications(), Is.Empty);
        CloseShare(app, dialog);

        var pdf = Pdf;
        File.WriteAllBytes(Path.Combine(Vault.RootPath, "missing.pdf"), pdf);
        var link = Submit(app);
        var page = await ReadPageAsync(_reader, link, Original);
        Assert.That(await _reader.GetByteArrayAsync(AttachmentUrl(link, page.Html, "pdf")), Is.EqualTo(pdf));
        AssertOnlyPublication(link);
    }

    [Test]
    public async Task PrivateMarkerReconnectsARenamedCopyWithoutRepublishingOrLeaking()
    {
        var first = OpenInvoice(Original);
        var link = SavePortableLink(first);
        var original = await ReadPageAsync(_reader, link, Original);
        first.Dispose();

        using var second = OpenCopiedNote("Renamed.md");
        Edit(second, "Edited on another device");
        VerifyLink(second, link);
        Assert.That(await ReadPageAsync(_reader, link, Original), Is.EqualTo(original),
            "Verifying the marker must not upload the local changes.");
        Assert.That(Submit(second, link), Is.EqualTo(link));
        var updated = await ReadPageAsync(_reader, link, "Edited on another device");
        Assert.That(updated.Html, Does.Not.Contain("infostacker:published").And.Not.Contain(Original));
        var directory = AssertOnlyPublication(link);
        Assert.That(File.ReadAllText(Path.Combine(directory, "content.md")),
            Does.Contain("Renamed").And.Not.Contain("infostacker:").And.Not.Contain(new Uri(link).Segments[^1]));
        Assert.That(File.ReadAllText(NotePath), Does.StartWith(Original));
    }

    private NoteManagerAppSession OpenInvoice(string markdown, Uri? endpoint = null)
    {
        endpoint ??= _server.Address;
        _receipts.Add((endpoint, NotePath));
        File.WriteAllText(NotePath, markdown);
        var app = Launch(infostackerBaseUri: endpoint);
        app.SelectNote(Invoice);
        app.WaitForSelectedTitle(Invoice);
        return app;
    }

    private NoteManagerAppSession OpenCopiedNote(string name)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Vault.WorkspacePath, "second-device"));
        var copy = Path.Combine(directory.FullName, name);
        File.Copy(NotePath, copy);
        _receipts.Add((_server.Address, copy));
        var app = NoteManagerAppSession.Launch(directory.FullName, infostackerBaseUri: _server.Address);
        try
        {
            app.WaitForIndexReady();
            app.WaitForSelectedTitle(name);
            return app;
        }
        catch
        {
            app.Dispose();
            throw;
        }
    }

    private string SavePortableLink(NoteManagerAppSession app)
    {
        var (dialog, publish) = OpenShare(app);
        var link = Publish(dialog, publish);
        AssertOnlyPublication(link);
        Assert.That(File.ReadAllText(NotePath), Is.EqualTo(Original), "Saving a marker requires consent.");
        UiWait.UntilNotNull(() => dialog.FindFirstDescendant(cf => cf.ByName("Save link in note")),
            "Save link in note").AsButton().Invoke();
        WaitForStatus(dialog, "Saved the private link marker");
        var marker = $"%% infostacker:published {new Uri(link).Segments[^1]} %%";
        Assert.That(File.ReadAllText(NotePath).ReplaceLineEndings("\n"), Is.EqualTo(Original + "\n\n" + marker));
        CloseShare(app, dialog);
        return link;
    }

    private static void VerifyLink(NoteManagerAppSession app, string link)
    {
        var (dialog, verify) = OpenShare(app, action: "Verify and copy existing link");
        Assert.That(Publish(dialog, verify), Is.EqualTo(link));
        Assert.That(dialog.FindFirstDescendant(cf => cf.ByName("Save link in note")), Is.Null);
        CloseShare(app, dialog);
    }

    private static void Edit(NoteManagerAppSession app, string text)
    {
        app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
        var editor = app.WaitForByAutomationId("MarkdownEditor").AsTextBox();
        Assert.That(editor.Text, Does.StartWith(Original).And.Contain("%% infostacker:published"));
        editor.Text = text + editor.Text[Original.Length..];
    }

    private static string WaitForStatus(Window dialog, string expected)
        => UiWait.UntilNotNull(() =>
        {
            var status = dialog.FindFirstDescendant(cf => cf.ByAutomationId("ShareStatusText"))?.Name;
            return status?.Contains(expected, StringComparison.OrdinalIgnoreCase) == true ? status : null;
        }, $"Share status containing '{expected}'");

    private static CheckBox Choice(Window dialog, string name)
        => UiWait.UntilNotNull(() => dialog.FindFirstDescendant(cf => cf.ByName(name))?.AsCheckBox(),
            $"attachment checkbox '{name}'");

    private static byte[] Image(byte red)
    {
        var gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAkQBADs=");
        gif[13] = red;
        gif[15] = (byte)(255 - red);
        return gif;
    }

    private async Task<string> CheckPublicImageAsync(string link, string approved, byte[] bytes, string excluded)
    {
        var directory = AssertOnlyPublication(link);
        var attachments = Directory.GetFiles(directory).Select(Path.GetFileName).Where(name => name != "content.md").ToArray();
        Assert.That(attachments, Has.Length.EqualTo(1));
        Assert.That(attachments.Single(), Does.EndWith(approved));
        Assert.That(File.ReadAllText(Path.Combine(directory, "content.md")),
            Does.Not.Contain(excluded).And.Not.Contain("03 Invoice.pdf"));
        var page = await ReadPageAsync(_reader, link, Original);
        var url = AttachmentUrl(link, page.Html, "image");
        Assert.That(await _reader.GetByteArrayAsync(url), Is.EqualTo(bytes));
        Assert.That(page.Html, Does.Not.Contain(excluded).And.Not.Contain("03 Invoice.pdf"));
        return url;
    }

    private string[] Publications()
        => Directory.Exists(ServiceNotes)
            ? Directory.GetDirectories(ServiceNotes).Where(path => Guid.TryParse(Path.GetFileName(path), out _)).ToArray()
            : [];

    private string AssertOnlyPublication(string link)
    {
        var expected = Path.Combine(ServiceNotes, Guid.ParseExact(new Uri(link).Segments[^1], "D").ToString("D"));
        Assert.That(Publications(), Is.EqualTo(new[] { expected }));
        return expected;
    }
}
