using NoteManager.App.Models;
using NoteManager.App.Services;

namespace NoteManager.App.ViewModels;

public sealed partial class MainViewModel
{
    private static readonly TimeSpan DraftCheckpointInterval = TimeSpan.FromMilliseconds(500);
    private readonly DraftRecoveryStore _draftRecoveryStore;
    private readonly Dictionary<NoteItem, CancellationTokenSource> _pendingDraftCheckpoints = [];
    private readonly Dictionary<string, DraftRecoveryStore.StoredDraft> _recoverableDrafts = new(StringComparer.Ordinal);
    private readonly Dictionary<NoteItem, DraftRecoveryStore.StoredDraft> _restoredDraftCheckpoints = [];
    private readonly List<DraftRecoveryStore.StoredDraft> _otherDrafts = [];
    private readonly Dictionary<NoteItem, string> _checkpointWarnings = [];

    public sealed record DraftAlternative(string Label, string Text, string Path);
    public IReadOnlyList<DraftAlternative> OtherDrafts => _otherDrafts
        .Where(draft => draft.Draft.NotePath == SelectedNote?.SourceFilePath)
        .Select(draft => new DraftAlternative(
            $"Draft from {draft.Draft.UpdatedAt.LocalDateTime:g}", draft.Draft.Markdown, draft.Path))
        .ToArray();

    public string? DraftWarning => SelectedNote is { } note && _checkpointWarnings.TryGetValue(note, out var warning)
        ? warning : _draftRecoveryStore.ReadWarning;
    public bool CanRetryRecovery => _draftRecoveryStore.ReadWarning is not null || _draftRecoveryStore.HasPendingResolution;
    public bool CanRetryDraft => SelectedNote is { IsDirty: true } note && _checkpointWarnings.ContainsKey(note);

    public void RetryDraftCheckpoint()
    {
        if (CanRetryDraft && SelectedNote is { } note)
        {
            QueueDraftCheckpoint(note);
        }
    }

    public async Task RetryDraftRecoveryAsync()
    {
        if (!IsFolderMode || _isDisposed || !CanRetryRecovery)
        {
            return;
        }

        var folder = CurrentFolderPath;
        var generation = VaultGeneration;
        try
        {
            var drafts = await Task.Run(() =>
            {
                _draftRecoveryStore.RetryResolutions();
                return ReadDraftCheckpoints(folder);
            });
            if (!IsCurrentVault(folder, generation) || _isDisposed)
            {
                return;
            }

            // A retry can finish after the editor has changed. Offer those copies
            // for review and leave both the live draft and its baseline alone.
            var known = _recoverableDrafts.Values.Concat(_restoredDraftCheckpoints.Values)
                .Concat(_otherDrafts).Select(item => item.Path).ToHashSet(StringComparer.Ordinal);
            foreach (var draft in drafts.Where(item => known.Add(item.Path)))
            {
                var note = FindLoadedNote(draft.Draft.NotePath);
                if (draft.ReviewOnly || note?.IsDirty == true || !_recoverableDrafts.TryAdd(draft.Draft.NotePath, draft))
                {
                    _otherDrafts.Add(draft);
                }
            }

            _allNotes.ReplaceRange(AddMissingRecoveryNotes(_allNotes.ToArray()));
            if (SelectedNote is { IsDirty: false, IsContentLoaded: true } selected)
            {
                RestoreDraftCheckpoint(selected);
            }
            RefreshNoteFilter();
            foreach (var note in _checkpointWarnings.Keys.Where(item => !item.IsDirty).ToArray())
            {
                SetCheckpointWarning(note, null);
            }
            OnPropertyChanged(nameof(OtherDrafts));
            OnPropertyChanged(nameof(DraftWarning));
            OnPropertyChanged(nameof(CanRetryRecovery));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _activityLog.TryWriteOperationFailure("Retry draft recovery", error);
            if (IsCurrentVault(folder, generation))
            {
                SetStatus($"Could not retry draft recovery. {error.Message}");
            }
        }
    }

    public void DismissReviewedDraft(DraftAlternative alternative)
    {
        var reviewed = _otherDrafts.FirstOrDefault(item => item.Path == alternative.Path
            && item.Draft.Markdown == alternative.Text && item.Draft.NotePath == SelectedNote?.SourceFilePath);
        if (reviewed is null)
        {
            return;
        }

        try
        {
            DraftRecoveryStore.Resolve(reviewed.Path, reviewed.Hash);
            _otherDrafts.Remove(reviewed);
            OnPropertyChanged(nameof(OtherDrafts));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Could not dismiss this draft. {exception.Message}");
        }
    }

    private void SetCheckpointWarning(NoteItem note, string? message)
    {
        if (message is null)
        {
            _checkpointWarnings.Remove(note);
        }
        else
        {
            _checkpointWarnings[note] = message;
        }

        OnPropertyChanged(nameof(DraftWarning));
        OnPropertyChanged(nameof(CanRetryDraft));
        OnPropertyChanged(nameof(CanRetryRecovery));
    }

    private IReadOnlyList<DraftRecoveryStore.StoredDraft> ReadDraftCheckpoints(string vaultPath)
    {
        try
        {
            return _draftRecoveryStore.ReadVault(vaultPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _activityLog.TryWriteOperationFailure("Read note draft recovery", exception);
            return [];
        }
    }

    private string? LoadDraftCheckpoints(IReadOnlyList<DraftRecoveryStore.StoredDraft> drafts)
    {
        _recoverableDrafts.Clear();
        _otherDrafts.Clear();
        _checkpointWarnings.Clear();
        _restoredDraftCheckpoints.Clear();
        OnPropertyChanged(nameof(DraftWarning));
        OnPropertyChanged(nameof(CanRetryRecovery));
        foreach (var draft in drafts)
        {
            if (draft.ReviewOnly || !_recoverableDrafts.TryAdd(draft.Draft.NotePath, draft))
            {
                _otherDrafts.Add(draft);
            }
        }

        return drafts.FirstOrDefault(item => !item.ReviewOnly)?.Draft.NotePath;
    }

    private IEnumerable<NoteItem> AddMissingRecoveryNotes(IReadOnlyList<NoteItem> notes)
    {
        foreach (var note in notes)
        {
            yield return note;
        }

        if (_recoverableDrafts.Count == 0 && _otherDrafts.Count == 0)
        {
            yield break;
        }

        var knownPaths = notes.Select(note => note.SourceFilePath).ToHashSet(StringComparer.Ordinal);
        foreach (var recovery in _recoverableDrafts.Values.Concat(_otherDrafts))
        {
            var draft = recovery.Draft;
            if (!knownPaths.Add(draft.NotePath))
            {
                continue;
            }

            var fileName = Path.GetFileName(draft.NotePath);
            yield return new NoteItem
            {
                Title = fileName,
                FileName = fileName,
                Subtitle = "Recovered Markdown draft",
                Size = string.Empty,
                Date = draft.UpdatedAt.LocalDateTime.ToString("dd.MM.yyyy"),
                Notebook = new DirectoryInfo(draft.VaultPath).Name,
                ThumbnailKind = ThumbnailKind.Markdown,
                DocumentHeading = Path.GetFileNameWithoutExtension(fileName),
                DocumentSubheading = Path.GetRelativePath(draft.VaultPath, draft.NotePath),
                Paragraphs = [],
                Tags = MarkdownMetadataParser.ParseTags(draft.Markdown),
                UpdatedAt = draft.UpdatedAt.UtcDateTime,
                SourceFilePath = draft.NotePath,
                IsMarkdownFile = true
            };
        }
    }

    private void RestoreDraftCheckpoint(NoteItem note)
    {
        if (!_recoverableDrafts.Remove(note.SourceFilePath, out var storedDraft))
        {
            return;
        }

        _restoredDraftCheckpoints.Add(note, storedDraft);
        var draft = storedDraft.Draft;
        OnPropertyChanged(nameof(OtherDrafts));
        var disk = note.IsContentLoaded ? note.FileRevision : null;
        if (disk?.Content.Equals(draft.Markdown, StringComparison.Ordinal) == true)
        {
            DiscardDraftCheckpoint(note, CurrentFolderPath);
            return;
        }

        var baselineChanged = disk?.Matches(draft.BaselineHash) != true;
        if (baselineChanged)
        {
            note.LoadMarkdownRevision(draft.GetBaseline());
        }

        note.PlainTextContent = draft.Markdown;
        note.KeepDraft();
        if (baselineChanged)
        {
            // A failed read is inconclusive until the file can be checked again.
            var kind = disk is null && IsMissingEntry(note.SourceFilePath)
                ? NoteSaveConflictKind.ExternalDeletion
                : NoteSaveConflictKind.ExternalModification;
            SetSaveConflict(note, kind, disk);
        }
        else
        {
            SetStatus($"Recovered unsaved changes for {note.FileName}.");
        }
    }

    private void QueueDraftCheckpoint(NoteItem note)
    {
        if (_isDisposed || !IsFolderMode || note.FileRevision is null || _pendingDraftCheckpoints.ContainsKey(note))
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _pendingDraftCheckpoints.Add(note, cancellation);
        _ = WriteDraftCheckpointAfterDelayAsync(note, CurrentFolderPath, cancellation);
    }

    private async Task WriteDraftCheckpointAfterDelayAsync(
        NoteItem note, string vaultPath, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        DraftRecoveryStore.RecoveryDraft? captured = null;
        try
        {
            await Task.Delay(DraftCheckpointInterval, token);
            for (var attempt = 0; note is { IsDirty: true, FileRevision: { } revision }; attempt++)
            {
                token.ThrowIfCancellationRequested();
                captured = DraftRecoveryStore.RecoveryDraft.Capture(vaultPath, note.SourceFilePath, note.PlainTextContent, revision);
                try
                {
                    await Task.Run(() => _draftRecoveryStore.Write(captured, token), token);
                    if (!token.IsCancellationRequested)
                    {
                        SetCheckpointWarning(note, null);
                    }
                    break;
                }
                catch (Exception exception) when (attempt < 3 && exception is
                    (IOException and not DraftRecoveryStore.DraftTooLargeException) or UnauthorizedAccessException)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(150 << attempt), token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A confirmed save, discard, or shutdown owns this checkpoint now.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _activityLog.TryWriteOperationFailure("Write note draft recovery", exception);
            if (!token.IsCancellationRequested)
            {
                SetCheckpointWarning(note, $"Could not checkpoint {note.FileName}. {exception.Message}");
            }
        }
        finally
        {
            if (_pendingDraftCheckpoints.GetValueOrDefault(note) == cancellation)
            {
                _pendingDraftCheckpoints.Remove(note);
                if (captured is not null && note.IsDirty && note.PlainTextContent != captured.Markdown)
                {
                    QueueDraftCheckpoint(note);
                }
            }

            cancellation.Dispose();
        }
    }

    private void DiscardDraftCheckpoint(NoteItem note, string vaultPath)
    {
        if (_pendingDraftCheckpoints.Remove(note, out var cancellation))
        {
            cancellation.Cancel();
        }

        _restoredDraftCheckpoints.TryGetValue(note, out var restored);
        SetCheckpointWarning(note, null);
        try
        {
            _draftRecoveryStore.Discard(vaultPath, note.SourceFilePath, restored);
            _restoredDraftCheckpoints.Remove(note);
            foreach (var alternative in _otherDrafts.Where(item => item.Draft.NotePath == note.SourceFilePath
                && item.Draft.Markdown == note.PlainTextContent && !note.IsDirty).ToArray())
            {
                DraftRecoveryStore.Resolve(alternative.Path, alternative.Hash);
                _otherDrafts.Remove(alternative);
            }
            OnPropertyChanged(nameof(OtherDrafts));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A concurrent checkpoint is left intact. The saved note is already durable.
            _activityLog.TryWriteOperationFailure("Discard note draft recovery", exception);
            SetCheckpointWarning(note, $"Could not record draft cleanup. {exception.Message}");
        }
    }

    private void FlushPendingDraftCheckpoints()
    {
        foreach (var (note, cancellation) in _pendingDraftCheckpoints.ToArray())
        {
            _pendingDraftCheckpoints.Remove(note);
            cancellation.Cancel();
        }

        foreach (var note in _allNotes.Where(item => item.IsDirty && item.FileRevision is not null))
        {
            try
            {
                var draft = DraftRecoveryStore.RecoveryDraft.Capture(CurrentFolderPath, note.SourceFilePath,
                    note.PlainTextContent, note.FileRevision!);
                _draftRecoveryStore.Write(draft, CancellationToken.None);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                _activityLog.TryWriteOperationFailure("Flush note draft recovery", exception);
            }
        }
    }
}
