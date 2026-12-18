using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using NoteManager.Desktop.UiTests.Infrastructure;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[Category("EndToEnd")]
[NonParallelizable]
internal sealed class NoteSafetyUiTests : UiTestBase
{
    private const string Note = "03 Invoice.md";
    private const string OtherNote = "04 Draft invoice.md";
    private const string Draft = "# Invoice\r\n\r\nLocal changes — café 東京";
    private const string External = "External payment recorded";
    private string NotePath => Path.Combine(Vault.RootPath, Note);

    [Test]
    public void CrashRecoversTheCompleteUnsavedDraftAndAllowsSaving()
    {
        var (app, checkpoint) = RestartAfterCrash();
        Assert.That(OpenEditor(app).Text, Is.EqualTo(Draft));

        app.SelectNote(OtherNote);
        app.WaitForSelectedTitle(OtherNote);
        Assert.That(File.ReadAllText(NotePath), Is.EqualTo(Draft));
        Assert.That(File.Exists(checkpoint), Is.False, "A saved draft should not recover again.");
    }

    [Test]
    public void FailedSaveCancelsShutdownAndAllowsEditingUntilCloseSucceeds()
    {
        var original = File.ReadAllBytes(NotePath);
        var app = EditInvoice();
        const string amended = Draft + " after the failed close";
        using (File.Open(NotePath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            app.MainWindow.Close();
            app.WaitForStatusContaining("Could not save " + Note);
            app.WaitForSelectedTitle(Note);
            var editor = Editor(app);
            Assert.That(editor.IsEnabled, Is.True);
            Assert.That(editor.Text, Is.EqualTo(Draft));
            editor.Text = amended;
            Assert.That(editor.Text, Is.EqualTo(amended));
        }

        Assert.That(File.ReadAllBytes(NotePath), Is.EqualTo(original));
        app.MainWindow.Close();
        app.WaitForExit();
        Assert.That(File.ReadAllText(NotePath), Is.EqualTo(amended));
    }

    [Test]
    public void CrashWithAnExternalEditShowsBothRevisionsAndSavesTheMerge()
    {
        var (app, checkpoint) = RestartAfterCrash(externalEdit: External);
        var editor = OpenEditor(app);
        Assert.That(editor.Text, Is.EqualTo(Draft));
        WaitForDiskRevision(app, External);
        Assert.That(File.ReadAllText(NotePath), Is.EqualTo(External));

        const string merged = Draft + "\r\n" + External;
        editor.Text = merged;
        Invoke(app, "SaveMergedDraft");
        UiWait.Until(() => File.ReadAllText(NotePath) == merged, "the merged note on disk");
        app.SelectNote(OtherNote);
        app.SelectNote(Note);
        Assert.That(Editor(app).Text, Is.EqualTo(merged));
        Assert.That(File.Exists(checkpoint), Is.False);
    }

    [Test]
    public void OverwriteConfirmationCannotReplaceANewerExternalRevision()
    {
        var app = EditInvoice();
        TriggerConflict(app, External);
        var dialog = OpenConfirmation(app, "OverwriteDisk", "Overwrite external revision");
        const string latest = "Newer payment recorded while confirmation was open";
        File.WriteAllText(NotePath, latest);
        Respond(app, dialog, confirm: true);

        WaitForDiskRevision(app, latest);
        Assert.That(File.ReadAllText(NotePath), Is.EqualTo(latest));
        Assert.That(Editor(app).Text, Is.EqualTo(Draft));
        ReloadDisk(app, latest);
    }

    [TestCase("RecreateNote", "Recreate note")]
    [TestCase("AcceptDeletion", "Discard local draft")]
    public void ExternalDeletionRequiresConfirmation(string action, string title)
    {
        var app = EditInvoice();
        TriggerConflict(app, null);
        Respond(app, OpenConfirmation(app, action, title), confirm: false);
        Assert.That(File.Exists(NotePath), Is.False);
        app.WaitForSelectedTitle(Note);
        Assert.That(Editor(app).Text, Is.EqualTo(Draft));

        Respond(app, OpenConfirmation(app, action, title), confirm: true);
        if (action == "RecreateNote")
        {
            UiWait.Until(() => File.ReadAllText(NotePath) == Draft, "the recreated Markdown file");
            app.SelectNote(OtherNote);
            app.SelectNote(Note);
            Assert.That(Editor(app).Text, Is.EqualTo(Draft));
        }
        else
        {
            app.WaitForNoteCount(6);
            app.WaitForDisplayedNoteItems(6);
            Assert.That(app.WaitForByAutomationId("NotesList")
                .FindFirstDescendant(cf => cf.ByName(Note)), Is.Null);
            Assert.That(File.Exists(NotePath), Is.False);
        }
    }

    [Test]
    public void DeleteConfirmsTheRelativePathAndRefreshesSearchForSameNamedNotes()
    {
        const string fileName = "Ledger.md";
        const string removed = "Northernpayment";
        const string kept = "Southernpayment";
        var north = CreateLedger("North", removed);
        var south = CreateLedger("South", kept);
        var app = Launch(expectedNoteCount: 9);
        app.SetSearchText(removed);
        app.WaitForDisplayedNoteItems(1);
        app.SelectNote(fileName);
        Assert.That(OpenEditor(app).Text, Is.EqualTo(removed));
        var dialog = OpenConfirmation(app, "DeleteNoteButton", "Delete note");
        var message = DialogControl(dialog, "ConfirmationMessage").Name;
        Respond(app, dialog, confirm: false);
        Assert.That(File.ReadAllText(north), Is.EqualTo(removed));
        Assert.That(File.ReadAllText(south), Is.EqualTo(kept));
        Assert.That(message, Does.Contain(Path.Combine("North", fileName)));

        Respond(app, OpenConfirmation(app, "DeleteNoteButton", "Delete note"), confirm: true);
        app.WaitForNoSearchResults();
        app.WaitForIndexReady();
        Assert.That(File.Exists(north), Is.False);
        Assert.That(File.ReadAllText(south), Is.EqualTo(kept));
        app.SetSearchText(kept);
        app.WaitForDisplayedNoteItems(1);
        app.SelectNote(fileName);
        Assert.That(Editor(app).Text, Is.EqualTo(kept));
        app.SetSearchText(removed);
        app.WaitForNoSearchResults();

        string CreateLedger(string folder, string text)
        {
            var directory = Directory.CreateDirectory(Path.Combine(Vault.RootPath, folder));
            var path = Path.Combine(directory.FullName, fileName);
            File.WriteAllText(path, text);
            return path;
        }
    }

    [TestCase("DeleteNoteButton", "Delete note", "Delete this note?", "cannot be undone", "Delete note")]
    [TestCase("OverwriteDisk", "Overwrite external revision", "Overwrite the disk version?",
        "only if it has not changed again", "Overwrite disk")]
    [TestCase("RecreateNote", "Recreate note", "Recreate this note?", "from your local draft", "Recreate note")]
    [TestCase("AcceptDeletion", "Discard local draft", "Discard your local draft?",
        "discard your unsaved draft", "Accept deletion")]
    public void ConfirmationAndCancelProtectBothVersions(
        string action, string title, string heading, string warning, string confirmLabel)
    {
        var app = EditInvoice();
        string? disk = File.ReadAllText(NotePath);
        if (action != "DeleteNoteButton")
        {
            disk = action == "OverwriteDisk" ? External : null;
            TriggerConflict(app, disk);
        }

        var dialog = OpenConfirmation(app, action, title);
        var displayedHeading = DialogControl(dialog, "ConfirmationHeading").Name;
        var message = DialogControl(dialog, "ConfirmationMessage").Name;
        var button = DialogControl(dialog, "ConfirmButton").Name;
        Respond(app, dialog, confirm: false);

        app.WaitForSelectedTitle(Note);
        using var assertions = Assert.EnterMultipleScope();
        Assert.That(displayedHeading, Is.EqualTo(heading));
        Assert.That(message, Does.Contain(Note).And.Contain(warning));
        Assert.That(button, Is.EqualTo(confirmLabel));
        Assert.That(Editor(app).Text, Is.EqualTo(Draft));
        Assert.That(File.Exists(NotePath) ? File.ReadAllText(NotePath) : null, Is.EqualTo(disk));

        // Resolve the conflict before reporting label failures so the test process can exit normally.
        if (disk == External)
        {
            ReloadDisk(app, External);
        }
        else if (disk is null)
        {
            Respond(app, OpenConfirmation(app, "AcceptDeletion", "Discard local draft"), confirm: true);
            app.WaitForNoteCount(6);
        }
    }

    private NoteManagerAppSession EditInvoice()
    {
        var app = Launch();
        app.SelectNote(Note);
        app.WaitForSelectedTitle(Note);
        var editor = OpenEditor(app);
        editor.Text = Draft;
        Assert.That(editor.Text, Is.EqualTo(Draft));
        return app;
    }

    private (NoteManagerAppSession App, string Checkpoint) RestartAfterCrash(string? externalEdit = null)
    {
        var original = File.ReadAllBytes(NotePath);
        var app = EditInvoice();
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NoteManager", "Drafts");
        var checkpoint = WaitForCheckpoint(root);
        app.TerminateWithoutSaving();
        app.Dispose();

        try
        {
            Assert.That(File.ReadAllBytes(NotePath), Is.EqualTo(original));
            if (externalEdit is not null)
            {
                File.WriteAllText(NotePath, externalEdit);
            }

            var restored = Launch();
            restored.WaitForSelectedTitle(Note);
            return (restored, checkpoint);
        }
        finally
        {
            // Leave the dead session's marker in place during recovery, then clean up just that marker.
            var name = Path.GetFileNameWithoutExtension(checkpoint);
            if (Guid.TryParseExact(name[(name.LastIndexOf('-') + 1)..], "N", out var session))
            {
                File.Delete(Path.Combine(root, $"{session:N}.owner"));
            }
        }
    }

    private string WaitForCheckpoint(string root)
    {
        // Only inspect completed checkpoints belonging to this disposable vault.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Vault.RootPath.ToUpperInvariant())));
        var directory = Path.Combine(root, key);
        return UiWait.UntilNotNull(() =>
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
            {
                using var json = JsonDocument.Parse(File.ReadAllBytes(path));
                if (json.RootElement.GetProperty("NotePath").GetString() == NotePath
                    && json.RootElement.GetProperty("Markdown").GetString() == Draft)
                {
                    return path;
                }
            }
            return null;
        }, "a complete checkpoint for the unsaved invoice");
    }

    private void TriggerConflict(NoteManagerAppSession app, string? external)
    {
        if (external is null)
        {
            File.Delete(NotePath);
        }
        else
        {
            File.WriteAllText(NotePath, external);
        }

        // Selecting another row requests a save. The conflict must block that selection.
        app.WaitForNoteItem(OtherNote).Select();
        app.WaitForStatusContaining("Save conflict for " + Note);
        app.WaitForSelectedTitle(Note);
        Assert.That(Editor(app).Text, Is.EqualTo(Draft));
        if (external is not null)
        {
            WaitForDiskRevision(app, external);
        }
    }

    private static void WaitForDiskRevision(NoteManagerAppSession app, string expected)
    {
        var disk = app.WaitForByAutomationId("ExternalRevision").AsTextBox();
        UiWait.Until(() => disk.Text == expected, $"the displayed disk revision to read '{expected}'");
        Assert.That(disk.IsReadOnly, Is.True);
    }

    private static void ReloadDisk(NoteManagerAppSession app, string expected)
    {
        Invoke(app, "ReloadDiskAfterSaveConflict");
        UiWait.Until(() => Editor(app).Text == expected, "the current revision to reload");
    }

    private static TextBox OpenEditor(NoteManagerAppSession app)
    {
        Invoke(app, "NoteEditButton");
        return Editor(app);
    }

    private static TextBox Editor(NoteManagerAppSession app)
        => app.WaitForByAutomationId("MarkdownEditor").AsTextBox();

    private static void Invoke(NoteManagerAppSession app, string id)
        => app.WaitForByAutomationId(id).AsButton().Invoke();

    private static Window OpenConfirmation(NoteManagerAppSession app, string action, string title)
    {
        Invoke(app, action);
        return app.WaitForWindow(title);
    }

    private static AutomationElement DialogControl(Window dialog, string id)
        => UiWait.UntilNotNull(() => dialog.FindFirstDescendant(cf => cf.ByAutomationId(id)), id);

    private static void Respond(NoteManagerAppSession app, Window dialog, bool confirm)
    {
        DialogControl(dialog, confirm ? "ConfirmButton" : "CancelButton").AsButton().Invoke();
        UiWait.Until(() => app.MainWindow.IsEnabled, "the confirmation to close");
    }
}
