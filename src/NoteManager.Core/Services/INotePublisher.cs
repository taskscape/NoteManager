namespace NoteManager.App.Services;

internal interface INotePublisher
{
    (PublicationState State, bool HasMarker) GetPublication(string notePath, string markdown);
    Uri NoteUri(Guid id);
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
    Guid? Id = null, string? ETag = null, string? Key = null, string? PendingHash = null);

internal sealed record ReviewedAttachment(PublicationAttachment Attachment, string? ContentHash)
{
    public PublicationAttachment Candidate { get; init; } = Attachment;
}
