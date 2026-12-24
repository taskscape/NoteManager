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
    private const ushort HomeScanCode = 0x47;
    private const ushort EndScanCode = 0x4F;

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

    [TestCase("MarkdownBold", "**")]
    [TestCase("MarkdownItalic", "*")]
    public void MarkdownContextMenuFormatsOnlyTheSelectionAndSupportsUndo(string command, string marker)
    {
        const string original = "Before\nselected text";
        var (app, editor) = OpenMarkdownEditor(original);
        editor.RightClick();
        Assert.That(MenuItem(app, "MarkdownBold").IsEnabled, Is.False);
        Assert.That(MenuItem(app, "MarkdownItalic").IsEnabled, Is.False);
        Assert.That(MenuItem(app, "MarkdownCut").IsEnabled, Is.False);
        Assert.That(MenuItem(app, "MarkdownCopy").IsEnabled, Is.False);
        Assert.That(MenuItem(app, "MarkdownPaste").IsEnabled, Is.True);
        Keyboard.Type(VirtualKeyShort.ESCAPE);
        UiWait.Until(() => app.FindInOpenWindows(command) is null, "the menu to close");

        editor.Focus();
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.END);
        SelectToLineBoundary(HomeScanCode);
        Keyboard.Type(VirtualKeyShort.APPS);
        // The popup can be visible to automation before its bindings reflect the keyboard selection.
        UiWait.Until(() => MenuItem(app, "MarkdownCut").IsEnabled &&
                           MenuItem(app, "MarkdownCopy").IsEnabled &&
                           MenuItem(app, command).IsEnabled, "selection commands to become enabled", TimeSpan.FromSeconds(5));
        MenuItem(app, command).Click();
        UiWait.Until(() => editor.Text == $"Before\n{marker}selected text{marker}", "only the selection to be formatted");

        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_Z);
        UiWait.Until(() => editor.Text == original, "undo to remove the formatting");
    }

    [TestCase("MarkdownInsertTable", "\n\n| column 1 | column 2 |\n| -------- | -------- |\n|          |          |\n")]
    [TestCase("MarkdownInsertLink", "[link text](<linked file>)")]
    public void MarkdownContextMenuInsertsAtTheCaretAndSavesTheNote(string command, string insertion)
    {
        var (app, editor) = OpenMarkdownEditor("Before\nAfter");
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.HOME);
        Keyboard.Type(VirtualKeyShort.END);
        Keyboard.Type(VirtualKeyShort.APPS);
        MenuItem(app, command).Click();

        var expected = $"Before{insertion}\nAfter";
        UiWait.Until(() => editor.Text == expected, "the template to be inserted at the caret");
        app.SelectNote("04 Draft invoice.md");
        app.WaitForSelectedTitle("04 Draft invoice.md");
        Assert.That(File.ReadAllText(Path.Combine(Vault.RootPath, "03 Invoice.md")), Is.EqualTo(expected));
    }

    [Test]
    public void MarkdownContextMenuInsertsAtTheActiveEndWithoutDeletingSelectedText()
    {
        var (app, editor) = OpenMarkdownEditor("Before\nAfter");
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.HOME);
        SelectToLineBoundary(EndScanCode);
        Keyboard.Type(VirtualKeyShort.APPS);
        MenuItem(app, "MarkdownInsertLink").Click();
        UiWait.Until(() => editor.Text == "Before[link text](<linked file>)\nAfter", "the selection to stay intact");
    }

    private static void SelectToLineBoundary(ushort scanCode)
    {
        // Send the extended Home or End key. Windows can release Shift for the corresponding
        // numeric keypad key, moving the caret without selecting the line.
        using (Keyboard.Pressing(VirtualKeyShort.SHIFT))
            Keyboard.TypeScanCode(scanCode, true);
    }

    private (NoteManagerAppSession App, TextBox Editor) OpenMarkdownEditor(string text)
    {
        const string fileName = "03 Invoice.md";
        File.WriteAllText(Path.Combine(Vault.RootPath, fileName), text);
        var app = Launch();
        app.SelectNote(fileName);
        app.WaitForSelectedTitle(fileName);
        app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
        app.MainWindow.Focus();
        var editor = app.WaitForByAutomationId("MarkdownEditor").AsTextBox();
        editor.Focus();
        return (app, editor);
    }

    private static AutomationElement MenuItem(NoteManagerAppSession app, string id)
        => UiWait.UntilNotNull(() => app.FindInOpenWindows(id), id, TimeSpan.FromSeconds(5));

    [TestCase("\n")]
    [TestCase("\r\n")]
    public void EnterUsesTheNotesExistingLineEnding(string newline)
    {
        const string fileName = "03 Invoice.md";
        const string other = "04 Draft invoice.md";
        var path = Path.Combine(Vault.RootPath, fileName);
        File.WriteAllText(path, $"first{newline}second");
        var app = Launch();
        app.SelectNote(fileName);
        app.WaitForSelectedTitle(fileName);
        app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
        app.MainWindow.Focus();
        var editor = app.WaitForByAutomationId("MarkdownEditor").AsTextBox();
        editor.Focus();
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.END);
        Keyboard.Type(VirtualKeyShort.RETURN);
        Keyboard.Type("third");
        UiWait.Until(() => editor.Text.EndsWith("third", StringComparison.Ordinal), "the new line to be entered");

        app.SelectNote(other);
        app.WaitForSelectedTitle(other);
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(System.Text.Encoding.UTF8.GetBytes($"first{newline}second{newline}third")));
    }

    [Test]
    public void LargeGeneratedTableShowsASourceFallback()
    {
        const string fileName = "03 Invoice.md";
        var table = "| A | B | C | D | E | F | G | H |\n| --- | --- | --- | --- | --- | --- | --- | --- |\n"
            + string.Concat(Enumerable.Repeat("| 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8 |\n", 4_000));
        File.WriteAllText(Path.Combine(Vault.RootPath, fileName), table);
        var app = Launch();
        app.SelectNote(fileName);
        app.WaitForSelectedTitle(fileName);

        WaitForMarkdownPreview(app, "This note is too large or complex to preview. Select Edit to read the Markdown source.");
    }

    [Test]
    public async Task AutomationFolderChangeReportsAnUnresolvedSaveConflict()
    {
        const string fileName = "03 Invoice.md";
        var next = Directory.CreateDirectory(Path.Combine(Vault.RootPath, "next vault"));
        var app = Launch(enableAutomation: true);
        app.SelectNote(fileName);
        app.WaitForSelectedTitle(fileName);
        app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
        var editor = app.WaitForByAutomationId("MarkdownEditor").AsTextBox();
        editor.Text = "Local editor draft";
        var notePath = Path.Combine(Vault.RootPath, fileName);
        File.WriteAllText(notePath, "External disk edit");

        var reply = await app.ChangeFolderAsync(next.FullName);

        Assert.That(reply, Does.StartWith("ERROR|").And.Contain("Save conflict"));
        app.WaitForSelectedTitle(fileName);
        Assert.That(editor.Text, Is.EqualTo("Local editor draft"));
        Assert.That(File.ReadAllText(notePath), Is.EqualTo("External disk edit"));
        app.WaitForByAutomationId("ReloadDiskAfterSaveConflict").AsButton().Invoke();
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

        Keyboard.Type(VirtualKeyShort.END);
        Keyboard.Type("X");
        UiWait.Until(() => editor.Text == matchingText, "the edited first note to match the second");
        Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_Z);
        UiWait.Until(() => editor.Text == original, "undo to work within the first note");
        Keyboard.Type(VirtualKeyShort.END);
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
