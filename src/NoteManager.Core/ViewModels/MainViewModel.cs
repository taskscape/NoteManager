using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using NoteManager.App.Infrastructure;
using NoteManager.App.Models;
using NoteManager.App.Services;

namespace NoteManager.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly RangeObservableCollection<NoteItem> _allNotes;
    private readonly RangeObservableCollection<NoteItem> _visibleNotes;
    private readonly ObservableCollection<PublicationAttachment> _publishAttachments = [];
    private readonly InfostackerPublishingService _infostackerPublishingService;
    private readonly ApplicationActivityLog _activityLog;
    // Injectable reader makes transient file-access recovery deterministic in regression tests.
    private readonly Func<string, string> _readMarkdownContent;
    // Injectable folder loader lets regression tests hold an open request at its await boundary.
    private readonly Func<string, MarkdownFolderLoadResult> _loadMarkdownFolder;
    private readonly Func<string, string> _createMarkdownFile;
    // Injectable deletion lets regression tests hold the worker after the file is removed.
    private readonly Action<string> _deleteMarkdownFile;
    // This test seam pauses after a PDF copy, letting tests exercise the UI continuation deterministically.
    private readonly Action _afterPdfImportFiles;
    private CancellationTokenSource? _indexCancellation;
    private CancellationTokenSource? _mediaRefreshCancellation;
    private CancellationTokenSource? _publishCancellation;
    private CancellationTokenSource? _searchCancellation;
    private Dictionary<string, NoteSearchHit>? _fullTextHits;
    // Tracks the active vault's actual path identity so case-distinct notes remain separate in UI state.
    private StringComparer _vaultPathComparer = StringComparer.Ordinal;
    private NoteSearchMode? _activeSearchMode;
    private string _searchText = string.Empty;
    private NoteItem? _selectedNote;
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
    private NoteSaveConflict? _pendingSaveConflict;
    private string _centerHeading = "All notes";
    private string _currentFolderPath = string.Empty;
    private string _gitStatusText = "GIT synced";
    private string _searchIndexStatus = string.Empty;
    private string _shareStatusText = string.Empty;
    private NoteSortType _selectedSortType = NoteSortType.Updated;
    private EmbeddedMediaVaultIndex? _mediaIndex;
    // Tracks drafts whose authorized deletion is in flight so navigation cannot autosave them back to disk.
    private readonly HashSet<NoteItem> _deletingNotes = [];
    private readonly Dictionary<NoteItem, List<ImportedPdf>> _pendingPdfCopies = [];
    // Changes only when the active vault changes, so same-vault work can outlive index restarts.
    private long _vaultGeneration;
    // Identifies individual index runs without changing the active vault's identity.
    private long _indexGeneration;
    // This generation belongs to open-folder requests, which can overlap before either request applies.
    private long _folderLoadGeneration;
    private long _searchGeneration;
    private long _refreshGeneration;
    private HashSet<NoteItem>? _notesSavedDuringRefresh;

    private const string AllNotesFilterKey = "*";
    private const string UntaggedFilterKey = "__untagged__";

    public MainViewModel(
        InfostackerPublishingService? infostackerPublishingService = null,
        ApplicationActivityLog? activityLog = null)
        : this(
            infostackerPublishingService,
            activityLog,
            useSampleDataForTesting: false,
            readMarkdownContent: File.ReadAllText,
            loadMarkdownFolder: MarkdownFolderService.LoadFolder,
            deleteMarkdownFile: File.Delete,
            afterPdfImportFiles: null)
    {
    }

    /// <summary>
    /// Provides tests with deterministic read failures while production keeps
    /// using <see cref="File.ReadAllText(string)"/> for Markdown content.
    /// </summary>
    internal MainViewModel(Func<string, string> readMarkdownContent)
        : this(
            infostackerPublishingService: null,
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
            infostackerPublishingService: null,
            activityLog: null,
            useSampleDataForTesting: false,
            readMarkdownContent: File.ReadAllText,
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
            infostackerPublishingService: null,
            activityLog: null,
            useSampleDataForTesting: false,
            readMarkdownContent: File.ReadAllText,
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
            infostackerPublishingService: null,
            activityLog: null,
            useSampleDataForTesting: false,
            readMarkdownContent: File.ReadAllText,
            loadMarkdownFolder: MarkdownFolderService.LoadFolder,
            deleteMarkdownFile: File.Delete,
            afterPdfImportFiles: afterPdfImportFiles)
    {
    }

    private MainViewModel(
        InfostackerPublishingService? infostackerPublishingService,
        ApplicationActivityLog? activityLog,
        bool useSampleDataForTesting,
        Func<string, string> readMarkdownContent,
        Func<string, MarkdownFolderLoadResult> loadMarkdownFolder,
        Action<string> deleteMarkdownFile,
        Action? afterPdfImportFiles,
        Func<string, string>? createMarkdownFile = null)
    {
        _infostackerPublishingService =
            infostackerPublishingService ?? new InfostackerPublishingService();
        // Share failures are recoverable, but still need the application log's full exception details.
        _activityLog = activityLog ?? new ApplicationActivityLog();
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
        ShareCommand = new RelayCommand(_ => ToggleSharePanel());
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
    public static MainViewModel CreateWithSampleDataForTesting(
        InfostackerPublishingService? infostackerPublishingService = null,
        ApplicationActivityLog? activityLog = null)
        => new(
            infostackerPublishingService,
            activityLog,
            useSampleDataForTesting: true,
            readMarkdownContent: File.ReadAllText,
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
            if (!ReferenceEquals(value, _selectedNote)
                && !TrySaveSelectedNote())
            {
                OnPropertyChanged(nameof(SelectedNote));
                return;
            }

            if (!ReferenceEquals(value, _selectedNote))
            {
                CancelPublishing();
                ShareStatusText = string.Empty;
            }

            if (value is { IsMarkdownFile: true, IsContentLoaded: false })
            {
                TryLoadMarkdownContent(value);
            }

            var previousNote = _selectedNote;
            if (SetProperty(ref _selectedNote, value))
            {
                DetachSelectedNote(previousNote);
                AttachSelectedNote(value);
                OnPropertyChanged(nameof(CanDeleteSelectedNote));
                OnPropertyChanged(nameof(CanEditSelectedNote));
                OnPropertyChanged(nameof(CanPublishSelectedNote));
                OnPropertyChanged(nameof(CanAssignTags));
                OnPropertyChanged(nameof(CanRetryLoadSelectedNote));
                RetryLoadSelectedNoteCommand.RaiseCanExecuteChanged();
                OpenAttachmentCommand.RaiseCanExecuteChanged();
            }
        }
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

    public bool IsSharePanelOpen
    {
        get => _isSharePanelOpen;
        set => SetProperty(ref _isSharePanelOpen, value);
    }

    public bool IsPublishing
    {
        get => _isPublishing;
        private set
        {
            if (SetProperty(ref _isPublishing, value))
            {
                OnPropertyChanged(nameof(ShareActionText));
                OnPropertyChanged(nameof(CanPublishSelectedNote));
            }
        }
    }

    public string ShareStatusText
    {
        get => _shareStatusText;
        private set => SetProperty(ref _shareStatusText, value);
    }

    public string ShareActionText
        => IsPublishing
            ? "Publishing…"
            : "Publish and copy public link";

    public string PublishAttachmentSummary
    {
        get
        {
            var unavailablePdfs = _publishAttachments.Count(
                attachment => attachment.IsPdf && !attachment.IsAvailable);
            if (unavailablePdfs > 0)
            {
                return unavailablePdfs == 1
                    ? "1 referenced PDF must be restored before publishing."
                    : $"{unavailablePdfs:N0} referenced PDFs must be restored before publishing.";
            }

            var unavailableAttachments = _publishAttachments.Count(
                attachment => !attachment.IsAvailable);
            if (unavailableAttachments > 0)
            {
                return unavailableAttachments == 1
                    ? "1 non-PDF attachment cannot be included."
                    : $"{unavailableAttachments:N0} non-PDF attachments cannot be included.";
            }

            return _publishAttachments.Count switch
            {
                0 => "No attachments will be included.",
                1 => "1 attachment will be included.",
                _ => $"{_publishAttachments.Count:N0} attachments will be included."
            };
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
        set => SetProperty(ref _statusText, value);
    }

    /// <summary>
    /// Holds the disk revision that blocked a save so the user can resolve it
    /// without losing the draft currently shown in the editor.
    /// </summary>
    public NoteSaveConflict? PendingSaveConflict
    {
        get => _pendingSaveConflict;
        private set
        {
            if (SetProperty(ref _pendingSaveConflict, value))
            {
                OnPropertyChanged(nameof(HasPendingSaveConflict));
            }
        }
    }

    public bool HasPendingSaveConflict => PendingSaveConflict is not null;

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
        => CanEditSelectedNote && !IsPublishing;

    public bool CanAssignTags
        => SelectedNote is { } note && CanAssignTagsTo(note);

    public bool CanRetryLoadSelectedNote
        => SelectedNote is { IsMarkdownFile: true, IsContentUnavailable: true };

    // Only expose a rebuild after a failed index read; indexing itself already retries on the next vault mutation.
    public bool CanRetrySearchIndex
        => IsFolderMode
           && !_isSearchIndexAvailable
           && !IsIndexing
           && !string.IsNullOrWhiteSpace(CurrentFolderPath);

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

        return TryLoadMarkdownContent(note);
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
                VaultGeneration = _vaultGeneration
            };
    }

    public TagAssignmentContext? CreateTagAssignmentContext()
    {
        var note = SelectedNote;
        return note is null || !CanAssignTagsTo(note)
            ? null
            : TagAssignmentService.CreateContext(_allNotes, note);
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

        var normalizedTags = MarkdownTagEditorService.NormalizeTags(selectedTags);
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

    private void RefreshNoteFilter()
    {
        _visibleNotes.ReplaceRange(SortNotes(_allNotes.Where(FilterNote)));
        EnsureSelectedNote();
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
        var loadGeneration = _folderLoadGeneration;
        try
        {
            var note = await Task.Run(() =>
            {
                var path = _createMarkdownFile(folderPath);
                return MarkdownFolderService.CreateNote(folderPath, new FileInfo(path), mediaIndex);
            });
            if (!IsCurrentVault(folderPath, vaultGeneration)
                || loadGeneration != _folderLoadGeneration)
            {
                return;
            }

            // A plugin scan started before this file existed must not hide it afterward.
            _refreshGeneration++;
            if (!_allNotes.Any(existing => _vaultPathComparer.Equals(existing.SourceFilePath, note.SourceFilePath)))
            {
                _allNotes.Add(note);
            }

            RebuildTagNavigation();
            if (TrySaveSelectedNote(updateSearchIndex: false))
            {
                SearchText = string.Empty;
                ClearTagFilter();
                SelectedNote = _allNotes.First(existing => _vaultPathComparer.Equals(existing.SourceFilePath, note.SourceFilePath));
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
        var target = CreateSelectedNoteOperationTarget();
        if (target is null)
        {
            SetStatus("Select a Markdown note from the current folder before deleting");
            return false;
        }

        return await DeleteNoteAsync(target);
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

        var folderPath = target.VaultPath;
        var filePath = Path.GetFullPath(note.SourceFilePath);
        var fileName = Path.GetFileName(filePath);
        var operation = new NoteDeletionOperation(note, folderPath);
        // Mark before starting worker I/O so any intervening navigation preserves this exact draft.
        _deletingNotes.Add(note);
        RefreshFileCommandState();

        try
        {
            await Task.Run(() =>
            {
                VerifyVaultFilePath(folderPath, filePath, allowMissingFile: true);
                _deleteMarkdownFile(filePath);
            });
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
            || !_vaultPathComparer.Equals(CurrentFolderPath, target.VaultPath))
        {
            SetStatus($"{operationName} cancelled because the notes folder changed while the dialog was open.");
            return false;
        }

        note = _allNotes.FirstOrDefault(candidate => _vaultPathComparer.Equals(
            candidate.SourceFilePath,
            target.SourceFilePath))!;
        if (note is null || !File.Exists(note.SourceFilePath))
        {
            // A refresh may replace NoteItem instances, so path identity—not the stale object reference—proves the target remains.
            SetStatus($"{operationName} cancelled because {Path.GetFileName(target.SourceFilePath)} no longer exists in this folder.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Applies a completed deletion only while the initiating vault is still
    /// active; a user who opened another vault must not have it replaced.
    /// </summary>
    private bool CanApplyDeletionToOriginalVault(NoteDeletionOperation operation)
        => _deletingNotes.Contains(operation.Note)
           && IsFolderMode
           && _vaultPathComparer.Equals(CurrentFolderPath, operation.FolderPath)
           // A reload may have already removed this instance while the worker was running.
           && _allNotes.Contains(operation.Note);

    /// <summary>
    /// Removes the deleted note from the owning collection without saving its
    /// draft or changing the selection in a different vault.
    /// </summary>
    private void RemoveDeletedNoteFromCurrentVault(NoteDeletionOperation operation)
    {
        _refreshGeneration++;
        _allNotes.Remove(operation.Note);
        FinishPdfImports(operation.Note, string.Empty);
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
    }

    public bool CanTargetPdfNote(NoteItem? note)
        => note is { IsMarkdownFile: true }
           && _allNotes.Contains(note)
           && CanDeleteNote(note);

    public bool CanImportPdfIntoNote(NoteItem? note)
        => note is { IsContentLoaded: true } && CanTargetPdfNote(note);

    public bool CanImportPdfDocuments
        => IsFolderMode && !string.IsNullOrWhiteSpace(CurrentFolderPath);

    public async Task<ImportedPdf[]> ImportPdfDocumentsAsync(
        IReadOnlyList<string> sourcePaths)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);

        var pdfPaths = sourcePaths
            .Where(path => File.Exists(path)
                           && Path.GetExtension(path).Equals(
                               ".pdf",
                               StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (pdfPaths.Length == 0)
        {
            SetStatus("Select one or more PDF files to import as documents");
            return [];
        }

        if (!CanImportPdfDocuments)
        {
            SetStatus("Open a Markdown folder before importing PDF documents");
            return [];
        }

        var folderPath = CurrentFolderPath;
        // Index updates do not change this value, so a normal save cannot cancel a document import.
        var vaultGeneration = _vaultGeneration;
        SetStatus(
            pdfPaths.Length == 1
                ? $"Importing {Path.GetFileName(pdfPaths[0])} for conversion…"
                : $"Importing {pdfPaths.Length:N0} PDF documents for conversion…");

        try
        {
            // Do not create a Markdown embed here: the converter owns the new document's Markdown counterpart.
            var importedPdfs = await Task.Run(() =>
            {
                var imported = ImportPdfFiles(pdfPaths, folderPath, markdownFilePath: null);
                _afterPdfImportFiles();
                return imported;
            });
            if (!IsCurrentVault(folderPath, vaultGeneration))
            {
                DeleteCopiedImports(importedPdfs);
                // A user-requested import must explain why its owned copy was rolled back.
                SetStatus("PDF import cancelled because the notes folder changed while the PDF was being copied.");
                return [];
            }

            var copiedCount = importedPdfs.Count(pdf => pdf.WasCopied);
            SetStatus(
                copiedCount == 0
                    ? $"Imported {importedPdfs.Length:N0} PDF document(s) for conversion"
                    : $"Imported {importedPdfs.Length:N0} PDF document(s); {copiedCount:N0} copied to the folder root");
            return importedPdfs;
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
    }

    public async Task ImportPdfFilesAsync(
        NoteItem targetNote,
        IReadOnlyList<string> sourcePaths,
        int? insertionIndex)
    {
        ArgumentNullException.ThrowIfNull(targetNote);
        ArgumentNullException.ThrowIfNull(sourcePaths);

        var pdfPaths = sourcePaths
            .Where(path => File.Exists(path)
                           && Path.GetExtension(path).Equals(
                               ".pdf",
                               StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (pdfPaths.Length == 0)
        {
            SetStatus("Drop one or more PDF files to embed them in a note");
            return;
        }

        if (!CanTargetPdfNote(targetNote))
        {
            SetStatus("Select a Markdown note inside the open folder before dropping a PDF");
            return;
        }

        if (!ReferenceEquals(SelectedNote, targetNote))
        {
            SelectedNote = targetNote;
            if (!ReferenceEquals(SelectedNote, targetNote))
            {
                return;
            }
        }

        if (!targetNote.IsContentLoaded)
        {
            SetStatus($"Could not embed the PDF because {targetNote.FileName} could not be read.");
            return;
        }

        var folderPath = CurrentFolderPath;
        var targetPath = targetNote.SourceFilePath;
        // Keep the vault identity separate from index runs started by saves or renames.
        var vaultGeneration = _vaultGeneration;
        SetStatus(
            pdfPaths.Length == 1
                ? $"Importing {Path.GetFileName(pdfPaths[0])}…"
                : $"Importing {pdfPaths.Length:N0} PDF files…");

        try
        {
            var importedPdfs = await Task.Run(() =>
            {
                var imported = ImportPdfFiles(
                    pdfPaths,
                    folderPath,
                    targetPath);
                _afterPdfImportFiles();
                return imported;
            });
            if (!IsCurrentVault(folderPath, vaultGeneration)
                || !ReferenceEquals(SelectedNote, targetNote)
                || !CanImportPdfIntoNote(targetNote))
            {
                DeleteCopiedImports(importedPdfs);
                // Report cancellation instead of silently discarding a copied file and requested embed.
                SetStatus("PDF import cancelled because the notes folder or target note changed while the PDF was being copied.");
                return;
            }

            var copiedPdfs = importedPdfs.Where(pdf => pdf.WasCopied).ToArray();
            if (copiedPdfs.Length > 0)
            {
                if (!_pendingPdfCopies.TryGetValue(targetNote, out var pending))
                {
                    pending = [];
                    _pendingPdfCopies.Add(targetNote, pending);
                }

                pending.AddRange(copiedPdfs);
            }

            targetNote.PlainTextContent = PdfDropImportService.InsertMarkdownEmbeds(
                targetNote.PlainTextContent,
                importedPdfs.Select(pdf => pdf.MarkdownEmbed),
                insertionIndex);
            targetNote.AddEmbeddedMediaReferences(
                importedPdfs.Select(pdf => new EmbeddedMediaReference(
                    pdf.EmbedTarget,
                    pdf.DestinationPath,
                    EmbeddedMediaKind.Pdf)));

            if (!TrySaveSelectedNote())
            {
                return;
            }

            var copiedCount = importedPdfs.Count(pdf => pdf.WasCopied);
            var copySummary = copiedCount == 0
                ? string.Empty
                : $" · {copiedCount:N0} copied to the folder root";
            SetStatus(
                $"Embedded {importedPdfs.Length:N0} PDF file(s) in {targetNote.FileName}{copySummary}");
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            SetStatus($"Could not embed the dropped PDF: {exception.Message}");
        }
    }

    /// <summary>
    /// Confirms that an asynchronous document import still belongs to the
    /// vault in which it started, independently of any index restart.
    /// </summary>
    public bool IsOpenVault(string folderPath)
        => IsFolderMode && !string.IsNullOrWhiteSpace(folderPath)
           && _vaultPathComparer.Equals(CurrentFolderPath, Path.GetFullPath(folderPath));

    private bool IsCurrentVault(string folderPath, long vaultGeneration)
        => IsFolderMode
           && vaultGeneration == _vaultGeneration
           && _vaultPathComparer.Equals(CurrentFolderPath, folderPath);

    /// <summary>
    /// Keeps an embed import attached to its original note while allowing
    /// ordinary saves and same-note renames to restart indexing safely.
    /// </summary>
    private static ImportedPdf[] ImportPdfFiles(
        IEnumerable<string> sourcePaths,
        string folderPath,
        string? markdownFilePath)
    {
        var importedPdfs = new List<ImportedPdf>();
        try
        {
            foreach (var sourcePath in sourcePaths)
            {
                importedPdfs.Add(
                    PdfDropImportService.Import(
                        sourcePath,
                        folderPath,
                        markdownFilePath));
            }

            return importedPdfs.ToArray();
        }
        catch
        {
            DeleteCopiedImports(importedPdfs);
            throw;
        }
    }

    private static void DeleteCopiedImports(IEnumerable<ImportedPdf> importedPdfs)
    {
        foreach (var importedPdf in importedPdfs.Where(pdf => pdf.WasCopied))
        {
            try
            {
                if (File.Exists(importedPdf.DestinationPath))
                {
                    File.Delete(importedPdf.DestinationPath);
                }
            }
            catch (Exception exception) when (
                exception is IOException or UnauthorizedAccessException)
            {
                // Best-effort rollback must not hide the original import outcome.
            }
        }
    }

    private void FinishPdfImports(NoteItem note, string savedContent)
    {
        if (!_pendingPdfCopies.Remove(note, out var copies))
        {
            return;
        }

        foreach (var pdf in copies)
        {
            var fileName = Path.GetFileName(pdf.DestinationPath);
            if (MentionsPdf(savedContent, fileName))
            {
                continue;
            }

            try
            {
                if (!VaultFilePath.IsUnlinkedDescendant(CurrentFolderPath, pdf.DestinationPath)
                    || ImportedPdf.ReadCopyRevision(pdf.DestinationPath) != pdf.CopyRevision
                    || _allNotes.Any(other => !ReferenceEquals(other, note) && other.IsDirty
                                              && MentionsPdf(other.PlainTextContent, fileName)))
                {
                    continue;
                }

                // Include external notes and both Markdown links and wiki embeds. An ambiguous
                // mention or an unreadable note is enough reason to retain the attachment.
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = false,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                    MatchCasing = MatchCasing.CaseInsensitive
                };
                if (!Directory.EnumerateFiles(CurrentFolderPath, "*.md", options)
                        .Where(path => !_vaultPathComparer.Equals(path, note.SourceFilePath))
                        .Any(path => MentionsPdf(File.ReadAllText(path), fileName)))
                {
                    File.Delete(pdf.DestinationPath);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _activityLog.TryWriteOperationFailure("Discarded PDF import cleanup", exception);
            }
        }
    }

    private static bool MentionsPdf(string markdown, string fileName)
        => markdown.Contains(fileName, StringComparison.OrdinalIgnoreCase)
           || Uri.UnescapeDataString(markdown).Contains(fileName, StringComparison.OrdinalIgnoreCase);

    public async Task<string?> PublishSelectedNoteAsync()
    {
        var note = SelectedNote;
        if (note is null
            || !CanPublishSelectedNote)
        {
            ShareStatusText =
                "Select a Markdown note from the current folder before publishing.";
            return null;
        }

        if (!TrySaveSelectedNote())
        {
            ShareStatusText = StatusText;
            return null;
        }

        RefreshPublishAttachmentPreview();
        var missingPdfs = _publishAttachments
            .Where(attachment => attachment.IsPdf && !attachment.IsAvailable)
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
        var folderPath = CurrentFolderPath;

        IsPublishing = true;
        ShareStatusText = $"Publishing {note.FileName}…";
        try
        {
            var publicUrl = await _infostackerPublishingService.PublishAsync(
                note,
                folderPath,
                cancellationToken);
            ShareStatusText = "Published. Copying public link…";
            return publicUrl;
        }
        catch (OperationCanceledException)
        {
            ShareStatusText = "Publishing cancelled.";
            return null;
        }
        catch (InfostackerPublishingException exception)
        {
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

    public void ConfirmPublicLinkCopied(string publicUrl)
    {
        ShareStatusText = "Public link copied to the clipboard.";
        SetStatus($"Published note to Infostacker: {publicUrl}");
    }

    /// <summary>
    /// Resolves attachments from the current editor text before the share
    /// dialog appears. The publisher validates again from the saved file.
    /// </summary>
    public void RefreshPublishAttachmentPreview()
    {
        _publishAttachments.Clear();
        var note = SelectedNote;
        if (note is null || !CanDeleteSelectedNote)
        {
            NotifyPublishAttachmentPreviewChanged();
            return;
        }

        try
        {
            foreach (var attachment in _infostackerPublishingService.PreviewAttachments(
                         note,
                         CurrentFolderPath,
                         note.PlainTextContent))
            {
                _publishAttachments.Add(attachment);
            }

            ShareStatusText = _publishAttachments.Any(
                attachment => attachment.IsPdf && !attachment.IsAvailable)
                ? "A referenced PDF needs attention. Review its listed correction before publishing."
                : PublishAttachmentSummary;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or ArgumentException)
        {
            ShareStatusText = $"Could not inspect attachments: {exception.Message}";
        }
        finally
        {
            NotifyPublishAttachmentPreviewChanged();
        }
    }

    public void ReportClipboardFailure(string message, Exception? exception = null)
    {
        // Clipboard failures occur after publishing, so record them separately from upload failures.
        _activityLog.TryWriteOperationFailure(
            "Copying a public link to the clipboard",
            exception ?? new InvalidOperationException(message));
        ShareStatusText =
            $"The note was published, but the public link could not be copied: {message}";
        SetStatus("Note published, but copying the public link failed");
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
    {
        for (var suffix = 0; suffix <= 10_000; suffix++)
        {
            var fileName = suffix == 0
                ? "Untitled note.md"
                : $"Untitled note ({suffix}).md";
            var candidatePath = Path.Combine(folderPath, fileName);

            try
            {
                using var stream = new FileStream(
                    candidatePath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.Read);
                return candidatePath;
            }
            catch (IOException) when (File.Exists(candidatePath))
            {
                // Try the next available deterministic file name.
            }
        }

        throw new IOException("No available Untitled note file name was found.");
    }

    public bool TryRenameNote(NoteItem note, string requestedFileName)
    {
        ArgumentNullException.ThrowIfNull(note);
        return TryRenameNoteTarget(new NoteOperationTarget(note.SourceFilePath, CurrentFolderPath), requestedFileName);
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
            var destinationPath = FindAvailableMarkdownPath(
                sourceFolder,
                fileName,
                sourcePath,
                _vaultPathComparer);
            VerifyVaultFilePath(CurrentFolderPath, destinationPath, allowMissingFile: true);
            File.Move(sourcePath, destinationPath);
            _refreshGeneration++;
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

    private static string FindAvailableMarkdownPath(
        string folderPath,
        string requestedFileName,
        string sourcePath,
        StringComparer pathComparer)
    {
        var requestedPath = Path.GetFullPath(
            Path.Combine(folderPath, requestedFileName));
        // A case-only rename is available only when the vault treats its two spellings as one path.
        if (pathComparer.Equals(requestedPath, sourcePath)
            || !File.Exists(requestedPath))
        {
            return requestedPath;
        }

        var stem = Path.GetFileNameWithoutExtension(requestedFileName);
        var extension = Path.GetExtension(requestedFileName);
        for (var suffix = 1; suffix <= 10_000; suffix++)
        {
            var candidatePath = Path.Combine(
                folderPath,
                $"{stem} ({suffix}){extension}");
            if (!File.Exists(candidatePath))
            {
                return candidatePath;
            }
        }

        throw new IOException($"No available file name was found for {requestedFileName}.");
    }

    public bool TrySaveSelectedNote(bool updateSearchIndex = true)
        => TrySaveSelectedNote(updateSearchIndex, allowConflictOverwrite: false);

    public bool TrySaveVaultDrafts()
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
            // Save-conflict resolution must not authorize a different case-distinct note.
            || !_vaultPathComparer.Equals(conflict.SourceFilePath, note.SourceFilePath))
        {
            return false;
        }

        if (conflict.Kind == NoteSaveConflictKind.ExternalDeletion)
        {
            SetStatus($"{note.FileName} was deleted externally; reload is unavailable until the file is restored.");
            return false;
        }

        try
        {
            VerifyVaultFilePath(CurrentFolderPath, note.SourceFilePath);
            var content = File.ReadAllText(note.SourceFilePath);
            note.LoadPlainTextContent(content);
            _notesSavedDuringRefresh?.Add(note);
            PendingSaveConflict = null;
            RefreshSavedNoteMetadata(note);
            FinishPdfImports(note, content);
            SetStatus($"Reloaded the external revision of {note.FileName}");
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

        if (note is not { IsMarkdownFile: true, IsDirty: true })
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

        var conflict = PendingSaveConflict;
        var hasMatchingConflict = conflict is not null
            // A conflict belongs to exactly one filesystem identity within the vault.
            && _vaultPathComparer.Equals(conflict.SourceFilePath, note.SourceFilePath);
        if (hasMatchingConflict && !allowConflictOverwrite)
        {
            SetStatus($"Save conflict for {note.FileName} is unresolved; your draft is preserved.");
            return false;
        }

        if (allowConflictOverwrite && !hasMatchingConflict)
        {
            SetStatus($"No save conflict is available to resolve for {note.FileName}.");
            return false;
        }

        try
        {
            VerifyVaultFilePath(CurrentFolderPath, note.SourceFilePath, allowMissingFile: true);
            if (hasMatchingConflict && conflict!.Kind == NoteSaveConflictKind.ExternalDeletion)
            {
                // A deleted file is recreated only after an explicit choice and only if it remains absent.
                AtomicNoteFile.CreateIfMissing(note.SourceFilePath, note.PlainTextContent);
            }
            else
            {
                var expectedContent = hasMatchingConflict
                    ? conflict!.ExternalContent
                    : note.FileRevisionBaselineContent;
                if (expectedContent is null)
                {
                    SetSaveConflict(note, NoteSaveConflictKind.BaselineUnavailable, externalContent: null);
                    return false;
                }

                Func<string, bool> matchesRevision = hasMatchingConflict
                    ? content => content.Equals(expectedContent, StringComparison.Ordinal)
                    : note.MatchesFileRevisionBaseline;
                AtomicNoteFile.Replace(note.SourceFilePath, note.PlainTextContent, matchesRevision);
            }

            note.MarkSaved();
            _notesSavedDuringRefresh?.Add(note);
            // A successful replacement becomes the new authoritative save baseline.
            note.CaptureFileRevisionBaseline(note.PlainTextContent);
            PendingSaveConflict = null;
            RefreshSavedNoteMetadata(note);
            FinishPdfImports(note, note.PlainTextContent);
            SetStatus($"Saved {note.FileName}");
            if (updateSearchIndex)
            {
                StartBackgroundIndex(CurrentFolderPath);
            }

            return true;
        }
        catch (NoteSaveConflictException exception)
        {
            SetSaveConflict(note, exception.Kind, exception.ExternalContent, exception.RecoveryPath);
            return false;
        }
        catch (NoteSaveRecoveryException exception)
        {
            SetStatus($"Could not complete the save of {note.FileName}. {exception.Message}");
            return false;
        }
        catch (FileNotFoundException)
        {
            // A file disappearing between selection and save is a conflict, never an implicit recreate.
            SetSaveConflict(note, NoteSaveConflictKind.ExternalDeletion, externalContent: null);
            return false;
        }
        catch (IOException) when (!File.Exists(note.SourceFilePath))
        {
            // File.Replace can report a deletion as a generic I/O failure on some file systems.
            SetSaveConflict(note, NoteSaveConflictKind.ExternalDeletion, externalContent: null);
            return false;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            SetStatus(
                $"Could not save {note.FileName}; the current note remains open: {exception.Message}");
            return false;
        }
    }

    /// <summary>
    /// Captures the competing revision for an explicit user decision instead
    /// of changing the editor text or marking its unsaved draft as saved.
    /// </summary>
    private void SetSaveConflict(
        NoteItem note,
        NoteSaveConflictKind kind,
        string? externalContent,
        string? recoveryPath = null)
    {
        PendingSaveConflict = new NoteSaveConflict(
            kind,
            note.SourceFilePath,
            note.FileName,
            note.PlainTextContent,
            note.FileRevisionBaselineContent,
            externalContent);
        var resolution = kind == NoteSaveConflictKind.ExternalDeletion
            ? "The file was deleted outside NoteManager. Restore it, merge elsewhere, or explicitly recreate it with your draft."
            : "Reload the disk revision, merge it into the draft, or explicitly overwrite it.";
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
        var selectedFilterKey = SelectedNavigationItem?.FilterKey ?? AllNotesFilterKey;
        UpdateNoteMetadataFromDisk(note);
        // Parse the persisted editor text only after the write succeeds so failed saves retain their prior navigation state.
        note.ReplaceTags(MarkdownMetadataParser.ParseTags(note.PlainTextContent));
        RebuildTagNavigation();

        var restoredNavigation = NavigationItems.FirstOrDefault(item =>
            item.FilterKey.Equals(selectedFilterKey, StringComparison.OrdinalIgnoreCase))
            ?? NavigationItems.FirstOrDefault(item => item.FilterKey == AllNotesFilterKey);
        // Bypass the navigation setter because the note is already saved and this is a collection replacement, not user navigation.
        SetSelectedNavigationItemAfterRefresh(restoredNavigation);
        RefreshEmbeddedMediaReferences(note);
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
        string? selectedFilePath = null)
    {
        // A later open supersedes every earlier request, even when the later request cannot begin.
        var loadGeneration = ++_folderLoadGeneration;
        if (!TrySaveVaultDrafts())
        {
            // Stop exposing the old request as an active transition after its successor was rejected.
            IsLoadingFolder = false;
            return false;
        }

        CancelPublishing();
        IsLoadingFolder = true;
        SetStatus($"Loading Markdown notes from {folderPath}…");
        var sortPreferenceWarning = string.Empty;

        try
        {
            var result = await Task.Run(() => _loadMarkdownFolder(folderPath));

            // Obsolete requests must not overwrite the folder selected by a later completion.
            if (loadGeneration != _folderLoadGeneration)
            {
                return false;
            }

            // Revalidate immediately before replacement because an already-queued edit can arrive during the read.
            if (!TrySaveVaultDrafts())
            {
                return false;
            }

            _refreshGeneration++;

            SearchText = string.Empty;
            SelectedNavigationItem = null;
            SelectedNote = null;
            _mediaIndex = result.MediaIndex;
            _allNotes.ReplaceRange(result.Notes);

            var nextFolderPath = Path.GetFullPath(folderPath);
            // Determine identity once for this completed vault transition and reuse it throughout the UI.
            var nextVaultPathComparer = FileSystemPathIdentity.GetComparer(nextFolderPath);
            var vaultChanged = !IsFolderMode
                || !nextVaultPathComparer.Equals(CurrentFolderPath, nextFolderPath);
            CurrentFolderPath = nextFolderPath;
            _vaultPathComparer = nextVaultPathComparer;
            IsFolderMode = true;
            if (vaultChanged)
            {
                // Only a completed transition to another vault invalidates its asynchronous work.
                _vaultGeneration++;
            }
            ApplySortType(NoteSortPreferenceService.Load(CurrentFolderPath));
            try
            {
                NoteSortPreferenceService.Save(
                    CurrentFolderPath,
                    SelectedSortType);
            }
            catch (Exception exception) when (
                exception is IOException
                or UnauthorizedAccessException
                or NotSupportedException)
            {
                sortPreferenceWarning =
                    $" (sort preference could not be saved: {exception.Message})";
            }

            RebuildTagNavigation();
            SelectedNavigationItem = NavigationItems.FirstOrDefault(item => item.FilterKey == AllNotesFilterKey);
            SelectedNote = selectedFilePath is null
                ? NotesView.FirstOrDefault()
                : NotesView
                    .FirstOrDefault(note => _vaultPathComparer.Equals(
                        note.SourceFilePath,
                        selectedFilePath))
                  ?? NotesView.FirstOrDefault();
            OnPropertyChanged(nameof(VisibleNoteCount));

            var skippedText = result.FailedFileCount > 0
                ? $" ({result.FailedFileCount:N0} unreadable file(s) skipped)"
                : string.Empty;
            SetStatus(
                $"Loaded {result.Notes.Count:N0} Markdown note(s) from {CurrentFolderPath}{skippedText}{sortPreferenceWarning}");
            StartBackgroundIndex(CurrentFolderPath);
            return true;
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
            var result = await Task.Run(() => _loadMarkdownFolder(folderPath), cancellationToken);
            if (result.FailedFileCount > 0 && IsCurrentRefresh())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
                if (IsCurrentRefresh())
                {
                    result = await Task.Run(() => _loadMarkdownFolder(folderPath), cancellationToken);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentRefresh())
            {
                return;
            }

            // Capture live state only after the worker completes so navigation and typing during the await win.
            var selectedPath = SelectedNote?.SourceFilePath;
            var selectedFilterKey = SelectedNavigationItem?.FilterKey ?? AllNotesFilterKey;
            var preservedNotes = _allNotes
                .Where(note => note.IsDirty || IsNoteDeleting(note) || notesSavedDuringRefresh.Contains(note))
                .ToDictionary(note => note.SourceFilePath, _vaultPathComparer);

            // Preserve drafts and keep the last good row for files that could not be read.
            var unreadablePaths = result.FailedFilePaths.ToHashSet(_vaultPathComparer);
            var refreshedNotes = result.Notes
                .Select(note => preservedNotes.TryGetValue(note.SourceFilePath, out var liveNote)
                    ? liveNote
                    : note)
                .ToList();
            var refreshedPaths = refreshedNotes.Select(note => note.SourceFilePath).ToHashSet(_vaultPathComparer);
            foreach (var previousNote in _allNotes)
            {
                if ((preservedNotes.ContainsKey(previousNote.SourceFilePath)
                     || unreadablePaths.Contains(previousNote.SourceFilePath))
                    && refreshedPaths.Add(previousNote.SourceFilePath))
                {
                    refreshedNotes.Add(previousNote);
                }
            }

            _mediaIndex = result.MediaIndex;
            _allNotes.ReplaceRange(refreshedNotes);
            RebuildTagNavigation();

            var restoredNavigation = NavigationItems.FirstOrDefault(item =>
                item.FilterKey.Equals(selectedFilterKey, StringComparison.OrdinalIgnoreCase))
                ?? NavigationItems.FirstOrDefault(item => item.FilterKey == AllNotesFilterKey);
            SetSelectedNavigationItemAfterRefresh(restoredNavigation);

            var restoredSelection = selectedPath is null
                ? null
                : _allNotes.FirstOrDefault(note => _vaultPathComparer.Equals(
                    note.SourceFilePath,
                    selectedPath));
            if (restoredSelection is not null)
            {
                SelectedNote = restoredSelection;
            }

            RefreshNoteFilter();
            var skippedText = result.FailedFileCount == 0
                ? string.Empty
                : $" ({result.FailedFileCount:N0} unreadable file(s), retaining known notes)";
            SetStatus($"Refreshed {result.Notes.Count:N0} Markdown note(s) from {CurrentFolderPath}{skippedText}");
            StartBackgroundIndex(CurrentFolderPath, reportStatus: false);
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

    private void SetSelectedNavigationItemAfterRefresh(NavigationItem? value)
    {
        if (SetProperty(ref _selectedNavigationItem, value))
        {
            CenterHeading = value?.Label ?? "All notes";
        }
    }

    private void StartBackgroundIndex(string folderPath, bool forceRebuild = false, bool reportStatus = true)
    {
        _indexCancellation?.Cancel();
        _indexCancellation?.Dispose();
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();

        _indexCancellation = new CancellationTokenSource();
        _searchCancellation = null;
        _searchGeneration++;
        // Index work is independently versioned so save and rename restarts cannot invalidate vault work.
        var generation = ++_indexGeneration;
        var cancellationToken = _indexCancellation.Token;

        SetSearchIndexAvailable(false);
        IsIndexing = true;
        SearchIndexStatus = "Indexing 0%";
        var progress = new Progress<NoteSearchIndexProgress>(update =>
        {
            if (generation != _indexGeneration || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var percentage = update.TotalFiles == 0
                ? 100
                : (int)Math.Round(update.ProcessedFiles * 100d / update.TotalFiles);
            SearchIndexStatus = $"Indexing {Math.Clamp(percentage, 0, 100)}%";
            if (reportStatus)
            {
                SetStatus($"Updating full-text index… {update.ProcessedFiles:N0} / {update.TotalFiles:N0} notes");
            }
        });

        _ = RunIndexUpdateAsync(folderPath, generation, progress, cancellationToken, forceRebuild, reportStatus);
    }

    private async Task RunIndexUpdateAsync(
        string folderPath,
        long generation,
        IProgress<NoteSearchIndexProgress> progress,
        CancellationToken cancellationToken,
        bool forceRebuild,
        bool reportStatus)
    {
        try
        {
            var result = await Task.Run(
                () => NoteSearchIndexService.UpdateIndex(folderPath, progress, cancellationToken, forceRebuild));
            if (generation != _indexGeneration || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            SearchIndexStatus = "Full-text ready";
            SetSearchIndexAvailable(true);
            IsIndexing = false;
            var changeSummary = result.UpdatedFiles == 0 && result.RemovedFiles == 0
                ? "no changes"
                : $"{result.UpdatedFiles:N0} updated, {result.RemovedFiles:N0} removed";
            var failureSummary = result.FailedFiles == 0
                ? string.Empty
                : $", {result.FailedFiles:N0} unreadable";
            if (reportStatus)
            {
                SetStatus($"Full-text index ready · {result.TotalFiles:N0} notes · {changeSummary}{failureSummary}");
            }
            QueueFullTextSearch(useDebounce: false);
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

            SearchIndexStatus = "Index unavailable";
            SetSearchIndexAvailable(false);
            IsIndexing = false;
            SetStatus($"Notes loaded; full-text index unavailable: {exception.Message}");
        }
    }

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

    private void QueueFullTextSearch(bool useDebounce)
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
            cancellationToken);
    }

    private async Task RunFullTextSearchAsync(
        string folderPath,
        string queryText,
        ParsedNoteSearchQuery query,
        long indexGeneration,
        long searchGeneration,
        bool useDebounce,
        CancellationToken cancellationToken)
    {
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
            var result = await Task.Run(
                () => NoteSearchIndexService.Search(
                    folderPath,
                    query,
                    maxResults: int.MaxValue,
                    cancellationToken));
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

            if (result.IsAvailable)
            {
                if (result.Error is not null)
                {
                    SetStatus($"Search expression error: {result.Error}");
                    return;
                }

                _fullTextHits = result.Hits.ToDictionary(
                    hit => hit.Path,
                    // Hit keys must use the same volume identity used when notes were loaded.
                    _vaultPathComparer);
                SetActiveSearchMode(result.Mode);
                RefreshNoteFilter();
                SetStatus(
                    $"{(result.Mode == NoteSearchMode.Strict ? "Strict search" : "Best match")} · "
                    + $"{NotesView.Count:N0} notes");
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
            // Recreate a missing or unreadable SQLite index without requiring the user to reopen the vault.
            StartBackgroundIndex(CurrentFolderPath, forceRebuild: true);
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
        RetrySearchIndexCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        TrySaveSelectedNote(updateSearchIndex: false);
        // Prevent an already-running folder read from applying after this view model has been torn down.
        _folderLoadGeneration++;
        // Disposal ends both vault and index lifetimes so no late continuation can update this instance.
        _vaultGeneration++;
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
        RefreshEmbeddedMediaReferences(note);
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
            OnPropertyChanged(nameof(CanAssignTags));
            OnPropertyChanged(nameof(CanRetryLoadSelectedNote));
            RetryLoadSelectedNoteCommand.RaiseCanExecuteChanged();
        }

        if (e.PropertyName == nameof(NoteItem.PlainTextContent)
            && sender is NoteItem note
            && ReferenceEquals(note, SelectedNote))
        {
            QueueEmbeddedMediaRefresh(note);
        }
    }

    /// <summary>
    /// Reads Markdown into the editor only on success; I/O diagnostics remain
    /// in the note's unavailable state so retry can safely read the real file.
    /// </summary>
    private bool TryLoadMarkdownContent(NoteItem note)
    {
        try
        {
            VerifyVaultFilePath(CurrentFolderPath, note.SourceFilePath);
            note.LoadPlainTextContent(_readMarkdownContent(note.SourceFilePath));
            UpdateNoteMetadataFromDisk(note);
            RefreshEmbeddedMediaReferences(note);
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

    private void QueueEmbeddedMediaRefresh(NoteItem note)
    {
        _mediaRefreshCancellation?.Cancel();
        _mediaRefreshCancellation?.Dispose();
        _mediaRefreshCancellation = null;

        if (_mediaIndex is null || !CanResolveEmbeddedMediaFor(note))
        {
            return;
        }

        _mediaRefreshCancellation = new CancellationTokenSource();
        var cancellationToken = _mediaRefreshCancellation.Token;
        // Media refreshes need only the vault identity; saving the note may restart indexing meanwhile.
        var generation = _vaultGeneration;
        _ = RefreshEmbeddedMediaReferencesAsync(note, generation, cancellationToken);
    }

    private async Task RefreshEmbeddedMediaReferencesAsync(
        NoteItem note,
        long generation,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(180, cancellationToken);
            if (cancellationToken.IsCancellationRequested
                || generation != _vaultGeneration
                || !ReferenceEquals(note, SelectedNote))
            {
                return;
            }

            RefreshEmbeddedMediaReferences(note);
        }
        catch (OperationCanceledException)
        {
            // A newer edit, folder switch, or shutdown superseded this refresh.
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
