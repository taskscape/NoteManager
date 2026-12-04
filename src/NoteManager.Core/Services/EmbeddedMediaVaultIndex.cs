using NoteManager.App.Models;

namespace NoteManager.App.Services;

public sealed class EmbeddedMediaVaultIndex
{
    private readonly string _rootFolder;
    // The media snapshot must retain the same file identity semantics as the active vault.
    private readonly StringComparer _pathComparer;
    // Keep every vault file so conversion-source metadata can resolve DOCX and other non-previewable documents.
    private readonly IReadOnlyList<string> _vaultFilePaths;
    private readonly ILookup<string, string> _pathSpellings;
    private readonly IReadOnlyDictionary<string, string[]> _filesByFolder;
    private readonly ILookup<string, string> _folderSpellings;

    private EmbeddedMediaVaultIndex(
        string rootFolder,
        StringComparer pathComparer,
        IReadOnlyList<string> vaultFilePaths,
        IReadOnlyDictionary<string, string[]> filesByFolder)
    {
        _rootFolder = rootFolder;
        _pathComparer = pathComparer;
        _vaultFilePaths = vaultFilePaths;
        _pathSpellings = vaultFilePaths.ToLookup(path => path, StringComparer.OrdinalIgnoreCase);
        _filesByFolder = filesByFolder;
        _folderSpellings = filesByFolder.Keys.ToLookup(path => path, StringComparer.OrdinalIgnoreCase);
    }

    public static EmbeddedMediaVaultIndex Create(
        string rootFolder,
        EnumerationOptions options)
    {
        // Preserve case-distinct folders and attachments on case-sensitive vault volumes.
        var pathComparer = FileSystemPathIdentity.GetComparer(rootFolder);
        // Capture every file once because related-document matching needs formats
        // beyond the PDF and image paths used by explicit Markdown embeds.
        var allPaths = VaultFileDiscovery
            .EnumerateFiles(rootFolder, "*", options)
            .OrderBy(path => path, pathComparer)
            .ToArray();
        // Grouping the snapshot by folder avoids enumerating the same directory
        // once per Markdown note when a conversion output contains many notes.
        var filesByFolder = allPaths
            .GroupBy(
                path => Path.GetDirectoryName(path) ?? rootFolder,
                StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.ToArray(),
                StringComparer.Ordinal);

        return new EmbeddedMediaVaultIndex(
            rootFolder,
            pathComparer,
            allPaths,
            filesByFolder);
    }

    public EmbeddedMediaReference[] ResolveAll(
        string markdown,
        string markdownFilePath)
    {
        var resolvedPaths = new HashSet<string>(StringComparer.Ordinal);
        var embeddedReferences = MarkdownMetadataParser
            .ParseInlineEmbeddedMediaEmbeds(markdown)
            .Select(target =>
            {
                var resolution = ResolveAttachment(target, markdownFilePath);
                return new EmbeddedMediaReference(target, resolution.ResolvedPath, GetKind(target))
                {
                    Issue = resolution.Issue
                };
            })
            .Where(IncludeReference)
            .ToArray();

        // Conversion metadata survives a Markdown rename, unlike implicit basename matching, and exposes non-media sources as attachments.
        var conversionSourceReferences = MarkdownMetadataParser
            .ParseDocumentConversionSourceReferences(markdown)
            .Select(target => ResolveConversionSource(target, markdownFilePath))
            .OfType<EmbeddedMediaReference>();

        // Related documents follow explicit Markdown embeds so authored content
        // keeps its original order, while automatic attachments remain below it.
        var relatedDocuments = conversionSourceReferences
            .Concat(ResolveRelatedDocuments(markdownFilePath))
            .Where(IncludeReference);

        return [.. embeddedReferences, .. relatedDocuments];

        bool IncludeReference(EmbeddedMediaReference reference)
            => reference.ResolvedPath is not { } path || resolvedPaths.Add(GetPathIdentity(path));
    }

    private string GetPathIdentity(string resolvedPath)
    {
        // A spelling shared by distinct paths in the snapshot is ambiguous, including in sensitive children of insensitive vaults.
        var spellings = _pathSpellings[resolvedPath];
        using var paths = spellings.GetEnumerator();
        if (!paths.MoveNext())
        {
            return resolvedPath;
        }

        var onlyPath = paths.Current;
        return !paths.MoveNext() && FileSystemPathIdentity.AreSameFilePath(resolvedPath, onlyPath)
            ? onlyPath
            : resolvedPath;
    }

    /// <summary>
    /// Finds corresponding files beside a Markdown note, including PDF Markdown
    /// companions such as note.pdf.md for note.md.
    /// </summary>
    private EmbeddedMediaReference[] ResolveRelatedDocuments(
        string markdownFilePath)
    {
        var fullMarkdownPath = Path.GetFullPath(markdownFilePath);
        var noteFolder = Path.GetDirectoryName(fullMarkdownPath);
        if (noteFolder is null)
        {
            return [];
        }

        if (!_filesByFolder.TryGetValue(noteFolder, out var siblingPaths))
        {
            var actualFolder = _folderSpellings[noteFolder].FirstOrDefault(
                path => FileSystemPathIdentity.AreSameDirectoryPath(path, noteFolder));
            if (actualFolder is null)
            {
                return [];
            }

            noteFolder = actualFolder;
            siblingPaths = _filesByFolder[actualFolder];
        }

        var markdownFileName = Path.GetFileName(fullMarkdownPath);
        var markdownStem = Path.GetFileNameWithoutExtension(markdownFileName);
        var matches = new List<(string Path, string Extension, bool UsesMarkdownStem)>();
        foreach (var path in siblingPaths)
        {
            var extension = Path.GetExtension(path);
            var candidateStem = Path.GetFileNameWithoutExtension(path);
            if (extension.Equals(".md", StringComparison.OrdinalIgnoreCase))
            {
                var precedingExtension = Path.GetExtension(candidateStem);
                if (precedingExtension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                    && MatchesSiblingName(path, noteFolder, Path.GetFileNameWithoutExtension(candidateStem),
                        markdownStem, precedingExtension + extension))
                {
                    matches.Add((path, extension, UsesMarkdownStem: true));
                }

                continue;
            }

            var usesMarkdownStem = MatchesSiblingName(path, noteFolder, candidateStem, markdownStem, extension);
            if (usesMarkdownStem || MatchesSiblingName(path, noteFolder, candidateStem, markdownFileName, extension))
            {
                matches.Add((path, extension, usesMarkdownStem));
            }
        }

        return matches
            .OrderByDescending(match => match.UsesMarkdownStem)
            .ThenBy(match => Path.GetFileName(match.Path), _pathComparer)
            .Select(match => new EmbeddedMediaReference(
                Path.GetFileName(match.Path),
                Path.GetFullPath(match.Path),
                match.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                    ? EmbeddedMediaKind.Pdf : EmbeddedMediaKind.Document))
            .ToArray();
    }

    private static bool MatchesSiblingName(
        string candidatePath,
        string folder,
        string candidateStem,
        string expectedStem,
        string extension)
        => candidateStem.Equals(expectedStem, StringComparison.Ordinal)
           || (candidateStem.Equals(expectedStem, StringComparison.OrdinalIgnoreCase)
               && FileSystemPathIdentity.AreSameFilePath(
                   candidatePath, Path.Combine(folder, expectedStem + extension)));

    private EmbeddedMediaReference? ResolveConversionSource(string reference, string markdownFilePath)
    {
        try
        {
            var target = MarkdownMetadataParser.DecodeDocumentConversionSourceReference(reference)
                .Replace('/', Path.DirectorySeparatorChar);
            var noteFolder = Path.GetDirectoryName(Path.GetFullPath(markdownFilePath))!;
            var path = Path.GetFullPath(target, noteFolder);
            return VaultFilePath.IsUnlinkedDescendant(_rootFolder, path) && File.Exists(path)
                ? new EmbeddedMediaReference(reference, path, GetKindOrDocument(path))
                : null;
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException or UriFormatException)
        {
            return null;
        }
    }

    private static EmbeddedMediaKind GetKind(string target)
    {
        if (EmbeddedMediaReference.TryGetKind(target, out var kind))
        {
            return kind;
        }

        throw new ArgumentException(
            $"Unsupported embedded media reference: {target}",
            nameof(target));
    }

    private static EmbeddedMediaKind GetKindOrDocument(string target)
        => EmbeddedMediaReference.TryGetKind(target, out var kind)
            ? kind
            : EmbeddedMediaKind.Document;

    public string? Resolve(string rawTarget, string markdownFilePath)
        => ResolveAttachment(rawTarget, markdownFilePath).ResolvedPath;

    private VaultAttachmentResolution ResolveAttachment(string rawTarget, string markdownFilePath)
    {
        try
        {
            return VaultAttachmentResolutionPolicy.Resolve(
                ObsidianEmbedTarget.GetLiteralPath(rawTarget),
                markdownFilePath,
                _rootFolder,
                _vaultFilePaths,
                _pathComparer);
        }
        catch (Exception exception) when (
            exception is ArgumentException
            or NotSupportedException
            or PathTooLongException
            or UriFormatException)
        {
            return new VaultAttachmentResolution(null, "attachment path is invalid");
        }
    }
}
