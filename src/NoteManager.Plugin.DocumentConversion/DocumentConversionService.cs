using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NoteManager.App.Services;
using NoteManager.Plugins;

namespace NoteManager.Plugin.DocumentConversion;

public sealed record DocumentConversionResult(
    bool Succeeded,
    bool Skipped,
    string Message,
    int Total = 0,
    int Converted = 0,
    int ExistingOrSkipped = 0,
    int Failures = 0);

public sealed class DocumentConversionService(
    IDoc2MdProcessRunner runner,
    DocumentConversionLog log,
    DocumentConversionOptions options)
{
    private bool _refreshPending;
    private const string StageOwner = ".notemanager-stage-owner";
    private static readonly HashSet<string> SupportedExtensions = new(
        [".pdf", ".doc", ".docx", ".docm", ".xlsx", ".xls", ".xlsm",
         ".pptx", ".ppt", ".pptm", ".rtf", ".odt", ".ods", ".odp",
         ".txt", ".text", ".csv", ".html", ".htm", ".epub"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> OfficeExtensions = new(
        [".doc", ".docx", ".docm", ".xls", ".xlsx", ".xlsm", ".ppt", ".pptx", ".pptm"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string> ModernizedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".doc"] = ".docx",
        [".docm"] = ".docx",
        [".rtf"] = ".docx",
        [".odt"] = ".docx",
        [".xls"] = ".xlsx",
        [".xlsm"] = ".xlsx",
        [".ods"] = ".xlsx",
        [".ppt"] = ".pptx",
        [".pptm"] = ".pptx",
        [".odp"] = ".pptx"
    };

    // Explicit byte-order marks allow text copied from Windows applications to retain its original characters.
    private static readonly byte[] Utf8ByteOrderMark = [0xEF, 0xBB, 0xBF];
    private static readonly byte[] Utf16LittleEndianByteOrderMark = [0xFF, 0xFE];
    private static readonly byte[] Utf16BigEndianByteOrderMark = [0xFE, 0xFF];
    private static readonly byte[] Utf32LittleEndianByteOrderMark = [0xFF, 0xFE, 0x00, 0x00];
    private static readonly byte[] Utf32BigEndianByteOrderMark = [0x00, 0x00, 0xFE, 0xFF];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly UTF8Encoding Utf8WithByteOrderMark = new(true);
    private static readonly UnicodeEncoding Utf16LittleEndian = new(false, false, true);
    private static readonly UnicodeEncoding Utf16BigEndian = new(true, false, true);
    private static readonly UTF32Encoding Utf32LittleEndian = new(false, false, true);
    private static readonly UTF32Encoding Utf32BigEndian = new(true, false, true);

    public async Task<DocumentConversionResult> ConvertPendingAsync(
        PluginHostContext context,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lockPath = Path.Combine(context.ConfigurationDirectory, "conversion.lock");
        FileStream? conversionLock;
        try
        {
            conversionLock = await PluginFileLock.TryAcquireAsync(lockPath, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var message = $"Document conversion could not open its lock at '{lockPath}': {exception.Message}";
            await LogAndReportAsync(context, message, cancellationToken);
            return new DocumentConversionResult(false, false, message);
        }

        if (conversionLock is null)
        {
            const string message =
                "Another NoteManager process is converting documents in this notes folder.";
            context.ReportStatus(message);
            return new DocumentConversionResult(false, true, message);
        }

        await using var heldConversionLock = conversionLock;
        var protectedPdfs = new ProtectedPdfResults(context.ConfigurationDirectory, options);
        context.ReportStatus("Checking for documents that need Markdown counterparts…");
        var (pendingDocuments, collisions, deferred) = await DiscoverDocumentsAsync(
            context.VaultPath,
            options.Recursive,
            cancellationToken);
        await log.TryWriteAsync(
            $"Starting newest-first conversion of {pendingDocuments.Count:N0} document(s).",
            cancellationToken);
        foreach (var collision in collisions)
        {
            await log.TryWriteAsync(collision, cancellationToken);
        }

        var converted = 0;
        string? singleFailure = null;
        DocumentConversionResult result;
        try
        {
            result = await ConvertBatchAsync();
        }
        finally
        {
            _refreshPending |= converted > 0;
            if (_refreshPending && context.RefreshDocumentsAsync is not null)
            {
                // A failed refresh remains pending even on a later empty scan.
                // Published files survive cancellation and are never converted twice.
                _refreshPending = !await context.TryRefreshDocumentsAsync(CancellationToken.None);
            }
        }

        return _refreshPending && context.RefreshDocumentsAsync is not null
            ? result with { Succeeded = false, Message = result.Message + " The note list still needs a refresh." }
            : result;

        async Task<DocumentConversionResult> ConvertBatchAsync()
        {
            var skipped = 0;
            var failures = deferred;
            var retries = 0;
            byte[]? retryRevision = null;
            for (var index = 0; index < pendingDocuments.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var document = pendingDocuments[index];
                if (retries == 0)
                {
                    retryRevision = null;
                }
                if (File.Exists(document.OutputPath))
                {
                    // A note created during backoff ends this document's retry.
                    // This skip bypasses the cleanup that normally resets the retry budget.
                    retries = 0;
                    skipped++;
                    continue;
                }

                var relativePath = Path.GetRelativePath(
                    context.VaultPath,
                    document.InputPath);
                StagingOutput? stagingOutput = null;
                var retry = false;
                try
                {
                    if (document.IsPdf && await protectedPdfs.MatchesAsync(document.InputPath, relativePath, cancellationToken))
                    {
                        skipped++;
                        continue;
                    }

                    context.ReportStatus(
                        $"Converting document {index + 1:N0} of {pendingDocuments.Count:N0}: {relativePath}");
                    stagingOutput = CreateStagingOutput(document.OutputPath);
                    var input = await PrepareConversionInputAsync(
                        document.InputPath, stagingOutput.DirectoryPath, cancellationToken);

                    if (retryRevision is not null && !retryRevision.AsSpan().SequenceEqual(input.Revision))
                    {
                        failures++;
                        await LogItemFailureAsync(relativePath, "the source changed before retry");
                        continue;
                    }
                    retryRevision = input.Revision;
                    var process = await runner.ConvertFileAsync(
                        input.Path,
                        stagingOutput.OutputPath,
                        cancellationToken);

                    if (process.WasCancelled || cancellationToken.IsCancellationRequested)
                    {
                        return await CancelledResultAsync();
                    }

                    if ((process.TimedOut || process.ExitCode == -1) && retries == 0 && !File.Exists(document.OutputPath))
                    {
                        // Each retry owns fresh staging files, including any CLI artifacts.
                        retry = true;
                        continue;
                    }
                    if (process.TimedOut)
                    {
                        failures++;
                        await LogItemFailureAsync(
                            relativePath,
                            $"exceeded the {options.CommandTimeoutMinutes:N0}-minute timeout");
                        continue;
                    }

                    if (!TryReadItemResult(process.StandardOutput, out var item))
                    {
                        failures++;
                        var detail = process.Succeeded
                            ? $"returned an invalid JSON result: {Bound(process.StandardOutput)}"
                            : $"failed with exit code {process.ExitCode}: {Bound(process.StandardError)}";
                        await LogItemFailureAsync(relativePath, detail);
                        continue;
                    }

                    if (item.Skipped)
                    {
                        skipped++;
                        continue;
                    }

                    var stagedDiagnostic = input.Path + ".ex";
                    var hasDiagnostic = File.Exists(stagedDiagnostic);
                    var hasOutput = process.Succeeded && item.Succeeded && File.Exists(stagingOutput.OutputPath);
                    var isProtected = IsPasswordProtectedPdf(document, item);
                    if (hasOutput)
                    {
                        // Complete post-processing while the output is private so failures cannot affect a concurrent note.
                        await InsertConversionMetadataAsync(document, stagingOutput.OutputPath, cancellationToken);
                    }

                    using var currentSource = hasDiagnostic || hasOutput || isProtected
                        ? VaultRegularFile.OpenRead(document.InputPath, asynchronous: true)
                        : null;
                    if (currentSource is not null)
                    {
                        var currentRevision = await SHA256.HashDataAsync(currentSource, cancellationToken);
                        if (!currentRevision.AsSpan().SequenceEqual(input.Revision))
                        {
                            failures++;
                            await LogItemFailureAsync(
                                relativePath,
                                "the source changed during conversion and will be retried on the next scan");
                            continue;
                        }
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        return await CancelledResultAsync();
                    }

                    if (hasDiagnostic)
                    {
                        // Keep DOC2MD's source diagnostic without replacing an earlier one.
                        TryPublishStagedDocument(stagedDiagnostic, document.InputPath + ".ex");
                    }

                    if (isProtected)
                    {
                        skipped++;
                        await protectedPdfs.TryRememberAsync(relativePath, input.Revision, cancellationToken);
                        await LogAndReportAsync(
                            context,
                            $"Document conversion skipped for '{relativePath}': PDF is password protected.",
                            CancellationToken.None);
                        continue;
                    }

                    if (hasOutput)
                    {
                        // A note may have been renamed while the converter was running.
                        var markers = await FindConvertedInputPathsAsync(context.VaultPath,
                            VaultFileDiscovery.CreateVaultEnumerationOptions(), cancellationToken);
                        if (markers.Unreadable.Count > 0 || markers.Paths.Any(path =>
                                FileSystemPathIdentity.AreSameFilePath(path, document.InputPath)))
                        {
                            failures++;
                            await LogItemFailureAsync(relativePath, "the existing conversion could not be ruled out");
                            continue;
                        }
                        // The file move commits the result. A later cancellation leaves that output published.
                        if (!TryPublishModernizedSibling(input.Path, document.InputPath))
                        {
                            failures++;
                            await LogItemFailureAsync(relativePath,
                                "a modernized source sibling appeared during conversion and will be used on the next scan");
                            continue;
                        }

                        if (!TryPublishStagedDocument(stagingOutput.OutputPath, document.OutputPath))
                        {
                            failures++;
                            await LogItemFailureAsync(
                                relativePath,
                                "the Markdown output path was created by another writer during conversion");
                            continue;
                        }

                        converted++;
                        continue;
                    }

                    failures++;
                    var diagnostic = item.Error ?? process.StandardError;
                    var failureDetail = string.IsNullOrWhiteSpace(diagnostic)
                        ? "DOC2MD reported that the document was not converted"
                        : Bound(diagnostic);
                    await LogItemFailureAsync(relativePath, failureDetail);
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    if (retries < 2 && FileRetry.IsTransient(exception) && !File.Exists(document.OutputPath))
                    {
                        retry = true;
                        continue;
                    }
                    failures++;
                    await LogItemFailureAsync(relativePath, exception.Message);
                }
                finally
                {
                    if (stagingOutput is not null)
                    {
                        CleanupStagingOutput(stagingOutput);
                    }
                    if (retry)
                    {
                        retries++;
                        index--;
                        // Make the repeated conversion visible while the next attempt is pending.
                        context.ReportStatus($"Retrying conversion of {relativePath}…");
                        await Task.Delay(100 * retries, cancellationToken);
                    }
                    else
                    {
                        retries = 0;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            // For a single failed import the diagnostic is already logged and displayed.
            // Keep it visible instead of immediately replacing it with a count.
            if (singleFailure is not null && collisions.Count == 0)
            {
                return new DocumentConversionResult(false, false, singleFailure,
                    pendingDocuments.Count, converted, skipped, failures);
            }

            var resultMessage = failures == 0
                ? $"Document conversion complete: {converted:N0} converted, {skipped:N0} already converted or skipped."
                : $"Document conversion completed with {failures:N0} failure(s): "
                  + $"{converted:N0} converted, {skipped:N0} skipped. Successful outputs were preserved.";
            if (collisions.Count > 0)
            {
                resultMessage += $" {collisions[0]}";
                if (collisions.Count > 1)
                {
                    resultMessage += $" See the conversion log for {collisions.Count - 1:N0} other name collision(s).";
                }
            }
            await LogAndReportAsync(context, resultMessage, cancellationToken);
            var result = new DocumentConversionResult(
                failures == 0,
                false,
                resultMessage,
                pendingDocuments.Count,
                converted,
                skipped,
                failures);
            return result;

            async Task<DocumentConversionResult> CancelledResultAsync()
            {
                var message = $"Document conversion was cancelled after {converted:N0} successful conversion(s).";
                await LogAndReportAsync(context, message, CancellationToken.None);
                return new DocumentConversionResult(
                    false, true, message, pendingDocuments.Count, converted, skipped, failures);
            }
        }

        async Task LogItemFailureAsync(string path, string detail)
        {
            var message = $"Document conversion failed for '{path}': {detail.TrimEnd('.')}.";
            if (pendingDocuments.Count == 1)
            {
                singleFailure = message;
            }
            await log.TryWriteAsync(message, CancellationToken.None);
            context.ReportStatus(message);
        }
    }

    internal static async Task<IReadOnlyList<PendingDocument>> FindPendingDocumentsAsync(
        string vaultPath,
        bool recursive,
        CancellationToken cancellationToken = default)
        => (await DiscoverDocumentsAsync(vaultPath, recursive, cancellationToken)).Pending;

    private static async Task<(IReadOnlyList<PendingDocument> Pending, IReadOnlyList<string> Collisions, int Deferred)> DiscoverDocumentsAsync(
        string vaultPath,
        bool recursive,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        var vaultRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(vaultPath));
        var markers = await FindConvertedInputPathsAsync(vaultRoot, enumerationOptions, cancellationToken);
        var convertedInputPaths = markers.Paths.ToLookup(path => Path.GetDirectoryName(path)!, StringComparer.OrdinalIgnoreCase);
        var abandoned = new List<string>();
        var documentsByFolder = VaultFileDiscovery.EnumerateFiles(vaultPath, "*", enumerationOptions,
                cancellationToken, abandoned.Add)
            .Where(IsSupportedDocument)
            .Select(path => new FileInfo(path))
            .GroupBy(file => file.DirectoryName!, StringComparer.Ordinal).ToArray();
        foreach (var stage in abandoned)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RecoverAbandonedStage(stage);
        }
        var comparers = new Dictionary<string, StringComparer>(StringComparer.Ordinal);
        var pending = new List<PendingDocument>();
        var collisions = new List<string>();
        var deferred = 0;
        foreach (var missing in markers.Unreadable)
        {
            collisions.Add($"Could not check the conversion marker in '{missing}'. Pending conversions will be retried.");
        }
        foreach (var folder in documentsByFolder)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var comparer = GetComparer(folder.Key);
            var convertedNames = convertedInputPaths[folder.Key]
                .Where(path => IsSameDirectory(folder.Key, Path.GetDirectoryName(path)!))
                .Select(path => Path.GetFileName(path))
                .ToHashSet(comparer);
            // DOC2MD's legacy conversion creates or reuses the modern sibling as part of the same input.
            foreach (var convertedName in convertedNames.ToArray())
            {
                if (ModernizedExtensions.TryGetValue(Path.GetExtension(convertedName), out var extension))
                {
                    convertedNames.Add(Path.ChangeExtension(convertedName, extension));
                }
            }

            var documentsByOutput = folder.GroupBy(file => Path.ChangeExtension(file.Name, ".md"), comparer);
            foreach (var output in documentsByOutput)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var readable = new List<FileInfo>();
                foreach (var file in output)
                {
                    try
                    {
                        // Capture metadata before sorting so one vanished file cannot abort the scan.
                        _ = file.Length;
                        readable.Add(file);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        deferred++;
                        collisions.Add($"Could not inspect '{file.FullName}'. {error.Message}");
                    }
                }
                if (readable.Count == 0)
                {
                    continue;
                }

                var candidates = readable
                    .OrderBy(file => ModernizedExtensions.ContainsKey(file.Extension) ? 1 : 0)
                    .ThenByDescending(file => file.LastWriteTimeUtc)
                    .ThenBy(file => file.FullName, comparer)
                    .ToArray();
                var input = candidates[0];
                var outputPath = Path.ChangeExtension(input.FullName, ".md");
                if (candidates.Length > 1 && !IsLegacyPair(candidates))
                {
                    var sources = string.Join(", ", candidates.Select(file => $"'{file.Name}'"));
                    collisions.Add($"Conversion name collision in '{Path.GetRelativePath(vaultRoot, folder.Key)}': "
                                   + $"{sources} share '{Path.GetFileName(outputPath)}'. Rename a source to create a separate counterpart.");
                }

                // A source marker follows a renamed note and prevents regeneration at the old basename.
                if (!File.Exists(outputPath) && !convertedNames.Contains(input.Name))
                {
                    // Relative source markers can refer across folders. An unreadable
                    // note makes an absent counterpart inconclusive for this scan.
                    if (markers.Unreadable.Count > 0)
                    {
                        deferred++;
                        continue;
                    }
                    pending.Add(new PendingDocument(input.FullName, outputPath, input.LastWriteTimeUtc));
                }
            }
        }

        var ordered = pending
            .OrderByDescending(document => document.LastWriteTimeUtc)
            .ThenBy(document => document.InputPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        cancellationToken.ThrowIfCancellationRequested();
        return (ordered, collisions, deferred);

        StringComparer GetComparer(string folderPath)
        {
            if (!comparers.TryGetValue(folderPath, out var comparer))
            {
                comparer = FileSystemPathIdentity.GetComparer(folderPath);
                comparers.Add(folderPath, comparer);
            }

            return comparer;
        }

        bool IsSameDirectory(string actual, string marked)
        {
            // Each directory controls whether its own child names are case-sensitive.
            while (!actual.Equals(marked, StringComparison.Ordinal))
            {
                var actualParent = Path.GetDirectoryName(actual);
                var markedParent = Path.GetDirectoryName(marked);
                if (actual.Equals(vaultRoot, StringComparison.Ordinal) || actualParent is null || markedParent is null
                    || !GetComparer(actualParent).Equals(Path.GetFileName(actual), Path.GetFileName(marked)))
                {
                    return false;
                }

                actual = actualParent;
                marked = markedParent;
            }

            return true;
        }
    }

    private static bool IsLegacyPair(FileInfo[] sources)
        => sources.Length == 2
           && ModernizedExtensions.TryGetValue(sources[1].Extension, out var modernExtension)
           && modernExtension.Equals(sources[0].Extension, StringComparison.OrdinalIgnoreCase);

    private static async Task<(List<string> Paths, List<string> Unreadable)> FindConvertedInputPathsAsync(
        string vaultPath,
        EnumerationOptions enumerationOptions,
        CancellationToken cancellationToken)
    {
        var convertedInputPaths = new List<string>();
        var unreadable = new List<string>();

        foreach (var markdownPath in VaultFileDiscovery.EnumerateFiles(
                     vaultPath,
                     "*.md",
                     enumerationOptions,
                     cancellationToken))
        {
            try
            {
                var markdownFolder = Path.GetDirectoryName(markdownPath)!;
                var markdown = (await MarkdownFileRevision.ReadAsync(markdownPath, cancellationToken)).Content;
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var sourceReference in MarkdownMetadataParser.ParseDocumentConversionSourceReferences(markdown))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sourcePath = Path.GetFullPath(Path.Combine(
                        markdownFolder,
                        MarkdownMetadataParser.DecodeDocumentConversionSourceReference(sourceReference)
                            .Replace('/', Path.DirectorySeparatorChar)));
                    if (IsPathInsideVault(sourcePath, vaultPath))
                    {
                        convertedInputPaths.Add(sourcePath);
                    }
                }
            }
            catch (Exception exception) when (
                exception is IOException
                or UnauthorizedAccessException
                or InvalidDataException
                or ArgumentException
                or NotSupportedException
                or UriFormatException)
            {
                // A local read failure is not proof that the original marker is absent.
                if (exception is IOException or UnauthorizedAccessException
                    && exception is not (InvalidMarkdownEncodingException or MarkdownFileTooLargeException))
                {
                    unreadable.Add(markdownPath);
                }
            }
        }

        return (convertedInputPaths, unreadable);
    }

    private static bool IsPathInsideVault(string path, string vaultPath)
    {
        var relativePath = Path.GetRelativePath(vaultPath, path);
        return !Path.IsPathRooted(relativePath)
               && !relativePath.Equals("..", StringComparison.Ordinal)
               && !relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static bool IsSupportedDocument(string path)
    {
        var extension = Path.GetExtension(path);
        if (!SupportedExtensions.Contains(extension))
        {
            return false;
        }

        return !OfficeExtensions.Contains(extension)
               || !Path.GetFileName(path).StartsWith("~$", StringComparison.Ordinal);
    }

    private const long MaximumTextBytes = 64L * 1024 * 1024;

    private static async Task<(string Path, byte[] Revision)> PrepareConversionInputAsync(
        string inputPath, string stagingDirectory, CancellationToken cancellationToken)
    {
        var stagingInputPath = Path.Combine(stagingDirectory, Path.GetFileName(inputPath));
        var plainText = Path.GetExtension(inputPath) is { } extension
            && (extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".text", StringComparison.OrdinalIgnoreCase));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var source = VaultRegularFile.OpenRead(inputPath, asynchronous: true))
        await using (var snapshot = new FileStream(stagingInputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (plainText && source.Length > MaximumTextBytes)
            {
                throw new InvalidDataException("Text conversion accepts up to 64 MiB per file.");
            }

            var buffer = new byte[64 * 1024];
            long total = 0;
            int count;
            while ((count = await source.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += count;
                if (plainText && total > MaximumTextBytes)
                {
                    throw new InvalidDataException("Text conversion accepts up to 64 MiB per file.");
                }

                hash.AppendData(buffer, 0, count);
                await snapshot.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }
        }

        if (plainText)
        {
            await TranscodeTextAsync(stagingInputPath, cancellationToken);
        }

        return (stagingInputPath, hash.GetHashAndReset());
    }

    private static async Task TranscodeTextAsync(string path, CancellationToken token)
    {
        // MarkItDown expects a UTF-8 BOM. Decode the private copy strictly, even when
        // a multi-byte character crosses a buffer boundary.
        var converted = path + ".utf8";
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            var prefix = new byte[(int)Math.Min(input.Length, 4)];
            await input.ReadExactlyAsync(prefix, token);
            var (encoding, skip) = DetectTextEncoding(prefix);
            input.Position = skip;
            using var reader = new StreamReader(input, encoding, detectEncodingFromByteOrderMarks: false);
            await using var output = new StreamWriter(converted, append: false, Utf8WithByteOrderMark);
            var buffer = new char[16 * 1024];
            int count;
            while ((count = await reader.ReadAsync(buffer, token)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, count), token);
            }
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidDataException("The text file is not valid UTF-8, UTF-16, or UTF-32 text.", exception);
        }

        token.ThrowIfCancellationRequested();
        File.Move(converted, path, overwrite: true);
    }

    private static (Encoding Encoding, int Skip) DetectTextEncoding(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith(Utf32LittleEndianByteOrderMark)) return (Utf32LittleEndian, 4);
        if (prefix.StartsWith(Utf32BigEndianByteOrderMark)) return (Utf32BigEndian, 4);
        if (prefix.StartsWith(Utf8ByteOrderMark)) return (StrictUtf8, 3);
        if (prefix.StartsWith(Utf16LittleEndianByteOrderMark)) return (Utf16LittleEndian, 2);
        if (prefix.StartsWith(Utf16BigEndianByteOrderMark)) return (Utf16BigEndian, 2);
        return (StrictUtf8, 0);
    }

    private static bool IsPasswordProtectedPdf(
        PendingDocument document,
        CliItemResult item)
    {
        // DOC2MD emits this structured error for encrypted PDFs before it creates Markdown output.
        return document.IsPdf
               && item.Error?.Contains("encrypted", StringComparison.OrdinalIgnoreCase) == true
               && item.Error?.Contains("password", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static StagingOutput CreateStagingOutput(string outputPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath))!;
        // A unique child directory confines converter artifacts to the operation that created them.
        var stagingDirectory = Path.Combine(
            directory,
            $"{VaultFileDiscovery.ConversionStagingPrefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDirectory);
        var owner = new FileStream(Path.Combine(stagingDirectory, StageOwner), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            // The marker binds cleanup to this specific operation. A matching
            // directory name alone is insufficient authority to remove files.
            owner.Write(Encoding.ASCII.GetBytes(Path.GetFileName(stagingDirectory)));
            owner.Flush(flushToDisk: true);
            return new StagingOutput(stagingDirectory,
                Path.Combine(stagingDirectory, Path.GetFileName(outputPath)), owner);
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    private static void RecoverAbandonedStage(string directory)
    {
        try
        {
            var path = Path.Combine(directory, StageOwner);
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0
                || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                return;
            }

            // Keep an active converter's files intact, even when two vault
            // configurations overlap. Older unmarked directories stay untouched.
            using (var owner = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var expected = Encoding.ASCII.GetBytes(Path.GetFileName(directory));
                if (owner.Length != expected.Length)
                {
                    return;
                }
                var bytes = new byte[expected.Length];
                owner.ReadExactly(bytes);
                if (!expected.AsSpan().SequenceEqual(bytes))
                {
                    return;
                }
            }

            DeleteStage(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A busy or inaccessible stage is isolated from other documents.
        }
    }

    private static bool TryPublishStagedDocument(
        string stagedOutputPath,
        string outputPath)
    {
        try
        {
            // Moving within the destination directory keeps publication atomic and rejects a concurrent destination.
            AtomicNoteFile.MoveWithoutReplacement(stagedOutputPath, outputPath);
            return true;
        }
        catch (IOException) when (File.Exists(outputPath))
        {
            return false;
        }
    }

    private static bool TryPublishModernizedSibling(string stagedInputPath, string actualInputPath)
    {
        if (!ModernizedExtensions.TryGetValue(Path.GetExtension(actualInputPath), out var extension))
        {
            return true;
        }

        var stagedSibling = Path.ChangeExtension(stagedInputPath, extension);
        var actualSibling = Path.ChangeExtension(actualInputPath, extension);
        // A modern sibling chosen by the next scan can contain different bytes from the generated one.
        return !File.Exists(actualSibling)
               && (!File.Exists(stagedSibling) || TryPublishStagedDocument(stagedSibling, actualSibling));
    }

    private static void CleanupStagingOutput(StagingOutput stagingOutput)
    {
        stagingOutput.Owner.Dispose();
        DeleteStage(stagingOutput.DirectoryPath);
    }

    private static void DeleteStage(string directory)
    {
        try
        {
            // Delete the marker last so a blocked artifact can be retried
            // next scan. Keep nested or linked entries for manual review.
            var entries = Directory.GetFileSystemEntries(directory);
            foreach (var entry in entries)
            {
                if ((File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                {
                    return;
                }
            }
            foreach (var entry in entries.Where(entry => Path.GetFileName(entry) != StageOwner))
            {
                FileRetry.Run(() => File.Delete(entry));
            }
            File.Delete(Path.Combine(directory, StageOwner));
            Directory.Delete(directory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The individual conversion failure remains the primary outcome.
        }
    }

    private static async Task InsertConversionMetadataAsync(
        PendingDocument document,
        string stagedOutputPath,
        CancellationToken cancellationToken)
    {
        var outputDirectory = Path.GetDirectoryName(document.OutputPath)!;
        var sourcePath = Path.GetRelativePath(outputDirectory, document.InputPath)
            .Replace(Path.DirectorySeparatorChar, '/');
        var output = await MarkdownFileRevision.ReadAsync(stagedOutputPath, cancellationToken);
        var newline = output.Content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n"
            : output.Content.Contains('\n') ? "\n" : output.Content.Contains('\r') ? "\r" : Environment.NewLine;
        var separator = newline + newline;
        var metadata = $"<!-- notemanager-conversion-source: {Uri.EscapeDataString(sourcePath)} -->";
        if (document.IsPdf)
        {
            metadata += $"{separator}![[./{ObsidianEmbedTarget.EscapeLiteralPath(sourcePath)}]]";
        }

        var documentTree = MarkdownSourceRanges.Parse(output.Content);
        var boundary = MarkdownSourceRanges.FindTrailingUnfinishedLiteralStart(output.Content, documentTree);
        var position = boundary ?? output.Content.Length;
        var insertion = MarkdownEditing.WithBlockSpacing(
            output.Content.AsSpan(0, position), metadata, output.Content.AsSpan(position), newline);
        MarkdownFileRevision.CheckSize(new FileInfo(stagedOutputPath).Length + output.Encoding.GetByteCount(insertion));
        var updated = output.Content.Insert(position, insertion);
        if (!MarkdownMetadataParser.ParseDocumentConversionSourceReferences(updated)
                .Contains(Uri.EscapeDataString(sourcePath), StringComparer.Ordinal)
            || document.IsPdf && !MarkdownMetadataParser.ParseActiveEmbeds(updated).Any(embed =>
                embed.Start >= position && embed.Start < position + insertion.Length
                && ObsidianEmbedTarget.GetLiteralPath(embed.Target) == "./" + sourcePath))
        {
            throw new InvalidDataException("Could not place an active source marker and attachment in the converted note.");
        }

        // Replace the private staged result only after its complete encoded
        // bytes are durable. The later no-overwrite publication remains separate.
        cancellationToken.ThrowIfCancellationRequested();
        AtomicNoteFile.Replace(stagedOutputPath, updated, output, cancellationToken.ThrowIfCancellationRequested);
    }

    private static bool TryReadItemResult(
        string standardOutput,
        out CliItemResult result)
    {
        result = new CliItemResult(false, false, null);
        try
        {
            using var document = JsonDocument.Parse(standardOutput);
            var root = document.RootElement;
            // Single-document success and error responses omit the skipped flag.
            if (root.ValueKind != JsonValueKind.Object
                || !TryReadBoolean(root, "succeeded", required: true, out var succeeded)
                || !TryReadBoolean(root, "skipped", required: false, out var skipped))
            {
                return false;
            }

            // DOC2MD reports command errors in "error" and converter errors in "stderr".
            result = new CliItemResult(succeeded, skipped, ReadDiagnostic("error") ?? ReadDiagnostic("stderr"));
            return true;

            string? ReadDiagnostic(string name)
            {
                var text = root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadBoolean(
        JsonElement item,
        string propertyName,
        bool required,
        out bool value)
    {
        value = false;
        if (!item.TryGetProperty(propertyName, out var property))
        {
            return !required;
        }

        if (property.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }

        return property.ValueKind == JsonValueKind.False;
    }

    private async Task LogAndReportAsync(
        PluginHostContext context,
        string message,
        CancellationToken cancellationToken)
    {
        await log.TryWriteAsync(message, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        context.ReportStatus(message);
    }

    private static string Bound(string value)
    {
        var normalized = value.Trim();
        return normalized.Length switch
        {
            0 => "no diagnostic output",
            > 1000 => normalized[..1000] + "…",
            _ => normalized
        };
    }

    internal sealed record PendingDocument(
        string InputPath,
        string OutputPath,
        DateTime LastWriteTimeUtc)
    {
        public bool IsPdf => Path.GetExtension(InputPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
    }

    // This record explicitly marks the directory and file that a single conversion operation owns.
    private sealed record StagingOutput(string DirectoryPath, string OutputPath, FileStream Owner);

    // Preserve DOC2MD's structured error so expected document states can be reported separately from failures.
    private sealed record CliItemResult(bool Succeeded, bool Skipped, string? Error);
}
