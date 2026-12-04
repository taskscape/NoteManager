namespace NoteManager.App.Services;

public sealed record ImportedPdf(
    string SourcePath,
    string DestinationPath,
    string EmbedTarget,
    bool WasCopied)
{
    public string MarkdownEmbed => $"![[{EmbedTarget}]]";

    internal AttachmentCopyRevision? CopyRevision { get; init; }
}

public static class PdfDropImportService
{
    public static ImportedPdf Import(
        string sourcePath,
        string vaultRoot,
        string? markdownFilePath = null)
        => AttachmentDropImportService.Import(sourcePath, vaultRoot, markdownFilePath, pdfOnly: true)
            .ToImportedPdf();

    public static string InsertMarkdownEmbeds(
        string markdown,
        IEnumerable<string> embeds,
        int? insertionIndex = null)
        => AttachmentDropImportService.InsertMarkdownEmbeds(markdown, embeds, insertionIndex);
}
