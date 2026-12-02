using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NoteManager.App.Models;

namespace NoteManager.App.Services;

public sealed class InfostackerPublishingException(
    string message,
    Exception? innerException = null) : Exception(message, innerException);

public sealed record PublicationAttachment(
    string FileName,
    string? ResolvedPath,
    bool IsPdf,
    bool IsImplicit,
    string? Issue)
{
    public bool IsAvailable => Issue is null && ResolvedPath is not null;

    public string DisplayText => IsAvailable
        ? IsImplicit
            ? $"{FileName} (original PDF, added at the end of the shared note)"
            : FileName
        : $"{FileName} — {Issue}";
}

public sealed partial class InfostackerPublishingService
{
    private const long MaximumUploadBytes = 100L * 1024 * 1024;
    private const int AttachmentBufferSize = 81920;
    // Publishing only needs a small JSON identifier, so reject oversized bodies before parsing untrusted data.
    private const int MaximumResponseBodyBytes = 1024 * 1024;
    // The deadline covers the upload, headers, response body, and parsing rather than relying on HttpClient headers behavior.
    private static readonly TimeSpan DefaultPublishingTimeout = TimeSpan.FromMinutes(2);
    private static readonly Uri ProductionBaseUri = new("https://shr.infostacker.com/");
    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(2)
    };

    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;
    private readonly TimeSpan _publishingTimeout;

    internal sealed record ReviewedAttachment(PublicationAttachment Attachment, string? ContentHash);

    public InfostackerPublishingService(
        HttpClient? httpClient = null,
        Uri? baseUri = null,
        TimeSpan? publishingTimeout = null)
    {
        _httpClient = httpClient ?? SharedHttpClient;
        _baseUri = EnsureTrailingSlash(baseUri ?? ProductionBaseUri);
        _publishingTimeout = publishingTimeout ?? DefaultPublishingTimeout;
        if (_publishingTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(publishingTimeout),
                "The publishing timeout must be greater than zero.");
        }
    }

    public async Task<string> PublishAsync(
        NoteItem note,
        string vaultRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(note);
        if (!note.IsMarkdownFile)
        {
            throw new InfostackerPublishingException(
                "Only a Markdown note inside the current folder can be published.");
        }

        return await PublishCoreAsync(note.SourceFilePath, vaultRoot, null, null, cancellationToken)
            .ConfigureAwait(false);
    }

    internal Task<string> PublishReviewedAsync(
        string notePath,
        string vaultRoot,
        string reviewedMarkdown,
        IReadOnlyList<ReviewedAttachment> reviewedAttachments,
        CancellationToken cancellationToken)
        => PublishCoreAsync(notePath, vaultRoot, reviewedMarkdown, reviewedAttachments, cancellationToken);

    private async Task<string> PublishCoreAsync(
        string sourcePath,
        string vaultRoot,
        string? reviewedMarkdown,
        IReadOnlyList<ReviewedAttachment>? reviewedAttachments,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultRoot);
        var notePath = Path.GetFullPath(sourcePath);
        var rootPath = Path.GetFullPath(vaultRoot);
        if (!File.Exists(notePath) || !VaultFilePath.IsUnlinkedDescendant(rootPath, notePath))
        {
            throw new InfostackerPublishingException(
                "Only a Markdown note inside the current folder can be published.");
        }

        // Link caller cancellation with an operation-wide deadline so a stalled response body cannot outlive the dialog.
        using var deadlineCancellation = new CancellationTokenSource(_publishingTimeout);
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadlineCancellation.Token);
        var operationToken = operationCancellation.Token;

        try
        {
            var source = MarkdownFileRevision.Decode(
                await File.ReadAllBytesAsync(notePath, operationToken).ConfigureAwait(false)).Content;
            if (reviewedMarkdown is not null && !string.Equals(source, reviewedMarkdown, StringComparison.Ordinal))
            {
                throw new InfostackerPublishingException(
                    "The saved note changed. Reload the folder, then review the note again in Share.");
            }

            var publication = PreparePublication(notePath, rootPath, source);
            if (reviewedAttachments is not null && !publication.Attachments.SequenceEqual(
                    reviewedAttachments.Select(review => review.Attachment)))
            {
                throw AttachmentReviewChanged();
            }

            EnsureReferencedPdfsAreAvailable(publication.Attachments);
            var title = Path.GetFileNameWithoutExtension(notePath);
            var publishedMarkdown = $"{title}\n\n{publication.Markdown}";
            var remainingBytes = MaximumUploadBytes - Encoding.UTF8.GetByteCount(publishedMarkdown);
            CheckUploadSize(remainingBytes);

            using var form = new MultipartFormDataContent();
            form.Add(
                new StringContent(publishedMarkdown, Encoding.UTF8),
                "markdown");

            for (var index = 0; index < publication.Attachments.Count; index++)
            {
                operationToken.ThrowIfCancellationRequested();
                var attachment = publication.Attachments[index];
                if (!attachment.IsAvailable)
                {
                    continue;
                }

                FileStream? snapshot = null;
                try
                {
                    using var input = OpenAttachment(rootPath, attachment.ResolvedPath!);
                    snapshot = new FileStream(
                        Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
                        FileMode.CreateNew,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        AttachmentBufferSize,
                        FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan);
                    var (hash, length) = await ReadAttachmentAsync(
                        input, remainingBytes, snapshot, operationToken).ConfigureAwait(false);
                    if (reviewedAttachments is not null && hash != reviewedAttachments[index].ContentHash)
                    {
                        throw AttachmentReviewChanged();
                    }

                    remainingBytes -= length;
                    snapshot.Position = 0;
                    var content = new StreamContent(snapshot);
                    content.Headers.ContentType =
                        new MediaTypeHeaderValue("application/octet-stream");
                    form.Add(content, "files", attachment.FileName);
                    snapshot = null; // The multipart content owns the verified snapshot from here.
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)
                {
                    if (reviewedAttachments is not null)
                    {
                        throw AttachmentReviewChanged(exception);
                    }

                    if (attachment.IsPdf)
                    {
                        throw new InfostackerPublishingException(
                            $"Cannot publish because the referenced PDF '{attachment.FileName}' could not be included.",
                            exception);
                    }

                    // Preserve the existing best-effort behavior for non-PDF
                    // attachments. Explicit PDFs are mandatory instead.
                }
                finally
                {
                    snapshot?.Dispose();
                }
            }

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                new Uri(_baseUri, "sharing/uploadmarkdownwithfiles"))
            {
                Content = form
            };
            request.Headers.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/json"));

            operationToken.ThrowIfCancellationRequested();
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                operationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge)
            {
                throw new InfostackerPublishingException(
                    "Infostacker rejected the upload because it exceeds the 100 MB limit.");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new InfostackerPublishingException(
                    $"Infostacker returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
            }

            await using var responseStream =
                await response.Content
                    .ReadAsStreamAsync(operationToken)
                    .ConfigureAwait(false);
            var responseBytes = await ReadResponseBodyAsync(response, responseStream, operationToken)
                .ConfigureAwait(false);
            // Parsing receives the same operation token after the bounded read keeps synchronous parser work small.
            await using var responseBodyStream = new MemoryStream(responseBytes, writable: false);
            using var document = await JsonDocument.ParseAsync(
                responseBodyStream,
                cancellationToken: operationToken).ConfigureAwait(false);
            // The sharing protocol requires an object response; JsonElement property access throws for valid scalar JSON.
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(idElement.GetString()))
            {
                throw new InfostackerPublishingException(
                    "Infostacker returned an invalid publishing response.");
            }

            var id = idElement.GetString()!;
            return new Uri(_baseUri, $"sharing/{Uri.EscapeDataString(id)}").AbsoluteUri;
        }
        catch (InfostackerPublishingException)
        {
            throw;
        }
        catch (OperationCanceledException exception) when (
            !cancellationToken.IsCancellationRequested)
        {
            // A deadline or HttpClient timeout is a recoverable network failure, unlike an explicit user cancellation.
            throw new InfostackerPublishingException(
                "Publishing timed out before Infostacker returned a complete response.",
                exception);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or HttpRequestException
            or JsonException
            or OverflowException)
        {
            throw new InfostackerPublishingException(
                "Failed to publish the note to Infostacker.",
                exception);
        }
    }

    internal async Task<IReadOnlyList<ReviewedAttachment>> ReviewAttachmentsAsync(
        string notePath,
        string rootPath,
        string markdown,
        CancellationToken cancellationToken)
    {
        var publication = PreparePublication(notePath, rootPath, markdown);
        var remainingBytes = MaximumUploadBytes - Encoding.UTF8.GetByteCount(
            $"{Path.GetFileNameWithoutExtension(notePath)}\n\n{publication.Markdown}");
        CheckUploadSize(remainingBytes);
        var reviewed = new List<ReviewedAttachment>(publication.Attachments.Count);
        foreach (var attachment in publication.Attachments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!attachment.IsAvailable)
            {
                reviewed.Add(new ReviewedAttachment(attachment, null));
                continue;
            }

            using var input = OpenAttachment(rootPath, attachment.ResolvedPath!);
            var (hash, length) = await ReadAttachmentAsync(
                input, remainingBytes, snapshot: null, cancellationToken).ConfigureAwait(false);
            remainingBytes -= length;
            reviewed.Add(new ReviewedAttachment(attachment, hash));
        }

        return reviewed;
    }

    private static FileStream OpenAttachment(string vaultRoot, string path)
    {
        if (!VaultFilePath.IsUnlinkedDescendant(vaultRoot, path))
        {
            throw new IOException($"Cannot read attachment '{Path.GetFileName(path)}' inside the current folder.");
        }

        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            AttachmentBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static async Task<(string Hash, long Length)> ReadAttachmentAsync(
        FileStream input,
        long remainingBytes,
        Stream? snapshot,
        CancellationToken cancellationToken)
    {
        CheckUploadSize(remainingBytes - input.Length);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(AttachmentBufferSize);
        long length = 0;
        try
        {
            int count;
            while ((count = await input.ReadAsync(buffer.AsMemory(0, AttachmentBufferSize), cancellationToken)
                       .ConfigureAwait(false)) != 0)
            {
                length += count;
                CheckUploadSize(remainingBytes - length);
                hash.AppendData(buffer, 0, count);
                if (snapshot is not null)
                {
                    await snapshot.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                }
            }

            return (Convert.ToHexString(hash.GetHashAndReset()), length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void CheckUploadSize(long remainingBytes)
    {
        if (remainingBytes < 0)
        {
            throw new InfostackerPublishingException(
                "The note and its embedded attachments exceed Infostacker's 100 MB upload limit.");
        }
    }

    private static InfostackerPublishingException AttachmentReviewChanged(Exception? cause = null)
        => new("The attachments changed or could not be read. Close Share and review the note again before publishing.", cause);

    private static async Task<byte[]> ReadResponseBodyAsync(
        HttpResponseMessage response,
        Stream responseStream,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaximumResponseBodyBytes)
        {
            throw new InfostackerPublishingException(
                "Infostacker returned a publishing response that exceeds the 1 MB limit.");
        }

        using var body = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (true)
            {
                var bytesRead = await responseStream
                    .ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                    .ConfigureAwait(false);
                if (bytesRead == 0)
                {
                    return body.ToArray();
                }

                if (body.Length + bytesRead > MaximumResponseBodyBytes)
                {
                    // Count bytes while reading because a peer can omit or lie about Content-Length.
                    throw new InfostackerPublishingException(
                        "Infostacker returned a publishing response that exceeds the 1 MB limit.");
                }

                await body.WriteAsync(
                        buffer.AsMemory(0, bytesRead),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Builds the attachment list shown by the share dialog from the current
    /// editor content. Publishing repeats this work against the saved file so a
    /// stale preview cannot permit an invalid PDF upload.
    /// </summary>
    public IReadOnlyList<PublicationAttachment> PreviewAttachments(
        NoteItem note,
        string vaultRoot,
        string markdown)
    {
        ArgumentNullException.ThrowIfNull(note);
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultRoot);
        ArgumentNullException.ThrowIfNull(markdown);

        var notePath = Path.GetFullPath(note.SourceFilePath);
        var rootPath = Path.GetFullPath(vaultRoot);
        if (!note.IsMarkdownFile
            || !File.Exists(notePath)
            || !VaultFilePath.IsUnlinkedDescendant(rootPath, notePath))
        {
            return [];
        }

        return PreparePublication(notePath, rootPath, markdown).Attachments;
    }

    private static PreparedPublication PreparePublication(
        string notePath,
        string rootPath,
        string source)
    {
        // Sharing enumerates the same vault snapshot policy as the editor so bare filenames cannot diverge by surface.
        var vaultFilePaths = EnumerateVaultFiles(rootPath).ToArray();
        // Publication attachment sets must retain the active vault's distinct filesystem paths.
        var pathComparer = FileSystemPathIdentity.GetComparer(rootPath);
        var attachments = new List<PublicationAttachment>();
        var resolvedPaths = new HashSet<string>(pathComparer);
        var originalPdfPaths = FindOriginalPdfPaths(notePath, rootPath, pathComparer).ToArray();
        var originalPdfPathSet = new HashSet<string>(
            originalPdfPaths,
            pathComparer);
        var originalPdfEmbedMatches = new List<Match>();
        var codeRanges = MarkdownCodeRanges.Find(source, out var unclosedFenceStart);
        var nextCodeRange = 0;

        foreach (Match match in AttachmentEmbedRegex().Matches(source))
        {
            while (nextCodeRange < codeRanges.Count && codeRanges[nextCodeRange].End <= match.Index)
            {
                nextCodeRange++;
            }

            if (nextCodeRange < codeRanges.Count && codeRanges[nextCodeRange].Start < match.Index + match.Length)
            {
                continue;
            }

            var target = ObsidianEmbedTarget.GetLiteralPath(match.Groups["target"].Value);
            if (target.Length == 0)
            {
                continue;
            }

            var fileName = Path.GetFileName(target.Replace('/', Path.DirectorySeparatorChar));
            var isPdf = Path.GetExtension(fileName).Equals(
                ".pdf",
                StringComparison.OrdinalIgnoreCase);
            var resolution = VaultAttachmentResolutionPolicy.Resolve(
                target,
                notePath,
                rootPath,
                vaultFilePaths,
                pathComparer);
            var resolvedPath = resolution.ResolvedPath;
            if (resolvedPath is not null && originalPdfPathSet.Contains(resolvedPath))
            {
                originalPdfEmbedMatches.Add(match);
            }

            if (resolvedPath is not null && resolvedPaths.Add(resolvedPath))
            {
                attachments.Add(new PublicationAttachment(
                    Path.GetFileName(resolvedPath),
                    resolvedPath,
                    isPdf,
                    IsImplicit: false,
                    Issue: null));
                continue;
            }

            if (resolvedPath is null)
            {
                attachments.Add(new PublicationAttachment(
                    fileName,
                    ResolvedPath: null,
                    IsPdf: isPdf,
                    IsImplicit: false,
                    isPdf
                        ? resolution.Issue
                        : $"{resolution.Issue} and will not be included"));
            }
        }

        var originalEmbeds = new List<string>();
        foreach (var originalPdfPath in originalPdfPaths)
        {
            if (resolvedPaths.Add(originalPdfPath))
            {
                attachments.Add(new PublicationAttachment(
                    Path.GetFileName(originalPdfPath),
                    originalPdfPath,
                    IsPdf: true,
                    IsImplicit: true,
                    Issue: null));
            }

            originalEmbeds.Add($"![[{ObsidianEmbedTarget.EscapeLiteralPath(Path.GetRelativePath(
                Path.GetDirectoryName(notePath)!,
                originalPdfPath))}]]");
        }

        if (originalEmbeds.Count == 0)
        {
            return new PreparedPublication(source, attachments);
        }

        var markdown = new StringBuilder(source);
        for (var index = originalPdfEmbedMatches.Count - 1; index >= 0; index--)
        {
            var embed = originalPdfEmbedMatches[index];
            markdown.Remove(embed.Index, embed.Length);
        }

        var embedBlock = string.Join(Environment.NewLine, originalEmbeds);
        if (unclosedFenceStart is { } fenceStart)
        {
            // Every removed embed precedes the trailing open fence.
            var insertion = fenceStart - originalPdfEmbedMatches.Sum(embed => embed.Length);
            markdown.Insert(insertion, (insertion == 0 ? string.Empty : "\n") + embedBlock + "\n\n");
        }
        else
        {
            markdown.Append("\n\n").Append(embedBlock);
        }

        return new PreparedPublication(markdown.ToString(), attachments);
    }

    private static void EnsureReferencedPdfsAreAvailable(
        IEnumerable<PublicationAttachment> attachments)
    {
        var missingPdfs = attachments
            .Where(attachment => attachment.IsPdf && !attachment.IsAvailable)
            // Include resolver guidance so users can correct ambiguous or outside-vault embeds without guessing.
            .Select(attachment => $"{attachment.FileName} — {attachment.Issue}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (missingPdfs.Length > 0)
        {
            throw new InfostackerPublishingException(
                "Cannot publish because these PDFs could not be included: "
                + string.Join(", ", missingPdfs));
        }
    }

    private static IEnumerable<string> EnumerateVaultFiles(string rootPath)
    {
        // Ignore inaccessible folders to match Markdown loading while retaining the root-bound search scope.
        return VaultFileDiscovery.EnumerateFiles(
            rootPath,
            "*",
            new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false
            });
    }

    private static IEnumerable<string> FindOriginalPdfPaths(
        string notePath,
        string rootPath,
        StringComparer pathComparer)
    {
        var candidates = new[]
        {
            Path.ChangeExtension(notePath, ".pdf"),
            $"{notePath}.pdf"
        };

        return candidates
            .Select(Path.GetFullPath)
            .Where(path => File.Exists(path) && VaultFilePath.IsUnlinkedDescendant(rootPath, path))
            // Case-distinct PDF companions are separate shareable attachments on sensitive volumes.
            .Distinct(pathComparer);
    }

    private static Uri EnsureTrailingSlash(Uri uri)
    {
        if (!uri.IsAbsoluteUri)
        {
            throw new ArgumentException(
                "The Infostacker base URL must be absolute.",
                nameof(uri));
        }

        return uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
            ? uri
            : new Uri($"{uri.AbsoluteUri}/");
    }

    [GeneratedRegex(@"!\[\[(?<target>.*?)\]\]")]
    private static partial Regex AttachmentEmbedRegex();

    private sealed record PreparedPublication(
        string Markdown,
        IReadOnlyList<PublicationAttachment> Attachments);
}
