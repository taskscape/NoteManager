using System.Security.Cryptography;
using Markdig.Extensions.Yaml;
using NoteManager.Plugins;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace NoteManager.App.Services;

internal enum AttachmentImportMode { PdfOnly, Picker, Drop }

internal sealed record AttachmentCopyRevision(long Length, DateTime LastWriteUtc, string Sha256);

internal sealed record ImportedAttachment(
    string SourcePath,
    string DestinationPath,
    string EmbedTarget,
    bool WasCopied)
{
    internal string MarkdownEmbed => $"![[{EmbedTarget}]]";

    internal AttachmentCopyRevision? CopyRevision { get; init; }

    internal ImportedPdf ToImportedPdf()
        => new(SourcePath, DestinationPath, EmbedTarget, WasCopied)
        {
            CopyRevision = CopyRevision
        };

    internal static AttachmentCopyRevision ReadCopyRevision(string path)
    {
        using var file = VaultRegularFile.OpenRead(path);
        return new AttachmentCopyRevision(
            file.Length,
            File.GetLastWriteTimeUtc(file.SafeFileHandle),
            Convert.ToHexString(SHA256.HashData(file)));
    }
}

public static class AttachmentDropImportService
{
    public static IReadOnlyList<string> SupportedExtensions { get; } =
        Array.AsReadOnly<string>([".pdf", ".jpg", ".jpeg", ".png", ".gif", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx"]);

    public static bool IsSupportedPath(string? path)
        => IsSupportedExtension(Path.GetExtension(path), pdfOnly: false);

    private static bool IsSupportedExtension(string? extension, bool pdfOnly)
        => extension is not null && (pdfOnly
            ? extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            : SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase));

    internal static string[] GetSourcePaths(IEnumerable<string> sourcePaths, bool pdfOnly)
    {
        var candidates = sourcePaths
            .Where(path => IsSupportedExtension(Path.GetExtension(path), pdfOnly))
            .Select(Path.GetFullPath);
        var paths = new List<string>();
        var spellings = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in candidates)
        {
            if (!spellings.TryGetValue(path, out var variants))
            {
                variants = [];
                spellings.Add(path, variants);
            }

            if (!variants.Any(variant => FileSystemPathIdentity.AreSameFilePath(path, variant)))
            {
                // Validate the entire selection before claiming any destination names.
                try
                {
                    var source = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
                    using var input = FileRetry.Run(() => VaultRegularFile.OpenRead(source));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"Could not read '{Path.GetFileName(path)}'. {exception.Message}", exception);
                }

                variants.Add(path);
                paths.Add(path);
            }
        }

        return paths.ToArray();
    }

    internal static ImportedAttachment Import(
        string sourcePath,
        string vaultRoot,
        string? markdownFilePath,
        bool pdfOnly)
        => ImportAsync(sourcePath, vaultRoot, markdownFilePath,
                pdfOnly ? AttachmentImportMode.PdfOnly : AttachmentImportMode.Drop, CancellationToken.None)
            .GetAwaiter().GetResult();

    internal static async Task<ImportedAttachment> ImportAsync(
        string sourcePath,
        string vaultRoot,
        string? markdownFilePath,
        AttachmentImportMode mode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultRoot);

        var fullSourcePath = Path.GetFullPath(sourcePath);
        var fullVaultRoot = Path.GetFullPath(vaultRoot);
        var pdfOnly = mode == AttachmentImportMode.PdfOnly;

        if (!Directory.Exists(fullVaultRoot))
        {
            throw new DirectoryNotFoundException(
                $"The open notes folder was not found: {fullVaultRoot}");
        }

        if (!File.Exists(fullSourcePath))
        {
            throw new FileNotFoundException(
                pdfOnly ? "The dropped PDF file was not found." : "The dropped file was not found.",
                fullSourcePath);
        }

        if (!IsSupportedExtension(Path.GetExtension(fullSourcePath), pdfOnly))
        {
            var fileName = Path.GetFileName(fullSourcePath);
            throw new NotSupportedException(pdfOnly
                ? $"Only PDF files can be embedded: {fileName}"
                : $"Unsupported attachment format for '{fileName}'.");
        }

        var embedBaseFolder = ResolveEmbedBaseFolder(markdownFilePath, fullVaultRoot);
        var canonicalSourcePath = Path.GetFullPath(Path.GetRelativePath(fullVaultRoot, fullSourcePath), fullVaultRoot);
        // A drop always owns a new sibling, even if its source is already beside the note.
        var isDrop = mode == AttachmentImportMode.Drop;
        var linkInPlace = !isDrop && VaultFilePath.IsUnlinkedDescendant(fullVaultRoot, canonicalSourcePath)
                                 && FileSystemPathIdentity.AreSameFilePath(fullSourcePath, canonicalSourcePath);
        if (linkInPlace)
        {
            using var source = VaultRegularFile.OpenRead(canonicalSourcePath);
        }

        var (destinationPath, revision) = linkInPlace
            ? (canonicalSourcePath, null)
            : await CopyWithUniqueNameAsync(fullSourcePath, isDrop ? embedBaseFolder : fullVaultRoot, isDrop, cancellationToken)
                .ConfigureAwait(false);
        var relativePath = Path.GetRelativePath(embedBaseFolder, destinationPath);
        var isNoteRelative = !string.IsNullOrWhiteSpace(markdownFilePath);
        if (isNoteRelative
            && !FileSystemPathIdentity.AreSameFilePath(
                Path.GetFullPath(Path.Combine(embedBaseFolder, relativePath)), destinationPath))
        {
            // Path.GetRelativePath can merge case-distinct directory names on Windows.
            relativePath = Path.GetRelativePath(fullVaultRoot, destinationPath);
            isNoteRelative = false;
        }

        relativePath = relativePath.Replace(Path.DirectorySeparatorChar, '/');
        if (isNoteRelative && !relativePath.StartsWith("../", StringComparison.Ordinal))
        {
            relativePath = "./" + relativePath;
        }

        return new ImportedAttachment(
            fullSourcePath,
            destinationPath,
            ObsidianEmbedTarget.EscapeLiteralPath(relativePath),
            WasCopied: !linkInPlace)
        {
            CopyRevision = revision
        };
    }

    internal static string InsertMarkdownEmbeds(
        string markdown,
        IEnumerable<string> embeds,
        int? insertionIndex = null,
        bool atCaret = false)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        ArgumentNullException.ThrowIfNull(embeds);

        var newLine = DetectNewLine(markdown);
        var embedBlock = string.Join(
            newLine,
            embeds.Where(embed => !string.IsNullOrWhiteSpace(embed)));
        if (embedBlock.Length == 0)
        {
            return markdown;
        }

        var caret = Math.Clamp(insertionIndex ?? markdown.Length, 0, markdown.Length);
        var index = FindEmbedBoundary(markdown, caret, atCaret && insertionIndex.HasValue);
        var insertion = MarkdownEditing.WithBlockSpacing(
            markdown.AsSpan(0, index), embedBlock, markdown.AsSpan(index), newLine);
        return markdown.Insert(index, insertion);
    }

    private static int FindEmbedBoundary(string markdown, int caret, bool atCaret)
    {
        if (caret > 0 && caret < markdown.Length
            && (markdown[caret - 1] == '\r' && markdown[caret] == '\n'
                || char.IsSurrogatePair(markdown, caret - 1)))
        {
            caret++;
        }

        var document = MarkdownSourceRanges.Parse(markdown);
        if (markdown.Contains("%%", StringComparison.Ordinal))
        {
            foreach (var range in MarkdownSourceRanges.FindLiteralRanges(markdown))
            {
                if (range.Start < caret && caret <= range.End && markdown.AsSpan(range.Start).StartsWith("%%"))
                {
                    // Place the embed outside the entire containing block, including list and quote prefixes.
                    var containing = document.FirstOrDefault(block => block.Span.Start <= range.Start
                        && block.Span.End >= range.Start);
                    return StartOfLine(markdown, containing?.Span.Start ?? range.Start);
                }
            }
        }

        var tagBlocks = MarkdownTagBlocks.Find(markdown);
        foreach (var tagBlock in tagBlocks)
        {
            if (caret >= tagBlock.Start && caret < tagBlock.End)
            {
                caret = tagBlock.End;
                break;
            }
        }

        if (MarkdownSourceRanges.FindTrailingUnfinishedLiteralStart(markdown, document) is { } literalStart
            && caret >= literalStart)
        {
            return literalStart;
        }

        foreach (var block in document)
        {
            var start = block.Span.Start;
            var end = Math.Min(block.Span.End + 1, markdown.Length);
            if (start < 0 || start >= end)
            {
                continue;
            }

            if (block is YamlFrontMatterBlock && caret <= end)
            {
                return EndOfLine(markdown, end);
            }

            if (caret > start && caret <= end)
            {
                return atCaret && block is ParagraphBlock
                    && CanSplitAtCaret(markdown, document, caret)
                    ? caret
                    : EndOfLine(markdown, end);
            }
        }

        return caret == markdown.Length ? caret : StartOfLine(markdown, caret);
    }

    private static bool CanSplitAtCaret(string markdown, MarkdownDocument document, int caret)
    {
        // A drop can split prose, but must not turn a code sample, link or existing
        // embed into two fragments when the updated Markdown is saved.
        if (markdown.AsSpan().Contains("%%", StringComparison.Ordinal)
            && MarkdownSourceRanges.FindLiteralRanges(markdown).Any(range => range.Start < caret && caret < range.End))
        {
            return false;
        }

        if (document.Descendants().Any(node =>
                node is CodeBlock or CodeInline or HtmlBlock or HtmlInline or LinkInline or AutolinkInline or EmphasisInline
                && node.Span.Start < caret && caret <= node.Span.End))
        {
            return false;
        }

        return !MarkdownMetadataParser.ParseActiveEmbeds(markdown)
            .Any(embed => embed.Start < caret && caret < embed.Start + embed.Length);
    }

    private static int StartOfLine(string markdown, int offset)
    {
        // A caret between CR and LF belongs to the line before the pair.
        if (offset > 0 && offset < markdown.Length && markdown[offset - 1] == '\r' && markdown[offset] == '\n')
        {
            offset--;
        }

        return markdown.AsSpan(0, offset).LastIndexOfAny('\r', '\n') + 1;
    }

    private static int EndOfLine(string markdown, int offset)
    {
        if (offset == markdown.Length || StartOfLine(markdown, offset) == offset)
        {
            return offset;
        }

        MarkdownCodeRanges.ReadLine(markdown, ref offset);
        return offset;
    }

    private static async Task<(string Path, AttachmentCopyRevision Revision)> CopyWithUniqueNameAsync(
        string sourcePath,
        string destinationFolder,
        bool isDrop,
        CancellationToken cancellationToken)
    {
        var stagedPath = Path.Combine(destinationFolder, $".notemanager-pdf-{Guid.NewGuid():N}.tmp");
        try
        {
            var regularSourcePath = File.ResolveLinkTarget(sourcePath, returnFinalTarget: true)?.FullName ?? sourcePath;
            // The input can become busy after validating the initial selection.
            using (var source = await FileRetry.RunAsync(() => VaultRegularFile.OpenRead(regularSourcePath, asynchronous: true),
                cancellationToken).ConfigureAwait(false))
            using (var destination = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.Asynchronous))
            {
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                destination.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            AttachmentCopyRevision revision;
            using (var copied = VaultRegularFile.OpenRead(stagedPath, asynchronous: true))
            {
                revision = new AttachmentCopyRevision(
                    copied.Length,
                    File.GetLastWriteTimeUtc(copied.SafeFileHandle),
                    Convert.ToHexString(await SHA256.HashDataAsync(copied, cancellationToken).ConfigureAwait(false)));
            }

            var path = NumberedFileName.Claim(destinationFolder, Path.GetFileName(sourcePath), candidate =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The vault sees a complete file, with ownership tied to the staged revision.
                AtomicNoteFile.MoveWithoutReplacement(stagedPath, candidate);
            }, useParentheses: !isDrop);
            return (path, revision);
        }
        finally
        {
            TryDeleteIncompleteCopy(stagedPath);
        }
    }

    private static string DetectNewLine(string markdown)
        => markdown.Contains("\r\n", StringComparison.Ordinal)
            ? "\r\n"
            : markdown.Contains('\n')
                ? "\n"
                : Environment.NewLine;

    private static string ResolveEmbedBaseFolder(
        string? markdownFilePath,
        string vaultRoot)
    {
        if (string.IsNullOrWhiteSpace(markdownFilePath))
        {
            return vaultRoot;
        }

        var fullMarkdownPath = Path.GetFullPath(markdownFilePath);
        if (!VaultFilePath.IsUnlinkedDescendant(vaultRoot, fullMarkdownPath, allowMissingFile: true))
        {
            throw new ArgumentException(
                "The target note is outside the open notes folder.",
                nameof(markdownFilePath));
        }

        return Path.GetDirectoryName(fullMarkdownPath) ?? vaultRoot;
    }

    private static void TryDeleteIncompleteCopy(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException)
        {
            // Preserve the original copy failure.
        }
    }
}
