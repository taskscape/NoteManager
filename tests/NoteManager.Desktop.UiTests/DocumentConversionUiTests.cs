using FlaUI.Core.AutomationElements;
using NoteManager.Desktop.UiTests.Infrastructure;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[Category("EndToEnd")]
[NonParallelizable]
internal sealed class DocumentConversionUiTests : UiTestBase
{
    [Test]
    public async Task ImportPdfCreatesSearchableMarkdownAndTheNextScanPreservesUserEdits()
    {
        var converter = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Taskscape", "DOC2MD", "DOC2MD.Cli.exe");
        if (!File.Exists(converter))
        {
            Assert.Ignore($"Install DOC2MD at {converter} to run the real PDF conversion test.");
        }

        const string pdf = "Market brief.pdf";
        const string note = "Market brief.md";
        var source = Path.Combine(Vault.WorkspacePath, pdf);
        File.Copy(Path.Combine(UiTestPaths.RepositoryRoot, "spikes", "AvaloniaPdfSpike", "Assets", "orbital-guide.pdf"), source);
        var original = File.ReadAllBytes(source);
        var imported = Path.Combine(Vault.RootPath, pdf);
        var markdown = Path.Combine(Vault.RootPath, note);

        var app = Launch(enableAutomation: true);
        var toggle = await app.OpenPluginsDialogAsync("Document Conversion");
        Assert.That(toggle.IsChecked, Is.False);
        toggle.Toggle();
        UiWait.Until(() => toggle.IsEnabled && toggle.IsChecked == true, "Document Conversion activation");
        app.WaitForPluginsByAutomationId("ClosePluginsButton").AsButton().Invoke();
        UiWait.Until(() => !app.IsWindowOpen("Plugins"), "Plugins dialog to close");

        await AttachmentInput.ImportPdfDocumentAsync(app, source);
        var status = app.WaitForByAutomationId("StatusText");
        UiWait.Until(() =>
        {
            // Worker callback errors surface through the import handler before conversion starts.
            Assert.That(status.Name, Does.Not.StartWith("Could not import or convert PDFs"));
            Assert.That(status.Name, Does.Not.StartWith("Document conversion failed"));
            return File.Exists(markdown);
        }, "DOC2MD to publish the converted note", TimeSpan.FromSeconds(60));
        app.WaitForNoteCount(8);
        app.WaitForNoteItem(note);
        app.WaitForIndexReady();
        Assert.That(File.ReadAllBytes(imported), Is.EqualTo(original));
        Assert.That(File.ReadAllBytes(source), Is.EqualTo(original));
        var generated = File.ReadAllText(markdown);
        Assert.That(generated, Does.Contain("grid flexibility").IgnoreCase);
        Assert.That(generated, Does.Contain("<!-- notemanager-conversion-source: Market%20brief.pdf -->"));
        Assert.That(generated, Does.Contain("![[./Market brief.pdf]]"));

        // This term occurs only inside the PDF, never in the filename or source marker.
        app.SetSearchText("body:milestones");
        app.WaitForNoteCount(1);
        app.WaitForSelectedTitle(note);
        app.SetSearchText(string.Empty);
        app.WaitForNoteCount(8);
        app.SelectNote(note);
        app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
        var editor = app.WaitForByAutomationId("MarkdownEditor").AsTextBox();
        Assert.That(editor.Text.ReplaceLineEndings(), Is.EqualTo(generated.ReplaceLineEndings()));
        var edited = "Reviewed by fieldteam" + Environment.NewLine + Environment.NewLine + editor.Text;
        editor.Text = edited;
        app.SelectNote("03 Invoice.md");
        Assert.That(File.ReadAllText(markdown).ReplaceLineEndings(), Is.EqualTo(edited.ReplaceLineEndings()));
        app.Dispose();

        var saved = File.ReadAllBytes(markdown);
        var written = File.GetLastWriteTimeUtc(markdown);
        // A second document proves a fresh startup scan finished before we check for overwrites.
        File.Copy(source, Path.Combine(Vault.RootPath, "Follow up.pdf"));
        app = Launch(expectedNoteCount: 9);
        app.WaitForNoteItem("Follow up.md");
        Assert.That(File.ReadAllText(Path.Combine(Vault.RootPath, "Follow up.md")), Does.Contain("![[./Follow up.pdf]]"));
        app.SetSearchText("body:fieldteam");
        app.WaitForNoteCount(1);
        app.WaitForSelectedTitle(note);
        Assert.That(File.ReadAllBytes(markdown), Is.EqualTo(saved));
        Assert.That(File.GetLastWriteTimeUtc(markdown), Is.EqualTo(written));
        Assert.That(File.ReadAllBytes(imported), Is.EqualTo(original));
    }
}
