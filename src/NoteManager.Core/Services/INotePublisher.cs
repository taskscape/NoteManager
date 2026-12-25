namespace NoteManager.App.Services;

internal interface INotePublisher
{
    (PublicationState State, bool HasMarker) GetPublication(string notePath, string markdown);
    Uri NoteUri(Guid id);
    string? GetSaveIdentity(string path);
    void RecordSave(string path, MarkdownFileRevision previous, MarkdownFileRevision saved, string? identity);
    // The pending receipt must be recoverable at the new path before the move commits.
    void MoveNote(string source, string destination, MarkdownFileRevision revision, Action move);
    void RecordDeletion(string path, byte[] reviewedHash);
    void RetireAssociation(string path, PublicationState expected);
    Task<string> RetryOriginalAsync(string path, string vaultRoot, PublicationState expected, CancellationToken token);
    string AddLinkMarker(string markdown, string url);

    Task<IReadOnlyList<ReviewedAttachment>> ReviewAttachmentsAsync(
        string notePath, string rootPath, string markdown, CancellationToken cancellationToken);

    Task<string> PublishReviewedAsync(
        string notePath, string vaultRoot, string reviewedMarkdown,
        IReadOnlyList<ReviewedAttachment> reviewedAttachments, IReadOnlySet<string> approvedSuggestions,
        CancellationToken cancellationToken, IReadOnlySet<string>? omittedOptionalAttachments,
        PublicationState? reviewedPublication, PublicationVersion? reviewedVersion);
}

public sealed class PublishingException(
    string message,
    Exception? innerException = null,
    bool outcomeUnknown = false) : Exception(message, innerException)
{
    public bool OutcomeUnknown { get; } = outcomeUnknown;
    internal PublicationVersion? CurrentVersion { get; init; }
    internal bool PublicationRemoved { get; init; }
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

internal sealed record PublicationVersion(Guid Id, string ETag, string Url);

internal sealed record PublicationState(
    Guid? Id = null, string? ETag = null, string? Key = null, string? PendingHash = null)
{
    public string? NoteHash { get; init; }
    public string? FileIdentity { get; init; }
    public bool Removed { get; init; }
    public DateTimeOffset? RetryAfter { get; init; }
    public PendingUpload? Original { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RequiresConfirmation { get; init; }
}

internal sealed record PendingUpload(string Markdown, string Fingerprint, PendingAttachment[] Attachments);
internal sealed record PendingAttachment(string RelativePath, string UploadName, string ContentHash);

internal sealed record ReviewedAttachment(PublicationAttachment Attachment, string? ContentHash)
{
    public PublicationAttachment Candidate { get; init; } = Attachment;
}
