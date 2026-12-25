using NoteManager.App.Models;

namespace NoteManager.App.Services;

public sealed record MarkdownFolderLoadResult(
    IReadOnlyList<NoteItem> Notes,
    int FailedFileCount,
    EmbeddedMediaVaultIndex MediaIndex)
{
    public IReadOnlyList<string> FailedFilePaths { get; init; } = [];
    internal IReadOnlyList<NoteItem> UnavailableNotes { get; init; } = [];
}

public static class MarkdownFolderService
{
    public static MarkdownFolderLoadResult LoadFolder(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);

        var normalizedFolder = Path.GetFullPath(folderPath);
        if (!Directory.Exists(normalizedFolder))
        {
            throw new DirectoryNotFoundException($"Folder not found: {normalizedFolder}");
        }

        var options = VaultFileDiscovery.CreateVaultEnumerationOptions();

        var files = VaultFileDiscovery
            .EnumerateFiles(normalizedFolder, "*.md", options)
            .Select(path => new FileInfo(path))
            .ToArray();
        var mediaIndex = EmbeddedMediaVaultIndex.Create(normalizedFolder, options);

        var notes = new List<NoteItem>(files.Length);
        var failedFilePaths = new List<string>();
        var unavailable = new List<NoteItem>();

        foreach (var file in files)
        {
            try
            {
                notes.Add(CreateNote(normalizedFolder, file, mediaIndex));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failedFilePaths.Add(file.FullName);
                // A failed stat must not be repeated when building the unavailable row.
                var placeholder = CreateRow(normalizedFolder, file, [], [], 0, unavailable: true);
                placeholder.MarkContentUnavailable($"The Markdown file could not be read.{Environment.NewLine}{exception.Message}");
                unavailable.Add(placeholder);
            }
        }

        // Sort captured metadata only. Files can disappear between enumeration and stat.
        var ordered = notes.OrderByDescending(note => note.UpdatedAt)
            .ThenBy(note => note.SourceFilePath, StringComparer.OrdinalIgnoreCase).ToArray();
        return new MarkdownFolderLoadResult(ordered, failedFilePaths.Count, mediaIndex)
        {
            FailedFilePaths = failedFilePaths,
            UnavailableNotes = unavailable
        };
    }

    internal static NoteItem CreateNote(
        string rootFolder,
        FileInfo file,
        EmbeddedMediaVaultIndex mediaIndex)
    {
        string? markdown;
        try
        {
            markdown = MarkdownFileRevision.ReadContent(file.FullName);
        }
        catch (Exception exception) when (exception is InvalidMarkdownEncodingException or MarkdownFileTooLargeException)
        {
            // Keep the row so the editor can explain the read failure and offer a retry.
            markdown = null;
        }

        var tags = markdown is null ? [] : MarkdownMetadataParser.ParseTags(markdown);
        var mediaReferences = markdown is null ? [] : mediaIndex.ResolveAll(markdown, file.FullName);
        return CreateRow(rootFolder, file, tags, mediaReferences, file.Length);
    }

    private static NoteItem CreateRow(string rootFolder, FileInfo file, string[] tags,
        EmbeddedMediaReference[] mediaReferences, long length, bool unavailable = false)
    {
        var relativePath = Path.GetRelativePath(rootFolder, file.FullName);
        var relativeFolder = Path.GetDirectoryName(relativePath);
        var subtitleParts = new List<string>();

        if (tags.Length > 0)
        {
            subtitleParts.Add(string.Join(", ", tags));
        }

        if (!string.IsNullOrWhiteSpace(relativeFolder))
        {
            subtitleParts.Add(relativeFolder);
        }

        var subtitle = subtitleParts.Count > 0
            ? string.Join(" · ", subtitleParts)
            : "Markdown note";
        var modified = unavailable ? DateTime.MinValue : file.LastWriteTime;

        return new NoteItem
        {
            Title = file.Name,
            Subtitle = subtitle,
            FileName = file.Name,
            Size = FormatFileSize(length),
            Date = modified.ToString("dd.MM.yyyy"),
            Notebook = new DirectoryInfo(rootFolder).Name,
            ThumbnailKind = ThumbnailKind.Markdown,
            DocumentHeading = Path.GetFileNameWithoutExtension(file.Name),
            DocumentSubheading = relativePath,
            Paragraphs = [],
            Tags = tags,
            CreatedAt = unavailable ? DateTime.MinValue : file.CreationTimeUtc,
            UpdatedAt = unavailable ? DateTime.MinValue : file.LastWriteTimeUtc,
            SizeBytes = length,
            // The note summary now accounts for inferred sibling documents as
            // well as authored embeds, avoiding an "embedded image" label for a
            // non-previewable DOCX or other related file.
            AttachmentDescription = mediaReferences.Length switch
            {
                0 => "Markdown note",
                1 when mediaReferences[0].Kind == EmbeddedMediaKind.Pdf => "1 embedded PDF",
                1 when mediaReferences[0].Kind == EmbeddedMediaKind.Image => "1 embedded image",
                1 => "1 related document",
                _ => $"{mediaReferences.Length:N0} attachments"
            },
            ModifiedAt = modified.ToString("dd.MM.yyyy HH:mm"),
            GeneratedFilePath = file.FullName,
            IsMarkdownFile = true,
            SourceFilePath = file.FullName,
            // Markdown is intentionally lazy-loaded so read failures can remain recoverable state.
            PlainTextContent = string.Empty,
            EmbeddedMediaReferences = mediaReferences
        };
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes:N0} B";
        }

        if (bytes < 1024 * 1024)
        {
            return $"{bytes / 1024d:N1} KB";
        }

        return $"{bytes / (1024d * 1024d):N1} MB";
    }

}
