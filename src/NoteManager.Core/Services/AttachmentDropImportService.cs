using System.Security.Cryptography;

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
    private const int MaximumCollisionSuffix = 10_000;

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
    {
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
        var isInsideVault = VaultFilePath.IsUnlinkedDescendant(fullVaultRoot, fullSourcePath);
        var (destinationPath, revision) = isInsideVault
            ? (fullSourcePath, null)
            : CopyToVaultRootWithUniqueName(fullSourcePath, fullVaultRoot);
        var relativePath = Path.GetRelativePath(embedBaseFolder, destinationPath);
        var isNoteRelative = markdownFilePath is not null;
        if (isNoteRelative
            && !FileSystemPathIdentity.AreSameFilePath(
                Path.GetFullPath(Path.Combine(embedBaseFolder, relativePath)), destinationPath))
        {
            // Path.GetRelativePath can merge case-distinct directory names on Windows.
            relativePath = Path.GetRelativePath(fullVaultRoot, destinationPath);
            isNoteRelative = false;
        }

        relativePath = relativePath.Replace(Path.DirectorySeparatorChar, '/');
        if (isNoteRelative
            && relativePath.Contains('/')
            && !relativePath.StartsWith("../", StringComparison.Ordinal))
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

        var index = Math.Clamp(insertionIndex ?? markdown.Length, 0, markdown.Length);
        var prefix = markdown[..index];
        var suffix = markdown[index..];

        if (prefix.Length > 0 && !prefix.EndsWith('\n'))
        {
            embedBlock = $"{newLine}{newLine}{embedBlock}";
        }

        if (suffix.Length > 0
            && suffix[0] != '\r'
            && suffix[0] != '\n')
        {
            embedBlock = $"{embedBlock}{newLine}{newLine}";
        }

        return string.Concat(prefix, embedBlock, suffix);
    }

    private static (string Path, AttachmentCopyRevision Revision) CopyToVaultRootWithUniqueName(
        string sourcePath,
        string vaultRoot)
    {
        var baseName = Path.GetFileNameWithoutExtension(sourcePath);
        var extension = Path.GetExtension(sourcePath);

        var stagedPath = Path.Combine(vaultRoot, $".notemanager-pdf-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var source = File.OpenRead(sourcePath))
            using (var destination = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(destination);
                destination.Flush(flushToDisk: true);
            }

            var revision = ImportedAttachment.ReadCopyRevision(stagedPath);
            for (var suffix = 0; suffix <= MaximumCollisionSuffix; suffix++)
            {
                var fileName = suffix == 0
                    ? $"{baseName}{extension}"
                    : $"{baseName} ({suffix}){extension}";
                var candidatePath = Path.Combine(vaultRoot, fileName);
                try
                {
                    // The vault sees a complete file, and the recorded revision belongs to our staging file.
                    AtomicNoteFile.MoveWithoutReplacement(stagedPath, candidatePath);
                    return (candidatePath, revision);
                }
                catch (IOException) when (File.Exists(candidatePath))
                {
                    // An existing attachment won this name.
                }
            }

            throw new IOException(
                $"No available filename was found for {Path.GetFileName(sourcePath)}.");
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
