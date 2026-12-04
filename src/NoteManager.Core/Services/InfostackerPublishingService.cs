using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using NoteManager.App.Models;

namespace NoteManager.App.Services;

public sealed class InfostackerPublishingException(
    string message,
    Exception? innerException = null,
    bool outcomeUnknown = false) : Exception(message, innerException)
{
    public bool OutcomeUnknown { get; } = outcomeUnknown;
}

public sealed record PublicationAttachment(
    string FileName,
    string? ResolvedPath,
    bool IsPdf,
    bool IsImplicit,
    string? Issue)
{
    public bool IsConversionSource { get; init; }
    public bool IsRequired => IsPdf && !IsImplicit;
    public bool IsAvailable => Issue is null && ResolvedPath is not null;
    public bool IncludedByDefault { get; init; } = !IsImplicit;

    public string DisplayText => IsAvailable
        ? IsImplicit
            ? $"{FileName} ({(IsConversionSource ? "conversion source" : "matching PDF")})"
            : FileName
        : $"{FileName} — {Issue}";
}

public sealed class InfostackerPublishingService
{
    private const long MaximumUploadBytes = 100L * 1024 * 1024;
    private const int AttachmentBufferSize = 81920;
    // Publishing only needs a small JSON identifier, so reject oversized bodies before parsing untrusted data.
    private const int MaximumResponseBodyBytes = 1024 * 1024;
    // The deadline covers the upload, headers, response body, and parsing rather than relying on HttpClient headers behavior.
    private static readonly TimeSpan DefaultPublishingTimeout = TimeSpan.FromMinutes(2);
    private static readonly Uri ProductionBaseUri = new("https://shr.infostacker.com/");
    private const string UnknownOutcomeMessage =
        "Infostacker may already have published this version. Check Infostacker before sharing it again.";
    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(2)
    };

    private readonly HttpClient _httpClient;
    private readonly Uri _baseUri;
    private readonly TimeSpan _publishingTimeout;
    private readonly string? _attemptDirectory;
    private readonly HashSet<string> _attempts = new(StringComparer.Ordinal);

    internal sealed record ReviewedAttachment(PublicationAttachment Attachment, string? ContentHash)
    {
        public PublicationAttachment Candidate { get; init; } = Attachment;
    }

    public InfostackerPublishingService(
        HttpClient? httpClient = null,
        Uri? baseUri = null,
        TimeSpan? publishingTimeout = null)
        : this(httpClient, baseUri, publishingTimeout, httpClient is null ? ProductionAttemptDirectory : null)
    {
    }

    internal InfostackerPublishingService(
        HttpClient? httpClient,
        Uri? baseUri,
        TimeSpan? publishingTimeout,
        string? attemptDirectory)
    {
        _httpClient = httpClient ?? SharedHttpClient;
        _baseUri = EnsureTrailingSlash(baseUri ?? ProductionBaseUri);
        _publishingTimeout = publishingTimeout ?? DefaultPublishingTimeout;
        _attemptDirectory = attemptDirectory;
        if (_publishingTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(publishingTimeout),
                "The publishing timeout must be greater than zero.");
        }
    }

    private static string ProductionAttemptDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NoteManager", "publications", "pending");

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

        return await PublishCoreAsync(note.SourceFilePath, vaultRoot, null, null, null, null, cancellationToken)
            .ConfigureAwait(false);
    }

    internal Task<string> PublishReviewedAsync(
        string notePath,
        string vaultRoot,
        string reviewedMarkdown,
        IReadOnlyList<ReviewedAttachment> reviewedAttachments,
        IReadOnlySet<string> approvedSuggestions,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? omittedOptionalAttachments = null)
        => PublishCoreAsync(notePath, vaultRoot, reviewedMarkdown, reviewedAttachments, approvedSuggestions,
            omittedOptionalAttachments, cancellationToken);

    private async Task<string> PublishCoreAsync(
        string sourcePath,
        string vaultRoot,
        string? reviewedMarkdown,
        IReadOnlyList<ReviewedAttachment>? reviewedAttachments,
        IReadOnlySet<string>? approvedSuggestions,
        IReadOnlySet<string>? omittedOptionalAttachments,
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
        var outcomeCanBeUnknown = false;

        try
        {
            var source = (await MarkdownFileRevision.ReadAsync(notePath, operationToken).ConfigureAwait(false)).Content;
            if (reviewedMarkdown is not null && !string.Equals(source, reviewedMarkdown, StringComparison.Ordinal))
            {
                throw new InfostackerPublishingException(
                    "The saved note changed. Reload the folder, then review the note again in Share.");
            }

            var publication = PreparePublication(notePath, rootPath, source);
            if (reviewedAttachments is not null && !publication.Attachments.SequenceEqual(
                    reviewedAttachments.Select(review => review.Candidate)))
            {
                throw AttachmentReviewChanged();
            }

            var manifest = reviewedAttachments ?? await ReviewAttachmentsAsync(
                notePath, rootPath, source, publication, operationToken).ConfigureAwait(false);
            var attachments = manifest.Select(review => review.Attachment).ToArray();
            EnsureReferencedPdfsAreAvailable(attachments);
            var uploadNames = CreateUploadNames(attachments, approvedSuggestions, omittedOptionalAttachments);
            var title = Path.GetFileNameWithoutExtension(notePath);
            var publishedMarkdown = $"{title}\n\n{BuildPublishedMarkdown(source, publication, uploadNames)}";
            var remainingBytes = MaximumUploadBytes - Encoding.UTF8.GetByteCount(publishedMarkdown);
            CheckUploadSize(remainingBytes);

            using var form = new PublicationForm();
            form.Add(
                new StringContent(publishedMarkdown, Encoding.UTF8),
                "markdown");
            var attemptParts = new List<string> { _baseUri.AbsoluteUri, publishedMarkdown };

            for (var index = 0; index < attachments.Length; index++)
            {
                operationToken.ThrowIfCancellationRequested();
                if (!uploadNames.TryGetValue(index, out var uploadName))
                {
                    continue;
                }

                var attachment = attachments[index];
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
                    form.Add(content, "files", uploadName);
                    snapshot = null; // The multipart content owns the verified snapshot from here.
                    attemptParts.Add(uploadName);
                    attemptParts.Add(hash);
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)
                {
                    if (reviewedAttachments is not null)
                    {
                        throw AttachmentReviewChanged(exception);
                    }

                    if (attachment.IsRequired)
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
            var attemptKey = GetAttemptKey(attemptParts);
            operationToken.ThrowIfCancellationRequested();
            BeginAttempt(attemptKey);
            outcomeCanBeUnknown = true;
            using var response = await SendPublicationAsync(request, operationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 400 and < 500 && response.StatusCode != HttpStatusCode.RequestTimeout)
            {
                EndAttempt(attemptKey);
                outcomeCanBeUnknown = false;
            }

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
            var publicUrl = new Uri(_baseUri, $"sharing/{Uri.EscapeDataString(id)}").AbsoluteUri;
            EndAttempt(attemptKey);
            return publicUrl;

            async Task<HttpResponseMessage> SendPublicationAsync(HttpRequestMessage message, CancellationToken token)
            {
                try
                {
                    return await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token)
                        .ConfigureAwait(false);
                }
                catch (HttpRequestException exception) when (
                    !form.HasStartedWriting && IsProvenConnectionFailure(exception))
                {
                    // Failures after transmission starts can be from a redirected request.
                    EndAttempt(attemptKey);
                    outcomeCanBeUnknown = false;
                    var diagnostic = exception.HttpRequestError == HttpRequestError.NameResolutionError
                        ? "Could not resolve Infostacker's address. Retry when the connection is restored."
                        : "Infostacker refused the connection. Retry when the service is available.";
                    throw new InfostackerPublishingException(diagnostic, exception);
                }
            }
        }
        catch (InfostackerPublishingException exception) when (outcomeCanBeUnknown)
        {
            throw UnknownOutcome(exception.Message, exception);
        }
        catch (InfostackerPublishingException)
        {
            throw;
        }
        catch (OperationCanceledException exception) when (
            !cancellationToken.IsCancellationRequested)
        {
            // A deadline or HttpClient timeout is a recoverable network failure, unlike an explicit user cancellation.
            const string message = "Publishing timed out before Infostacker returned a complete response.";
            throw outcomeCanBeUnknown ? UnknownOutcome(message, exception) : new InfostackerPublishingException(message, exception);
        }
        catch (OperationCanceledException exception) when (outcomeCanBeUnknown)
        {
            throw UnknownOutcome("Publishing was cancelled after the upload started.", exception);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (MarkdownFileTooLargeException exception)
        {
            throw new InfostackerPublishingException(exception.Message, exception);
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or HttpRequestException
            or JsonException
            or UriFormatException
            or OverflowException)
        {
            const string message = "Failed to publish the note to Infostacker.";
            throw outcomeCanBeUnknown ? UnknownOutcome(message, exception) : new InfostackerPublishingException(message, exception);
        }
    }

    private static bool IsProvenConnectionFailure(HttpRequestException exception)
        => exception.HttpRequestError == HttpRequestError.NameResolutionError
           || (exception.HttpRequestError == HttpRequestError.ConnectionError
               && exception.GetBaseException() is SocketException { SocketErrorCode: SocketError.ConnectionRefused });

    private static InfostackerPublishingException UnknownOutcome(string? detail = null, Exception? cause = null)
        => new(detail is null ? UnknownOutcomeMessage : $"{detail} {UnknownOutcomeMessage}", cause, outcomeUnknown: true);

    private static string GetAttemptKey(IEnumerable<string> parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[sizeof(int)];
        foreach (var part in parts)
        {
            BinaryPrimitives.WriteInt32LittleEndian(length, part.Length);
            hash.AppendData(length);
            hash.AppendData(MemoryMarshal.AsBytes(part.AsSpan()));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private void BeginAttempt(string key)
    {
        if (_attemptDirectory is null)
        {
            lock (_attempts)
            {
                if (!_attempts.Add(key))
                {
                    throw UnknownOutcome();
                }
            }

            return;
        }

        Directory.CreateDirectory(_attemptDirectory);
        var path = Path.Combine(_attemptDirectory, key);
        try
        {
            using var marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }
        catch (IOException exception) when (File.Exists(path))
        {
            throw UnknownOutcome(cause: exception);
        }
    }

    private void EndAttempt(string key)
    {
        if (_attemptDirectory is null)
        {
            lock (_attempts)
            {
                _attempts.Remove(key);
            }

            return;
        }

        try
        {
            File.Delete(Path.Combine(_attemptDirectory, key));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // If cleanup fails, the pending marker conservatively continues to block a retry.
        }
    }

    internal Task<IReadOnlyList<ReviewedAttachment>> ReviewAttachmentsAsync(
        string notePath,
        string rootPath,
        string markdown,
        CancellationToken cancellationToken)
        => ReviewAttachmentsAsync(notePath, rootPath, markdown, PreparePublication(notePath, rootPath, markdown),
            cancellationToken);

    private static async Task<IReadOnlyList<ReviewedAttachment>> ReviewAttachmentsAsync(
        string notePath,
        string rootPath,
        string markdown,
        PreparedPublication publication,
        CancellationToken cancellationToken)
    {
        var afterRequiredBytes = MaximumUploadBytes - Encoding.UTF8.GetByteCount(
            $"{Path.GetFileNameWithoutExtension(notePath)}\n\n{markdown}");
        CheckUploadSize(afterRequiredBytes);
        var reviewed = new ReviewedAttachment[publication.Attachments.Count];
        var order = Enumerable.Range(0, reviewed.Length)
            .OrderByDescending(index => publication.Attachments[index].IsRequired);
        long defaultOptionalBytes = 0;
        foreach (var index in order)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attachment = publication.Attachments[index];
            if (!attachment.IsAvailable)
            {
                reviewed[index] = new ReviewedAttachment(attachment, null);
                continue;
            }

            try
            {
                using var input = OpenAttachment(rootPath, attachment.ResolvedPath!);
                var (hash, length) = await ReadAttachmentAsync(input, afterRequiredBytes,
                    snapshot: null, cancellationToken).ConfigureAwait(false);
                if (attachment.IsRequired)
                {
                    afterRequiredBytes -= length;
                }
                var include = attachment.IsRequired
                    || (!attachment.IsImplicit && length <= afterRequiredBytes - defaultOptionalBytes);
                if (include && !attachment.IsRequired)
                {
                    defaultOptionalBytes += length;
                }
                reviewed[index] = new ReviewedAttachment(attachment with { IncludedByDefault = include }, hash)
                    { Candidate = attachment };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InfostackerPublishingException)
            {
                var issue = exception is InfostackerPublishingException
                    ? "the file exceeds the remaining 100 MB upload budget"
                    : "the file could not be read";
                reviewed[index] = new ReviewedAttachment(attachment with { Issue = issue }, null) { Candidate = attachment };
            }
        }

        return reviewed;
    }

    private static FileStream OpenAttachment(string vaultRoot, string path)
    {
        if (!VaultFilePath.IsUnlinkedDescendant(vaultRoot, path))
        {
            throw new IOException($"Cannot read attachment '{Path.GetFileName(path)}' inside the current folder.");
        }

        return VaultRegularFile.OpenRead(path, asynchronous: true);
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

    private static PreparedPublication PreparePublication(string notePath, string rootPath, string source)
    {
        var index = EmbeddedMediaVaultIndex.Create(rootPath, VaultFileDiscovery.CreateVaultEnumerationOptions());
        var attachments = new List<PublicationAttachment>();
        var paths = new Dictionary<string, int>(StringComparer.Ordinal);
        var embeds = new List<PublicationEmbed>();

        foreach (var embed in MarkdownMetadataParser.ParseActiveEmbeds(source))
        {
            var target = ObsidianEmbedTarget.GetLiteralPath(embed.ResolutionTarget);
            var fileName = Path.GetFileName(target.Replace('/', Path.DirectorySeparatorChar));
            var isPdf = Path.GetExtension(fileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
            var resolution = index.ResolveLiteralAttachment(target, notePath);
            if (resolution.ResolvedPath is not { } path)
            {
                var displayName = string.IsNullOrWhiteSpace(fileName) || fileName.Contains('\0')
                    ? embed.Target
                    : fileName;
                attachments.Add(new PublicationAttachment(displayName, null, isPdf, IsImplicit: false,
                    resolution.Issue ?? "attachment path is invalid"));
                continue;
            }

            var identity = index.GetPathIdentity(path);
            if (!paths.TryGetValue(identity, out var attachmentIndex))
            {
                attachmentIndex = attachments.Count;
                paths.Add(identity, attachmentIndex);
                attachments.Add(new PublicationAttachment(Path.GetFileName(identity), identity, isPdf, IsImplicit: false, null));
            }

            embeds.Add(new PublicationEmbed(embed, attachmentIndex));
        }

        foreach (var target in MarkdownMetadataParser.ParseDocumentConversionSourceReferences(source))
        {
            if (index.ResolveConversionSource(target, notePath)?.ResolvedPath is { } path)
            {
                AddSuggestion(path, isConversionSource: true);
            }
        }

        foreach (var sibling in index.ResolveRelatedDocuments(notePath))
        {
            if (sibling is { Kind: EmbeddedMediaKind.Pdf, ResolvedPath: { } path })
            {
                AddSuggestion(path, isConversionSource: false);
            }
        }

        return new PreparedPublication(attachments, embeds);

        void AddSuggestion(string path, bool isConversionSource)
        {
            var identity = index.GetPathIdentity(path);
            if (VaultFilePath.IsUnlinkedDescendant(rootPath, identity) && paths.TryAdd(identity, attachments.Count))
            {
                var fileName = Path.GetFileName(identity);
                var isPdf = Path.GetExtension(fileName).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
                attachments.Add(new PublicationAttachment(fileName, identity, isPdf, IsImplicit: true, null)
                {
                    IsConversionSource = isConversionSource
                });
            }
        }
    }

    private static Dictionary<int, string> CreateUploadNames(
        IReadOnlyList<PublicationAttachment> attachments,
        IReadOnlySet<string>? approvedSuggestions,
        IReadOnlySet<string>? omittedOptionalAttachments)
    {
        var included = Enumerable.Range(0, attachments.Count).Where(index =>
        {
            var attachment = attachments[index];
            if (!attachment.IsAvailable)
            {
                return false;
            }

            return attachment.IsRequired || (attachment.IsImplicit
                ? approvedSuggestions?.Contains(attachment.ResolvedPath!) == true
                : omittedOptionalAttachments is null
                    ? attachment.IncludedByDefault
                    : !omittedOptionalAttachments.Contains(attachment.ResolvedPath!));
        }).ToArray();
        var reserved = included.Select(index => attachments[index].FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<int, string>();
        foreach (var index in included)
        {
            var original = attachments[index].FileName;
            var name = original;
            if (!used.Add(name))
            {
                var stem = Path.GetFileNameWithoutExtension(original);
                var extension = Path.GetExtension(original);
                var suffix = 2;
                do
                {
                    name = $"{stem} ({suffix++}){extension}";
                }
                while (!reserved.Add(name));

                used.Add(name);
            }

            names.Add(index, name);
        }

        return names;
    }

    private static string BuildPublishedMarkdown(
        string source,
        PreparedPublication publication,
        IReadOnlyDictionary<int, string> uploadNames)
    {
        var collidingNames = uploadNames.Keys.GroupBy(
                index => publication.Attachments[index].FileName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group)
            .ToHashSet();
        if (collidingNames.Count > 0)
        {
            var updated = new StringBuilder(source);
            foreach (var (embed, attachmentIndex) in publication.Embeds.Reverse())
            {
                if (!collidingNames.Contains(attachmentIndex))
                {
                    continue;
                }

                var markupIndex = embed.Target.IndexOfAny(['#', '|']);
                var markup = markupIndex >= 0 ? embed.Target[markupIndex..] : string.Empty;
                var uploadName = ObsidianEmbedTarget.EscapeLiteralPath(uploadNames[attachmentIndex]);
                updated.Remove(embed.Start, embed.Length).Insert(embed.Start, $"![[{uploadName}{markup}]]");
            }

            source = updated.ToString();
        }

        var generatedEmbeds = uploadNames
            .Where(pair => publication.Attachments[pair.Key].IsImplicit)
            .Select(pair => $"![[{ObsidianEmbedTarget.EscapeLiteralPath(pair.Value)}]]")
            .ToArray();
        return generatedEmbeds.Length == 0 ? source : AttachmentDropImportService.InsertMarkdownEmbeds(source, generatedEmbeds);
    }

    private static void EnsureReferencedPdfsAreAvailable(
        IEnumerable<PublicationAttachment> attachments)
    {
        var missingPdfs = attachments
            .Where(attachment => attachment.IsRequired && !attachment.IsAvailable)
            // Include resolver guidance so users can correct ambiguous or outside-vault embeds without guessing.
            .Select(attachment => $"{attachment.FileName} — {attachment.Issue}")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (missingPdfs.Length > 0)
        {
            throw new InfostackerPublishingException(
                "Cannot publish because these PDFs could not be included: "
                + string.Join(", ", missingPdfs));
        }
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

    private sealed class PublicationForm : MultipartFormDataContent
    {
        private int _startedWriting;

        public bool HasStartedWriting => Volatile.Read(ref _startedWriting) != 0;

        protected override void SerializeToStream(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Volatile.Write(ref _startedWriting, 1);
            base.SerializeToStream(stream, context, cancellationToken);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            Volatile.Write(ref _startedWriting, 1);
            return base.SerializeToStreamAsync(stream, context);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Volatile.Write(ref _startedWriting, 1);
            return base.SerializeToStreamAsync(stream, context, cancellationToken);
        }
    }

    private sealed record PublicationEmbed(MarkdownMetadataParser.ActiveEmbed Embed, int AttachmentIndex);

    private sealed record PreparedPublication(
        IReadOnlyList<PublicationAttachment> Attachments,
        IReadOnlyList<PublicationEmbed> Embeds);
}
