using System.Net.Http.Headers;
using System.Text;
using NoteManager.App.Services;

namespace NoteManager.Plugin.Infostacker;

internal sealed partial class InfostackerPublishingService
{
    private static PublicationState Bind(PublicationState state, string path, MarkdownFileRevision revision)
        => state with
        {
            NoteHash = Convert.ToHexString(revision.Hash),
            FileIdentity = AtomicNoteFile.FileIdentity(path),
            RequiresConfirmation = false
        };

    private static PublicationState CheckBinding(PublicationState state, InfostackerNote note,
        string path, MarkdownFileRevision revision)
    {
        if (state.Id is null || state.ETag is null || note.PublishedId == state.Id
            || note.PendingKey is not null && state.Key == note.PendingKey)
        {
            return state;
        }

        return state with
        {
            RequiresConfirmation = state.NoteHash != Convert.ToHexString(revision.Hash)
                || state.FileIdentity != AtomicNoteFile.FileIdentity(path)
        };
    }

    // Capture the old file identity before atomic replacement changes the platform file ID.
    public string? GetSaveIdentity(string path)
        => _publications.ReadLocal(_publications.Location(path)) is { Id: not null } or { PendingHash: not null }
            ? AtomicNoteFile.FileIdentity(path) : null;

    public void RecordSave(string path, MarkdownFileRevision previous, MarkdownFileRevision saved, string? identity)
    {
        var location = _publications.Location(path);
        if (_publications.ReadLocal(location) is { Id: null, PendingHash: null })
        {
            return;
        }

        using var lease = _publications.Acquire(location);
        var state = _publications.ReadLocal(location);
        if (!state.Removed && (state.Id is not null || state.PendingHash is not null) && state.FileIdentity == identity
            && state.NoteHash == Convert.ToHexString(previous.Hash))
        {
            _publications.Save(location, Bind(state, path, saved));
        }
    }

    public void MoveNote(string source, string destination, MarkdownFileRevision revision, Action move)
    {
        var oldLocation = _publications.Location(source);
        var newLocation = _publications.RequestedLocation(destination);
        if (oldLocation == newLocation)
        {
            move();
            return;
        }

        // Lock even an empty record. A concurrent POST could otherwise
        // create a receipt under the old path while the note is moving.
        var oldFirst = string.CompareOrdinal(oldLocation, newLocation) < 0;
        using var previous = _publications.Acquire(oldFirst ? oldLocation : newLocation);
        using var current = _publications.Acquire(oldFirst ? newLocation : oldLocation);
        var state = _publications.ReadLocal(oldLocation);
        if (state is { Id: null, PendingHash: null } || state.Removed)
        {
            move();
            return;
        }

        if (state.NoteHash != Convert.ToHexString(revision.Hash)
            || state.FileIdentity != AtomicNoteFile.FileIdentity(source))
        {
            throw new PublishingException("The publication belongs to a different revision. Review it in Share before renaming.");
        }

        if (_publications.ReadLocal(newLocation) != new PublicationState())
        {
            throw new PublishingException("That name already has a publication record. Choose a different name.");
        }

        // Stage the same key before moving the file. A crash or blocked
        // cleanup can leave an old receipt, but cannot strand the upload.
        _publications.Save(newLocation, state, overwrite: false);
        try
        {
            move();
        }
        catch
        {
            _publications.TryRemoveAfterMove(newLocation);
            throw;
        }
        _publications.TryRemoveAfterMove(oldLocation);
    }

    public void RecordDeletion(string path, byte[] reviewedHash)
    {
        var location = _publications.Location(path);
        if (_publications.ReadLocal(location).Id is null)
        {
            return;
        }

        using var lease = _publications.Acquire(location);
        var state = _publications.ReadLocal(location);
        if (!state.Removed && state.Id is not null && state.NoteHash == Convert.ToHexString(reviewedHash))
        {
            _publications.Save(location, null);
        }
    }

    public void RetireAssociation(string path, PublicationState expected)
    {
        var location = _publications.Location(path);
        using var lease = _publications.Acquire(location);
        var saved = _publications.ReadLocal(location);
        if (saved.Id != expected.Id || saved.ETag != expected.ETag || saved.Key != expected.Key
            || saved.PendingHash != expected.PendingHash || saved.NoteHash != expected.NoteHash)
        {
            throw new PublishingException("The publication changed. Reopen Share to review it.");
        }

        if (saved.PendingHash is not null)
        {
            // A deliberate reset archives the attempt under its own key for later reconciliation.
            _publications.Save("retired-" + Guid.NewGuid().ToString("N"), saved);
        }

        _publications.Save(location, null);
    }

    public async Task<string> RetryOriginalAsync(string path, string vaultRoot, PublicationState expected, CancellationToken token)
    {
        using var operation = BeginOperation();
        try
        {
            return await RetryOriginalCoreAsync(path, vaultRoot, expected, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && !Lifetime.IsCancellationRequested)
        {
            // A deadline during preparation must retain the saved request and key.
            throw new PublishingException("Recovery timed out. Retry the original upload.", error);
        }
    }

    private async Task<string> RetryOriginalCoreAsync(string path, string vaultRoot, PublicationState expected, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime);
        deadline.CancelAfter(_publishingTimeout);
        var location = _publications.Location(path);
        using var lease = _publications.Acquire(location);
        var state = _publications.ReadLocal(location);
        if (state.Key != expected.Key || state.PendingHash != expected.PendingHash
            || state.Original?.Fingerprint != expected.Original?.Fingerprint
            || state.Original is not { } original || state.Id is not null || state.Key is null)
        {
            throw new PublishingException("The pending upload changed. Reopen Share to review it.");
        }

        CheckRetryTime(state);
        if (!VaultFilePath.IsUnlinkedDescendant(vaultRoot, path))
        {
            throw new PublishingException("The note is no longer inside the open folder.");
        }

        using var form = new PublicationForm();
        form.Add(new StringContent(original.Markdown, Encoding.UTF8), "markdown");
        var parts = new List<string> { _baseUri.AbsoluteUri, original.Markdown };
        var remaining = MaximumUploadBytes - Encoding.UTF8.GetByteCount(original.Markdown);
        try
        {
            foreach (var attachment in original.Attachments)
            {
                var fullPath = Path.GetFullPath(attachment.RelativePath, vaultRoot);
                using var input = OpenAttachment(vaultRoot, fullPath);
                var snapshot = CreateSnapshot();
                var content = new StreamContent(snapshot);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                form.Add(content, "files", attachment.UploadName);
                var (hash, length) = await ReadAttachmentAsync(input, remaining, snapshot, deadline.Token).ConfigureAwait(false);
                if (hash != attachment.ContentHash)
                {
                    throw AttachmentReviewChanged();
                }

                remaining -= length;
                snapshot.Position = 0;
                parts.Add(attachment.UploadName);
                parts.Add(hash);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw AttachmentReviewChanged(exception);
        }

        if (form.Headers.ContentLength is { } totalLength)
        {
            CheckUploadSize(MaximumUploadBytes - totalLength);
        }

        if (GetAttemptKey(parts) != state.PendingHash)
        {
            throw new PublishingException("The original upload cannot be verified. Check Infostacker before resetting the attempt.");
        }

        deadline.Token.ThrowIfCancellationRequested();
        using var request = PublishRequest(location, state, state.PendingHash, original.Fingerprint, original);
        request.Content = form;
        // The current note may differ. The recovered link requires a fresh review before a PUT.
        // Retain the verified pending marker association after a successful replay.
        return await SendPublicationAsync(request, location, state, state.Key, deadline.Token, token).ConfigureAwait(false);
    }

    private static FileStream CreateSnapshot()
        => new(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, AttachmentBufferSize,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan);

    private static void CheckRetryTime(PublicationState state)
    {
        if (state.RetryAfter is { } retry && retry > DateTimeOffset.UtcNow)
        {
            throw new PublishingException($"Infostacker is busy. Retry after {retry.ToLocalTime():g}.");
        }
    }
}
