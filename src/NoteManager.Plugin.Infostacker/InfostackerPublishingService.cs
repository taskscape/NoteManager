using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NoteManager.App.Models;
using NoteManager.App.Services;

namespace NoteManager.Plugin.Infostacker;

internal sealed partial class InfostackerPublishingService : INotePublisher
{
    private const long MaximumUploadBytes = 100L * 1024 * 1024;
    private const int MaximumFiles = 20;
    private const int MaximumMarkdownLength = 1_000_000;
    private const int MaximumFileNameLength = 222;
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".doc", ".docx", ".jpg", ".jpeg", ".png", ".gif", ".mp4" };
    private const int AttachmentBufferSize = 81920;
    // Publishing only needs a small JSON identifier, so reject oversized bodies before parsing untrusted data.
    private const int MaximumResponseBodyBytes = 1024 * 1024;
    // The deadline covers the upload, headers, response body, and parsing rather than relying on HttpClient headers behavior.
    private static readonly TimeSpan DefaultPublishingTimeout = TimeSpan.FromMinutes(2);
    private static readonly Uri ProductionBaseUri = new("https://shr.infostacker.com/");
    private const string UnknownOutcomeMessage =
        "Infostacker may already have published this version. Reopen Share with the same note and attachments to retry safely.";
    private static readonly HttpClient SharedHttpClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromMinutes(2)
    };

    private readonly HttpClient _httpClient;
    internal CancellationToken Lifetime { get; init; }
    private readonly Lock _operationLock = new();
    private int _operations;
    private TaskCompletionSource? _drained;

    // Stop rejects new work before disposing the token used by active HTTP requests.
    internal async Task DrainAsync()
    {
        Task wait;
        lock (_operationLock)
        {
            _drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_operations == 0)
            {
                _drained.SetResult();
            }
            wait = _drained.Task;
        }
        await wait.ConfigureAwait(false);
    }

    private IDisposable BeginOperation()
    {
        lock (_operationLock)
        {
            Lifetime.ThrowIfCancellationRequested();
            _operations++;
            return new Operation(this);
        }
    }

    private sealed class Operation(InfostackerPublishingService service) : IDisposable
    {
        public void Dispose()
        {
            lock (service._operationLock)
            {
                if (--service._operations == 0)
                {
                    service._drained?.TrySetResult();
                }
            }
        }
    }
    private readonly Uri _baseUri;
    private readonly TimeSpan _publishingTimeout;
    private readonly InfostackerPublicationStore _publications;

    private sealed record ReviewedUpload(
        string Markdown,
        IReadOnlyList<ReviewedAttachment> Attachments,
        IReadOnlySet<string> ApprovedSuggestions,
        IReadOnlySet<string>? OmittedAttachments,
        PublicationState? Publication,
        PublicationVersion? ConfirmedVersion);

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
        _publications = new InfostackerPublicationStore(_baseUri, attemptDirectory);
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
            throw new PublishingException(
                "Only a Markdown note inside the current folder can be published.");
        }

        return await PublishCoreAsync(note.SourceFilePath, vaultRoot, null, cancellationToken)
            .ConfigureAwait(false);
    }

    public (PublicationState State, bool HasMarker) GetPublication(string notePath, string markdown)
    {
        var note = InfostackerNote.Parse(markdown);
        var state = _publications.Read(_publications.Location(Path.GetFullPath(notePath)), note);
        if (state.Id is not null && state.ETag is not null)
        {
            state = CheckBinding(state, note, notePath, MarkdownFileRevision.Read(notePath));
        }

        return (state, note.PublishedId is not null);
    }

    public string AddLinkMarker(string markdown, string url)
    {
        var id = Guid.ParseExact(new Uri(url).Segments[^1], "D");
        var body = InfostackerNote.Parse(markdown).Body;
        var newline = body.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        return $"{body}{newline}{newline}%% infostacker:published {id:D} %%";
    }

    public Task<string> PublishReviewedAsync(
        string notePath,
        string vaultRoot,
        string reviewedMarkdown,
        IReadOnlyList<ReviewedAttachment> reviewedAttachments,
        IReadOnlySet<string> approvedSuggestions,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? omittedOptionalAttachments = null,
        PublicationState? reviewedPublication = null,
        PublicationVersion? reviewedVersion = null)
        => PublishCoreAsync(notePath, vaultRoot,
            new ReviewedUpload(reviewedMarkdown, reviewedAttachments, approvedSuggestions,
                omittedOptionalAttachments, reviewedPublication, reviewedVersion), cancellationToken);

    private async Task<string> PublishCoreAsync(
        string sourcePath,
        string vaultRoot,
        ReviewedUpload? review,
        CancellationToken cancellationToken)
    {
        using var operation = BeginOperation();
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultRoot);
        var notePath = Path.GetFullPath(sourcePath);
        var rootPath = Path.GetFullPath(vaultRoot);
        if (!File.Exists(notePath) || !VaultFilePath.IsUnlinkedDescendant(rootPath, notePath))
        {
            throw new PublishingException(
                "Only a Markdown note inside the current folder can be published.");
        }

        // Link caller cancellation with an operation-wide deadline so a stalled response body cannot outlive the dialog.
        using var deadlineCancellation = new CancellationTokenSource(_publishingTimeout);
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadlineCancellation.Token, Lifetime);
        var operationToken = operationCancellation.Token;

        try
        {
            var revision = await MarkdownFileRevision.ReadAsync(notePath, operationToken).ConfigureAwait(false);
            var source = revision.Content;
            if (review is not null && !string.Equals(source, review.Markdown, StringComparison.Ordinal))
            {
                throw new PublishingException(
                    "The saved note changed. Reload the folder, then review the note again in Share.");
            }

            var note = InfostackerNote.Parse(source);
            var location = _publications.Location(notePath);
            using var lease = _publications.Acquire(location);
            var state = CheckBinding(_publications.Read(location, note), note, notePath, revision);
            if (state.RequiresConfirmation && review?.ConfirmedVersion is null)
            {
                throw new PublishingException("The note’s identity changed. Review the existing public link before replacing it.");
            }

            CheckRetryTime(state);
            if (state.PendingHash is not null && state.FileIdentity != AtomicNoteFile.FileIdentity(notePath)
                && note.PendingKey != state.Key)
            {
                throw new PublishingException("The pending upload belongs to a different file. Review its original receipt first.");
            }
            state = Bind(state, notePath, revision);
            if (review?.Publication is { } reviewedPublication
                && (reviewedPublication.Id != state.Id || reviewedPublication.ETag != state.ETag
                    || reviewedPublication.Key is not null && reviewedPublication.Key != state.Key))
            {
                throw new PublishingException("The publication changed. Close Share and review the note again.");
            }
            if (state is { Id: { } existingId, ETag: null })
            {
                // A marker from another device establishes identity, not permission
                // to overwrite whatever is currently published.
                PublicationVersion version;
                try
                {
                    version = await GetVersionAsync(existingId, operationToken).ConfigureAwait(false);
                }
                catch (PublishingException exception) when (exception.PublicationRemoved)
                {
                    RememberRemoval(location, state, note.PendingKey);
                    throw;
                }
                _publications.Save(location, state with { ETag = version.ETag });
                return version.Url;
            }

            var publication = PreparePublication(notePath, rootPath, note.Body);
            if (review is not null && !publication.Attachments.SequenceEqual(
                    review.Attachments.Select(item => item.Candidate)))
            {
                throw AttachmentReviewChanged();
            }

            var manifest = review?.Attachments ?? await ReviewAttachmentsAsync(
                notePath, rootPath, note.Body, publication, operationToken).ConfigureAwait(false);
            var attachments = manifest.Select(review => review.Attachment).ToArray();
            EnsureReferencedPdfsAreAvailable(attachments);
            var uploadNames = CreateUploadNames(attachments, review?.ApprovedSuggestions, review?.OmittedAttachments);
            var title = Path.GetFileNameWithoutExtension(notePath);
            var publishedMarkdown = $"{title}\n\n{BuildPublishedMarkdown(note.Body, publication, uploadNames)}";
            if (publishedMarkdown.Length > MaximumMarkdownLength)
            {
                throw new PublishingException("Infostacker accepts up to 1,000,000 characters including the title.");
            }
            var remainingBytes = MaximumUploadBytes - Encoding.UTF8.GetByteCount(publishedMarkdown);
            CheckUploadSize(remainingBytes);

            using var form = new PublicationForm();
            form.Add(
                new StringContent(publishedMarkdown, Encoding.UTF8),
                "markdown");
            var attemptParts = new List<string> { _baseUri.AbsoluteUri, publishedMarkdown };
            var selected = new List<PendingAttachment>();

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
                    snapshot = CreateSnapshot();
                    var (hash, length) = await ReadAttachmentAsync(
                        input, remainingBytes, snapshot, operationToken).ConfigureAwait(false);
                    if (hash != manifest[index].ContentHash)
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
                    selected.Add(new(Path.GetRelativePath(rootPath, attachment.ResolvedPath!), uploadName, hash));
                }
                catch (Exception exception) when (
                    exception is IOException or UnauthorizedAccessException)
                {
                    // Dropping a selected file here would change a replay or remove it on PUT.
                    throw AttachmentReviewChanged(exception);
                }
                finally
                {
                    snapshot?.Dispose();
                }
            }

            if (form.Headers.ContentLength is { } lengthWithHeaders)
            {
                CheckUploadSize(MaximumUploadBytes - lengthWithHeaders);
            }
            operationToken.ThrowIfCancellationRequested();
            var fingerprint = note.Fingerprint(rootPath, notePath);
            using var request = state.Id is { } id
                ? UpdateRequest(id, state.ETag, review?.ConfirmedVersion)
                : PublishRequest(location, state, GetAttemptKey(attemptParts), fingerprint,
                    new PendingUpload(publishedMarkdown, fingerprint, selected.ToArray()));
            request.Content = form;
            return await SendPublicationAsync(request, location, state, note.PendingKey, operationToken, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (
            !cancellationToken.IsCancellationRequested && !Lifetime.IsCancellationRequested)
        {
            // A deadline or HttpClient timeout is a recoverable network failure, unlike an explicit user cancellation.
            const string message = "Publishing timed out before Infostacker returned a complete response.";
            throw new PublishingException(message, exception);
        }
        catch (MarkdownFileTooLargeException exception)
        {
            throw new PublishingException(exception.Message, exception);
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or HttpRequestException
            or JsonException
            or UriFormatException
            or OverflowException)
        {
            throw new PublishingException("Failed to publish the note to Infostacker.", exception);
        }
    }

    private static bool IsProvenConnectionFailure(HttpRequestException exception)
        => exception.HttpRequestError == HttpRequestError.NameResolutionError
           || (exception.HttpRequestError == HttpRequestError.ConnectionError
               && exception.GetBaseException() is SocketException { SocketErrorCode: SocketError.ConnectionRefused });

    private static PublishingException UnknownOutcome(string? detail = null, Exception? cause = null)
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

    public async Task<IReadOnlyList<ReviewedAttachment>> ReviewAttachmentsAsync(
        string notePath,
        string rootPath,
        string markdown,
        CancellationToken cancellationToken)
    {
        using var scope = BeginOperation();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime);
        operation.Token.ThrowIfCancellationRequested();
        var body = InfostackerNote.Parse(markdown).Body;
        return await ReviewAttachmentsAsync(notePath, rootPath, body, PreparePublication(notePath, rootPath, body),
            operation.Token).ConfigureAwait(false);
    }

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
        var defaultCount = 0;
        foreach (var index in order)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attachment = publication.Attachments[index];
            if (!attachment.IsAvailable)
            {
                reviewed[index] = new ReviewedAttachment(attachment, null);
                continue;
            }
            if (attachment.IsRequired && defaultCount == MaximumFiles)
            {
                reviewed[index] = new ReviewedAttachment(attachment with
                    { Issue = "Infostacker accepts at most 20 attachments" }, null) { Candidate = attachment };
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
                    || (!attachment.IsImplicit && defaultCount < MaximumFiles
                        && length <= afterRequiredBytes - defaultOptionalBytes);
                if (include)
                {
                    defaultCount++;
                }
                if (include && !attachment.IsRequired)
                {
                    defaultOptionalBytes += length;
                }
                reviewed[index] = new ReviewedAttachment(attachment with { IncludedByDefault = include }, hash)
                    { Candidate = attachment };
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PublishingException)
            {
                var issue = exception is PublishingException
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
            throw new PublishingException(
                "The note and its embedded attachments exceed Infostacker's 100 MB upload limit.");
        }
    }

    private static PublishingException AttachmentReviewChanged(Exception? cause = null)
        => new("The attachments changed or could not be read. Close Share and review the note again before publishing.", cause);

    private static async Task<byte[]> ReadResponseBodyAsync(
        HttpResponseMessage response,
        Stream responseStream,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is > MaximumResponseBodyBytes)
        {
            throw new PublishingException(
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
                    throw new PublishingException(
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

        return PreparePublication(notePath, rootPath, InfostackerNote.Parse(markdown).Body).Attachments;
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
                attachments.Add(new PublicationAttachment(Path.GetFileName(identity), identity, isPdf, IsImplicit: false,
                    FormatIssue(identity)));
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
                attachments.Add(new PublicationAttachment(fileName, identity, isPdf, IsImplicit: true, FormatIssue(identity))
                {
                    IsConversionSource = isConversionSource
                });
            }
        }
    }

    private static string? FormatIssue(string path)
        => SupportedExtensions.Contains(Path.GetExtension(path)) ? null : "file type not supported by Infostacker";

    // Match NoteFiles.Normalize in InfostackerService before comparing names.
    [GeneratedRegex(@"[^a-zA-Z0-9().\- ]")]
    private static partial Regex UnsafeNameCharacters();

    private static string StoredName(string name) => UnsafeNameCharacters().Replace(name, "_");

    private static string UploadName(string name, string suffix = "")
    {
        var extension = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var budget = MaximumFileNameLength - extension.Length - suffix.Length;
        if (stem.Length > budget)
        {
            stem = StoredName(stem)[..budget];
        }
        // Quoted multipart filenames cannot contain quotes or line breaks.
        if (stem.IndexOfAny(['"', '\r', '\n']) >= 0)
        {
            stem = StoredName(stem);
        }
        return stem + suffix + extension;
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
        if (included.Length > MaximumFiles)
        {
            throw new PublishingException("Select at most 20 attachments for Infostacker.");
        }

        var reserved = included.Select(index => StoredName(UploadName(attachments[index].FileName)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new Dictionary<int, string>();
        foreach (var index in included)
        {
            var original = attachments[index].FileName;
            var name = UploadName(original);
            if (!used.Add(StoredName(name)))
            {
                var suffix = 2;
                do
                {
                    name = UploadName(original, $" ({suffix++})");
                }
                while (!reserved.Add(StoredName(name)));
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
        // Preserve plugin-compatible paths and aliases on a replay. The service
        // matches basenames but does not decode URLs or strip page fragments.
        var collisions = uploadNames.Keys
            .GroupBy(index => StoredName(publication.Attachments[index].FileName), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).SelectMany(group => group).ToHashSet();
        var updated = new StringBuilder();
        var start = 0;
        foreach (var (embed, index) in publication.Embeds)
        {
            if (!uploadNames.TryGetValue(index, out var name))
            {
                // An unchecked embed would expose its path and alias as literal text on the public page.
                updated.Append(source, start, embed.Start - start);
                start = embed.Start + embed.Length;
                continue;
            }

            var aliasIndex = embed.Target.IndexOf('|');
            var alias = aliasIndex >= 0 ? embed.Target[aliasIndex..] : string.Empty;
            var path = aliasIndex >= 0 ? embed.Target[..aliasIndex] : embed.Target;
            if (!collisions.Contains(index) && !Path.IsPathRooted(path) && path[(path.LastIndexOf('/') + 1)..] == name)
            {
                continue;
            }
            updated.Append(source, start, embed.Start - start);
            updated.Append("![[").Append(StoredName(name)).Append(alias).Append("]]");
            start = embed.Start + embed.Length;
        }
        if (start > 0)
        {
            source = updated.Append(source, start, source.Length - start).ToString();
        }

        var generatedEmbeds = uploadNames
            .Where(pair => publication.Attachments[pair.Key].IsImplicit)
            .Select(pair => $"![[{StoredName(pair.Value)}]]")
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
            throw new PublishingException(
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
