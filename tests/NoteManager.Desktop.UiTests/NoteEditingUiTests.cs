using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using NoteManager.Desktop.UiTests.Infrastructure;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[Category("EndToEnd")]
[NonParallelizable]
internal sealed class NoteEditingUiTests : UiTestBase
{
    [Test]
    public void MarkdownOpensInViewAndSwitchingModesKeepsTheDraft()
    {
        const string fileName = "03 Invoice.md";
        const string draftHeading = "Updated invoice";
        const string draft = "# " + draftHeading;
        var app = Launch();
        app.SelectNote(fileName);
        app.WaitForSelectedTitle(fileName);
        WaitForMarkdownPreview(app, "Invoice");

        app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
        var editor = app.WaitForByAutomationId("MarkdownEditor").AsTextBox();
        Assert.That(editor.Text, Does.StartWith("# Invoice"));
        editor.Text = draft;

        app.WaitForByAutomationId("NoteViewButton").AsButton().Invoke();
        WaitForMarkdownPreview(app, draftHeading);

        app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
        Assert.That(app.WaitForByAutomationId("MarkdownEditor").AsTextBox().Text, Is.EqualTo(draft));
    }

    [Test]
    public void UndoAfterSwitchingBetweenIdenticalEditorTexts_CannotChangeTheSecondNote()
    {
        const string firstName = "03 Invoice.md";
        const string secondName = "04 Draft invoice.md";
        const string original = "Common";
        const string matchingText = "CommonX";
        File.WriteAllText(Path.Combine(Vault.RootPath, firstName), original);
        var secondPath = Path.Combine(Vault.RootPath, secondName);
        File.WriteAllText(secondPath, matchingText);
        var app = Launch();
        app.SelectNote(firstName);
        app.WaitForSelectedTitle(firstName);
        app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
        app.MainWindow.Focus();
        var editor = app.WaitForByAutomationId("MarkdownEditor").AsTextBox();
        editor.Focus();

        Keyboard.Press(VirtualKeyShort.END);
        Keyboard.Type("X");
        UiWait.Until(() => editor.Text == matchingText, "the edited first note to match the second");
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_Z);
        UiWait.Until(() => editor.Text == original, "undo to work within the first note");
        Keyboard.Press(VirtualKeyShort.END);
        Keyboard.Type("X");
        UiWait.Until(() => editor.Text == matchingText, "the first note to match the second again");

        app.SelectNote(secondName);
        app.WaitForSelectedTitle(secondName);
        editor.Focus();
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_Z);
        Wait.UntilInputIsProcessed();
        Assert.That(editor.Text, Is.EqualTo(matchingText));
        app.SelectNote(firstName);
        app.WaitForSelectedTitle(firstName);

        Assert.That(File.ReadAllText(secondPath), Is.EqualTo(matchingText));
    }

    [Test]
    public void ExternalSaveConflict_RestoresThePreviouslySelectedRow()
    {
        const string firstName = "03 Invoice.md";
        const string secondName = "04 Draft invoice.md";
        const string draft = "Local editor draft";
        const string external = "External disk edit";
        var app = Launch();
        app.SelectNote(firstName);
        app.WaitForSelectedTitle(firstName);
        app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
        var editor = app.WaitForByAutomationId("MarkdownEditor").AsTextBox();
        editor.Text = draft;
        var firstPath = Path.Combine(Vault.RootPath, firstName);
        File.WriteAllText(firstPath, external);

        var attemptedRow = app.WaitForNoteItem(secondName);
        attemptedRow.ScrollIntoView();
        attemptedRow.Select();
        app.WaitForStatusContaining("Save conflict for " + firstName);

        UiWait.Until(
            () => app.WaitForNoteItem(firstName).IsSelected && !attemptedRow.IsSelected,
            "the note with the unresolved draft to stay highlighted");
        app.WaitForSelectedTitle(firstName);
        Assert.That(editor.Text, Is.EqualTo(draft));
        Assert.That(File.ReadAllText(firstPath), Is.EqualTo(external));

        app.WaitForByAutomationId("ReloadDiskAfterSaveConflict").AsButton().Invoke();
        UiWait.Until(() => editor.Text == external, "the external revision to load");
        app.SelectNote(secondName);
        app.WaitForSelectedTitle(secondName);
    }

    [Test]
    public void UnreadableNote_DisablesTheEditorUntilRetrySucceeds()
    {
        const string fileName = "03 Invoice.md";
        var app = Launch();
        app.WaitForDisplayedNoteItems(7);

        using (var exclusive = new FileStream(
                   Path.Combine(Vault.RootPath, fileName),
                   FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            app.SelectNote(fileName);
            app.WaitForSelectedTitle(fileName);
            app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
            UiWait.Until(
                () => !app.WaitForByAutomationId("MarkdownEditor").IsEnabled,
                "the Markdown editor to be disabled while the note is unreadable");
            Assert.That(app.WaitForByAutomationId("RetryLoadSelectedNote").IsEnabled, Is.True);
        }

        app.WaitForByAutomationId("RetryLoadSelectedNote").AsButton().Invoke();
        UiWait.Until(
            () => app.WaitForByAutomationId("MarkdownEditor").IsEnabled,
            "the Markdown editor to be enabled after a successful retry");
        Assert.That(app.WaitForByAutomationId("MarkdownEditor").AsTextBox().Text,
            Does.Contain("This invoice is paid."));
    }

    private static void WaitForMarkdownPreview(NoteManagerAppSession app, string heading)
    {
        var preview = app.WaitForByAutomationId("NoteMarkdownPreview");
        UiWait.Until(
            () => preview.FindFirstDescendant(factory => factory.ByName(heading)) is not null,
            $"the Markdown preview to render the heading '{heading}'");
        var editor = app.MainWindow.FindFirstDescendant(factory => factory.ByAutomationId("MarkdownEditor"));
        Assert.That(editor is null || editor.IsOffscreen, Is.True);
    }
}
