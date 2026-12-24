using System.Drawing.Imaging;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using NoteManager.Desktop.UiTests.Infrastructure;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[Category("EndToEnd")]
[NonParallelizable]
internal sealed class NoteManagementUiTests : UiTestBase
{
    private const string Invoice = "03 Invoice.md";
    private const string OtherInvoice = "04 Draft invoice.md";
    private string InvoicePath => Path.Combine(Vault.RootPath, Invoice);

    [Test]
    public void NoteContextMenuOffersFileAndLocationActions()
    {
        var app = Launch();
        var row = app.WaitForNoteItem(OtherInvoice);
        row.ScrollIntoView();
        row.RightClick();

        UiWait.Until(() => app.MainWindow.FindFirstDescendant(cf => cf.ByName("Open file in editor")) is not null,
            "open file context menu item");
        Assert.That(app.MainWindow.FindFirstDescendant(cf => cf.ByName("Open file path")), Is.Not.Null);
    }

    [Test]
    public void CtrlNWhileFilteredSavesDraftClearsFiltersAndOpensUniqueNoteForEditing()
    {
        var existing = Path.Combine(Vault.RootPath, "Untitled note.md");
        var numbered = Path.Combine(Vault.RootPath, "Untitled note (1).md");
        File.WriteAllText(existing, "First occupied name");
        File.WriteAllText(numbered, "Second occupied name");
        var app = Launch(expectedNoteCount: 9);
        app.SelectNavigationItem("finance");
        app.WaitForNoteCount(2);
        app.SetSearchText("paid");
        app.WaitForNoteCount(1);
        app.WaitForSelectedTitle(Invoice);
        Assert.That(app.WaitForNavigationItem("finance").IsSelected, Is.True);

        var original = File.ReadAllText(InvoicePath);
        var draft = original.Replace("is paid", "is paid in full");
        var editor = OpenEditor(app);
        editor.Text = draft;
        Assert.That(editor.Text, Is.Not.EqualTo(original));
        Assert.That(File.ReadAllText(InvoicePath), Is.EqualTo(original));
        app.MainWindow.Focus();
        editor.Focus();
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_N);

        const string created = "Untitled note (2).md";
        app.WaitForSelectedTitle(created);
        app.WaitForSearchText(string.Empty);
        app.WaitForNoteCount(10);
        Assert.That(app.WaitForNavigationItem("All notes").IsSelected, Is.True);
        Assert.That(File.ReadAllText(InvoicePath), Is.EqualTo(draft));
        Assert.That(File.ReadAllText(existing), Is.EqualTo("First occupied name"));
        Assert.That(File.ReadAllText(numbered), Is.EqualTo("Second occupied name"));
        var newPath = Path.Combine(Vault.RootPath, created);
        Assert.That(File.ReadAllText(newPath), Is.Empty);
        var newEditor = app.WaitForByAutomationId("MarkdownEditor").AsTextBox();
        Assert.That(newEditor.Text, Is.Empty);
        newEditor.Text = "New note body";
        app.SelectNote(Invoice);
        Assert.That(File.ReadAllText(newPath), Is.EqualTo("New note body"));
        Assert.That(newEditor.Text, Is.EqualTo(draft));
    }

    [Test]
    public void AssignTagsValidatesCancelsThenPersistsCountsAndSearchAcrossRestart()
    {
        const string body = "# Invoice\r\n\r\nThis invoice is paid.\r\n\r\n";
        var original = body + "tags:\r\n  - finance";
        var updated = body + "tags:\r\n  - active\r\n  - reviewed";
        File.WriteAllText(InvoicePath, original);
        var app = Launch();
        app.SelectNote(Invoice);
        WaitForBadge(app, "finance", 2);
        var dialog = OpenTags(app);
        ChangeTags(dialog);
        TagField(dialog, "NewTags").Text = "Reviewed, REVIEWED; invalid/tag";
        TagButton(dialog, "Save tags").Invoke();
        UiWait.Until(() => dialog.FindFirstDescendant(cf => cf.ByAutomationId("TagValidation"))?.Name
            == "Unsupported tag names: invalid/tag", "invalid tag validation");
        Assert.That(File.ReadAllText(InvoicePath), Is.EqualTo(original));
        CloseTags(app, dialog, "Cancel");
        Assert.That(File.ReadAllText(InvoicePath), Is.EqualTo(original));
        WaitForBadge(app, "finance", 2);
        WaitForBadge(app, "active", 2);

        dialog = OpenTags(app);
        Assert.That(TagField(dialog, "NewTags").Text, Is.Empty);
        ChangeTags(dialog);
        TagField(dialog, "NewTags").Text = "Reviewed, reviewed; ACTIVE";
        CloseTags(app, dialog, "Save tags");
        UiWait.Until(() => File.ReadAllText(InvoicePath) == updated, "one normalized tag block with the body intact");
        CheckTagsAndSearch(app);
        app.Dispose();

        app = Launch();
        CheckTagsAndSearch(app);
        Assert.That(File.ReadAllText(InvoicePath), Is.EqualTo(updated));
        dialog = OpenTags(app);
        Assert.That(TagChoice(dialog, "active").IsChecked, Is.True);
        Assert.That(TagChoice(dialog, "reviewed").IsChecked, Is.True);
        Assert.That(TagChoice(dialog, "finance").IsChecked, Is.False);
        CloseTags(app, dialog, "Cancel");
    }

    [Test]
    public void ImportAtCaretCopiesWithoutOverwritingAndRestoresPreviewsOnRestart()
    {
        const string original = "Opening paragraph\r\n\r\nClosing paragraph";
        const string expected = "Opening paragraph\r\n\r\n![[./Brief (1).doc]]\r\n![[./Guide (2).pdf]]\r\n\r\nClosing paragraph";
        File.WriteAllText(InvoicePath, original);
        var source = Directory.CreateDirectory(Path.Combine(Vault.WorkspacePath, "incoming files"));
        var brief = Path.Combine(source.FullName, "Brief.doc");
        var guide = Path.Combine(source.FullName, "Guide.pdf");
        File.WriteAllText(brief, @"{\rtf1\ansi External brief}");
        File.Copy(Path.Combine(UiTestPaths.RepositoryRoot, "spikes", "AvaloniaPdfSpike", "Assets", "orbital-guide.pdf"), guide);
        var document = File.ReadAllBytes(brief);
        var pdf = File.ReadAllBytes(guide);
        var occupied = new[] { "Brief.doc", "Guide.pdf", "Guide (1).pdf" };
        foreach (var name in occupied)
        {
            File.WriteAllText(Path.Combine(Vault.RootPath, name), "Keep " + name);
        }

        var app = Launch();
        app.SelectNote(Invoice);
        var editor = OpenEditor(app);
        app.MainWindow.Focus();
        editor.Focus();
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.END);
        Keyboard.Type(VirtualKeyShort.HOME);
        Wait.UntilInputIsProcessed();
        AttachmentInput.ChooseFiles(app, brief, guide);
        WaitForSavedEmbeds(app, InvoicePath, expected);
        Assert.That(editor.Text, Is.EqualTo(expected));
        CheckPreviews(app, "NoteAttachments");
        foreach (var name in occupied)
        {
            Assert.That(File.ReadAllText(Path.Combine(Vault.RootPath, name)), Is.EqualTo("Keep " + name));
        }
        Assert.That(File.ReadAllBytes(brief), Is.EqualTo(document));
        Assert.That(File.ReadAllBytes(guide), Is.EqualTo(pdf));
        app.Dispose();

        // The reopened previews must use the vault copies, with the original directory unavailable.
        File.Delete(brief);
        File.Delete(guide);
        app = Launch();
        app.SelectNote(Invoice);
        CheckPreviews(app, "NoteMarkdownPreview");
        Assert.That(OpenEditor(app).Text, Is.EqualTo(expected));
        Assert.That(File.ReadAllBytes(Path.Combine(Vault.RootPath, "Brief (1).doc")), Is.EqualTo(document));
        Assert.That(File.ReadAllBytes(Path.Combine(Vault.RootPath, "Guide (2).pdf")), Is.EqualTo(pdf));
    }

    [Test]
    [Category("AttachmentDrop")]
    public void DropAllSupportedFormatsIntoEditorPreservesOrderAndInlinePreviewsAfterRestart()
    {
        const string note = "05 Archived roadmap.md";
        var folder = Path.Combine(Vault.RootPath, "Archive");
        var path = Path.Combine(folder, note);
        File.WriteAllText(path, "BeforeAfter");
        var incoming = Directory.CreateDirectory(Path.Combine(Vault.WorkspacePath, "incoming files"));
        var samples = AttachmentSamples.CreateBatch(incoming.FullName);
        var sources = samples.Select(sample => sample.Path).ToArray();
        string[] formats = [".pdf", ".jpg", ".jpeg", ".png", ".gif", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx"];
        Assert.That(sources.Select(Path.GetExtension), Is.EquivalentTo(formats).IgnoreCase);
        var originals = sources.ToDictionary(source => source, File.ReadAllBytes);
        var embeds = string.Join("\r\n", sources.Select(source => $"![[./{Path.GetFileName(source)}]]"));
        var expected = $"Before\r\n\r\n{embeds}\r\n\r\nAfter";
        string[] preview =
        [
            "Before",
            .. samples.SelectMany(sample => new[] { Path.GetFileName(sample.Path), sample.Preview }),
            "After"
        ];

        var app = Launch();
        app.SelectNote(note);
        var editor = OpenEditor(app);
        DropAtCaret(app, editor, "Before".Length, sources);
        WaitForSavedEmbeds(app, path, expected);
        Assert.That(editor.Text, Is.EqualTo(expected));
        foreach (var (source, bytes) in originals)
        {
            var name = Path.GetFileName(source);
            Assert.That(File.ReadAllBytes(source), Is.EqualTo(bytes), $"Original {name}");
            Assert.That(File.ReadAllBytes(Path.Combine(folder, name)), Is.EqualTo(bytes), $"Copy of {name}");
            Assert.That(File.Exists(Path.Combine(Vault.RootPath, name)), Is.False, $"Unexpected root copy of {name}");
        }

        app.WaitForByAutomationId("NoteViewButton").AsButton().Invoke();
        CheckInlinePreviews(app, preview);
        app.Dispose();

        // The reopened note must render each attachment from its saved sibling copy.
        foreach (var source in sources)
        {
            File.Delete(source);
        }
        app = Launch();
        app.SelectNote(note);
        CheckInlinePreviews(app, preview);
        Assert.That(OpenEditor(app).Text, Is.EqualTo(expected));
    }

    [Test]
    [Category("AttachmentDrop")]
    public void DropTwoFilesWithTheSameNameNumbersBothCopiesAndKeepsTheDraft()
    {
        const string expected = "Draft\r\n\r\n![[./file 1.png]]\r\n![[./file 2.png]]\r\n\r\nEnd";
        var local = AttachmentSamples.WriteImage(Path.Combine(Vault.RootPath, "file.png"), ImageFormat.Png, 2);
        var external = AttachmentSamples.WriteImage(Path.Combine(Vault.WorkspacePath, "file.png"), ImageFormat.Png, 7);
        var ignored = Path.Combine(Vault.WorkspacePath, "ignore.txt");
        File.WriteAllText(ignored, "Unsupported file");
        var first = File.ReadAllBytes(local);
        var second = File.ReadAllBytes(external);

        var app = Launch();
        app.SelectNote(Invoice);
        var editor = OpenEditor(app);
        var saved = File.ReadAllText(InvoicePath);
        editor.Text = "DraftEnd";
        Assert.That(File.ReadAllText(InvoicePath), Is.EqualTo(saved));
        DropAtCaret(app, editor, "Draft".Length, local, ignored, external);
        WaitForSavedEmbeds(app, InvoicePath, expected);
        Assert.That(editor.Text, Is.EqualTo(expected));
        Assert.That(File.ReadAllBytes(local), Is.EqualTo(first));
        Assert.That(File.ReadAllBytes(external), Is.EqualTo(second));
        Assert.That(File.ReadAllBytes(Path.Combine(Vault.RootPath, "file 1.png")), Is.EqualTo(first));
        Assert.That(File.ReadAllBytes(Path.Combine(Vault.RootPath, "file 2.png")), Is.EqualTo(second));
        Assert.That(File.Exists(Path.Combine(Vault.RootPath, "ignore.txt")), Is.False);
        app.WaitForByAutomationId("NoteViewButton").AsButton().Invoke();
        CheckInlinePreviews(app, ["Draft", "file 1.png", "Image ready · 2 × 3", "file 2.png", "Image ready · 7 × 8", "End"]);
    }

    [Test]
    [Category("AttachmentDrop")]
    public void DropIntoEditorCopiesBesideNoteAndRendersAtTheCaretAfterRestart()
    {
        const string note = "05 Archived roadmap.md";
        const string expected = "Before\r\n\r\n![[./Photo 2.GIF]]\r\n\r\nAfter";
        var folder = Path.Combine(Vault.RootPath, "Archive");
        var path = Path.Combine(folder, note);
        File.WriteAllText(path, "BeforeAfter");
        var source = Path.Combine(Vault.RootPath, "Photo.GIF");
        var image = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        File.WriteAllBytes(source, image);
        File.WriteAllText(Path.Combine(folder, "Photo.GIF"), "keep original");
        File.WriteAllText(Path.Combine(folder, "Photo 1.GIF"), "keep first copy");

        var app = Launch();
        app.SelectNote(note);
        var editor = OpenEditor(app);
        DropAtCaret(app, editor, "Before".Length, source);
        WaitForSavedEmbeds(app, path, expected);
        Assert.That(editor.Text, Is.EqualTo(expected));
        Assert.That(File.ReadAllBytes(source), Is.EqualTo(image));
        Assert.That(File.ReadAllBytes(Path.Combine(folder, "Photo 2.GIF")), Is.EqualTo(image));
        Assert.That(File.ReadAllText(Path.Combine(folder, "Photo.GIF")), Is.EqualTo("keep original"));
        Assert.That(File.ReadAllText(Path.Combine(folder, "Photo 1.GIF")), Is.EqualTo("keep first copy"));
        app.WaitForByAutomationId("NoteViewButton").AsButton().Invoke();
        string[] preview = ["Before", "Photo 2.GIF", "Image ready · 1 × 1", "After"];
        CheckInlinePreviews(app, preview);
        app.Dispose();

        File.Delete(source);
        app = Launch();
        app.SelectNote(note);
        CheckInlinePreviews(app, preview);
    }

    [Test]
    [Category("AttachmentDrop")]
    public void DropOnUnselectedRowAppendsOnlyToThatNoteAndPreservesTheDraft()
    {
        const string draft = "Do not attach here\r\n\r\nKeep this unsaved edit";
        const string target = "Target introduction\r\n\r\nFinal target paragraph";
        const string appended = target + "\r\n\r\n![[./Review.doc]]\r\n![[./Terms.doc]]";
        var targetPath = Path.Combine(Vault.RootPath, OtherInvoice);
        File.WriteAllText(targetPath, target);
        var review = Path.Combine(Vault.WorkspacePath, "Review.doc");
        var terms = Path.Combine(Vault.WorkspacePath, "Terms.doc");
        File.WriteAllText(review, @"{\rtf1\ansi Review copy}");
        File.WriteAllText(terms, @"{\rtf1\ansi Terms copy}");
        var original = File.ReadAllText(InvoicePath);
        var app = Launch();
        app.SelectNote(Invoice);
        var editor = OpenEditor(app);
        editor.Text = draft;
        app.MainWindow.Focus();
        editor.Focus();
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.HOME);
        var row = app.WaitForNoteItem(OtherInvoice);
        Assert.That(row.IsSelected, Is.False);
        Assert.That(File.ReadAllText(InvoicePath), Is.EqualTo(original));

        AttachmentInput.DropFiles(app, row, review, terms);
        WaitForSavedEmbeds(app, targetPath, appended);
        app.WaitForSelectedTitle(OtherInvoice);
        Assert.That(editor.Text, Is.EqualTo(appended));
        Assert.That(File.ReadAllText(InvoicePath), Is.EqualTo(draft));
        Assert.That(Directory.GetFiles(Vault.RootPath, "*.doc").Select(Path.GetFileName),
            Is.EquivalentTo(new[] { "Review.doc", "Terms.doc" }));
        foreach (var source in new[] { review, terms })
        {
            var copy = Path.Combine(Vault.RootPath, Path.GetFileName(source));
            Assert.That(File.ReadAllBytes(copy), Is.EqualTo(File.ReadAllBytes(source)));
        }
        app.SelectNote(Invoice);
        Assert.That(editor.Text, Is.EqualTo(draft));
        Assert.That(File.ReadAllText(targetPath), Is.EqualTo(appended));
    }

    private static void DropAtCaret(NoteManagerAppSession app, TextBox editor, int offset, params string[] paths)
    {
        app.MainWindow.Focus();
        editor.Focus();
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.HOME);
        for (var index = 0; index < offset; index++)
        {
            Keyboard.Type(VirtualKeyShort.RIGHT);
        }
        Wait.UntilInputIsProcessed();
        AttachmentInput.DropFiles(app, editor, paths);
    }

    private static void CheckInlinePreviews(NoteManagerAppSession app, string[] expected)
    {
        var preview = app.WaitForByAutomationId("NoteMarkdownPreview");
        // The native PDF web view can lead recursive UI Automation searches back to the
        // main window. Read only the Markdown blocks and each viewer's own text fields.
        string[] ReadBlocks() => preview.FindAllChildren()
            .SelectMany(block => block.ControlType == ControlType.Text
                ? new[] { block.Name }
                : block.FindAllChildren()
                    .SelectMany(viewer => viewer.FindAllChildren(cf => cf.ByControlType(ControlType.Text)))
                    .Where(field => field.AutomationId is "FileNameText" or "PreviewText" or "StatusText")
                    .Select(field => field.Name))
            .ToArray();

        Assert.That(ReadBlocks, Is.EqualTo(expected).After(15000, 200), "Inline filenames and decoded previews in note order");
        Assert.That(app.WaitForByAutomationId("NoteAttachments").FindAllChildren(), Is.Empty,
            "Inline previews must not appear a second time below the note");
    }

    private static void WaitForSavedEmbeds(NoteManagerAppSession app, string path, string expected)
    {
        UiWait.Until(() => File.ReadAllText(path).Contains("![[", StringComparison.Ordinal),
            $"attachment embeds in {Path.GetFileName(path)}", TimeSpan.FromSeconds(10));
        Assert.That(File.ReadAllText(path), Is.EqualTo(expected));
        app.WaitForIndexReady();
    }

    private static void CheckPreviews(NoteManagerAppSession app, string container)
    {
        var attachments = app.WaitForByAutomationId(container);
        foreach (var text in new[] { "Brief (1).doc", "DOC document", "Guide (2).pdf", "Interactive PDF ready" })
        {
            UiWait.UntilNotNull(() => attachments.FindFirstDescendant(cf => cf.ByName(text)),
                $"attachment preview '{text}'");
        }
    }

    private static void CheckTagsAndSearch(NoteManagerAppSession app)
    {
        app.WaitForIndexReady();
        WaitForBadge(app, "finance", 1);
        WaitForBadge(app, "active", 3);
        WaitForBadge(app, "reviewed", 1);
        app.SelectNavigationItem("reviewed");
        app.WaitForNoteCount(1);
        app.WaitForSelectedTitle(Invoice);
        app.SelectNavigationItem("All notes");
        app.WaitForNoteCount(7);
        app.SetSearchText("tag:finance");
        app.WaitForNoteCount(1);
        app.WaitForSelectedTitle(OtherInvoice);
        app.SetSearchText("tag:reviewed");
        app.WaitForSelectedTitle(Invoice);
        app.WaitForNoteCount(1);
    }

    private static void WaitForBadge(NoteManagerAppSession app, string tag, int count)
    {
        var row = app.WaitForNavigationItem(tag);
        UiWait.Until(() => row.FindFirstDescendant(cf => cf.ByAutomationId("NavigationCount"))?.Name == $"{count}",
            $"navigation badge '{tag}' to show {count}");
    }

    private static Window OpenTags(NoteManagerAppSession app)
    {
        app.WaitForByAutomationId("AssignTagsButton").AsButton().Invoke();
        return app.WaitForWindow("Assign tags");
    }

    private static void ChangeTags(Window dialog)
    {
        var finance = TagChoice(dialog, "finance");
        Assert.That(finance.IsChecked, Is.True);
        finance.Toggle();
        var filter = TagField(dialog, "TagFilter");
        filter.Text = "ACTI";
        UiWait.Until(() => dialog.FindFirstDescendant(cf => cf.ByName("finance")) is null, "tag list to filter");
        var active = TagChoice(dialog, "active");
        Assert.That(active.IsChecked, Is.False);
        active.Toggle();
        filter.Text = string.Empty;
        Assert.That(TagChoice(dialog, "finance").IsChecked, Is.False);
        Assert.That(TagChoice(dialog, "active").IsChecked, Is.True);
    }

    private static CheckBox TagChoice(Window dialog, string tag)
        => UiWait.UntilNotNull(() => dialog.FindFirstDescendant(cf => cf.ByName(tag))?.AsCheckBox(), $"tag '{tag}'");

    private static TextBox TagField(Window dialog, string id)
        => UiWait.UntilNotNull(() => dialog.FindFirstDescendant(cf => cf.ByAutomationId(id))?.AsTextBox(), id);

    private static Button TagButton(Window dialog, string name)
        => UiWait.UntilNotNull(() => dialog.FindFirstDescendant(cf => cf.ByName(name))?.AsButton(), name);

    private static void CloseTags(NoteManagerAppSession app, Window dialog, string button)
    {
        TagButton(dialog, button).Invoke();
        UiWait.Until(() => app.MainWindow.IsEnabled, "Assign tags to close");
    }

    private static TextBox OpenEditor(NoteManagerAppSession app)
    {
        app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
        return app.WaitForByAutomationId("MarkdownEditor").AsTextBox();
    }
}
