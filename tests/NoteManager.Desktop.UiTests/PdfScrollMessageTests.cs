using NoteManager.Desktop.Controls;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Category("Unit")]
internal sealed class PdfScrollMessageTests
{
    [TestCase("null")]
    [TestCase("[]")]
    [TestCase("{")]
    [TestCase("""{"type":3}""")]
    [TestCase("""{"type":"note-scroll","deltaY":"1","deltaMode":0}""")]
    [TestCase("""{"type":"note-scroll","deltaY":1e999,"deltaMode":0}""")]
    [TestCase("""{"type":"note-scroll","deltaY":1,"deltaMode":"0"}""")]
    [TestCase("""{"type":"note-scroll","deltaY":1,"deltaMode":3}""")]
    public void UnsupportedWebViewMessagesAreIgnored(string message)
    {
        Assert.That(PdfViewer.TryReadNoteScrollMessage(message, out _, out _), Is.False);
    }

    [Test]
    public void ValidMessageCarriesLineScroll()
    {
        var parsed = PdfViewer.TryReadNoteScrollMessage(
            """{"type":"note-scroll","deltaY":-1.5,"deltaMode":1}""",
            out var delta,
            out var mode);

        Assert.That(parsed, Is.True);
        Assert.That(delta, Is.EqualTo(-1.5));
        Assert.That(mode, Is.EqualTo(ScrollDeltaMode.Line));
    }
}
