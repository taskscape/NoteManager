using System.IO.Compression;
using NoteManager.Desktop.Services;
using NoteManager.Desktop.UiTests.Infrastructure;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Category("Unit")]
internal sealed class OfficeTextPreviewTests
{
    [Test]
    public async Task WordPreviewTruncatesLongTextWithoutSplittingUnicode()
    {
        var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.DOCX");
        try
        {
            var prefix = new string('a', 799);
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open()))
            {
                writer.Write($"""
                    <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                      <w:body><w:p><w:r><w:t>{prefix}😀 More text</w:t></w:r></w:p></w:body>
                    </w:document>
                    """);
            }

            Assert.That(await OfficeTextPreview.ReadAsync(path, CancellationToken.None), Is.EqualTo(prefix + "…"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task LegacyWordPreviewReadsOnlyTheMainTextPiece()
    {
        var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.doc");
        try
        {
            AttachmentSamples.WriteLegacyWord(path);
            Assert.That(await OfficeTextPreview.ReadAsync(path, CancellationToken.None), Is.EqualTo("Quarterly review"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestCase(".doc")]
    [TestCase(".xlsx")]
    [TestCase(".pptx")]
    public async Task MalformedOfficeFileKeepsTheAttachmentWithoutAnExcerpt(string extension)
    {
        var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}{extension}");
        try
        {
            File.WriteAllText(path, "Invalid format");
            Assert.That(await OfficeTextPreview.ReadAsync(path, CancellationToken.None), Is.Null.Or.Empty);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
