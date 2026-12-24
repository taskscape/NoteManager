using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using NoteManager.App.Infrastructure;
using NoteManager.App.Models;
using NoteManager.App.Services;

namespace NoteManager.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly RangeObservableCollection<NoteItem> _allNotes;
    private readonly RangeObservableCollection<NoteItem> _visibleNotes;
    private readonly ObservableCollection<PublicationAttachment> _publishAttachments = [];
    private INotePublisher? _publisher;
    private readonly ApplicationActivityLog _activityLog;
    // Injectable reader makes transient file-access recovery deterministic in regression tests.
    private readonly Func<string, MarkdownFileRevision> _readMarkdownContent;
    // Injectable folder loader lets regression tests hold an open request at its await boundary.
    private readonly Func<string, MarkdownFolderLoadResult> _loadMarkdownFolder;
    private readonly Func<string, string> _createMarkdownFile;
    // Injectable deletion lets regression tests hold the worker after the file is removed.
    private readonly Action<string> _deleteMarkdownFile;
    // This test seam pauses after a PDF copy, letting tests exercise the UI continuation deterministically.
    private readonly Action _afterPdfImportFiles;
    private readonly object _pdfImportGate = new();
    private TaskCompletionSource? _pdfImportsCompleted;
    private readonly HashSet<CancellationTokenSource> _activePdfImports = [];
    private bool _pdfImportsPaused;
    private CancellationTokenSource? _indexCancellation;
    private CancellationTokenSource? _mediaRefreshCancellation;
    private CancellationTokenSource? _publishCancellation;
    private CancellationTokenSource? _searchCancellation;
    private Dictionary<string, NoteSearchHit>? _fullTextHits;
    private NoteSearchMode? _activeSearchMode;
    private string _searchText = string.Empty;
    private NoteItem? _selectedNote;
    private bool _isEditingMarkdown;
    private NavigationItem? _selectedNavigationItem;
    private bool _isSharePanelOpen;
    private bool _isSynced;
    private bool _isFolderMode;
    private bool _isGitStatusVisible;
    private bool _isLoadingFolder;
    private bool _isIndexing;
    private bool _isPublishing;
    private bool _isSearchIndexAvailable;
    private bool _isSearching;
    private string _statusText = string.Empty;
    private long _statusVersion;
    internal long StatusVersion => Interlocked.Read(ref _statusVersion);
    private readonly Dictionary<NoteItem, NoteSaveConflict> _saveConflicts = [];
    private string _centerHeading = "All notes";
    private string _currentFolderPath = string.Empty;
    private string _gitStatusText = "GIT pending";
    private string _searchIndexStatus = string.Empty;
    private string _shareStatusText = string.Empty;
    private string? _publishedPublicUrl;
    private PublicationReview? _publicationReview;
    private bool _publicationOutcomeUnknown;
    private PublicationVersion? _conflictingVersion;
    private bool _hasReviewedPublicVersion;
    private bool _restoringPublicationSelection;
    private bool _restoringFolderSelection;
    private bool _isDisposed;
    private NoteSortType _selectedSortType = NoteSortType.Updated;
    private EmbeddedMediaVaultIndex? _mediaIndex;
    // Tracks drafts whose authorized deletion is in flight so navigation cannot autosave them back to disk.
    private readonly HashSet<NoteItem> _deletingNotes = [];
    private readonly Dictionary<NoteItem, List<ImportedAttachment>> _pendingAttachmentCopies = [];
    // Changes only when the active vault changes, so same-vault work can outlive index restarts.
    private long _vaultGeneration;
    // Identifies individual index runs without changing the active vault's identity.
    private long _indexGeneration;
    // This generation belongs to open-folder requests, which can overlap before either request applies.
    private long _folderLoadGeneration;
    private long _searchGeneration;
    private long _refreshGeneration;
    private long _vaultContentsVersion;
    private long _markdownSaveVersion;
    private HashSet<NoteItem>? _notesSavedDuringRefresh;
    private bool _searchIndexNeedsUpdate;
    private bool _indexIncomplete;
    private bool _incrementalRetry;
    private HashSet<string> _unreadableNotes = new(StringComparer.Ordinal);

    private const string AllNotesFilterKey = "*";
    private const string UntaggedFilterKey = "__untagged__";

    public MainViewModel(ApplicationActivityLog? activityLog = null)
        : this(publisher: null, activityLog)
    {
    }

    internal MainViewModel(
        INotePublisher? publisher,
        ApplicationActivityLog? activityLog = null)
        : this(
            publisher,
            activityLog,
            useSampleDataForTesting: false,
            readMarkdownContent: MarkdownFileRevision.Read,
            loadMarkdownFolder: MarkdownFolderService.LoadFolder,
            deleteMarkdownFile: File.Delete,
            afterPdfImportFiles: null)
    {
    }

    /// <summary>
    /// Provides tests with deterministic Markdown read failures.
    /// </summary>
    internal MainViewModel(Func<string, MarkdownFileRevision> readMarkdownContent)
        : this(
            publisher: null,
            activityLog: null,
            useSampleDataForTesting: false,
            readMarkdownContent: readMarkdownContent,
            loadMarkdownFolder: MarkdownFolderService.LoadFolder,
            deleteMarkdownFile: File.Delete,
            afterPdfImportFiles: null)
    {
    }

    /// <summary>
    /// Provides tests with a controllable folder-load boundary so a late draft
    /// edit and reverse-order folder completion remain deterministic.
    /// </summary>
    internal MainViewModel(
        Func<string, MarkdownFolderLoadResult> loadMarkdownFolder,
        Func<string, string>? createMarkdownFile = null)
        : this(
            publisher: null,
            activityLog: null,
            useSampleDataForTesting: false,
            readMarkdownContent: MarkdownFileRevision.Read,
            loadMarkdownFolder: loadMarkdownFolder,
            deleteMarkdownFile: File.Delete,
            afterPdfImportFiles: null,
            createMarkdownFile: createMarkdownFile)
    {
    }

    /// <summary>
    /// Provides tests with a controllable worker deletion boundary after the
    /// file has been removed but before the UI continuation can run.
    /// </summary>
    internal MainViewModel(Action<string> deleteMarkdownFile)
        : this(
            publisher: null,
            activityLog: null,
            useSampleDataForTesting: false,
            readMarkdownContent: MarkdownFileRevision.Read,
            loadMarkdownFolder: MarkdownFolderService.LoadFolder,
            deleteMarkdownFile: deleteMarkdownFile,
            afterPdfImportFiles: null)
    {
    }

    /// <summary>
    /// Provides tests with a post-copy boundary so normal saves and vault
    /// switches can be verified before the PDF-import continuation applies.
    /// </summary>
    internal MainViewModel(Action afterPdfImportFiles)
        : this(
            publisher: null,
            activityLog: null,
            useSampleDataForTesting: false,
            readMarkdownContent: MarkdownFileRevision.Read,
            loadMarkdownFolder: MarkdownFolderService.LoadFolder,
            deleteMarkdownFile: File.Delete,
            afterPdfImportFiles: afterPdfImportFiles)
    {
    }

    internal MainViewModel(DraftRecoveryStore draftRecoveryStore)
        : this(publisher: null, activityLog: null, useSampleDataForTesting: false,
            MarkdownFileRevision.Read, MarkdownFolderService.LoadFolder, File.Delete, afterPdfImportFiles: null,
            draftRecoveryStore: draftRecoveryStore)
    {
    }

    private MainViewModel(
        INotePublisher? publisher,
        ApplicationActivityLog? activityLog,
        bool useSampleDataForTesting,
        Func<string, MarkdownFileRevision> readMarkdownContent,
        Func<string, MarkdownFolderLoadResult> loadMarkdownFolder,
        Action<string> deleteMarkdownFile,
        Action? afterPdfImportFiles,
        Func<string, string>? createMarkdownFile = null,
        DraftRecoveryStore? draftRecoveryStore = null)
    {
        _publisher = publisher;
        // Share failures are recoverable, but still need the application log's full exception details.
        _activityLog = activityLog ?? new ApplicationActivityLog();
        _draftRecoveryStore = draftRecoveryStore ?? new DraftRecoveryStore();
        _readMarkdownContent = readMarkdownContent
            ?? throw new ArgumentNullException(nameof(readMarkdownContent));
        _loadMarkdownFolder = loadMarkdownFolder
            ?? throw new ArgumentNullException(nameof(loadMarkdownFolder));
        _createMarkdownFile = createMarkdownFile ?? CreateEmptyMarkdownFile;
        _deleteMarkdownFile = deleteMarkdownFile
            ?? throw new ArgumentNullException(nameof(deleteMarkdownFile));
        // Production intentionally has no pause; tests opt in to control the post-copy race.
        _afterPdfImportFiles = afterPdfImportFiles ?? (() => { });
        _allNotes = new RangeObservableCollection<NoteItem>();
        _visibleNotes = new RangeObservableCollection<NoteItem>();
        PublishAttachments = new ReadOnlyObservableCollection<PublicationAttachment>(
            _publishAttachments);
        NavigationItems = [];

        NewNoteCommand = new AsyncRelayCommand(_ => CreateNewNoteAsync(), _ => CanCreateNote);
        ClearTagFilterCommand = new RelayCommand(_ => ClearTagFilter());
        SyncCommand = new RelayCommand(_ => Sync());
        ShareCommand = new RelayCommand(_ => ToggleSharePanel(), _ => IsSharingAvailable);
        CloseShareCommand = new RelayCommand(_ => IsSharePanelOpen = false);
        RetryLoadSelectedNoteCommand = new RelayCommand(
            _ => RetryLoadSelectedNote(),
            _ => CanRetryLoadSelectedNote);
        // An unavailable index must have an in-product recovery path after a search read fails.
        RetrySearchIndexCommand = new RelayCommand(
            _ => RetrySearchIndex(),
            _ => CanRetrySearchIndex);
        OpenAttachmentCommand = new RelayCommand(_ => OpenAttachment(), _ => SelectedNote is not null);
        SortNotesCommand = new RelayCommand(
            parameter =>
            {
                if (Enum.TryParse<NoteSortType>(
                        parameter?.ToString(),
                        ignoreCase: true,
                        out var sortType))
                {
                    SetSortType(sortType);
                }
            },
            _ => CanSortNotes);
        ViewModeCommand = new RelayCommand(
            parameter => ChangeView(parameter?.ToString() ?? "View updated"));

        if (useSampleDataForTesting)
        {
            _allNotes.ReplaceRange(SampleDataService.CreateNotes());
            RebuildTagNavigation();
            _visibleNotes.ReplaceRange(SortNotes(_allNotes));
            SelectedNote = _allNotes.FirstOrDefault(
                note => note.ThumbnailKind == ThumbnailKind.SpacePoster);
        }
    }

    /// <summary>
    /// Creates a view model populated with the design samples for tests that
    /// need representative note data without opening a user folder.
    /// </summary>
    public static MainViewModel CreateWithSampleDataForTesting(ApplicationActivityLog? activityLog = null)
        => new(
            publisher: null,
            activityLog,
            useSampleDataForTesting: true,
            readMarkdownContent: MarkdownFileRevision.Read,
            // Sample data uses the production loader if a test later opens a real folder.
            loadMarkdownFolder: MarkdownFolderService.LoadFolder,
            deleteMarkdownFile: File.Delete,
            // Sample data never pauses imports; only targeted race tests supply that hook.
            afterPdfImportFiles: null);

    public ObservableCollection<NavigationItem> NavigationItems { get; }
    public ObservableCollection<NoteItem> NotesView => _visibleNotes;
    public ReadOnlyObservableCollection<PublicationAttachment> PublishAttachments { get; }

    public AsyncRelayCommand NewNoteCommand { get; }
    public RelayCommand ClearTagFilterCommand { get; }
    public RelayCommand SyncCommand { get; }
    public RelayCommand ShareCommand { get; }
    public RelayCommand CloseShareCommand { get; }
    public RelayCommand RetryLoadSelectedNoteCommand { get; }
    public RelayCommand RetrySearchIndexCommand { get; }
    public RelayCommand OpenAttachmentCommand { get; }
    public RelayCommand SortNotesCommand { get; }
    public RelayCommand ViewModeCommand { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                HandleSearchTextChanged();
            }
        }
    }

    public string CenterHeading
    {
        get => _centerHeading;
        private set => SetProperty(ref _centerHeading, value);
    }

    public string VisibleNoteCount => $"{NotesView.Count:N0} notes";
    public bool HasNoSearchResults => IsSearchActive && NotesView.Count == 0;
    public bool IsSearchAvailable
        => IsFolderMode && _isSearchIndexAvailable && !IsIndexing;
    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (SetProperty(ref _isSearching, value))
            {
                OnPropertyChanged(nameof(IsSearchShortcutVisible));
            }
        }
    }
    public bool IsSearchInputEnabled => IsSearchAvailable;
    public bool IsSearchShortcutVisible => IsSearchInputEnabled && !IsSearching;
    public string SearchPlaceholderText
        => IsIndexing
            ? "Indexing in progress"
            : !IsFolderMode
                ? "Open a folder to search"
                : _isSearchIndexAvailable
                    ? "Search notes"
                    : "Search unavailable";

    public NoteSortType SelectedSortType => _selectedSortType;
    public bool IsSearchActive => _activeSearchMode is not null;
    public bool CanSortNotes => !IsSearchActive;
    public string SortNotesToolTip
        => IsSearchActive ? "Search mode controls note order" : "Sort notes";
    public bool IsSortByTitle
        => !IsSearchActive && SelectedSortType == NoteSortType.Title;
    public bool IsSortByCreated
        => !IsSearchActive && SelectedSortType == NoteSortType.Created;
    public bool IsSortByUpdated
        => !IsSearchActive && SelectedSortType == NoteSortType.Updated;
    public bool IsSortBySize
        => !IsSearchActive && SelectedSortType == NoteSortType.Size;

    public NoteItem? SelectedNote
    {
        get => _selectedNote;
        set
        {
            // A list reset can briefly report no selection while the reviewed row is still visible.
            if (value is null && IsPublishing && _selectedNote is { } selected && NotesView.Contains(selected))
            {
                return;
            }

            if (!ReferenceEquals(value, _selectedNote)
                && !TrySaveSelectedNote())
            {
                OnPropertyChanged(nameof(SelectedNote));
                return;
            }

            var tagsChanged = false;
            if (value is { IsMarkdownFile: true, IsContentLoaded: false })
            {
                TryLoadMarkdownContent(value, out tagsChanged);
            }

            if (!_restoringPublicationSelection && !ReferenceEquals(value, _selectedNote)
                && (_publicationReview is not { } review
                    || !MatchesPublicationTarget(review.Target, review.Markdown, value)))
            {
                ShareStatusText = string.Empty;
                CancelPublishing();
            }

            var previousNote = _selectedNote;
            if (SetProperty(ref _selectedNote, value))
            {
                DetachSelectedNote(previousNote);
                AttachSelectedNote(value);
                OnPropertyChanged(nameof(OtherDrafts));
                OnPropertyChanged(nameof(DraftWarning));
                OnPropertyChanged(nameof(CanRetryDraft));
                if (!_restoringFolderSelection && value is not null)
                {
                    RestoreDraftCheckpoint(value);
                }
                NotifySelectedSaveConflictChanged();
                OnPropertyChanged(nameof(CanDeleteSelectedNote));
                OnPropertyChanged(nameof(CanEditSelectedNote));
                OnPropertyChanged(nameof(CanPublishSelectedNote));
                OnPropertyChanged(nameof(CanSubmitPublication));
                OnPropertyChanged(nameof(CanAssignTags));
                OnPropertyChanged(nameof(CanRetryLoadSelectedNote));
                RetryLoadSelectedNoteCommand.RaiseCanExecuteChanged();
                OpenAttachmentCommand.RaiseCanExecuteChanged();
            }

            if (tagsChanged)
            {
                RefreshTagsAndFilteredNotes();
            }
        }
    }

    public bool IsEditingMarkdown
    {
        get => _isEditingMarkdown;
        set => SetProperty(ref _isEditingMarkdown, value);
    }

    public NavigationItem? SelectedNavigationItem
    {
        get => _selectedNavigationItem;
        set
        {
            if (!ReferenceEquals(value, _selectedNavigationItem)
                && !TrySaveSelectedNote())
            {
                OnPropertyChanged(nameof(SelectedNavigationItem));
                return;
            }

            if (!SetProperty(ref _selectedNavigationItem, value))
            {
                return;
            }

            CenterHeading = value?.Label ?? "All notes";
            RefreshNoteFilter();
        }
    }

    public bool IsSharingAvailable => _publisher is not null;

    internal void SetPublisher(INotePublisher? publisher)
    {
        if (ReferenceEquals(_publisher, publisher))
        {
            return;
        }

        _publisher = publisher;
        _publicationReview = null;
        CancelPublishing();
        _publicationOutcomeUnknown = false;
        PublishedPublicUrl = null;
        ShareStatusText = string.Empty;
        _publishAttachments.Clear();
        SetConflictingVersion(null);
        IsSharePanelOpen = false;
        OnPropertyChanged(nameof(IsSharingAvailable));
        OnPropertyChanged(nameof(CanPublishSelectedNote));
        OnPropertyChanged(nameof(CurrentPublicVersionUrl));
        OnPropertyChanged(nameof(ShowExistingLink));
        ShareCommand.RaiseCanExecuteChanged();
    }

    public bool IsSharePanelOpen
    {
        get => _isSharePanelOpen;
        set => SetProperty(ref _isSharePanelOpen, value && IsSharingAvailable);
    }

    public bool IsPublishing
    {
        get => _isPublishing;
        private set
        {
            if (SetProperty(ref _isPublishing, value))
            {
                OnPropertyChanged(nameof(ShareActionText));
                OnPropertyChanged(nameof(CanRecoverPublication));
                OnPropertyChanged(nameof(CanRetirePublication));
                OnPropertyChanged(nameof(CanPublishSelectedNote));
                OnPropertyChanged(nameof(CanSubmitPublication));
            }
        }
    }

    public string ShareStatusText
    {
        get => _shareStatusText;
        private set => SetProperty(ref _shareStatusText, value);
    }

    public string? PublishedPublicUrl
    {
        get => _publishedPublicUrl;
        private set
        {
            if (SetProperty(ref _publishedPublicUrl, value))
            {
                OnPropertyChanged(nameof(HasPublishedPublicUrl));
                OnPropertyChanged(nameof(CanRecoverPublication));
                OnPropertyChanged(nameof(CanRetirePublication));
                OnPropertyChanged(nameof(ShowExistingLink));
                OnPropertyChanged(nameof(CanSavePublicLinkInNote));
            }
        }
    }

    public bool HasPublishedPublicUrl => PublishedPublicUrl is not null;

    public bool CanSubmitPublication => CanPublishSelectedNote && !_publicationOutcomeUnknown
        && (!RequiresVersionReview || HasReviewedPublicVersion);

    public bool RequiresVersionReview => _conflictingVersion is not null;
    public bool ShowExistingLink => !HasPublishedPublicUrl && CurrentPublicVersionUrl is not null;
    public string? CurrentPublicVersionUrl => _publicationReview?.Publication is { Id: { } id, ETag: not null }
        ? _publisher?.NoteUri(id).AbsoluteUri : null;
    public bool HasReviewedPublicVersion
    {
        get => _hasReviewedPublicVersion;
        set
        {
            if (SetProperty(ref _hasReviewedPublicVersion, value))
            {
                OnPropertyChanged(nameof(CanSubmitPublication));
            }
        }
    }

    private void SetConflictingVersion(PublicationVersion? version)
    {
        _conflictingVersion = version;
        HasReviewedPublicVersion = false;
        OnPropertyChanged(nameof(RequiresVersionReview));
        OnPropertyChanged(nameof(CanSubmitPublication));
    }

    public string ShareActionText => IsPublishing ? "Publishing…" : _publicationReview?.Publication switch
    {
        { Id: not null, ETag: null } => "Verify and copy existing link",
        { Id: not null } => "Update and copy public link",
        { Key: not null } => "Retry and copy public link",
        _ => "Publish and copy public link"
    };

    public string ShareDescription => _publicationReview?.Publication switch
    {
        { Id: not null, ETag: null } => "Verify the synced link without uploading. Reopen Share to publish local changes.",
        { RequiresConfirmation: true } => "This file may have replaced another note. Review the existing public link before updating it, or start a new link.",
        { Id: not null } => "Replace the note and attachments at the existing link. Anyone with the link will see the update.",
        { PendingHash: not null } => "An earlier upload is unconfirmed. Retry the original upload or check Infostacker before resetting it.",
        { Key: not null } => "Recover the link using the same text and attachments as the first upload.",
        _ => "Create a public link for this note and copy it to the clipboard."
    };

    public bool CanRecoverPublication => !IsPublishing && !HasPublishedPublicUrl
        && _publicationReview?.Publication is { PendingHash: not null, Original: not null };
    public bool CanRetirePublication => !IsPublishing && !HasPublishedPublicUrl
        && _publicationReview is { HasMarker: false, Publication: { } state }
        && (state.RequiresConfirmation || state.PendingHash is not null);

    public bool CanSavePublicLinkInNote => HasPublishedPublicUrl && _publicationReview is { HasMarker: false };

    public string PublishAttachmentSummary
    {
        get
        {
            var unavailablePdfs = _publishAttachments.Count(
                attachment => attachment.IsRequired && !attachment.IsAvailable);
            if (unavailablePdfs > 0)
            {
                return unavailablePdfs == 1
                    ? "1 referenced PDF must be restored before publishing."
                    : $"{unavailablePdfs:N0} referenced PDFs must be restored before publishing.";
            }

            var readyFiles = _publishAttachments.Count(attachment => attachment.IsAvailable && attachment.IncludedByDefault);
            var suggestions = _publishAttachments.Count(attachment => attachment.IsAvailable && attachment.IsImplicit);
            var unavailable = _publishAttachments.Count(attachment => !attachment.IsAvailable);
            var summary = readyFiles switch
            {
                0 => "No attachments selected by default.",
                1 => "1 attachment selected by default.",
                _ => $"{readyFiles:N0} attachments selected by default."
            };
            if (_publishAttachments.Count > 20)
            {
                summary += " Select up to 20 files.";
            }
            if (suggestions > 0)
            {
                summary += " Select any suggested originals to include them.";
            }

            return unavailable > 0 ? summary + $" {unavailable:N0} unavailable." : summary;
        }
    }

    public bool IsSynced
    {
        get => _isSynced;
        set => SetProperty(ref _isSynced, value);
    }

    public bool IsFolderMode
    {
        get => _isFolderMode;
        private set
        {
            if (SetProperty(ref _isFolderMode, value))
            {
                RefreshFileCommandState();
                NotifySearchAvailabilityChanged();
            }
        }
    }

    public bool IsLoadingFolder
    {
        get => _isLoadingFolder;
        private set
        {
            if (SetProperty(ref _isLoadingFolder, value))
            {
                RefreshFileCommandState();
            }
        }
    }

    public bool IsIndexing
    {
        get => _isIndexing;
        private set
        {
            if (SetProperty(ref _isIndexing, value))
            {
                NotifySearchAvailabilityChanged();
            }
        }
    }

    public string CurrentFolderPath
    {
        get => _currentFolderPath;
        private set
        {
            if (SetProperty(ref _currentFolderPath, value))
            {
                RefreshFileCommandState();
            }
        }
    }

    public string SearchIndexStatus
    {
        get => _searchIndexStatus;
        private set => SetProperty(ref _searchIndexStatus, value);
    }

    public string GitStatusText
    {
        get => _gitStatusText;
        set => SetProperty(ref _gitStatusText, value);
    }

    public bool IsGitStatusVisible
    {
        get => _isGitStatusVisible;
        set => SetProperty(ref _isGitStatusVisible, value);
    }

    public string StatusText
    {
        get => _statusText;
        set
        {
            Interlocked.Increment(ref _statusVersion);
            SetProperty(ref _statusText, value);
        }
    }

    /// <summary>
    /// Holds the disk revision that blocked a save so the user can resolve it
    /// without losing the draft currently shown in the editor.
    /// </summary>
    public NoteSaveConflict? PendingSaveConflict => SelectedNote is { } note ? _saveConflicts.GetValueOrDefault(note) : null;

    public bool HasPendingSaveConflict => PendingSaveConflict is not null;
    public bool CanAcceptExternalDeletion => PendingSaveConflict?.Kind == NoteSaveConflictKind.ExternalDeletion;
    public bool HasExternalRevision => PendingSaveConflict?.ExternalContent is not null;
    public bool CanResolveSaveConflictByWriting => CanAcceptExternalDeletion || HasExternalRevision;
    public string ExternalDeletionGuidance
        => CanAcceptExternalDeletion && SelectedNote is { } note && GetUnavailableOriginalFolder(note) is { } parent
            ? $"Restore the original note folder '{parent}' before recreating the note. Your draft is preserved."
            : "The file was deleted outside NoteManager. Discard your draft to accept the deletion, or recreate the file from your draft.";

    private void NotifySelectedSaveConflictChanged()
    {
        OnPropertyChanged(nameof(PendingSaveConflict));
        OnPropertyChanged(nameof(HasPendingSaveConflict));
        OnPropertyChanged(nameof(CanAcceptExternalDeletion));
        OnPropertyChanged(nameof(HasExternalRevision));
        OnPropertyChanged(nameof(CanResolveSaveConflictByWriting));
        OnPropertyChanged(nameof(ExternalDeletionGuidance));
    }

    private void ClearSaveConflict(NoteItem note)
    {
        if (_saveConflicts.Remove(note) && ReferenceEquals(note, SelectedNote))
        {
            NotifySelectedSaveConflictChanged();
        }
    }

    public bool CanCreateNote
        => IsFolderMode
           && !IsLoadingFolder
           && Directory.Exists(CurrentFolderPath);

    public bool CanDeleteSelectedNote
        => SelectedNote is { } note && CanDeleteNote(note);

    // Content writes require a verified disk revision; metadata selection alone is insufficient.
    public bool CanEditSelectedNote
        // Keep the editor binding locked for the entire folder transition, including its final save check.
        => !IsLoadingFolder
           && CanDeleteSelectedNote
           && SelectedNote is { IsContentLoaded: true };

    public bool CanPublishSelectedNote
        => IsSharingAvailable && CanEditSelectedNote && !IsPublishing;

    public bool CanAssignTags
        => SelectedNote is { } note && CanAssignTagsTo(note);

    public bool CanRetryLoadSelectedNote
        => SelectedNote is { IsMarkdownFile: true, IsContentUnavailable: true };

    // Partial results remain searchable while a retry is available.
    public bool CanRetrySearchIndex
        => IsFolderMode
           && (!_isSearchIndexAvailable || _indexIncomplete)
           && !IsIndexing
           && !string.IsNullOrWhiteSpace(CurrentFolderPath);

    public string RetrySearchLabel => _indexIncomplete || _incrementalRetry ? "Retry index" : "Rebuild index";

    // Target-specific eligibility keeps modal operations independent from a later UI selection.
    private bool CanDeleteNote(NoteItem note)
        => CanCreateNote
           && !IsNoteDeleting(note)
           && IsMarkdownPathInCurrentFolder(note.SourceFilePath);

    // Tag assignment writes Markdown, so its captured target must also be loaded and editable.
    private bool CanAssignTagsTo(NoteItem note)
        => CanDeleteNote(note) && note.IsContentLoaded;

    /// <summary>
    /// Attempts a fresh disk read after a recoverable load failure without
    /// treating the error diagnostic as document content.
    /// </summary>
    public bool RetryLoadSelectedNote()
    {
        var note = SelectedNote;
        if (note is null || !CanRetryLoadSelectedNote)
        {
            return false;
        }

        var loaded = TryLoadMarkdownContent(note, out var tagsChanged);
        if (tagsChanged)
        {
            RefreshTagsAndFilteredNotes();
        }

        return loaded;
    }

    /// <summary>
    /// Captures a note path and vault path before a modal action starts, so a
    /// later selection change cannot redirect that action to another note.
    /// </summary>
    public NoteOperationTarget? CreateSelectedNoteOperationTarget()
    {
        var note = SelectedNote;
        return note is null || !IsFolderMode || string.IsNullOrWhiteSpace(CurrentFolderPath)
            ? null
            : new NoteOperationTarget(
                Path.GetFullPath(note.SourceFilePath),
                Path.GetFullPath(CurrentFolderPath))
            {
                VaultGeneration = _vaultGeneration,
                ReviewedHash = note.FileRevision?.Hash,
                ReviewedLineage = note.RevisionLineage
            };
    }

    public TagAssignmentContext? CreateTagAssignmentContext()
    {
        var note = SelectedNote;
        return note is null || !CanAssignTagsTo(note)
            ? null
            : TagAssignmentService.CreateContext(_allNotes, note) with
            {
                SelectedTags = MarkdownMetadataParser.ParseTags(note.PlainTextContent)
            };
    }

    public bool ApplyTagsToSelectedNote(IEnumerable<string> selectedTags)
    {
        var target = CreateSelectedNoteOperationTarget();
        if (target is null)
        {
            SetStatus("Select a Markdown note from the current folder before assigning tags");
            return false;
        }

        return ApplyTagsToNote(target, selectedTags);
    }

    /// <summary>
    /// Applies modal tag choices only to the note and vault that were captured
    /// when the dialog opened, never to a selection that changed while it was open.
    /// </summary>
    public bool ApplyTagsToNote(
        NoteOperationTarget target,
        IEnumerable<string> selectedTags)
        => ApplyTagsToNoteCore(target, selectedTags, reviewedTags: null);

    public bool ApplyTagsToNote(
        NoteOperationTarget target,
        IEnumerable<string> selectedTags,
        IEnumerable<string> reviewedTags)
    {
        ArgumentNullException.ThrowIfNull(reviewedTags);
        return ApplyTagsToNoteCore(target, selectedTags, reviewedTags);
    }

    private bool ApplyTagsToNoteCore(
        NoteOperationTarget target,
        IEnumerable<string> selectedTags,
        IEnumerable<string>? reviewedTags)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(selectedTags);

        if (!TryResolveCurrentNoteTarget(target, "Tag assignment", out var note))
        {
            return false;
        }

        if (!CanAssignTagsTo(note))
        {
            // A refresh may retain the path but leave the replacement note unavailable for editing.
            SetStatus($"Tag assignment cancelled because {note.FileName} is no longer available for editing.");
            return false;
        }

        var currentTags = MarkdownMetadataParser.ParseTags(note.PlainTextContent);
        if (reviewedTags is not null
            && !currentTags.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(reviewedTags))
        {
            SetStatus($"Tags changed in {note.FileName}. Open Tags again to review the current tags.");
            return false;
        }

        var normalizedTags = MarkdownTagEditorService.NormalizeTags(selectedTags, currentTags);
        if (normalizedTags.ToHashSet(StringComparer.Ordinal)
            .SetEquals(currentTags))
        {
            return true;
        }

        var updatedMarkdown = MarkdownTagEditorService.RewriteTagBlocks(
            note.PlainTextContent,
            normalizedTags);

        note.PlainTextContent = updatedMarkdown;
        // The common save pipeline parses persisted Markdown so a failed dialog write cannot alter model tags or navigation.
        if (!TrySaveNote(note, updateSearchIndex: true, allowConflictOverwrite: false))
        {
            return false;
        }

        SetStatus(
            normalizedTags.Length == 1
                ? $"Assigned 1 tag to {note.FileName}"
                : $"Assigned {normalizedTags.Length:N0} tags to {note.FileName}");
        return true;
    }

    private bool FilterNote(NoteItem note)
    {
        var selectedTag = SelectedNavigationItem?.FilterKey;
        if (selectedTag == UntaggedFilterKey && note.Tags.Length > 0)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(selectedTag)
            && selectedTag != AllNotesFilterKey
            && selectedTag != UntaggedFilterKey
            && !note.Tags.Any(tag => tag.Equals(selectedTag, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (!IsSearchActive || _fullTextHits is null)
        {
            return true;
        }

        return _fullTextHits.ContainsKey(note.SourceFilePath);
    }

    private void RefreshNoteFilter(bool ensureSelection = true)
    {
        _visibleNotes.ReplaceRange(SortNotes(_allNotes.Where(FilterNote)));
        if (ensureSelection)
        {
            EnsureSelectedNote();
        }
        OnPropertyChanged(nameof(VisibleNoteCount));
        OnPropertyChanged(nameof(HasNoSearchResults));
    }

    public void SetSortType(NoteSortType sortType)
    {
        if (!Enum.IsDefined(sortType))
        {
            throw new ArgumentOutOfRangeException(nameof(sortType));
        }

        if (IsSearchActive)
        {
            return;
        }

        if (!ApplySortType(sortType))
        {
            return;
        }

        RefreshNoteFilter();
        if (!IsFolderMode)
        {
            return;
        }

        try
        {
            NoteSortPreferenceService.Save(CurrentFolderPath, sortType);
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            SetStatus(
                $"Sorted notes by {sortType}, but the preference could not be saved: {exception.Message}");
        }
    }

    private bool ApplySortType(NoteSortType sortType)
    {
        if (_selectedSortType == sortType)
        {
            return false;
        }

        _selectedSortType = sortType;
        OnPropertyChanged(nameof(SelectedSortType));
        OnPropertyChanged(nameof(IsSortByTitle));
        OnPropertyChanged(nameof(IsSortByCreated));
        OnPropertyChanged(nameof(IsSortByUpdated));
        OnPropertyChanged(nameof(IsSortBySize));
        return true;
    }

    private IEnumerable<NoteItem> SortNotes(IEnumerable<NoteItem> notes)
    {
        if (IsSearchActive)
        {
            if (_activeSearchMode == NoteSearchMode.BestMatch
                && _fullTextHits is not null)
            {
                return notes
                    .OrderByDescending(note =>
                        _fullTextHits.TryGetValue(note.SourceFilePath, out var hit)
                            ? hit.RelevanceScore
                            : double.MinValue)
                    .ThenByDescending(note =>
                        _fullTextHits.TryGetValue(note.SourceFilePath, out var hit)
                            ? hit.MatchedPositiveTermCount
                            : -1)
                    .ThenByDescending(note => note.UpdatedAt)
                    .ThenBy(note => note.Title, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(
                        note => note.SourceFilePath,
                        StringComparer.OrdinalIgnoreCase);
            }

            return notes
                .OrderByDescending(note => note.UpdatedAt)
                .ThenBy(note => note.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(
                    note => note.SourceFilePath,
                    StringComparer.OrdinalIgnoreCase);
        }

        var sorted = SelectedSortType switch
        {
            NoteSortType.Title => notes
                .OrderBy(note => note.Title, StringComparer.OrdinalIgnoreCase),
            NoteSortType.Created => notes
                .OrderByDescending(note => note.CreatedAt),
            NoteSortType.Size => notes
                .OrderByDescending(note => note.SizeBytes),
            _ => notes
                .OrderByDescending(note => note.UpdatedAt)
        };

        return sorted
            .ThenBy(note => note.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(note => note.SourceFilePath, StringComparer.OrdinalIgnoreCase);
    }

    private void EnsureSelectedNote()
    {
        if (SelectedNote is not null && NotesView.Contains(SelectedNote))
        {
            return;
        }

        SelectedNote = NotesView.FirstOrDefault();
    }

    internal async Task CreateNewNoteAsync()
    {
        if (!CanCreateNote || _mediaIndex is not { } mediaIndex)
        {
            SetStatus("Open a notes folder before creating a note");
            return;
        }

        if (!TrySaveSelectedNote())
        {
            return;
        }

        var folderPath = CurrentFolderPath;
        var vaultGeneration = _vaultGeneration;
        try
        {
            var note = await Task.Run(() =>
            {
                var path = _createMarkdownFile(folderPath);
                return MarkdownFolderService.CreateNote(folderPath, new FileInfo(path), mediaIndex);
            });
            if (!IsCurrentVault(folderPath, vaultGeneration))
            {
                return;
            }

            _vaultContentsVersion++;
            var currentNote = FindLoadedNote(note.SourceFilePath);
            if (currentNote is null)
            {
                _allNotes.Add(note);
                currentNote = note;
            }

            RebuildTagNavigation();
            if (TrySaveSelectedNote(updateSearchIndex: false))
            {
                SearchText = string.Empty;
                ClearTagFilter();
                SelectedNote = currentNote;
                IsEditingMarkdown = true;
                SetStatus($"Created {note.FileName}");
            }

            RefreshNoteFilter();
            StartBackgroundIndex(folderPath);
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            SetStatus($"Could not create note: {exception.Message}");
        }
    }

    public async Task<bool> DeleteSelectedNoteAsync()
    {
        var target = CreateSelectedNoteDeletionTarget();
        return target is not null && await DeleteNoteAsync(target);
    }

    public NoteOperationTarget? CreateSelectedNoteDeletionTarget()
    {
        var target = CreateSelectedNoteOperationTarget();
        if (target is null || SelectedNote is not { } note || !CanDeleteSelectedNote)
        {
            SetStatus("Select a Markdown note from the current folder before deleting");
            return null;
        }

        try
        {
            if (note.FileRevision is not { } reviewedRevision || !note.IsContentLoaded)
            {
                SetStatus($"Read {note.FileName} successfully before deleting it.");
                return null;
            }

            VerifyVaultFilePath(target.VaultPath, target.SourceFilePath);
            var diskHash = AtomicNoteFile.ReadDeletionRevision(target.SourceFilePath);
            if (!reviewedRevision.Matches(diskHash))
            {
                MarkdownFileRevision? diskRevision;
                try
                {
                    diskRevision = MarkdownFileRevision.Read(target.SourceFilePath);
                }
                catch (InvalidMarkdownEncodingException)
                {
                    diskRevision = null;
                }

                SetSaveConflict(note, NoteSaveConflictKind.ExternalModification, diskRevision);
                return null;
            }

            return target with { DeletionHash = diskHash };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            SetStatus($"Could not prepare to delete {Path.GetFileName(target.SourceFilePath)}: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Deletes only the note and vault captured before confirmation; a refresh,
    /// rename, external deletion, or vault change cancels instead of using a new selection.
    /// </summary>
    public async Task<bool> DeleteNoteAsync(NoteOperationTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (!TryResolveCurrentNoteTarget(target, "Deletion", out var note))
        {
            return false;
        }

        if (!CanDeleteNote(note))
        {
            // Recheck command eligibility for the resolved target rather than the note currently selected in the UI.
            SetStatus($"Deletion cancelled because {note.FileName} is no longer available in the current folder.");
            return false;
        }

        var confirmedHash = target.DeletionHash;
        if (confirmedHash is null)
        {
            SetStatus("Review the note before confirming deletion again.");
            return false;
        }

        var folderPath = target.VaultPath;
        var filePath = Path.GetFullPath(note.SourceFilePath);
        var fileName = Path.GetFileName(filePath);
        var operation = new NoteDeletionOperation(note, folderPath);
        var publisher = _publisher;
        // Mark before starting worker I/O so any intervening navigation preserves this exact draft.
        _deletingNotes.Add(note);
        RefreshFileCommandState();

        try
        {
            await Task.Run(() =>
            {
                VerifyVaultFilePath(folderPath, filePath);
                AtomicNoteFile.DeleteIfUnchanged(filePath, confirmedHash, _deleteMarkdownFile);
            });
            TrackPublication(() => publisher?.RecordDeletion(filePath, confirmedHash));
            if (CanApplyDeletionToOriginalVault(operation))
            {
                // Remove only the operation's note, avoiding a late folder reload that can replace another vault.
                RemoveDeletedNoteFromCurrentVault(operation);
                SetStatus($"Deleted {fileName}");
            }

            return true;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            if (CanApplyDeletionToOriginalVault(operation))
            {
                // The note stays dirty and in the collection so its unsaved draft remains recoverable.
                SetStatus($"Could not delete note: {exception.Message}");
            }

            return false;
        }
        finally
        {
            // Re-enable normal save behavior only after the deletion outcome is known.
            _deletingNotes.Remove(note);
            RefreshFileCommandState();
        }
    }

    /// <summary>
    /// Revalidates a modal action's immutable note and vault identity after the
    /// dialog closes, before an operation can modify a file or editor state.
    /// </summary>
    private bool TryResolveCurrentNoteTarget(
        NoteOperationTarget target,
        string operationName,
        out NoteItem note)
    {
        note = null!;
        if (!IsFolderMode
            || string.IsNullOrWhiteSpace(CurrentFolderPath)
            || (target.VaultGeneration is { } generation && generation != _vaultGeneration)
            || !string.Equals(CurrentFolderPath, target.VaultPath, StringComparison.Ordinal))
        {
            SetStatus($"{operationName} cancelled because the notes folder changed while the dialog was open.");
            return false;
        }

        // A refresh may replace NoteItem instances. Check the reviewed bytes as well as
        // the exact discovered path so a different file cannot inherit a pending action.
        note = FindLoadedNote(target.SourceFilePath)!;
        if (note is null || !File.Exists(note.SourceFilePath))
        {
            SetStatus($"{operationName} cancelled because {Path.GetFileName(target.SourceFilePath)} no longer exists in this folder.");
            return false;
        }

        if (target.ReviewedHash is { } reviewedHash
            && ((!note.IsContentLoaded && !TryLoadMarkdownContent(note, out _))
                || !MatchesReviewedRevision(note, reviewedHash, target.ReviewedLineage)))
        {
            SetStatus($"{operationName} cancelled because {note.FileName} changed. Review the current revision and try again.");
            return false;
        }

        return true;
    }

    private NoteItem? FindLoadedNote(string path)
        => _allNotes.FirstOrDefault(note => string.Equals(note.SourceFilePath, path, StringComparison.Ordinal));

    private static bool MatchesReviewedRevision(NoteItem note, byte[] reviewedHash, object? reviewedLineage)
        => ReferenceEquals(note.RevisionLineage, reviewedLineage) || note.FileRevision?.Matches(reviewedHash) == true;

    private NoteItem? FindNoteForOpen(string path)
        => FindLoadedNote(path)
           ?? _allNotes.FirstOrDefault(note => FileSystemPathIdentity.AreSameFilePath(note.SourceFilePath, path))
           ?? _deletingNotes.FirstOrDefault(note => IsQuarantinedNotePath(note.SourceFilePath, path));

    private static bool IsQuarantinedNotePath(string notePath, string requestedPath)
    {
        // A pending deletion temporarily moves the file away from its original name.
        if (!notePath.Equals(requestedPath, StringComparison.OrdinalIgnoreCase)
            || Path.GetDirectoryName(notePath) is not { } noteFolder
            || Path.GetDirectoryName(requestedPath) is not { } requestedFolder
            || !FileSystemPathIdentity.AreSameDirectoryPath(noteFolder, requestedFolder))
        {
            return false;
        }

        return FileSystemPathIdentity.GetComparer(noteFolder).Equals(
            Path.GetFileName(notePath), Path.GetFileName(requestedPath));
    }

    /// <summary>
    /// Applies a completed deletion only while the initiating vault is still
    /// active; a user who opened another vault must not have it replaced.
    /// </summary>
    private bool CanApplyDeletionToOriginalVault(NoteDeletionOperation operation)
        => _deletingNotes.Contains(operation.Note)
           && IsFolderMode
           && string.Equals(CurrentFolderPath, operation.FolderPath, StringComparison.Ordinal)
           // A reload may have already removed this instance while the worker was running.
           && _allNotes.Contains(operation.Note);

    /// <summary>
    /// Removes the deleted note from the owning collection without saving its
    /// draft or changing the selection in a different vault.
    /// </summary>
    private void RemoveDeletedNoteFromCurrentVault(NoteDeletionOperation operation)
    {
        _vaultContentsVersion++;
        _allNotes.Remove(operation.Note);
        DiscardDraftCheckpoint(operation.Note, operation.FolderPath);
        ClearSaveConflict(operation.Note);
        FinishAttachmentImports(operation.Note, string.Empty);
        var selectedFilterKey = SelectedNavigationItem?.FilterKey ?? AllNotesFilterKey;
        RebuildTagNavigation();
        // Preserve the current filter when it still exists, otherwise return to a valid vault-wide filter.
        SetSelectedNavigationItemAfterRefresh(
            NavigationItems.FirstOrDefault(item => item.FilterKey.Equals(
                selectedFilterKey,
                StringComparison.OrdinalIgnoreCase))
            ?? NavigationItems.FirstOrDefault(item => item.FilterKey == AllNotesFilterKey));
        RefreshNoteFilter();
        if (ReferenceEquals(SelectedNote, operation.Note))
        {
            // The deletion state intentionally makes this selection change skip autosave.
            SelectedNote = null;
            EnsureSelectedNote();
        }

        OnPropertyChanged(nameof(VisibleNoteCount));
        // Deletion changes the vault contents, so refresh the index only for the still-active original vault.
        StartBackgroundIndex(operation.FolderPath);
    }

    // Carries the identity and vault captured at authorization so an old worker cannot update a later vault.
    private sealed record NoteDeletionOperation(
        NoteItem Note,
        string FolderPath);

    /// <summary>
    /// Identifies the exact Markdown file and vault approved by a modal action.
    /// </summary>
    public sealed record NoteOperationTarget(
        string SourceFilePath,
        string VaultPath)
    {
        internal long? VaultGeneration { get; init; }
        internal byte[]? ReviewedHash { get; init; }
        internal object? ReviewedLineage { get; init; }
        internal byte[]? DeletionHash { get; init; }
    }

    public bool CanTargetPdfNote(NoteItem? note)
        => CanTargetAttachmentNote(note);

    public bool CanTargetAttachmentNote(NoteItem? note)
        => note is { IsMarkdownFile: true }
           && _allNotes.Contains(note)
           && CanDeleteNote(note);

    public bool CanImportPdfIntoNote(NoteItem? note)
        => CanImportAttachmentsIntoNote(note);

    public bool CanImportAttachmentsIntoNote(NoteItem? note)
        => note is { IsContentLoaded: true } && CanTargetAttachmentNote(note);

    public bool CanImportPdfDocuments
        => IsFolderMode && !string.IsNullOrWhiteSpace(CurrentFolderPath);

    public async Task<ImportedPdf[]> ImportPdfDocumentsAsync(
        IReadOnlyList<string> sourcePaths)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);

        if (!CanImportPdfDocuments)
        {
            SetStatus("Open a Markdown folder before importing PDF documents");
            return [];
        }

        if (BeginPdfImport() is not { } import)
        {
            return [];
        }

        var folderPath = CurrentFolderPath;
        // Index updates do not change this value, so a normal save cannot cancel a document import.
        var vaultGeneration = _vaultGeneration;

        try
        {
            var pdfPaths = await Task.Run(
                () => AttachmentDropImportService.GetSourcePaths(sourcePaths, pdfOnly: true), import.Token);
            import.Token.ThrowIfCancellationRequested();
            if (pdfPaths.Length == 0)
            {
                SetStatus("Select one or more PDF files to import as documents");
                return [];
            }

            if (!IsCurrentVault(folderPath, vaultGeneration))
            {
                SetStatus("PDF import cancelled because the notes folder changed.");
                return [];
            }

            SetStatus(
                pdfPaths.Length == 1
                    ? $"Importing {Path.GetFileName(pdfPaths[0])} for conversion…"
                    : $"Importing {pdfPaths.Length:N0} PDF documents for conversion…");
            // Do not create a Markdown embed here: the converter owns the new document's Markdown counterpart.
            var importedPdfs = await CopyAttachmentFilesAsync(
                pdfPaths, folderPath, markdownFilePath: null, AttachmentImportMode.PdfOnly, import.Token);
            if (import.IsCancellationRequested || !IsCurrentVault(folderPath, vaultGeneration))
            {
                DiscardUnreferencedAttachmentCopies(importedPdfs, folderPath);
                SetStatus(import.IsCancellationRequested
                    ? "PDF import cancelled."
                    : "PDF import cancelled because the notes folder changed while the PDF was being copied.");
                return [];
            }

            var copiedCount = importedPdfs.Count(pdf => pdf.WasCopied);
            SetStatus(
                copiedCount == 0
                    ? $"Imported {importedPdfs.Length:N0} PDF document(s) for conversion"
                    : $"Imported {importedPdfs.Length:N0} PDF document(s); {copiedCount:N0} copied to the folder root");
            return importedPdfs.Select(attachment => attachment.ToImportedPdf()).ToArray();
        }
        catch (OperationCanceledException) when (import.IsCancellationRequested)
        {
            SetStatus("PDF import cancelled.");
            return [];
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            SetStatus($"Could not import the PDF document: {exception.Message}");
            return [];
        }
        finally
        {
            EndPdfImport(import);
        }
    }

    public Task ImportPdfFilesAsync(
        NoteItem targetNote,
        IReadOnlyList<string> sourcePaths,
        int? insertionIndex)
        => TryImportPdfFilesAsync(targetNote, sourcePaths, insertionIndex);

    public Task<bool> TryImportPdfFilesAsync(
        NoteItem targetNote,
        IReadOnlyList<string> sourcePaths,
        int? insertionIndex)
    {
        ArgumentNullException.ThrowIfNull(targetNote);
        return ImportAttachmentsIntoNoteAsync(
            targetNote, sourcePaths, insertionIndex, contentAtPicker: null, AttachmentImportMode.PdfOnly);
    }

    public Task ImportDroppedAttachmentsAsync(
        NoteItem targetNote,
        IReadOnlyList<string> sourcePaths,
        int? insertionIndex)
    {
        ArgumentNullException.ThrowIfNull(targetNote);
        return ImportAttachmentsIntoNoteAsync(
            targetNote, sourcePaths, insertionIndex, contentAtPicker: null, AttachmentImportMode.Drop);
    }

    public Task ImportPdfFilesAsync(
        NoteOperationTarget target,
        IReadOnlyList<string> sourcePaths,
        int insertionIndex,
        string contentAtPicker)
        => ImportPickedFilesAsync(target, sourcePaths, insertionIndex, contentAtPicker, pdfOnly: true);

    public Task ImportPickedAttachmentsAsync(
        NoteOperationTarget target,
        IReadOnlyList<string> sourcePaths,
        int insertionIndex,
        string contentAtPicker)
        => ImportPickedFilesAsync(target, sourcePaths, insertionIndex, contentAtPicker, pdfOnly: false);

    private Task ImportPickedFilesAsync(
        NoteOperationTarget target,
        IReadOnlyList<string> sourcePaths,
        int insertionIndex,
        string contentAtPicker,
        bool pdfOnly)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(contentAtPicker);
        return TryResolveCurrentNoteTarget(target, pdfOnly ? "PDF import" : "Attachment import", out var note)
            ? ImportAttachmentsIntoNoteAsync(note, sourcePaths, insertionIndex, contentAtPicker,
                pdfOnly ? AttachmentImportMode.PdfOnly : AttachmentImportMode.Picker)
            : Task.CompletedTask;
    }

    private async Task<bool> ImportAttachmentsIntoNoteAsync(
        NoteItem targetNote,
        IReadOnlyList<string> sourcePaths,
        int? insertionIndex,
        string? contentAtPicker,
        AttachmentImportMode mode)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);

        if (!CanTargetAttachmentNote(targetNote))
        {
            SetStatus("Select a Markdown note inside the open folder before dropping files");
            return false;
        }

        if (BeginPdfImport() is not { } import)
        {
            return false;
        }

        var pdfOnly = mode == AttachmentImportMode.PdfOnly;
        var attachmentDescription = pdfOnly ? "PDF" : "attachment";
        var folderPath = CurrentFolderPath;
        var vaultGeneration = _vaultGeneration;
        var selectedBeforeCheckingSources = SelectedNote;
        var contentAtCaret = contentAtPicker
            ?? (ReferenceEquals(targetNote, selectedBeforeCheckingSources) ? targetNote.PlainTextContent : null);
        try
        {
            var attachmentPaths = await Task.Run(
                () => AttachmentDropImportService.GetSourcePaths(sourcePaths, pdfOnly), import.Token);
            import.Token.ThrowIfCancellationRequested();
            if (attachmentPaths.Length == 0)
            {
                SetStatus(pdfOnly
                    ? "Drop one or more available PDF files to embed them in a note"
                    : "Choose available PDF, image, Word, Excel, or PowerPoint files to attach to a note");
                return false;
            }

            if (!IsCurrentVault(folderPath, vaultGeneration)
                || !ReferenceEquals(SelectedNote, selectedBeforeCheckingSources)
                || !CanTargetAttachmentNote(targetNote))
            {
                SetStatus("Attachment import cancelled because the notes folder or target note changed.");
                return false;
            }

            if (!ReferenceEquals(SelectedNote, targetNote))
            {
                SelectedNote = targetNote;
                if (!ReferenceEquals(SelectedNote, targetNote))
                {
                    return false;
                }
            }

            if (!targetNote.IsContentLoaded)
            {
                SetStatus($"Could not embed the {attachmentDescription} because {targetNote.FileName} could not be read.");
                return false;
            }

            var targetPath = targetNote.SourceFilePath;
            var reviewedRevision = targetNote.FileRevision;
            var reviewedLineage = targetNote.RevisionLineage;

            SetStatus(
                attachmentPaths.Length == 1
                    ? $"Importing {Path.GetFileName(attachmentPaths[0])}…"
                    : $"Importing {attachmentPaths.Length:N0} {attachmentDescription} files…");
            var importedAttachments = await CopyAttachmentFilesAsync(attachmentPaths, folderPath, targetPath, mode, import.Token);
            // A refresh can replace the model at this path, while a rename updates the original model's path.
            var currentNote = FindLoadedNote(targetNote.SourceFilePath);
            if (import.IsCancellationRequested
                || !IsCurrentVault(folderPath, vaultGeneration)
                || currentNote is not { IsContentLoaded: true }
                || reviewedRevision is not null && !MatchesReviewedRevision(currentNote, reviewedRevision.Hash, reviewedLineage)
                || !ReferenceEquals(SelectedNote, currentNote)
                || !CanTargetAttachmentNote(currentNote))
            {
                DiscardUnreferencedAttachmentCopies(importedAttachments, folderPath);
                // Report cancellation instead of silently discarding a copied file and requested embed.
                SetStatus(import.IsCancellationRequested
                    ? "Attachment import cancelled."
                    : pdfOnly
                        ? "PDF import cancelled because the notes folder or target note changed while the PDF was being copied."
                        : "Attachment import cancelled because the notes folder or target note changed while files were being copied.");
                return false;
            }

            targetNote = currentNote;
            var currentContent = targetNote.PlainTextContent;
            var updated = AttachmentDropImportService.InsertMarkdownEmbeds(
                currentContent,
                importedAttachments.Select(attachment => attachment.MarkdownEmbed),
                // A caret from an older revision has no reliable position in the edited text.
                currentContent.Equals(contentAtCaret, StringComparison.Ordinal) ? insertionIndex : null,
                atCaret: mode == AttachmentImportMode.Drop);
            var preceding = MarkdownMetadataParser.ParseActiveEmbeds(currentContent);
            var active = MarkdownMetadataParser.ParseActiveEmbeds(updated);
            var expected = preceding.Select(item => item.Target).Concat(importedAttachments.Select(item => item.EmbedTarget));
            if (!expected.Order(StringComparer.Ordinal).SequenceEqual(
                    active.Select(item => item.Target).Order(StringComparer.Ordinal)))
            {
                DiscardUnreferencedAttachmentCopies(importedAttachments, folderPath);
                SetStatus("Could not place the attachments outside protected Markdown. Choose another insertion point.");
                return false;
            }

            var copiedAttachments = importedAttachments.Where(attachment => attachment.WasCopied).ToArray();
            if (copiedAttachments.Length > 0)
            {
                if (!_pendingAttachmentCopies.TryGetValue(targetNote, out var pending))
                {
                    pending = [];
                    _pendingAttachmentCopies.Add(targetNote, pending);
                }

                pending.AddRange(copiedAttachments);
            }

            targetNote.PlainTextContent = updated;
            targetNote.AddEmbeddedMediaReferences(
                importedAttachments.Select(attachment => new EmbeddedMediaReference(
                    attachment.EmbedTarget,
                    attachment.DestinationPath,
                    EmbeddedMediaReference.TryGetKind(attachment.DestinationPath, out var kind)
                        ? kind
                        : EmbeddedMediaKind.Document)));

            if (!TrySaveSelectedNote())
            {
                return false;
            }

            var copySummary = copiedAttachments.Length == 0
                ? string.Empty
                : mode == AttachmentImportMode.Drop
                    ? $" · {copiedAttachments.Length:N0} copied beside the note"
                    : $" · {copiedAttachments.Length:N0} copied to the folder root";
            SetStatus(
                $"Embedded {importedAttachments.Length:N0} {attachmentDescription} file(s) in {targetNote.FileName}{copySummary}");
            return true;
        }
        catch (OperationCanceledException) when (import.IsCancellationRequested)
        {
            SetStatus("Attachment import cancelled.");
            return false;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            SetStatus($"Could not embed the dropped {attachmentDescription}: {exception.Message}");
            return false;
        }
        finally
        {
            EndPdfImport(import);
        }
    }

    public Task PauseAndWaitForPdfImportsAsync()
    {
        lock (_pdfImportGate)
        {
            _pdfImportsPaused = true;
            return _pdfImportsCompleted?.Task ?? Task.CompletedTask;
        }
    }

    public void ResumePdfImports()
    {
        lock (_pdfImportGate)
        {
            _pdfImportsPaused = false;
        }

        if (!_isDisposed && _searchIndexNeedsUpdate && IsFolderMode)
        {
            StartBackgroundIndex(CurrentFolderPath);
        }
    }

    public void CancelPendingPdfImports()
    {
        lock (_pdfImportGate)
        {
            foreach (var import in _activePdfImports)
            {
                import.Cancel();
            }
        }
    }

    private CancellationTokenSource? BeginPdfImport()
    {
        lock (_pdfImportGate)
        {
            if (_pdfImportsPaused)
            {
                SetStatus("Wait for the current attachment imports to stop before starting a new import.");
                return null;
            }

            if (_activePdfImports.Count == 0)
            {
                _pdfImportsCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            var import = new CancellationTokenSource();
            _activePdfImports.Add(import);
            return import;
        }
    }

    private void EndPdfImport(CancellationTokenSource import)
    {
        lock (_pdfImportGate)
        {
            _activePdfImports.Remove(import);
            import.Dispose();
            if (_activePdfImports.Count == 0)
            {
                _pdfImportsCompleted!.SetResult();
                _pdfImportsCompleted = null;
            }
        }
    }

    /// <summary>
    /// Confirms that an asynchronous document import still belongs to the
    /// vault in which it started, independently of any index restart.
    /// </summary>
    public bool IsOpenVault(string folderPath)
        => IsFolderMode && !string.IsNullOrWhiteSpace(folderPath)
           && FileSystemPathIdentity.AreSameDirectoryPath(CurrentFolderPath, folderPath);

    // A plugin can capture the current generation before posting back to the UI thread.
    public long VaultGeneration => Interlocked.Read(ref _vaultGeneration);

    public bool IsCurrentVault(string folderPath, long vaultGeneration)
        => IsFolderMode
           && vaultGeneration == _vaultGeneration
           && string.Equals(CurrentFolderPath, folderPath, StringComparison.Ordinal);

    private async Task<ImportedAttachment[]> CopyAttachmentFilesAsync(
        IEnumerable<string> sourcePaths,
        string folderPath,
        string? markdownFilePath,
        AttachmentImportMode mode,
        CancellationToken cancellationToken)
    {
        var importedAttachments = new List<ImportedAttachment>();
        try
        {
            await Task.Run(async () =>
            {
                foreach (var sourcePath in sourcePaths)
                {
                    importedAttachments.Add(await AttachmentDropImportService.ImportAsync(
                        sourcePath, folderPath, markdownFilePath, mode, cancellationToken));
                }

                _afterPdfImportFiles();
                cancellationToken.ThrowIfCancellationRequested();
            }, cancellationToken);

            return importedAttachments.ToArray();
        }
        catch
        {
            DiscardUnreferencedAttachmentCopies(importedAttachments, folderPath);
            throw;
        }
    }

    private void FinishAttachmentImports(NoteItem note, string savedContent)
    {
        if (_pendingAttachmentCopies.Remove(note, out var copies))
        {
            DiscardUnreferencedAttachmentCopies(copies, CurrentFolderPath, savedContent);
        }
    }

    private void DiscardUnreferencedAttachmentCopies(
        IEnumerable<ImportedAttachment> copies,
        string folderPath,
        string? savedContent = null)
    {
        var ownedCopies = copies.Where(attachment => attachment.CopyRevision is not null).ToArray();
        if (ownedCopies.Length == 0)
        {
            return;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive
        };
        IEnumerable<NoteItem> currentNotes = IsOpenVault(folderPath) ? _allNotes : [];
        bool IsReferenced(string fileName)
            => currentNotes.Any(note => note.IsDirty && MentionsAttachment(note.PlainTextContent, fileName))
               || VaultFileDiscovery.EnumerateFiles(folderPath, "*.md", options)
                   .Any(path => MentionsAttachment(MarkdownFileRevision.ReadContent(path), fileName));

        foreach (var attachment in ownedCopies)
        {
            var path = attachment.DestinationPath;
            var fileName = Path.GetFileName(path);
            if (savedContent is not null && MentionsAttachment(savedContent, fileName))
            {
                continue;
            }

            try
            {
                if (!VaultFilePath.IsUnlinkedDescendant(folderPath, path)
                    || ImportedAttachment.ReadCopyRevision(path) != attachment.CopyRevision
                    || IsReferenced(fileName))
                {
                    continue;
                }

                // Recheck the file actually moved so a replacement racing the first check is preserved.
                var stagedPath = Path.Combine(Path.GetDirectoryName(path)!, $".notemanager-pdf-rollback-{Guid.NewGuid():N}.tmp");
                AtomicNoteFile.MoveWithoutReplacement(path, stagedPath);
                var remove = false;
                try
                {
                    if (VaultFilePath.IsUnlinkedDescendant(folderPath, stagedPath)
                        && ImportedAttachment.ReadCopyRevision(stagedPath) == attachment.CopyRevision
                        && !IsReferenced(fileName))
                    {
                        File.Delete(stagedPath);
                        remove = true;
                    }
                }
                finally
                {
                    if (!remove)
                    {
                        // Never overwrite a file that arrived while the original was staged.
                        try
                        {
                            AtomicNoteFile.MoveWithoutReplacement(stagedPath, path);
                        }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                        {
                            throw new IOException($"An attachment revision was preserved at '{stagedPath}'.", exception);
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _activityLog.TryWriteOperationFailure("Discarded attachment cleanup", exception);
            }
        }
    }

    private static bool MentionsAttachment(string markdown, string fileName)
        => markdown.Contains(fileName, StringComparison.OrdinalIgnoreCase)
           || Uri.UnescapeDataString(markdown).Contains(fileName, StringComparison.OrdinalIgnoreCase);

    public sealed class PublicationReview
    {
        internal PublicationReview(
            NoteOperationTarget target,
            string markdown,
            IReadOnlyList<ReviewedAttachment> attachments,
            PublicationState publication,
            bool hasMarker)
        {
            Target = target;
            Markdown = markdown;
            Attachments = attachments;
            Publication = publication;
            HasMarker = hasMarker;
        }

        internal NoteOperationTarget Target { get; }
        internal string Markdown { get; }
        internal IReadOnlyList<ReviewedAttachment> Attachments { get; }
        internal PublicationState Publication { get; }
        internal bool HasMarker { get; set; }
        internal bool IsReconnect => Publication is { Id: not null, ETag: null };
        public string NotePath => Path.GetRelativePath(Target.VaultPath, Target.SourceFilePath);
    }

    private void TrackPublication(Action update)
    {
        try
        {
            update();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PublishingException
                                         or NotSupportedException or ArgumentException)
        {
            // The note's commit is independent of the local receipt. An unverified binding
            // will require review before a later publication can replace its contents.
            _activityLog.TryWriteOperationFailure("Update publication identity", exception);
        }
    }

    public async Task<string?> PublishSelectedNoteAsync()
        => await CreatePublicationReviewAsync() is { } review
            ? await PublishReviewedNoteAsync(review)
            : null;

    public async Task<PublicationReview?> CreatePublicationReviewAsync()
    {
        if (_publisher is not { } publisher)
        {
            return null;
        }
        var note = SelectedNote;
        if (note is null || !CanPublishSelectedNote || CreateSelectedNoteOperationTarget() is not { } target)
        {
            ShareStatusText =
                "Select a Markdown note from the current folder before publishing.";
            return null;
        }

        try
        {
            var markdown = note.PlainTextContent;
            var (publication, hasMarker) = publisher.GetPublication(target.SourceFilePath, markdown);
            IReadOnlyList<ReviewedAttachment> reviewedAttachments =
                publication is { Id: not null, ETag: null } ? [] :
                    await Task.Run(() => publisher.ReviewAttachmentsAsync(
                        target.SourceFilePath, target.VaultPath, markdown, CancellationToken.None));
            if (!ReferenceEquals(_publisher, publisher))
            {
                return null;
            }
            if (!CanPublishSelectedNote || !MatchesPublicationTarget(target, markdown, SelectedNote))
            {
                ShareStatusText = "The note changed. Open Share again to review the current note.";
                SetStatus(ShareStatusText);
                return null;
            }

            var review = new PublicationReview(target, markdown, reviewedAttachments, publication, hasMarker);
            _publicationReview = review;
            _publicationOutcomeUnknown = false;
            SetConflictingVersion(publication is { RequiresConfirmation: true, Id: { } id, ETag: { } tag }
                ? new PublicationVersion(id, tag, publisher.NoteUri(id).AbsoluteUri) : null);
            OnPropertyChanged(nameof(CanRecoverPublication));
            OnPropertyChanged(nameof(CanRetirePublication));
            OnPropertyChanged(nameof(ShareDescription));
            OnPropertyChanged(nameof(ShareActionText));
            OnPropertyChanged(nameof(CurrentPublicVersionUrl));
            OnPropertyChanged(nameof(ShowExistingLink));
            PublishedPublicUrl = null;
            _publishAttachments.Clear();
            foreach (var reviewedAttachment in reviewedAttachments)
            {
                _publishAttachments.Add(reviewedAttachment.Attachment);
            }

            NotifyPublishAttachmentPreviewChanged();
            ShareStatusText = _publishAttachments.Any(attachment => attachment.IsRequired && !attachment.IsAvailable)
                ? "A referenced PDF needs attention. Review its listed correction before publishing."
                : string.Empty;
            return review;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or PublishingException)
        {
            if (!ReferenceEquals(_publisher, publisher))
            {
                return null;
            }
            ShareStatusText = $"Could not prepare sharing. {exception.Message}";
            SetStatus(ShareStatusText);
            return null;
        }
    }

    private bool MatchesPublicationTarget(NoteOperationTarget target, string markdown, NoteItem? note)
        => note is { IsContentLoaded: true }
           && target.VaultGeneration == _vaultGeneration
           && string.Equals(target.VaultPath, CurrentFolderPath, StringComparison.Ordinal)
           && string.Equals(target.SourceFilePath, note.SourceFilePath, StringComparison.Ordinal)
           && string.Equals(markdown, note.PlainTextContent, StringComparison.Ordinal);

    public Task<string?> PublishReviewedNoteAsync(PublicationReview review)
        => PublishReviewedNoteAsync(review, []);

    public Task<string?> PublishReviewedNoteAsync(PublicationReview review, IEnumerable<string> approvedSuggestions)
        => PublishReviewedNoteAsync(review, approvedSuggestions, omittedOptionalAttachments: null);

    public async Task<string?> PublishReviewedNoteAsync(
        PublicationReview review,
        IEnumerable<string> approvedSuggestions,
        IEnumerable<string>? omittedOptionalAttachments)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(approvedSuggestions);
        if (_publisher is not { } publisher || !ReferenceEquals(review, _publicationReview)
            || !CanSubmitPublication || HasPublishedPublicUrl)
        {
            return null;
        }

        var target = review.Target;
        var note = SelectedNote;
        if (note is null
            || !CanPublishSelectedNote
            || !MatchesPublicationTarget(target, review.Markdown, note))
        {
            ShareStatusText = "The note changed. Close Share and review the note again before publishing.";
            SetStatus(ShareStatusText);
            return null;
        }

        // Saving can refresh the note list and change its selection. Continue to use the reviewed target.
        if (!TrySaveNote(note, updateSearchIndex: true, allowConflictOverwrite: false))
        {
            ShareStatusText = StatusText;
            return null;
        }

        var missingPdfs = review.Attachments
            .Select(reviewed => reviewed.Attachment)
            .Where(attachment => attachment.IsRequired && !attachment.IsAvailable)
            // Surface the resolver's correction rather than calling an ambiguous or external target merely missing.
            .Select(attachment => $"{attachment.FileName} — {attachment.Issue}")
            .ToArray();
        if (missingPdfs.Length > 0)
        {
            ShareStatusText =
                "Cannot publish because these PDFs could not be included: "
                + string.Join(", ", missingPdfs);
            SetStatus(ShareStatusText);
            return null;
        }

        CancelPublishing();
        var publishingCancellation = new CancellationTokenSource();
        _publishCancellation = publishingCancellation;
        var cancellationToken = publishingCancellation.Token;

        IsPublishing = true;
        ShareStatusText = review.IsReconnect ? "Verifying the existing link…" : $"Publishing {note.FileName}…";
        try
        {
            var publicUrl = await publisher.PublishReviewedAsync(
                target.SourceFilePath,
                target.VaultPath,
                review.Markdown,
                review.Attachments,
                approvedSuggestions.ToHashSet(StringComparer.Ordinal),
                cancellationToken,
                omittedOptionalAttachments?.ToHashSet(StringComparer.Ordinal),
                review.Publication,
                _conflictingVersion);
            if (!ReferenceEquals(review, _publicationReview))
            {
                return null;
            }
            SetConflictingVersion(null);
            PublishedPublicUrl = publicUrl;
            ShareStatusText = review.IsReconnect ? "Verified. Copying public link…" : "Published. Copying public link…";
            SetStatus(review.IsReconnect ? $"Verified existing Infostacker link: {publicUrl}" : $"Published note to Infostacker: {publicUrl}");
            return publicUrl;
        }
        catch (Exception exception) when (!ReferenceEquals(review, _publicationReview)
                                          && exception is OperationCanceledException or PublishingException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            ShareStatusText = "Publishing cancelled.";
            return null;
        }
        catch (PublishingException exception)
        {
            if (exception.CurrentVersion is { } current)
            {
                SetConflictingVersion(current);
            }
            if (exception.PublicationRemoved)
            {
                _publicationOutcomeUnknown = true;
                OnPropertyChanged(nameof(CanSubmitPublication));
            }
            if (exception.OutcomeUnknown)
            {
                _publicationOutcomeUnknown = true;
                OnPropertyChanged(nameof(CanSubmitPublication));
            }

            // Preserve the wrapped transport or parsing cause while the dialog shows a friendly message.
            _activityLog.TryWriteOperationFailure("Publishing a public link", exception);
            ShareStatusText = exception.Message;
            SetStatus(exception.Message);
            return null;
        }
        finally
        {
            IsPublishing = false;
            if (ReferenceEquals(_publishCancellation, publishingCancellation))
            {
                _publishCancellation = null;
            }

            // The active operation owns disposal so a dialog cancel cannot dispose a token still being observed by HttpClient.
            publishingCancellation.Dispose();
        }
    }

    public async Task<string?> RetryOriginalPublicationAsync(PublicationReview review)
    {
        if (!ReferenceEquals(review, _publicationReview) || !CanRecoverPublication || _publisher is not { } publisher
            || !MatchesPublicationTarget(review.Target, review.Markdown, SelectedNote))
        {
            return null;
        }

        using var cancellation = new CancellationTokenSource();
        _publishCancellation = cancellation;
        IsPublishing = true;
        try
        {
            var url = await publisher.RetryOriginalAsync(review.Target.SourceFilePath, review.Target.VaultPath,
                review.Publication, cancellation.Token);
            if (!ReferenceEquals(_publicationReview, review))
            {
                return null;
            }

            PublishedPublicUrl = url;
            ShareStatusText = "Recovered the original link. Reopen Share to review any edits before updating it.";
            return url;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is PublishingException or IOException or UnauthorizedAccessException
                                         or OperationCanceledException or HttpRequestException)
        {
            _activityLog.TryWriteOperationFailure("Recover Infostacker publication", exception);
            ShareStatusText = exception.Message;
            return null;
        }
        finally
        {
            if (ReferenceEquals(_publishCancellation, cancellation))
            {
                _publishCancellation = null;
            }
            IsPublishing = false;
        }
    }

    public bool RetirePublication(PublicationReview review)
    {
        if (!ReferenceEquals(review, _publicationReview) || !CanRetirePublication || _publisher is not { } publisher
            || !MatchesPublicationTarget(review.Target, review.Markdown, SelectedNote))
        {
            return false;
        }

        try
        {
            publisher.RetireAssociation(review.Target.SourceFilePath, review.Publication);
            _publicationReview = null;
            ShareStatusText = "Reopen Share to create a new link.";
            SetStatus(ShareStatusText);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PublishingException)
        {
            ShareStatusText = exception.Message;
            return false;
        }
    }

    public void SavePublicLinkInNote(PublicationReview review)
    {
        if (!ReferenceEquals(review, _publicationReview) || !CanSavePublicLinkInNote
            || SelectedNote is not { } note || !MatchesPublicationTarget(review.Target, review.Markdown, note)
            || PublishedPublicUrl is not { } url || _publisher is not { } publisher)
        {
            ShareStatusText = "The note changed. Reopen Share before saving the link in it.";
            return;
        }

        // Opt in only. A vault may be checked into a repository shared with others.
        note.PlainTextContent = publisher.AddLinkMarker(review.Markdown, url);
        if (!TrySaveNote(note, updateSearchIndex: true, allowConflictOverwrite: false))
        {
            ShareStatusText = StatusText;
            return;
        }

        review.HasMarker = true;
        OnPropertyChanged(nameof(CanSavePublicLinkInNote));
        ShareStatusText = "Saved the private link marker. Sync this note to use the same link on other devices.";
    }

    public async Task CopyPublishedPublicLinkAsync(
        PublicationReview review,
        Func<string, Task>? copyToClipboard)
    {
        if (!ReferenceEquals(review, _publicationReview) || PublishedPublicUrl is not { } publicUrl)
        {
            return;
        }

        if (copyToClipboard is null)
        {
            ReportClipboardFailure("The system clipboard is unavailable.");
            return;
        }

        try
        {
            await copyToClipboard(publicUrl);
            if (ReferenceEquals(review, _publicationReview))
            {
                ShareStatusText = "Public link copied to the clipboard.";
            }
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(review, _publicationReview))
            {
                ReportClipboardFailure(exception.Message, exception);
            }
        }
    }

    private void ReportClipboardFailure(string message, Exception? exception = null)
    {
        // Clipboard failures occur after publishing, so record them separately from upload failures.
        _activityLog.TryWriteOperationFailure(
            "Copying a public link to the clipboard",
            exception ?? new InvalidOperationException(message));
        ShareStatusText =
            $"The note was published, but the public link could not be copied: {message}";
    }

    /// <summary>
    /// Records an unexpected desktop publishing failure so an async UI event
    /// handler can keep the editor usable instead of forwarding it to the dispatcher.
    /// </summary>
    public void ReportUnexpectedPublishingFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // Preserve diagnostic detail in the activity log while keeping the status safe and actionable for the user.
        _activityLog.TryWriteOperationFailure("Publishing a public link", exception);
        ShareStatusText = "Publishing failed unexpectedly. Your note remains available for editing.";
        SetStatus("Publishing failed unexpectedly; the note remains available for editing.");
    }

    private static string CreateEmptyMarkdownFile(string folderPath)
        => NumberedFileName.Claim(folderPath, "Untitled note.md", candidatePath =>
        {
            using var stream = new FileStream(candidatePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        });

    public bool TryRenameNote(NoteItem note, string requestedFileName)
    {
        ArgumentNullException.ThrowIfNull(note);
        var target = new NoteOperationTarget(note.SourceFilePath, CurrentFolderPath)
        {
            ReviewedHash = note.FileRevision?.Hash,
            ReviewedLineage = note.RevisionLineage
        };
        return TryRenameNoteTarget(target, requestedFileName);
    }

    public bool TryRenameNoteTarget(NoteOperationTarget target, string requestedFileName)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!TryResolveCurrentNoteTarget(target, "Rename", out var note))
        {
            return false;
        }

        if (!CanDeleteNote(note))
        {
            SetStatus("Select a Markdown note from the current folder before renaming");
            return false;
        }

        string fileName;
        try
        {
            fileName = NormalizeMarkdownFileName(requestedFileName);
        }
        catch (ArgumentException exception)
        {
            SetStatus($"Could not rename note: {exception.Message}");
            return false;
        }

        var sourcePath = Path.GetFullPath(note.SourceFilePath);
        var sourceFolder = Path.GetDirectoryName(sourcePath);
        if (sourceFolder is null)
        {
            SetStatus("Could not rename note: the note folder could not be resolved");
            return false;
        }

        if (Path.GetFileName(sourcePath).Equals(fileName, StringComparison.Ordinal))
        {
            return true;
        }

        if (!TrySaveNote(note, updateSearchIndex: false, allowConflictOverwrite: false))
        {
            return false;
        }

        try
        {
            VerifyVaultFilePath(CurrentFolderPath, sourcePath);
            var destinationPath = Path.Combine(sourceFolder, fileName);
            var caseOnly = FileSystemPathIdentity.AreSameFilePath(sourcePath, destinationPath);
            var reviewedHash = note.FileRevision?.Hash ?? AtomicNoteFile.ReadDeletionRevision(sourcePath);
            destinationPath = AtomicNoteFile.RenameIfUnchanged(sourcePath, reviewedHash, () =>
            {
                if (caseOnly)
                {
                    // The destination is another spelling of the source on this filesystem.
                    File.Move(sourcePath, destinationPath);
                    return destinationPath;
                }

                return NumberedFileName.Claim(sourceFolder, fileName,
                    candidate => AtomicNoteFile.MoveWithoutReplacement(sourcePath, candidate));
            });
            _vaultContentsVersion++;
            if (note.FileRevision is { } renamedRevision)
            {
                TrackPublication(() => _publisher?.RecordRename(sourcePath, destinationPath, renamedRevision));
            }

            note.UpdateFileIdentity(
                Path.GetFileName(destinationPath),
                destinationPath);
            RefreshEmbeddedMediaReferences(note);
            RefreshNoteFilter();
            SetStatus($"Renamed note to {note.FileName}");
            StartBackgroundIndex(CurrentFolderPath);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            if (_searchIndexNeedsUpdate)
            {
                StartBackgroundIndex(CurrentFolderPath);
            }

            SetStatus($"Could not rename {note.FileName}: {exception.Message}");
            return false;
        }
    }

    private static string NormalizeMarkdownFileName(string requestedFileName)
    {
        var fileName = requestedFileName?.Trim() ?? string.Empty;
        if (fileName.Length == 0)
        {
            throw new ArgumentException("Enter a file name.");
        }

        if (!Path.GetFileName(fileName).Equals(fileName, StringComparison.Ordinal)
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || fileName is "." or ".."
            || fileName.EndsWith(' ')
            || fileName.EndsWith('.'))
        {
            throw new ArgumentException("Enter a valid file name without a folder path.");
        }

        var extension = Path.GetExtension(fileName);
        if (extension.Length == 0)
        {
            return $"{fileName}.md";
        }

        if (!extension.Equals(".md", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Markdown note names must end in .md.");
        }

        return fileName;
    }

    public bool TrySaveSelectedNote(bool updateSearchIndex = true)
        => TrySaveSelectedNote(updateSearchIndex, allowConflictOverwrite: false);

    // Closing pauses imports before saving. Defer the index until the window
    // resumes if the close is cancelled, so shutdown does not reopen SQLite.
    public bool TrySaveVaultDrafts() => TrySaveVaultDrafts(deferIndex: _pdfImportsPaused);

    private bool TrySaveVaultDrafts(bool deferIndex)
    {
        try
        {
            return SaveAllDrafts();
        }
        finally
        {
            if (_searchIndexNeedsUpdate && !deferIndex && !_isDisposed && IsFolderMode)
            {
                StartBackgroundIndex(CurrentFolderPath);
            }
        }
    }

    private bool SaveAllDrafts()
    {
        if (_deletingNotes.Any(note => note.IsDirty))
        {
            SetStatus("Wait for the pending note deletion to finish, then try again.");
            return false;
        }

        if (!TrySaveSelectedNote(updateSearchIndex: false))
        {
            return false;
        }

        // A failed deletion can leave a draft in the list after the user has selected another note.
        foreach (var note in _allNotes.Where(note => note.IsDirty).ToArray())
        {
            if (!TrySaveNote(note, updateSearchIndex: false, allowConflictOverwrite: false))
            {
                SelectedNote = note;
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Reloads the externally changed file only after the user chooses this
    /// resolution; normal refreshes must continue preserving the draft.
    /// </summary>
    public bool TryReloadSelectedNoteAfterSaveConflict()
    {
        var note = SelectedNote;
        var conflict = PendingSaveConflict;
        if (note is null
            || conflict is null
            || !string.Equals(conflict.SourceFilePath, note.SourceFilePath, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            VerifyVaultFilePath(CurrentFolderPath, note.SourceFilePath, allowMissingFile: true);
            var revision = MarkdownFileRevision.Read(note.SourceFilePath);
            UpdateNoteMetadataFromDisk(note);
            note.LoadMarkdownRevision(revision);
            DiscardDraftCheckpoint(note, CurrentFolderPath);
            _markdownSaveVersion++;
            _notesSavedDuringRefresh?.Add(note);
            ClearSaveConflict(note);
            RefreshSavedNoteMetadata(note);
            FinishAttachmentImports(note, revision.Content);
            SetStatus($"Reloaded the external revision of {note.FileName}");
            StartBackgroundIndex(CurrentFolderPath);
            return true;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            SetStatus($"Could not reload {note.FileName}; the local draft is still preserved: {exception.Message}");
            return false;
        }
    }

    public bool TryAcceptExternalDeletion(NoteSaveConflict? confirmedConflict)
    {
        if (SelectedNote is not { } note
            || confirmedConflict?.Kind != NoteSaveConflictKind.ExternalDeletion
            || !ReferenceEquals(confirmedConflict, PendingSaveConflict)
            || !CanDeleteNote(note))
        {
            return false;
        }

        try
        {
            // An inaccessible file must not be mistaken for a missing file.
            _ = File.GetAttributes(note.SourceFilePath);
            VerifyVaultFilePath(CurrentFolderPath, note.SourceFilePath);
            SetSaveConflict(note, NoteSaveConflictKind.ExternalModification, MarkdownFileRevision.Read(note.SourceFilePath));
            return false;
        }
        catch (InvalidMarkdownEncodingException)
        {
            SetSaveConflict(note, NoteSaveConflictKind.ExternalModification, externalRevision: null);
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            note.MarkSaved();
            RemoveDeletedNoteFromCurrentVault(new NoteDeletionOperation(note, CurrentFolderPath));
            SetStatus($"Accepted deletion of {note.FileName}");
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            SetStatus($"Could not confirm the deletion of {note.FileName}; your draft is preserved: {exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// Saves the draft after the user has merged the external text into it;
    /// the external revision is checked again before it can be replaced.
    /// </summary>
    public bool TrySaveMergedConflictDraft(bool updateSearchIndex = true)
        => TrySaveSelectedNote(updateSearchIndex, allowConflictOverwrite: true);

    /// <summary>
    /// Performs the deliberate overwrite choice after revalidating the exact
    /// revision that originally caused the conflict.
    /// </summary>
    public bool TryOverwriteSelectedNoteAfterSaveConflict(bool updateSearchIndex = true)
        => TrySaveSelectedNote(updateSearchIndex, allowConflictOverwrite: true);

    public bool TryOverwriteSelectedNoteAfterSaveConflict(NoteSaveConflict? confirmedConflict)
        => confirmedConflict is not null
           && ReferenceEquals(confirmedConflict, PendingSaveConflict)
           && TryOverwriteSelectedNoteAfterSaveConflict();

    public bool TryPrepareSaveConflictWrite()
    {
        if (!CanResolveSaveConflictByWriting || SelectedNote is not { } note)
        {
            return false;
        }

        if (CanAcceptExternalDeletion)
        {
            OnPropertyChanged(nameof(ExternalDeletionGuidance));
            return CheckOriginalFolderForRecreate(note);
        }

        return true;
    }

    private bool TrySaveSelectedNote(
        bool updateSearchIndex,
        bool allowConflictOverwrite)
    {
        var note = SelectedNote;
        return TrySaveNote(note, updateSearchIndex, allowConflictOverwrite);
    }

    /// <summary>
    /// Saves a resolved operation target without consulting SelectedNote, which
    /// prevents a dialog result from persisting changes into a later selection.
    /// </summary>
    private bool TrySaveNote(
        NoteItem? note,
        bool updateSearchIndex,
        bool allowConflictOverwrite)
    {
        if (IsNoteDeleting(note))
        {
            // An authorized deletion owns this dirty draft until it either succeeds or fails.
            return true;
        }

        if (note is not { IsMarkdownFile: true } || (!note.IsDirty && !allowConflictOverwrite))
        {
            return true;
        }

        if (!note.IsContentLoaded)
        {
            // Guard programmatic callers as well as the disabled editor controls.
            SetStatus($"{note.FileName} must be read successfully before it can be saved.");
            return false;
        }

        if (!IsMarkdownPathInCurrentFolder(note.SourceFilePath))
        {
            SetStatus("The current note cannot be saved outside the selected folder");
            return false;
        }

        var conflict = _saveConflicts.GetValueOrDefault(note);
        if (conflict is not null && !allowConflictOverwrite)
        {
            SetStatus($"Save conflict for {note.FileName} is unresolved; your draft is preserved.");
            return false;
        }

        if (allowConflictOverwrite && conflict is null)
        {
            SetStatus($"No save conflict is available to resolve for {note.FileName}.");
            return false;
        }

        var writeCompleted = false;
        try
        {
            if (conflict?.Kind == NoteSaveConflictKind.ExternalDeletion && !CheckOriginalFolderForRecreate(note))
            {
                return false;
            }

            VerifyVaultFilePath(CurrentFolderPath, note.SourceFilePath, allowMissingFile: true);
            var previous = note.FileRevision;
            string? identity = null;
            if (conflict is null && previous is not null)
            {
                TrackPublication(() => identity = _publisher?.GetSaveIdentity(note.SourceFilePath));
            }

            MarkdownFileRevision savedRevision;
            if (conflict?.Kind == NoteSaveConflictKind.ExternalDeletion)
            {
                // A deleted file is recreated only after an explicit choice and only if it remains absent.
                savedRevision = AtomicNoteFile.CreateIfMissing(
                    note.SourceFilePath, note.PlainTextContent, note.FileRevision?.Encoding ?? MarkdownFileRevision.Utf8);
            }
            else
            {
                var expectedRevision = conflict is null ? note.FileRevision : conflict.ExternalRevision;
                if (expectedRevision is null)
                {
                    if (conflict is null)
                    {
                        SetSaveConflict(note, NoteSaveConflictKind.BaselineUnavailable, externalRevision: null);
                    }
                    else
                    {
                        SetStatus($"Reload a readable disk revision of {note.FileName} before saving. Your draft is preserved.");
                    }

                    return false;
                }

                savedRevision = AtomicNoteFile.Replace(note.SourceFilePath, note.PlainTextContent, expectedRevision);
            }

            writeCompleted = true;
            _searchIndexNeedsUpdate = true;
            _markdownSaveVersion++;
            _notesSavedDuringRefresh?.Add(note);
            note.FileRevision = savedRevision;
            if (conflict is null && previous is not null && identity is not null)
            {
                TrackPublication(() => _publisher?.RecordSave(note.SourceFilePath, previous, savedRevision, identity));
            }

            UpdateNoteMetadataFromDisk(note);
            note.MarkSaved();
            // A deletion while publishing the clean state must not strand the draft as a clean note.
            _ = File.GetAttributes(note.SourceFilePath);
            DiscardDraftCheckpoint(note, CurrentFolderPath);
            ClearSaveConflict(note);
            RefreshSavedNoteMetadata(note);
            FinishAttachmentImports(note, note.PlainTextContent);
            SetStatus($"Saved {note.FileName}");
            if (updateSearchIndex)
            {
                StartBackgroundIndex(CurrentFolderPath);
            }

            return true;
        }
        catch (NoteSaveConflictException exception)
        {
            SetSaveConflict(note, exception.Kind, exception.ExternalRevision, exception.RecoveryPath);
            return false;
        }
        catch (NoteSaveRecoveryException exception)
        {
            SetStatus($"Could not complete the save of {note.FileName}. {exception.Message}");
            return false;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException
                || exception is IOException && IsMissingEntry(note.SourceFilePath))
        {
            // A file disappearing between selection and save is a conflict, never an implicit recreate.
            if (writeCompleted)
            {
                note.KeepDraft();
            }

            SetSaveConflict(note, NoteSaveConflictKind.ExternalDeletion, externalRevision: null);
            return false;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or System.Text.EncoderFallbackException)
        {
            SetStatus(
                $"Could not save {note.FileName}; the current note remains open: {exception.Message}");
            return false;
        }
    }

    private static bool IsMissingEntry(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return exception is FileNotFoundException or DirectoryNotFoundException;
        }
    }

    private bool CheckOriginalFolderForRecreate(NoteItem note)
    {
        if (GetUnavailableOriginalFolder(note) is not { } parent)
        {
            return true;
        }

        SetStatus($"Restore the original note folder '{parent}' before recreating {note.FileName}. Your draft is preserved.");
        return false;
    }

    private string? GetUnavailableOriginalFolder(NoteItem note)
    {
        var parent = Path.GetDirectoryName(note.SourceFilePath);
        return parent is not null && (!Directory.Exists(parent)
            || (!FileSystemPathIdentity.AreSameDirectoryPath(parent, CurrentFolderPath)
                && !VaultFilePath.IsUnlinkedDescendant(CurrentFolderPath, parent)))
            ? parent
            : null;
    }

    /// <summary>
    /// Captures the competing revision for an explicit user decision instead
    /// of changing the editor text or marking its unsaved draft as saved.
    /// </summary>
    private void SetSaveConflict(
        NoteItem note,
        NoteSaveConflictKind kind,
        MarkdownFileRevision? externalRevision,
        string? recoveryPath = null)
    {
        _saveConflicts[note] = new NoteSaveConflict(
            kind,
            note.SourceFilePath,
            note.FileName,
            note.PlainTextContent,
            note.FileRevision?.Content,
            externalRevision?.Content)
        {
            ExternalRevision = externalRevision
        };
        if (ReferenceEquals(note, SelectedNote))
        {
            NotifySelectedSaveConflictChanged();
        }

        var resolution = kind switch
        {
            NoteSaveConflictKind.ExternalDeletion when GetUnavailableOriginalFolder(note) is { } parent
                => $"Restore the original note folder '{parent}' to recreate the note from your draft.",
            NoteSaveConflictKind.ExternalDeletion => "The file was deleted outside NoteManager. Accept the deletion, restore it, or recreate it with your draft.",
            _ when externalRevision is null => "A readable disk revision is unavailable. Restore a readable file to reload it.",
            _ => "Reload the disk revision, merge it into the draft, or explicitly overwrite it."
        };
        var recovery = recoveryPath is null ? string.Empty : $" A competing revision is also available at '{recoveryPath}'.";
        SetStatus($"Save conflict for {note.FileName}. Your draft and the external revision are preserved. {resolution}{recovery}");
    }

    private static void UpdateNoteMetadataFromDisk(NoteItem note)
    {
        var savedFile = new FileInfo(note.SourceFilePath);
        note.UpdateFileMetadata(
            MarkdownFolderService.FormatFileSize(savedFile.Length),
            savedFile.Length,
            savedFile.LastWriteTime.ToString("dd.MM.yyyy HH:mm"),
            savedFile.LastWriteTimeUtc);
    }

    /// <summary>
    /// Synchronizes the in-memory note and tag navigation with content that
    /// has already been persisted, so editor, dialog, and conflict-resolution
    /// saves expose identical tag state without a folder reload.
    /// </summary>
    private void RefreshSavedNoteMetadata(NoteItem note)
    {
        // Parse the persisted editor text only after the write succeeds so failed saves retain their prior navigation state.
        note.ReplaceTags(MarkdownMetadataParser.ParseTags(note.PlainTextContent));
        RefreshEmbeddedMediaReferences(note);
        RefreshTagsAndFilteredNotes();
    }

    private void RefreshTagsAndFilteredNotes()
    {
        var selectedFilterKey = SelectedNavigationItem?.FilterKey ?? AllNotesFilterKey;
        RebuildTagNavigation();

        var restoredNavigation = NavigationItems.FirstOrDefault(item =>
            item.FilterKey.Equals(selectedFilterKey, StringComparison.OrdinalIgnoreCase))
            ?? NavigationItems.FirstOrDefault(item => item.FilterKey == AllNotesFilterKey);
        // The previous filter can disappear when the accepted Markdown no longer contains its tag.
        SetSelectedNavigationItemAfterRefresh(restoredNavigation);
        RefreshNoteFilter();
    }

    private bool IsMarkdownPathInCurrentFolder(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)
            || string.IsNullOrWhiteSpace(CurrentFolderPath)
            || !Path.GetExtension(filePath).Equals(".md", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var relativePath = Path.GetRelativePath(
            Path.GetFullPath(CurrentFolderPath),
            Path.GetFullPath(filePath));
        return !Path.IsPathRooted(relativePath)
               && !relativePath.Equals("..", StringComparison.Ordinal)
               && !relativePath.StartsWith(
                   $"..{Path.DirectorySeparatorChar}",
                   StringComparison.Ordinal);
    }

    private static void VerifyVaultFilePath(string vaultPath, string filePath, bool allowMissingFile = false)
    {
        if (!VaultFilePath.IsUnlinkedDescendant(vaultPath, filePath, allowMissingFile))
        {
            throw new IOException("The file path must be accessible inside the vault without following a linked entry.");
        }
    }

    // Reference identity keeps suppression scoped to the exact NoteItem captured by deletion authorization.
    private bool IsNoteDeleting(NoteItem? note)
        => note is not null && _deletingNotes.Contains(note);

    private void RefreshFileCommandState()
    {
        OnPropertyChanged(nameof(CanCreateNote));
        OnPropertyChanged(nameof(CanDeleteSelectedNote));
        OnPropertyChanged(nameof(CanEditSelectedNote));
        OnPropertyChanged(nameof(CanPublishSelectedNote));
        OnPropertyChanged(nameof(CanSubmitPublication));
        OnPropertyChanged(nameof(CanAssignTags));
        OnPropertyChanged(nameof(CanRetryLoadSelectedNote));
        RetryLoadSelectedNoteCommand.RaiseCanExecuteChanged();
        NewNoteCommand.RaiseCanExecuteChanged();
    }

    private void ToggleSharePanel()
    {
        IsSharePanelOpen = !IsSharePanelOpen;
        if (IsSharePanelOpen && !CanPublishSelectedNote)
        {
            ShareStatusText =
                "Select a Markdown note from the current folder before publishing.";
        }
    }

    public void CancelPublishing()
    {
        // Dialog close and the explicit Cancel action both interrupt the active request without waiting for its response body.
        _publishCancellation?.Cancel();
    }

    private void ChangeView(string status)
    {
        if (TrySaveSelectedNote())
        {
            SetStatus(status);
        }
    }

    private void ClearTagFilter()
    {
        SelectedNavigationItem = IsFolderMode
            ? NavigationItems.FirstOrDefault(item => item.FilterKey == AllNotesFilterKey)
            : null;
    }

    private void RebuildTagNavigation()
    {
        var tags = _allNotes
            .SelectMany(note => note.Tags.Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new NavigationItem
            {
                Label = group.Key,
                Count = $"({group.Count():N0})",
                FilterKey = group.Key
            })
            .ToArray();

        NavigationItems.Clear();
        if (IsFolderMode)
        {
            NavigationItems.Add(new NavigationItem
            {
                Label = "All notes",
                Count = $"({_allNotes.Count:N0})",
                FilterKey = AllNotesFilterKey
            });
            NavigationItems.Add(new NavigationItem
            {
                Label = "Untagged",
                Count = $"({_allNotes.Count(note => note.Tags.Length == 0):N0})",
                FilterKey = UntaggedFilterKey
            });
        }

        foreach (var tag in tags)
        {
            NavigationItems.Add(tag);
        }
    }

    public async Task LoadMarkdownFolderAsync(
        string folderPath,
        string? selectedFilePath = null)
        => await TryLoadMarkdownFolderAsync(folderPath, selectedFilePath);

    public async Task<bool> TryLoadMarkdownFolderAsync(
        string folderPath,
        string? selectedFilePath = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // A later open supersedes every earlier request, even when the later request cannot begin.
        var loadGeneration = ++_folderLoadGeneration;

        try
        {
            if (!TrySaveVaultDrafts(deferIndex: true))
            {
                return false;
            }

            CancelPublishing();
            IsLoadingFolder = true;
            SetStatus($"Loading Markdown notes from {folderPath}…");
            var nextFolderPath = Path.GetFullPath(folderPath);
            var vaultChanged = !IsFolderMode
                || !FileSystemPathIdentity.AreSameDirectoryPath(CurrentFolderPath, nextFolderPath);
            if (!vaultChanged)
            {
                nextFolderPath = CurrentFolderPath;
            }

            MarkdownFolderLoadResult result;
            IReadOnlyList<DraftRecoveryStore.StoredDraft> recoverableDrafts;
            long scanVersion;
            long saveVersion;
            do
            {
                scanVersion = _vaultContentsVersion;
                saveVersion = _markdownSaveVersion;
                (result, recoverableDrafts) = await Task.Run(
                        () => (_loadMarkdownFolder(nextFolderPath), ReadDraftCheckpoints(nextFolderPath)), cancellationToken)
                    .WaitAsync(cancellationToken);

                if (loadGeneration != _folderLoadGeneration)
                {
                    return false;
                }

                // An edit can reach the model while the disk scan is running.
                if (!TrySaveVaultDrafts(deferIndex: true))
                {
                    return false;
                }
            }
            while (!vaultChanged && (scanVersion != _vaultContentsVersion || saveVersion != _markdownSaveVersion));

            cancellationToken.ThrowIfCancellationRequested();
            _refreshGeneration++;

            IReadOnlyList<NoteItem> notes = vaultChanged
                ? result.Notes.Concat(result.UnavailableNotes).ToArray()
                : MergeNoteSnapshot(result, _allNotes.Where(IsNoteDeleting), retainUnreadable: false);
            SearchText = string.Empty;
            SelectedNavigationItem = null;
            SelectedNote = null;
            _mediaIndex = result.MediaIndex;
            _unreadableNotes = result.FailedFilePaths.ToHashSet(StringComparer.Ordinal);
            var mostRecentDraft = LoadDraftCheckpoints(recoverableDrafts);
            _allNotes.ReplaceRange(AddMissingRecoveryNotes(notes));
            PruneRetiredSaveConflicts();

            CurrentFolderPath = nextFolderPath;
            IsFolderMode = true;
            if (vaultChanged)
            {
                // Only a completed transition to another vault invalidates its asynchronous work.
                Interlocked.Increment(ref _vaultGeneration);
                _saveConflicts.Clear();
            }
            ApplySortType(NoteSortPreferenceService.Load(CurrentFolderPath, out var sortPreferenceError));
            var sortPreferenceWarning = sortPreferenceError is null
                ? string.Empty
                : $" (sort preference could not be read: {sortPreferenceError})";

            RebuildTagNavigation();
            SetSelectedNavigationItemAfterRefresh(NavigationItems.FirstOrDefault(item => item.FilterKey == AllNotesFilterKey));
            _restoringFolderSelection = true;
            try
            {
                RefreshNoteFilter(ensureSelection: false);
                SelectedNote = (selectedFilePath is null ? null : FindNoteForOpen(selectedFilePath))
                    ?? (mostRecentDraft is null ? null : FindNoteForOpen(mostRecentDraft))
                    ?? NotesView.FirstOrDefault();
            }
            finally
            {
                _restoringFolderSelection = false;
            }

            if (SelectedNote is { } noteToRestore)
            {
                RestoreDraftCheckpoint(noteToRestore);
            }

            var skippedText = result.FailedFileCount > 0
                ? $" ({result.FailedFileCount:N0} unreadable file(s) skipped)"
                : string.Empty;
            var restoredDraft = SelectedNote is { } selected && _restoredDraftCheckpoints.ContainsKey(selected);
            if (!restoredDraft)
            {
                SetStatus(
                    $"Loaded {result.Notes.Count:N0} Markdown note(s) from {CurrentFolderPath}{skippedText}{sortPreferenceWarning}");
            }

            StartBackgroundIndex(CurrentFolderPath);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // An obsolete request must not replace the current folder's status with its own error.
            if (loadGeneration == _folderLoadGeneration)
            {
                SetStatus($"Could not open folder: {exception.Message}");
            }
            return false;
        }
        finally
        {
            // Only the active request may re-enable the editor after all older requests have settled.
            if (loadGeneration == _folderLoadGeneration)
            {
                IsLoadingFolder = false;
                if (_searchIndexNeedsUpdate && IsFolderMode)
                {
                    // A rejected transition can still have saved drafts in the active vault.
                    StartBackgroundIndex(CurrentFolderPath);
                }
            }
        }
    }

    /// <summary>
    /// Reloads documents created outside the editor without replacing the current draft.
    /// </summary>
    public async Task RefreshMarkdownFolderAsync(
        CancellationToken cancellationToken = default)
    {
        if (!IsFolderMode || string.IsNullOrWhiteSpace(CurrentFolderPath))
        {
            return;
        }

        var folderPath = CurrentFolderPath;
        var vaultGeneration = _vaultGeneration;
        var refreshGeneration = ++_refreshGeneration;
        var notesSavedDuringRefresh = new HashSet<NoteItem>();
        _notesSavedDuringRefresh = notesSavedDuringRefresh;

        bool IsCurrentRefresh()
            => refreshGeneration == _refreshGeneration && IsCurrentVault(folderPath, vaultGeneration);

        try
        {
            MarkdownFolderLoadResult result;
            long scanVersion;
            do
            {
                scanVersion = _vaultContentsVersion;
                result = await Task.Run(() => _loadMarkdownFolder(folderPath), cancellationToken);
                if (result.FailedFileCount > 0 && IsCurrentRefresh())
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
                    if (IsCurrentRefresh())
                    {
                        scanVersion = _vaultContentsVersion;
                        result = await Task.Run(() => _loadMarkdownFolder(folderPath), cancellationToken);
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!IsCurrentRefresh())
                {
                    return;
                }
            }
            while (scanVersion != _vaultContentsVersion);

            // Capture live state only after the worker completes so navigation and typing during the await win.
            var selectedPath = SelectedNote?.SourceFilePath;
            var selectedFilterKey = SelectedNavigationItem?.FilterKey ?? AllNotesFilterKey;
            var preservedNotes = _allNotes
                .Where(note => note.IsDirty || IsNoteDeleting(note) || notesSavedDuringRefresh.Contains(note)
                    || _recoverableDrafts.ContainsKey(note.SourceFilePath));
            var refreshedNotes = MergeNoteSnapshot(result, preservedNotes, retainUnreadable: true);

            var activeReview = IsPublishing ? _publicationReview : null;
            _restoringPublicationSelection = activeReview is not null;
            try
            {
                _mediaIndex = result.MediaIndex;
                _unreadableNotes = result.FailedFilePaths.ToHashSet(StringComparer.Ordinal);
                _allNotes.ReplaceRange(refreshedNotes);
                PruneRetiredSaveConflicts();
                RebuildTagNavigation();

                var restoredNavigation = NavigationItems.FirstOrDefault(item =>
                    item.FilterKey.Equals(selectedFilterKey, StringComparison.OrdinalIgnoreCase))
                    ?? NavigationItems.FirstOrDefault(item => item.FilterKey == AllNotesFilterKey);
                SetSelectedNavigationItemAfterRefresh(restoredNavigation);

                var restoredSelection = selectedPath is null ? null : FindLoadedNote(selectedPath);
                if (restoredSelection is not null)
                {
                    if (ReferenceEquals(SelectedNote, restoredSelection))
                    {
                        QueueEmbeddedMediaRefresh(restoredSelection, immediate: true);
                    }

                    SelectedNote = restoredSelection;
                }

                RefreshNoteFilter();
            }
            finally
            {
                _restoringPublicationSelection = false;
            }

            // Judge the upload by the refreshed note, after bindings finish applying the new rows.
            if (activeReview is not null && !MatchesPublicationTarget(activeReview.Target, activeReview.Markdown,
                    FindLoadedNote(activeReview.Target.SourceFilePath)))
            {
                CancelPublishing();
            }

            var skippedText = result.FailedFileCount == 0
                ? string.Empty
                : $" ({result.FailedFileCount:N0} unreadable file(s), retaining known notes)";
            SetStatus($"Refreshed {result.Notes.Count:N0} Markdown note(s) from {CurrentFolderPath}{skippedText}");
            StartBackgroundIndex(CurrentFolderPath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Folder changes and shutdown supersede a conversion-triggered refresh.
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            if (IsCurrentRefresh())
            {
                SetStatus($"Notes could not be refreshed: {exception.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(_notesSavedDuringRefresh, notesSavedDuringRefresh))
            {
                _notesSavedDuringRefresh = null;
            }
        }
    }

    private List<NoteItem> MergeNoteSnapshot(
        MarkdownFolderLoadResult result,
        IEnumerable<NoteItem> preservedNotes,
        bool retainUnreadable)
    {
        var preservedByPath = preservedNotes.ToDictionary(note => note.SourceFilePath, StringComparer.Ordinal);
        if (retainUnreadable)
        {
            var unreadablePaths = result.FailedFilePaths.ToHashSet(StringComparer.Ordinal);
            foreach (var previousNote in _allNotes.Where(note => unreadablePaths.Contains(note.SourceFilePath)))
            {
                preservedByPath.TryAdd(previousNote.SourceFilePath, previousNote);
            }
        }

        var merged = result.Notes.Concat(result.UnavailableNotes)
            .Select(note => preservedByPath.Remove(note.SourceFilePath, out var previousNote) ? previousNote : note)
            .ToList();
        merged.AddRange(preservedByPath.Values);
        return merged;
    }

    private void PruneRetiredSaveConflicts()
    {
        if (_saveConflicts.Count == 0)
        {
            return;
        }

        var currentNotes = _allNotes.ToHashSet();
        foreach (var note in _saveConflicts.Keys.Where(note => !currentNotes.Contains(note)).ToArray())
        {
            ClearSaveConflict(note);
        }
    }

    private void SetSelectedNavigationItemAfterRefresh(NavigationItem? value)
    {
        if (SetProperty(ref _selectedNavigationItem, value))
        {
            CenterHeading = value?.Label ?? "All notes";
        }
    }

    private void StartBackgroundIndex(string folderPath, bool forceRebuild = false)
    {
        _searchIndexNeedsUpdate = false;
        _indexIncomplete = false;
        _incrementalRetry = false;
        _indexCancellation?.Cancel();
        _indexCancellation?.Dispose();
        CancelQueuedSearch();

        _indexCancellation = new CancellationTokenSource();
        // Index work is independently versioned so save and rename restarts cannot invalidate vault work.
        var generation = ++_indexGeneration;
        var cancellationToken = _indexCancellation.Token;

        SetSearchIndexAvailable(false);
        if (IsSearchActive)
        {
            ClearActiveSearch(refreshNotes: true);
        }
        IsIndexing = true;
        SearchIndexStatus = "Indexing 0%";
        // Index progress has its own indicator. Never erase a later import result or recovery warning.
        var progress = new Progress<NoteSearchIndexProgress>(update =>
        {
            if (generation != _indexGeneration || cancellationToken.IsCancellationRequested || !IsIndexing)
            {
                return;
            }

            var percentage = update.TotalFiles == 0
                ? 100
                : (int)Math.Round(update.ProcessedFiles * 100d / update.TotalFiles);
            SearchIndexStatus = $"Indexing {Math.Clamp(percentage, 0, 100)}%";
        });

        _ = RunIndexUpdateAsync(folderPath, generation, progress, cancellationToken, forceRebuild);
    }

    private async Task RunIndexUpdateAsync(
        string folderPath,
        long generation,
        IProgress<NoteSearchIndexProgress> progress,
        CancellationToken cancellationToken,
        bool forceRebuild)
    {
        try
        {
            NoteSearchIndexResult result;
            var retryPaths = new HashSet<string>(_unreadableNotes, StringComparer.Ordinal);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    result = await Task.Run(
                        () => NoteSearchIndexService.UpdateIndex(folderPath, progress, cancellationToken, forceRebuild),
                        cancellationToken);
                }
                catch (Exception exception) when (IsTransientIndexFailure(exception))
                {
                    if (attempt >= 2)
                    {
                        throw;
                    }

                    await Task.Delay(150 * (attempt + 1), cancellationToken);
                    continue;
                }

                if (generation != _indexGeneration || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                retryPaths.UnionWith(result.RetryPaths);
                if (result.RetryPaths.Count == 0 || attempt >= 2)
                {
                    break;
                }

                await Task.Delay(150 * (attempt + 1), cancellationToken);
            }

            retryPaths.ExceptWith(result.RetryPaths);
            if (retryPaths.Count > 0 && _mediaIndex is { } media)
            {
                var recovered = await Task.Run(() => ReadRecoveredNotes(folderPath, retryPaths, media, cancellationToken),
                    cancellationToken);
                if (generation != _indexGeneration || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                foreach (var row in recovered)
                {
                    _unreadableNotes.Remove(row.SourceFilePath);
                    if (FindLoadedNote(row.SourceFilePath) is not { IsDirty: false } existing || IsNoteDeleting(existing))
                    {
                        continue;
                    }

                    if (ReferenceEquals(existing, SelectedNote))
                    {
                        if (!existing.IsContentLoaded)
                        {
                            TryLoadMarkdownContent(existing, out _);
                        }
                    }
                    else
                    {
                        _allNotes[_allNotes.IndexOf(existing)] = row;
                    }
                }

                if (recovered.Count > 0)
                {
                    RefreshTagsAndFilteredNotes();
                }
            }

            _indexIncomplete = result.FailedFiles > 0 || _unreadableNotes.Count > 0;
            SearchIndexStatus = _indexIncomplete
                ? $"Partial index · {Math.Max(result.FailedFiles, _unreadableNotes.Count):N0} unreadable"
                : "Full-text ready";
            SetSearchIndexAvailable(true);
            IsIndexing = false;
            QueueFullTextSearch(useDebounce: false, reportResult: false);
        }
        catch (OperationCanceledException)
        {
            // Switching folders and closing the window intentionally cancel indexing.
        }
        catch (Exception exception)
        {
            if (generation != _indexGeneration)
            {
                return;
            }

            _incrementalRetry = IsTransientIndexFailure(exception);
            SearchIndexStatus = "Index unavailable";
            ClearActiveSearch(refreshNotes: true);
            SetSearchIndexAvailable(false);
            IsIndexing = false;
            _activityLog.TryWriteOperationFailure("Update full-text index", exception);
        }
    }

    private static List<NoteItem> ReadRecoveredNotes(string folder, IEnumerable<string> paths,
        EmbeddedMediaVaultIndex media, CancellationToken token)
    {
        var recovered = new List<NoteItem>();
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                recovered.Add(MarkdownFolderService.CreateNote(folder, new FileInfo(path), media));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A second lock may have arrived after the index read. Keep the retryable row.
            }
        }

        return recovered;
    }

    private static bool IsTransientIndexFailure(Exception exception)
        => exception is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 or 14 }
            || exception is IOException io && NoteManager.Plugins.PluginFileLock.IsSharingContention(io);

    private void HandleSearchTextChanged()
    {
        CancelQueuedSearch();

        var parseResult = NoteSearchQueryParser.Parse(SearchText);
        if (!parseResult.IsValid)
        {
            SetStatus(
                $"Search expression error at character {parseResult.ErrorPosition + 1}: "
                + parseResult.Error);
            return;
        }

        if (parseResult.Query!.IsEmpty)
        {
            ClearActiveSearch(refreshNotes: true);
            return;
        }

        QueueFullTextSearch(useDebounce: true);
    }

    public void SubmitSearch()
    {
        QueueFullTextSearch(useDebounce: false);
    }

    private void QueueFullTextSearch(bool useDebounce, bool reportResult = true)
    {
        CancelQueuedSearch();

        var query = SearchText.Trim();
        var parseResult = NoteSearchQueryParser.Parse(query);
        if (!IsFolderMode
            || !IsSearchAvailable
            || string.IsNullOrWhiteSpace(CurrentFolderPath)
            || !parseResult.IsValid
            || parseResult.Query!.IsEmpty)
        {
            return;
        }

        _searchCancellation = new CancellationTokenSource();
        var cancellationToken = _searchCancellation.Token;
        var folderPath = CurrentFolderPath;
        // Searches are tied to the index snapshot rather than the vault-lifetime counter.
        var indexGeneration = _indexGeneration;
        var searchGeneration = ++_searchGeneration;
        _ = RunFullTextSearchAsync(
            folderPath,
            query,
            parseResult.Query,
            indexGeneration,
            searchGeneration,
            useDebounce,
            reportResult,
            cancellationToken);
    }

    private async Task RunFullTextSearchAsync(
        string folderPath,
        string queryText,
        ParsedNoteSearchQuery query,
        long indexGeneration,
        long searchGeneration,
        bool useDebounce,
        bool reportResult,
        CancellationToken cancellationToken)
    {
        var statusVersion = StatusVersion;
        try
        {
            if (useDebounce)
            {
                await Task.Delay(250);
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
            }

            IsSearching = true;
            Task<NoteSearchQueryResult> SearchAsync() => Task.Run(
                () => NoteSearchIndexService.Search(
                    folderPath,
                    query,
                    maxResults: int.MaxValue,
                    cancellationToken), cancellationToken);

            var result = await SearchAsync();
            if (result.IsTemporarilyUnavailable && indexGeneration == _indexGeneration
                && searchGeneration == _searchGeneration)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(150), cancellationToken);
                result = await SearchAsync();
            }

            if (cancellationToken.IsCancellationRequested
                || result.IsCanceled
                || indexGeneration != _indexGeneration
                || searchGeneration != _searchGeneration
                || !SearchText.Trim().Equals(
                    queryText,
                    StringComparison.Ordinal))
            {
                return;
            }

            if (result.IsTemporarilyUnavailable)
            {
                SetStatus($"Search is temporarily busy for \"{queryText}\". Previous results, if shown, are unchanged. Try again shortly.");
                return;
            }

            if (result.IsAvailable)
            {
                if (result.Error is not null)
                {
                    SetStatus($"Search expression error: {result.Error}");
                    return;
                }

                _fullTextHits = result.Hits.ToDictionary(
                    hit => hit.Path,
                    StringComparer.Ordinal);
                SetActiveSearchMode(result.Mode);
                RefreshNoteFilter();
                if (reportResult && StatusVersion == statusVersion)
                {
                    SetStatus(
                        $"{(result.Mode == NoteSearchMode.Strict ? "Strict search" : "Best match")} · "
                        + $"{NotesView.Count:N0} notes");
                }
                return;
            }

            // Never leave hits from an earlier expression visible as if they answered this failed query.
            ClearActiveSearch(refreshNotes: true);
            SearchIndexStatus = "Index unavailable — rebuild to retry";
            SetSearchIndexAvailable(false);
            SetStatus(
                $"Search unavailable for \"{queryText}\"; displayed notes are not search results. "
                + $"Rebuild the index to retry. {result.Error ?? "No diagnostic details were provided."}");
        }
        catch (OperationCanceledException)
        {
            // A later keystroke, folder switch, or shutdown superseded this query.
        }
        finally
        {
            if (searchGeneration == _searchGeneration)
            {
                IsSearching = false;
            }
        }
    }

    private void CancelQueuedSearch()
    {
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = null;
        _searchGeneration++;
        IsSearching = false;
    }

    private void RetrySearchIndex()
    {
        if (CanRetrySearchIndex)
        {
            // A partial scan or temporary lock does not require replacing the database.
            StartBackgroundIndex(CurrentFolderPath, forceRebuild: !_indexIncomplete && !_incrementalRetry);
        }
    }

    private void ClearActiveSearch(bool refreshNotes)
    {
        var wasActive = IsSearchActive;
        _fullTextHits = null;
        _activeSearchMode = null;
        if (wasActive)
        {
            NotifySearchStateChanged();
        }

        if (refreshNotes)
        {
            RefreshNoteFilter();
        }
    }

    private void SetActiveSearchMode(NoteSearchMode mode)
    {
        _activeSearchMode = mode;
        NotifySearchStateChanged();
    }

    private void NotifySearchStateChanged()
    {
        OnPropertyChanged(nameof(IsSearchActive));
        OnPropertyChanged(nameof(HasNoSearchResults));
        OnPropertyChanged(nameof(CanSortNotes));
        OnPropertyChanged(nameof(SortNotesToolTip));
        OnPropertyChanged(nameof(IsSortByTitle));
        OnPropertyChanged(nameof(IsSortByCreated));
        OnPropertyChanged(nameof(IsSortByUpdated));
        OnPropertyChanged(nameof(IsSortBySize));
        SortNotesCommand.RaiseCanExecuteChanged();
    }

    private void SetSearchIndexAvailable(bool value)
    {
        if (_isSearchIndexAvailable == value)
        {
            return;
        }

        _isSearchIndexAvailable = value;
        NotifySearchAvailabilityChanged();
    }

    private void NotifySearchAvailabilityChanged()
    {
        OnPropertyChanged(nameof(IsSearchAvailable));
        OnPropertyChanged(nameof(IsSearchInputEnabled));
        OnPropertyChanged(nameof(IsSearchShortcutVisible));
        OnPropertyChanged(nameof(SearchPlaceholderText));
        OnPropertyChanged(nameof(CanRetrySearchIndex));
        OnPropertyChanged(nameof(RetrySearchLabel));
        RetrySearchIndexCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        TrySaveSelectedNote(updateSearchIndex: false);
        FlushPendingDraftCheckpoints();
        _draftRecoveryStore.Dispose();
        // Prevent an already-running folder read from applying after this view model has been torn down.
        _folderLoadGeneration++;
        // Disposal ends both vault and index lifetimes so no late continuation can update this instance.
        Interlocked.Increment(ref _vaultGeneration);
        _indexGeneration++;
        _indexCancellation?.Cancel();
        _indexCancellation?.Dispose();
        _indexCancellation = null;
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        _searchCancellation = null;
        _mediaRefreshCancellation?.Cancel();
        _mediaRefreshCancellation?.Dispose();
        _mediaRefreshCancellation = null;
        DetachSelectedNote(SelectedNote);
        CancelPublishing();
    }

    private void Sync()
    {
        IsSynced = true;
        SetStatus($"All changes synced at {DateTime.Now:HH:mm}");
    }

    private void OpenAttachment()
    {
        if (SelectedNote is null)
        {
            return;
        }

        var path = string.IsNullOrWhiteSpace(SelectedNote.GeneratedFilePath)
            ? SampleDocumentService.EnsureDocument(SelectedNote)
            : SelectedNote.GeneratedFilePath;

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            SetStatus($"Opened {SelectedNote.FileName}");
        }
        catch (Exception exception)
        {
            SetStatus($"Could not open file: {exception.Message}");
        }
    }

    private void SetStatus(string message) => StatusText = message;

    private void NotifyPublishAttachmentPreviewChanged()
        => OnPropertyChanged(nameof(PublishAttachmentSummary));

    private void AttachSelectedNote(NoteItem? note)
    {
        if (note is null)
        {
            return;
        }

        note.PropertyChanged += SelectedNote_OnPropertyChanged;
        QueueEmbeddedMediaRefresh(note, immediate: true);
    }

    private void DetachSelectedNote(NoteItem? note)
    {
        if (note is not null)
        {
            note.PropertyChanged -= SelectedNote_OnPropertyChanged;
        }
    }

    private void SelectedNote_OnPropertyChanged(
        object? sender,
        PropertyChangedEventArgs e)
    {
        if (sender is NoteItem availabilityNote
            && ReferenceEquals(availabilityNote, SelectedNote)
            && e.PropertyName is nameof(NoteItem.IsContentLoaded)
                or nameof(NoteItem.IsContentUnavailable))
        {
            // A read retry changes every content-mutating command's availability in-place.
            OnPropertyChanged(nameof(CanEditSelectedNote));
            OnPropertyChanged(nameof(CanPublishSelectedNote));
            OnPropertyChanged(nameof(CanSubmitPublication));
            OnPropertyChanged(nameof(CanAssignTags));
            OnPropertyChanged(nameof(CanRetryLoadSelectedNote));
            RetryLoadSelectedNoteCommand.RaiseCanExecuteChanged();
        }

        if (e.PropertyName == nameof(NoteItem.PlainTextContent)
            && sender is NoteItem note
            && ReferenceEquals(note, SelectedNote))
        {
            QueueEmbeddedMediaRefresh(note);
            if (note.IsDirty)
            {
                QueueDraftCheckpoint(note);
            }
        }

        if (e.PropertyName == nameof(NoteItem.IsDirty) && sender is NoteItem { IsDirty: true } dirtyNote
            && ReferenceEquals(dirtyNote, SelectedNote))
        {
            QueueDraftCheckpoint(dirtyNote);
        }
    }

    /// <summary>
    /// Reads Markdown into the editor only on success; I/O diagnostics remain
    /// in the note's unavailable state so retry can safely read the real file.
    /// </summary>
    private bool TryLoadMarkdownContent(NoteItem note, out bool tagsChanged)
    {
        tagsChanged = false;
        try
        {
            VerifyVaultFilePath(CurrentFolderPath, note.SourceFilePath);
            var revision = _readMarkdownContent(note.SourceFilePath);
            UpdateNoteMetadataFromDisk(note);
            note.LoadMarkdownRevision(revision);
            var tags = MarkdownMetadataParser.ParseTags(revision.Content);
            tagsChanged = !note.Tags.SequenceEqual(tags, StringComparer.Ordinal);
            if (tagsChanged)
            {
                note.ReplaceTags(tags);
            }

            SetStatus($"Loaded {note.FileName}");
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            note.MarkContentUnavailable(
                $"The Markdown file could not be read.{Environment.NewLine}{exception.Message}");
            SetStatus($"Could not read {note.FileName}. Retry after access is restored.");
            return false;
        }
    }

    private void QueueEmbeddedMediaRefresh(NoteItem note, bool immediate = false)
    {
        _mediaRefreshCancellation?.Cancel();
        _mediaRefreshCancellation?.Dispose();
        _mediaRefreshCancellation = null;

        if (_mediaIndex is not { } index || !CanResolveEmbeddedMediaFor(note))
        {
            return;
        }

        _mediaRefreshCancellation = new CancellationTokenSource();
        var cancellationToken = _mediaRefreshCancellation.Token;
        // Media refreshes need only the vault identity; saving the note may restart indexing meanwhile.
        var generation = _vaultGeneration;
        _ = RefreshEmbeddedMediaReferencesAsync(note, index, note.PlainTextContent, note.SourceFilePath,
            generation, immediate, cancellationToken);
    }

    private async Task RefreshEmbeddedMediaReferencesAsync(
        NoteItem note,
        EmbeddedMediaVaultIndex index,
        string markdown,
        string sourcePath,
        long generation,
        bool immediate,
        CancellationToken cancellationToken)
    {
        try
        {
            if (!immediate)
            {
                await Task.Delay(180, cancellationToken);
            }

            var references = await Task.Run(() => index.ResolveAll(markdown, sourcePath), cancellationToken);
            if (cancellationToken.IsCancellationRequested
                || generation != _vaultGeneration
                || !ReferenceEquals(note, SelectedNote)
                || !ReferenceEquals(index, _mediaIndex)
                || !string.Equals(note.SourceFilePath, sourcePath, StringComparison.Ordinal)
                || !string.Equals(note.PlainTextContent, markdown, StringComparison.Ordinal))
            {
                return;
            }

            note.ReplaceEmbeddedMediaReferences(references);
        }
        catch (OperationCanceledException)
        {
            // A newer edit, folder switch, or shutdown superseded this refresh.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _activityLog.TryWriteOperationFailure("Refresh note attachments", exception);
        }
    }

    private void RefreshEmbeddedMediaReferences(NoteItem note)
    {
        if (_mediaIndex is null || !CanResolveEmbeddedMediaFor(note))
        {
            return;
        }

        note.ReplaceEmbeddedMediaReferences(
            _mediaIndex.ResolveAll(note.PlainTextContent, note.SourceFilePath));
    }

    private bool CanResolveEmbeddedMediaFor(NoteItem note)
        => note.IsMarkdownFile
           && IsFolderMode
           && IsMarkdownPathInCurrentFolder(note.SourceFilePath);
}
