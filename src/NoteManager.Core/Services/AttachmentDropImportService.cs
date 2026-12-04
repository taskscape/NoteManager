using System.Security.Cryptography;
using Markdig.Extensions.Yaml;
using Markdig.Syntax;

namespace NoteManager.App.Services;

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
        Array.AsReadOnly<string>([".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx"]);

    public static bool IsSupportedPath(string? path)
        => IsSupportedExtension(Path.GetExtension(path), pdfOnly: false);

    private static bool IsSupportedExtension(string? extension, bool pdfOnly)
        => extension is not null && (pdfOnly
            ? extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            : SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase));

    internal static string[] GetSourcePaths(IEnumerable<string> sourcePaths, bool pdfOnly)
    {
        var candidates = sourcePaths
            .Where(path => File.Exists(path)
                           && IsSupportedExtension(Path.GetExtension(path), pdfOnly))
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
        => ImportAsync(sourcePath, vaultRoot, markdownFilePath, pdfOnly, CancellationToken.None)
            .GetAwaiter().GetResult();

    internal static async Task<ImportedAttachment> ImportAsync(
        string sourcePath,
        string vaultRoot,
        string? markdownFilePath,
        bool pdfOnly,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultRoot);

        var fullSourcePath = Path.GetFullPath(sourcePath);
        var fullVaultRoot = Path.GetFullPath(vaultRoot);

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
        var isInsideVault = VaultFilePath.IsUnlinkedDescendant(fullVaultRoot, canonicalSourcePath)
                            && FileSystemPathIdentity.AreSameFilePath(fullSourcePath, canonicalSourcePath);
        if (isInsideVault)
        {
            using var source = VaultRegularFile.OpenRead(canonicalSourcePath);
        }

        var (destinationPath, revision) = isInsideVault
            ? (canonicalSourcePath, null)
            : await CopyToVaultRootWithUniqueNameAsync(fullSourcePath, fullVaultRoot, cancellationToken)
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
            WasCopied: !isInsideVault)
        {
            CopyRevision = revision
        };
    }

    internal static string InsertMarkdownEmbeds(
        string markdown,
        IEnumerable<string> embeds,
        int? insertionIndex = null)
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

        var index = FindEmbedBoundary(markdown, Math.Clamp(insertionIndex ?? markdown.Length, 0, markdown.Length));
        var prefix = markdown[..index];
        var suffix = markdown[index..];

        if (prefix.Length > 0)
        {
            var before = prefix.EndsWith(newLine + newLine, StringComparison.Ordinal) ? ""
                : prefix[^1] is '\r' or '\n' ? newLine : newLine + newLine;
            embedBlock = before + embedBlock;
        }

        if (suffix.Length > 0)
        {
            var after = suffix.StartsWith(newLine + newLine, StringComparison.Ordinal) ? ""
                : suffix[0] is '\r' or '\n' ? newLine : newLine + newLine;
            embedBlock += after;
        }

        return string.Concat(prefix, embedBlock, suffix);
    }

    private static int FindEmbedBoundary(string markdown, int caret)
    {
        var tagBlocks = MarkdownTagBlocks.Find(markdown);
        foreach (var tagBlock in tagBlocks)
        {
            if (caret >= tagBlock.Start && caret < tagBlock.End)
            {
                caret = tagBlock.End;
                break;
            }
        }

        var document = MarkdownSourceRanges.Parse(markdown);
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
                return EndOfLine(markdown, end);
            }
        }

        return caret == markdown.Length ? caret : StartOfLine(markdown, caret);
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

    private static async Task<(string Path, AttachmentCopyRevision Revision)> CopyToVaultRootWithUniqueNameAsync(
        string sourcePath,
        string vaultRoot,
        CancellationToken cancellationToken)
    {
        var stagedPath = Path.Combine(vaultRoot, $".notemanager-pdf-{Guid.NewGuid():N}.tmp");
        try
        {
            var regularSourcePath = File.ResolveLinkTarget(sourcePath, returnFinalTarget: true)?.FullName ?? sourcePath;
            using (var source = VaultRegularFile.OpenRead(regularSourcePath, asynchronous: true))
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

            var path = NumberedFileName.Claim(vaultRoot, Path.GetFileName(sourcePath), candidate =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The vault sees a complete file, with ownership tied to the staged revision.
                AtomicNoteFile.MoveWithoutReplacement(stagedPath, candidate);
            });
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
