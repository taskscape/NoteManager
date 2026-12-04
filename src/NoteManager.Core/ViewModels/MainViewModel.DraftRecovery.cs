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
        foreach (var draft in drafts)
        {
            _recoverableDrafts.TryAdd(draft.Draft.NotePath, draft);
        }

        return drafts.FirstOrDefault()?.Draft.NotePath;
    }

    private IEnumerable<NoteItem> AddMissingRecoveryNotes(IReadOnlyList<NoteItem> notes)
    {
        foreach (var note in notes)
        {
            yield return note;
        }

        if (_recoverableDrafts.Count == 0)
        {
            yield break;
        }

        var knownPaths = notes.Select(note => note.SourceFilePath).ToHashSet(StringComparer.Ordinal);
        foreach (var recovery in _recoverableDrafts.Values)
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
            if (note is { IsDirty: true, FileRevision: { } revision })
            {
                captured = DraftRecoveryStore.RecoveryDraft.Capture(vaultPath, note.SourceFilePath, note.PlainTextContent, revision);
                await Task.Run(() => _draftRecoveryStore.Write(captured, token), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A confirmed save, discard, or shutdown owns this checkpoint now.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _activityLog.TryWriteOperationFailure("Write note draft recovery", exception);
            if (ReferenceEquals(note, SelectedNote))
            {
                SetStatus($"Could not checkpoint the draft for {note.FileName}. Your edit remains open. {exception.Message}");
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

        _restoredDraftCheckpoints.Remove(note, out var restored);
        try
        {
            _draftRecoveryStore.Discard(vaultPath, note.SourceFilePath, restored);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A concurrent checkpoint is left intact. The saved note is already durable.
            _activityLog.TryWriteOperationFailure("Discard note draft recovery", exception);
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
