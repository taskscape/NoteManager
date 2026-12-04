using NoteManager.App.Infrastructure;
using NoteManager.App.Services;

namespace NoteManager.App.Models;

public enum ThumbnailKind
{
    Globe,
    ShippingLabel,
    LegalLetter,
    Invoice,
    Table,
    SignedLetter,
    SpacePoster,
    Receipt,
    Report,
    Markdown
}

public sealed class NoteItem : ObservableObject
{
    private string _title = string.Empty;
    private string _fileName = string.Empty;
    private string _sourceFilePath = string.Empty;
    private string _size = string.Empty;
    private string _modifiedAt = "26.07.2026 14:18";
    private string _plainTextContent = string.Empty;
    private string _editorNewLine = Environment.NewLine;
    private EmbeddedMediaReference[] _embeddedMediaReferences = [];
    private string[] _tags = [];
    private DateTime _updatedAt;
    private long _sizeBytes;
    // Read failures are state, not document text, so they can never be saved as Markdown.
    private string? _contentLoadError;
    private bool _isContentLoaded;
    private bool _isDirty;
    internal MarkdownFileRevision? FileRevision { get; set; }
    internal object RevisionLineage { get; private set; } = new();

    public required string Title
    {
        get => _title;
        set => SetProperty(ref _title, value);
    }

    public required string Subtitle { get; init; }
    public required string FileName
    {
        get => _fileName;
        init => _fileName = value;
    }
    public required string Size
    {
        get => _size;
        init => _size = value;
    }
    public required string Date { get; init; }
    public required string Notebook { get; init; }
    public required ThumbnailKind ThumbnailKind { get; init; }
    public required string DocumentHeading { get; init; }
    public required string DocumentSubheading { get; init; }
    public required string[] Paragraphs { get; init; }
    public required string[] Tags
    {
        get => _tags;
        init => _tags = value ?? [];
    }
    public string AttachmentDescription { get; init; } = "1 attachment";
    public string ModifiedAt
    {
        get => _modifiedAt;
        init => _modifiedAt = value;
    }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt
    {
        get => _updatedAt;
        init => _updatedAt = value;
    }
    public long SizeBytes
    {
        get => _sizeBytes;
        init => _sizeBytes = value;
    }
    public string GeneratedFilePath { get; set; } = string.Empty;
    public bool IsMarkdownFile { get; init; }
    public string SourceFilePath
    {
        get => _sourceFilePath;
        init => _sourceFilePath = value;
    }
    public string PlainTextContent
    {
        get => _plainTextContent;
        set
        {
            if (SetProperty(ref _plainTextContent, value))
            {
                IsDirty = true;
            }
        }
    }

    public string EditorNewLine
    {
        get => _editorNewLine;
        private set => SetProperty(ref _editorNewLine, value);
    }

    public bool IsContentLoaded
    {
        get => _isContentLoaded;
        private set
        {
            if (SetProperty(ref _isContentLoaded, value))
            {
                OnPropertyChanged(nameof(IsContentUnavailable));
            }
        }
    }

    /// <summary>
    /// Holds a recoverable disk-read diagnostic separately from Markdown so a
    /// failed read cannot become editable or persistable note content.
    /// </summary>
    public string? ContentLoadError
    {
        get => _contentLoadError;
        private set
        {
            if (SetProperty(ref _contentLoadError, value))
            {
                OnPropertyChanged(nameof(IsContentUnavailable));
            }
        }
    }

    public bool IsContentUnavailable
        => !IsContentLoaded && !string.IsNullOrWhiteSpace(ContentLoadError);

    public bool IsDirty
    {
        get => _isDirty;
        private set => SetProperty(ref _isDirty, value);
    }

    /// <summary>
    /// Loads disk content without treating it as a user edit and records the
    /// exact revision that a later save is allowed to replace.
    /// </summary>
    internal void LoadMarkdownRevision(MarkdownFileRevision revision)
    {
        FileRevision = revision;
        RevisionLineage = new object();
        var content = revision.Content;
        // Use the first existing newline in mixed files without rewriting untouched text.
        var breakIndex = content.AsSpan().IndexOfAny('\r', '\n');
        EditorNewLine = breakIndex < 0
            ? Environment.NewLine
            : content[breakIndex] == '\n'
                ? "\n"
                : breakIndex + 1 < content.Length && content[breakIndex + 1] == '\n' ? "\r\n" : "\r";
        if (!_plainTextContent.Equals(content, StringComparison.Ordinal))
        {
            _plainTextContent = content;
            OnPropertyChanged(nameof(PlainTextContent));
        }

        // A successful read is the only transition that clears the unavailable state.
        ContentLoadError = null;
        IsContentLoaded = true;
        IsDirty = false;
    }

    /// <summary>
    /// Records a recoverable read failure without modifying the Markdown field
    /// that is bound to the editor or marking a usable file revision as loaded.
    /// </summary>
    public void MarkContentUnavailable(string errorMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);

        IsContentLoaded = false;
        ContentLoadError = errorMessage;
        // Lazy-load placeholders must not trap navigation by appearing as an unsaved draft.
        IsDirty = false;
    }

    public bool HasFileRevisionBaseline => FileRevision is not null;

    public void MarkSaved() => IsDirty = false;

    internal void KeepDraft() => IsDirty = true;

    public void UpdateFileIdentity(string fileName, string sourceFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);

        if (!_fileName.Equals(fileName, StringComparison.Ordinal))
        {
            _fileName = fileName;
            OnPropertyChanged(nameof(FileName));
            OnPropertyChanged(nameof(IsWordDocument));
            OnPropertyChanged(nameof(AttachmentGlyph));
            OnPropertyChanged(nameof(ListAttachmentText));
        }

        if (!_sourceFilePath.Equals(sourceFilePath, StringComparison.Ordinal))
        {
            _sourceFilePath = sourceFilePath;
            OnPropertyChanged(nameof(SourceFilePath));
        }

        Title = fileName;
        GeneratedFilePath = sourceFilePath;
    }

    public void UpdateFileMetadata(
        string size,
        long sizeBytes,
        string modifiedAt,
        DateTime updatedAt)
    {
        if (!_size.Equals(size, StringComparison.Ordinal))
        {
            _size = size;
            OnPropertyChanged(nameof(Size));
        }

        if (_sizeBytes != sizeBytes)
        {
            _sizeBytes = sizeBytes;
            OnPropertyChanged(nameof(SizeBytes));
        }

        if (!_modifiedAt.Equals(modifiedAt, StringComparison.Ordinal))
        {
            _modifiedAt = modifiedAt;
            OnPropertyChanged(nameof(ModifiedAt));
        }

        if (_updatedAt != updatedAt)
        {
            _updatedAt = updatedAt;
            OnPropertyChanged(nameof(UpdatedAt));
        }
    }

    public void ReplaceTags(IEnumerable<string> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);

        var updatedTags = tags
            .Select(tag => tag.Trim().ToLowerInvariant())
            .Where(tag => tag.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (_tags.SequenceEqual(updatedTags, StringComparer.Ordinal))
        {
            return;
        }

        _tags = updatedTags;
        OnPropertyChanged(nameof(Tags));
    }

    public EmbeddedMediaReference[] EmbeddedMediaReferences
    {
        get => _embeddedMediaReferences;
        init => _embeddedMediaReferences = value ?? [];
    }

    public void AddEmbeddedMediaReferences(
        IEnumerable<EmbeddedMediaReference> references)
    {
        ArgumentNullException.ThrowIfNull(references);

        var updatedReferences = _embeddedMediaReferences
            .Concat(references.Where(reference => !string.IsNullOrWhiteSpace(reference.ResolvedPath)))
            .ToArray();
        if (_embeddedMediaReferences.SequenceEqual(updatedReferences))
        {
            return;
        }

        _embeddedMediaReferences = updatedReferences;
        OnPropertyChanged(nameof(EmbeddedMediaReferences));
    }

    public void ReplaceEmbeddedMediaReferences(
        IEnumerable<EmbeddedMediaReference> references)
    {
        ArgumentNullException.ThrowIfNull(references);

        var updatedReferences = references.ToArray();
        if (_embeddedMediaReferences.SequenceEqual(updatedReferences))
        {
            return;
        }

        _embeddedMediaReferences = updatedReferences;
        OnPropertyChanged(nameof(EmbeddedMediaReferences));
    }

    public bool IsWordDocument => string.Equals(Path.GetExtension(FileName), ".docx", StringComparison.OrdinalIgnoreCase);
    public string AttachmentGlyph => IsWordDocument ? "W" : "PDF";
    public string ListAttachmentText => IsMarkdownFile
        ? FileName
        : AttachmentDescription == "1 attachment"
        ? FileName
        : AttachmentDescription;

}
