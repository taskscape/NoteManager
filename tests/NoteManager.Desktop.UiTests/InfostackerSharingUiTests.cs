using FlaUI.Core.AutomationElements;
using NoteManager.Desktop.UiTests.Infrastructure;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[Category("EndToEnd")]
[NonParallelizable]
internal sealed class InfostackerSharingUiTests : InfostackerUiTestBase
{
    public enum Scenario
    {
        StayInVault,
        RestartWhileDisabled,
        SwitchVaults,
        RestartAfterPublishingBoth,
        RestartWithDifferentVaultSettings
    }

    [TestCase(Scenario.StayInVault, TestName = "PublishWithAttachmentsKeepsOneLinkAcrossRestartAndPluginReactivation")]
    [TestCase(Scenario.RestartWhileDisabled, TestName = "InfostackerStaysDisabledAfterRestartAndReusesTheLinkWhenReenabled")]
    [TestCase(Scenario.SwitchVaults, TestName = "SameNamedNotesInTwoVaultsKeepIndependentPublicLinksAcrossUpdates")]
    [TestCase(Scenario.RestartAfterPublishingBoth, TestName = "SameNamedNotesInTwoVaultsKeepIndependentLinksAndUpdatesAfterRestart")]
    [TestCase(Scenario.RestartWithDifferentVaultSettings,
        TestName = "RestartPreservesPerVaultActivationAndIndependentLinksAfterReenablingSharing")]
    public async Task PublishWithAttachmentsKeepsOneLinkAcrossRestartAndPluginReactivation(Scenario scenario)
    {
        using var server = await InfostackerTestServer.StartAsync(Vault.WorkspacePath);
        using var reader = CreateReader(server.Address);

        const string fileName = "03 Invoice.md";
        const string embeds = "\n\n![[invoice.pdf]]\n\n![[stamp.gif]]";
        var note = Path.Combine(Vault.RootPath, fileName);
        var twoVaults = scenario is Scenario.SwitchVaults or Scenario.RestartAfterPublishingBoth
            or Scenario.RestartWithDifferentVaultSettings;
        var otherVault = Path.Combine(Vault.WorkspacePath, "other-vault");
        var otherNote = Path.Combine(otherVault, fileName);
        var expectedIds = new HashSet<Guid>();
        var stamp = Path.Combine(Vault.RootPath, "stamp.gif");
        var pdf = File.ReadAllBytes(Path.Combine(UiTestPaths.RepositoryRoot,
            "spikes", "AvaloniaPdfSpike", "Assets", "orbital-guide.pdf"));
        var image = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAkQBADs=");
        File.WriteAllText(note, "Invoice pending" + embeds);
        File.WriteAllBytes(Path.Combine(Vault.RootPath, "invoice.pdf"), pdf);
        File.WriteAllBytes(stamp, image);

        try
        {
            var app = OpenInvoice();
            var link = PublishNew(app);
            var first = await ReadPublicationAsync(reader, link, "Invoice pending", pdf, image);
            app.Dispose();

            // Change the one-pixel GIF's palette under the same name and keep the PDF untouched.
            image[13] = 0xff;
            File.WriteAllBytes(stamp, image);
            app = OpenInvoice();
            Update(app, link, "Invoice paid");

            var second = await ReadPublicationAsync(reader, link, "Invoice paid", pdf, image);
            Assert.That(second.Html, Does.Not.Contain("Invoice pending"));
            Assert.That(second.ETag, Is.Not.EqualTo(first.ETag));
            Assert.That(second.Pdf, Is.EqualTo(first.Pdf));
            Assert.That(second.Image, Is.Not.EqualTo(first.Image));

            await app.ToggleInfostackerAsync(enable: false);
            Publication? other = null;
            byte[] otherPdf = [.. pdf, (byte)'\n'];
            var otherImage = image.ToArray();
            if (scenario == Scenario.RestartWhileDisabled)
            {
                app.Dispose();
                app = OpenInvoice();
            }
            else if (twoVaults)
            {
                // Use identical relative paths for the note and both attachments, with distinct bytes.
                Directory.CreateDirectory(otherVault);
                otherImage[14] = 0xff;
                File.WriteAllText(otherNote, "Supplier invoice pending" + embeds);
                File.WriteAllBytes(Path.Combine(otherVault, "invoice.pdf"), otherPdf);
                File.WriteAllBytes(Path.Combine(otherVault, "stamp.gif"), otherImage);
                await SwitchToInvoiceAsync(app, otherVault);
                await VerifySharingActivationAsync(app, enabled: true);
                var otherLink = PublishNew(app);
                Assert.That(otherLink, Is.Not.EqualTo(link));
                other = await ReadPublicationAsync(reader, otherLink, "Supplier invoice pending", otherPdf, otherImage);
                Assert.That(other.Html, Does.Not.Contain("Invoice paid"));

                if (scenario == Scenario.RestartWithDifferentVaultSettings)
                {
                    // Leave the first vault disabled until both settings have been checked after restart.
                    Assert.That(expectedIds, Has.Count.EqualTo(2));
                    app.Dispose();
                    app = OpenInvoice();
                    await VerifySharingActivationAsync(app, enabled: false);
                    await SwitchToInvoiceAsync(app, otherVault);
                    await VerifySharingActivationAsync(app, enabled: true);
                    await VerifyRestoredPublicationAsync(app, other, "Supplier invoice pending", otherPdf, otherImage);
                }

                await SwitchToInvoiceAsync(app, Vault.RootPath);
            }

            app.WaitForShareVisibility(visible: false);
            Assert.That(await app.OpenShareAsync(), Does.StartWith("ERROR|NotSupportedException|"));
            var disabled = await ReadPublicationAsync(reader, link, "Invoice paid", pdf, image);
            Assert.That(disabled, Is.EqualTo(second));
            AssertPublications();

            // The helper verifies the plugin is unchecked before enabling it.
            await app.ToggleInfostackerAsync(enable: true);
            AssertPublications();
            if (scenario == Scenario.RestartWithDifferentVaultSettings)
            {
                await VerifyRestoredPublicationAsync(app, second, "Invoice paid", pdf, image);
            }
            else if (scenario == Scenario.RestartAfterPublishingBoth)
            {
                // Check both saved links in a fresh process before either note is edited.
                Assert.That(expectedIds, Has.Count.EqualTo(2));
                app.Dispose();
                app = OpenInvoice();
                await VerifyRestoredPublicationAsync(app, second, "Invoice paid", pdf, image);
                await SwitchToInvoiceAsync(app, otherVault);
                await VerifyRestoredPublicationAsync(app, other!, "Supplier invoice pending", otherPdf, otherImage);
                await SwitchToInvoiceAsync(app, Vault.RootPath);
                AssertPublications();
            }

            Update(app, link, "Invoice archived");

            var third = await ReadPublicationAsync(reader, link, "Invoice archived", pdf, image);
            Assert.That(third.Html, Does.Not.Contain("Invoice paid"));
            Assert.That(third.ETag, Is.Not.EqualTo(second.ETag));
            Assert.That(third.Pdf, Is.EqualTo(second.Pdf));
            Assert.That(third.Image, Is.EqualTo(second.Image));

            if (other is not null)
            {
                var unchanged = await ReadPublicationAsync(
                    reader, other.Link, "Supplier invoice pending", otherPdf, otherImage);
                Assert.That(unchanged, Is.EqualTo(other), "Updating the first vault changed the second publication.");

                await SwitchToInvoiceAsync(app, otherVault);
                Update(app, other.Link, "Supplier invoice approved");
                var approved = await ReadPublicationAsync(
                    reader, other.Link, "Supplier invoice approved", otherPdf, otherImage);
                Assert.That(approved.Html, Does.Not.Contain("Supplier invoice pending"));
                Assert.That(approved.ETag, Is.Not.EqualTo(other.ETag));
                Assert.That(approved.Pdf, Is.EqualTo(other.Pdf));
                Assert.That(approved.Image, Is.EqualTo(other.Image));

                var original = await ReadPublicationAsync(reader, link, "Invoice archived", pdf, image);
                Assert.That(original, Is.EqualTo(third), "Updating the second vault changed the first publication.");
                AssertPublications();
            }
        }
        finally
        {
            RemoveReceipt(server.Address, note);
            if (twoVaults)
            {
                RemoveReceipt(server.Address, otherNote);
            }
        }

        NoteManagerAppSession OpenInvoice()
        {
            var app = Launch(enableAutomation: true, infostackerBaseUri: server.Address);
            app.SelectNote(fileName);
            app.WaitForSelectedTitle(fileName);
            return app;
        }

        async Task SwitchToInvoiceAsync(NoteManagerAppSession app, string folder)
        {
            Assert.That(await app.ChangeFolderAsync(folder), Is.EqualTo("OK"));
            app.WaitForIndexReady();
            app.SelectNote(fileName);
            app.WaitForSelectedTitle(fileName);
        }

        async Task VerifyRestoredPublicationAsync(
            NoteManagerAppSession app, Publication expected, string text, byte[] document, byte[] stampBytes)
        {
            var (dialog, _) = OpenShare(app, expected.Link);
            CloseShare(app, dialog);
            var current = await ReadPublicationAsync(reader, expected.Link, text, document, stampBytes);
            Assert.That(current, Is.EqualTo(expected), "Restarting NoteManager changed a published note.");
        }

        string PublishNew(NoteManagerAppSession app)
        {
            var url = Submit(app);
            Assert.That(url, Does.StartWith(server.Address.AbsoluteUri + "sharing/"));
            Assert.That(Guid.TryParseExact(new Uri(url).Segments[^1], "D", out var id), Is.True);
            Assert.That(expectedIds.Add(id), Is.True, "Two different notes received the same public ID.");
            AssertPublications();
            return url;
        }

        void Update(NoteManagerAppSession app, string url, string text)
        {
            app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
            app.WaitForByAutomationId("MarkdownEditor").AsTextBox().Text = text + embeds;
            Assert.That(Submit(app, url), Is.EqualTo(url));
            AssertPublications();
        }

        void AssertPublications()
        {
            var publications = Directory.EnumerateDirectories(Path.Combine(Vault.WorkspacePath, "notes"))
                .Select(Path.GetFileName)
                .Where(name => Guid.TryParse(name, out _));
            Assert.That(publications, Is.EquivalentTo(expectedIds.Select(id => id.ToString("D"))));
        }
    }

    private static async Task VerifySharingActivationAsync(NoteManagerAppSession app, bool enabled)
    {
        app.WaitForShareVisibility(visible: enabled);

        var toggle = await app.OpenPluginsDialogAsync("Infostacker Sharing");
        Assert.That(toggle.IsChecked, Is.EqualTo(enabled));
        app.WaitForPluginsByAutomationId("ClosePluginsButton").AsButton().Invoke();
        UiWait.Until(() => app.MainWindow.IsEnabled, "Plugins dialog to close");
    }

    private sealed record Publication(string Link, string Html, string ETag, string Pdf, string Image);

    private static async Task<Publication> ReadPublicationAsync(
        HttpClient reader, string link, string text, byte[] pdf, byte[] image)
    {
        var (html, tag) = await ReadPageAsync(reader, link, text);

        // Follow the URLs served to readers, including the service's generated storage names.
        var pdfUrl = AttachmentUrl(link, html, "pdf");
        var imageUrl = AttachmentUrl(link, html, "image");
        Assert.That(await reader.GetByteArrayAsync(pdfUrl), Is.EqualTo(pdf));
        Assert.That(await reader.GetByteArrayAsync(imageUrl), Is.EqualTo(image));
        return new(link, html, tag, pdfUrl, imageUrl);
    }
}
