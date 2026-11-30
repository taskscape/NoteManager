using FlaUI.Core.AutomationElements;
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
}
