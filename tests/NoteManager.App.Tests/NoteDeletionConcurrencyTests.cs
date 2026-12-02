using System.Diagnostics;
using Microsoft.Data.Sqlite;
using NoteManager.App.Models;
using NoteManager.App.Services;
using NoteManager.App.ViewModels;
using Xunit;

namespace NoteManager.App.Tests;

/// <summary>
/// Verifies that destructive modal actions keep their captured note target across worker/UI scheduling gaps.
/// </summary>
[Trait("Category", "Database")]
public sealed class NoteDeletionConcurrencyTests
{
    [Fact]
    public async Task DeleteNoteAsync_WhenConfirmedPathIsReplaced_PreservesTheReplacementAndTheLocalDraft()
    {
        using var folder = new TemporaryNoteFolder();
        var path = folder.WriteNote("note.md", "original");
        var movedPath = Path.Combine(folder.Path, "moved-note");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, path);
        await WaitForIndexAsync(viewModel);
        var note = viewModel.SelectedNote!;
        var target = viewModel.CreateSelectedNoteDeletionTarget()!;
        note.PlainTextContent = "local draft";

        File.Move(path, movedPath);
        File.WriteAllText(path, "replaced");

        Assert.False(await viewModel.DeleteNoteAsync(target));
        Assert.Equal("replaced", File.ReadAllText(path));
        Assert.Equal("original", File.ReadAllText(movedPath));
        Assert.True(note.IsDirty);
        Assert.Equal("local draft", note.PlainTextContent);
    }

    [Fact]
    public void AtomicDelete_WhenReplacementRacesTheRevisionCheck_RestoresItWithoutDeleting()
    {
        using var folder = new TemporaryNoteFolder();
        var path = folder.WriteNote("note.md", "original");
        var stagedByExternalEditor = folder.WriteNote("replacement.md", "replaced");
        var hash = AtomicNoteFile.ReadDeletionRevision(path);

        Assert.Throws<IOException>(() => AtomicNoteFile.DeleteIfUnchanged(
            path, hash, File.Delete, () => File.Move(stagedByExternalEditor, path, overwrite: true)));

        Assert.Equal("replaced", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(folder.Path, "*.recovery"));
    }

    [Fact]
    public async Task DeleteSelectedNoteAsync_WhenNavigationOccursAfterWorkerDeletes_DoesNotResurrectTheDraft()
    {
        using var folder = new TemporaryNoteFolder();
        var deletedPath = folder.WriteNote("deleted.md", "original");
        var retainedPath = folder.WriteNote("retained.md", "second note");
        using var workerDeletedFile = new ManualResetEventSlim();
        using var allowWorkerToFinish = new ManualResetEventSlim();
        using var viewModel = new MainViewModel(path =>
        {
            File.Delete(path);
            workerDeletedFile.Set();
            // Hold the worker after physical deletion so navigation runs before its UI continuation.
            allowWorkerToFinish.Wait(TimeSpan.FromSeconds(10));
        });
        await viewModel.LoadMarkdownFolderAsync(folder.Path, deletedPath);
        await WaitForIndexAsync(viewModel);
        var deletedNote = Assert.IsType<NoteItem>(viewModel.SelectedNote);
        deletedNote.PlainTextContent = "unsaved draft";
        var retainedNote = Assert.Single(viewModel.NotesView, note =>
            note.SourceFilePath.Equals(retainedPath, StringComparison.OrdinalIgnoreCase));

        var deletion = viewModel.DeleteSelectedNoteAsync();
        await WaitForSetAsync(workerDeletedFile);
        Assert.False(File.Exists(deletedPath));

        // Navigation must not autosave the authorized-for-deletion draft back to its missing path.
        viewModel.SelectedNote = retainedNote;
        Assert.Same(retainedNote, viewModel.SelectedNote);
        Assert.False(File.Exists(deletedPath));

        allowWorkerToFinish.Set();
        Assert.True(await deletion);
        Assert.False(File.Exists(deletedPath));
        Assert.DoesNotContain(viewModel.NotesView, note => ReferenceEquals(note, deletedNote));
        // Let the deletion-triggered index writer close its SQLite handles before test cleanup.
        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task DeleteSelectedNoteAsync_WhenWorkerDeleteFails_PreservesTheDirtyDraft()
    {
        using var folder = new TemporaryNoteFolder();
        var notePath = folder.WriteNote("draft.md", "original");
        // The explicit delegate selects the deletion seam over the two value-returning test seams.
        using var viewModel = new MainViewModel(new Action<string>(_ =>
            throw new IOException("Test deletion failure.")));
        await viewModel.LoadMarkdownFolderAsync(folder.Path, notePath);
        var note = Assert.IsType<NoteItem>(viewModel.SelectedNote);
        note.PlainTextContent = "unsaved draft";

        // A failed worker delete releases the state without marking or discarding the editor draft.
        Assert.False(await viewModel.DeleteSelectedNoteAsync());
        Assert.True(File.Exists(notePath));
        Assert.Same(note, viewModel.SelectedNote);
        Assert.Equal("unsaved draft", note.PlainTextContent);
        Assert.True(note.IsDirty);
        // The initial folder load also owns an asynchronous index writer.
        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task FailedDeleteWithDraft_BlocksVaultExitUntilTheDraftCanBeSaved()
    {
        using var folder = new TemporaryNoteFolder();
        using var otherVault = new TemporaryNoteFolder();
        var draftPath = folder.WriteNote("draft.md", "on disk");
        folder.WriteNote("other.md", "other note");
        otherVault.WriteNote("elsewhere.md", "another vault");
        using var workerStarted = new ManualResetEventSlim();
        using var allowDeleteToFinish = new ManualResetEventSlim();
        using var viewModel = new MainViewModel(new Action<string>(_ =>
        {
            workerStarted.Set();
            if (!allowDeleteToFinish.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("The test did not release deletion.");
            }

            throw new IOException("Transient sharing failure.");
        }));

        await viewModel.LoadMarkdownFolderAsync(folder.Path, draftPath);
        await WaitForIndexAsync(viewModel);
        var draft = viewModel.SelectedNote!;
        draft.PlainTextContent = "recover this draft";
        var deletion = viewModel.DeleteSelectedNoteAsync();
        await WaitForSetAsync(workerStarted);
        try
        {
            viewModel.SelectedNote = viewModel.NotesView.Single(note => note.FileName == "other.md");
            Assert.False(viewModel.TrySaveVaultDrafts());
            Assert.False(await viewModel.TryLoadMarkdownFolderAsync(otherVault.Path));
            Assert.Equal(folder.Path, viewModel.CurrentFolderPath);
        }
        finally
        {
            allowDeleteToFinish.Set();
        }

        Assert.False(await deletion);
        Assert.True(draft.IsDirty);
        Assert.True(await viewModel.TryLoadMarkdownFolderAsync(otherVault.Path));
        Assert.Equal("recover this draft", File.ReadAllText(draftPath));
        await WaitForIndexAsync(viewModel);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LoadingNotesDuringDelete_KeepsTargetUntilTheDeleteCompletes(bool reopen, bool alternateCase)
    {
        using var folder = new TemporaryNoteFolder();
        var deletedPath = folder.WriteNote("deleted.md", "uniquedeletiontoken");
        var retainedPath = folder.WriteNote("retained.md", "other note");
        File.SetLastWriteTimeUtc(deletedPath, File.GetLastWriteTimeUtc(retainedPath).AddMinutes(-5));
        using var workerStarted = new ManualResetEventSlim();
        using var allowDeleteToFinish = new ManualResetEventSlim();
        using var viewModel = new MainViewModel((string path) =>
        {
            workerStarted.Set();
            if (!allowDeleteToFinish.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("The test did not release deletion.");
            }

            File.Delete(path);
        });

        await viewModel.LoadMarkdownFolderAsync(folder.Path, deletedPath);
        await WaitForIndexAsync(viewModel);
        var note = viewModel.SelectedNote;
        var deletion = viewModel.DeleteSelectedNoteAsync();
        await WaitForSetAsync(workerStarted);
        try
        {
            if (reopen)
            {
                var reopenPath = folder.Path;
                var requestedNote = deletedPath;
                if (alternateCase)
                {
                    var alternate = Path.Combine(
                        Path.GetDirectoryName(folder.Path)!,
                        Path.GetFileName(folder.Path).ToUpperInvariant());
                    if (Directory.Exists(alternate))
                    {
                        reopenPath = alternate;
                        requestedNote = Path.Combine(alternate, "DELETED.MD");
                    }
                }

                Assert.True(await viewModel.TryLoadMarkdownFolderAsync(
                    reopenPath + Path.DirectorySeparatorChar,
                    requestedNote));
            }
            else
            {
                await viewModel.RefreshMarkdownFolderAsync();
            }

            await WaitForIndexAsync(viewModel);
            Assert.Same(note, viewModel.SelectedNote);
            Assert.False(viewModel.CanDeleteSelectedNote);
            Assert.False(viewModel.CanEditSelectedNote);
        }
        finally
        {
            allowDeleteToFinish.Set();
        }

        Assert.True(await deletion);
        await WaitForIndexAsync(viewModel);
        Assert.False(File.Exists(deletedPath));
        Assert.DoesNotContain(viewModel.NotesView, item => item.SourceFilePath == deletedPath);
        var search = NoteSearchIndexService.Search(folder.Path, "uniquedeletiontoken", 10, default);
        Assert.True(search.IsAvailable);
        Assert.Empty(search.Hits);
    }

    [Fact]
    public async Task CapturedActions_KeepCaseDistinctNotesSeparate()
    {
        using var folder = new TemporaryNoteFolder();
        var nestedFolder = Directory.CreateDirectory(Path.Combine(folder.Path, "nested")).FullName;
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "fsutil.exe",
                ArgumentList = { "file", "SetCaseSensitiveInfo", nestedFolder, "enable" },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            })!;
            if (!process.WaitForExit(5000) || process.ExitCode != 0)
            {
                return; // This volume or test account does not support case-sensitive directories.
            }
        }

        var upperPath = Path.Combine(nestedFolder, "Report.md");
        var lowerPath = Path.Combine(nestedFolder, "report.md");
        File.WriteAllText(upperPath, "upper note");
        if (File.Exists(lowerPath))
        {
            return; // This volume cannot create independently addressable names.
        }

        File.WriteAllText(lowerPath, "lower note");
        File.SetLastWriteTimeUtc(lowerPath, File.GetLastWriteTimeUtc(upperPath).AddMinutes(-5));

        var firstChild = Directory.CreateDirectory(Path.Combine(nestedFolder, "Vault")).FullName;
        var secondChild = Directory.CreateDirectory(Path.Combine(nestedFolder, "vault")).FullName;
        Assert.False(FileSystemPathIdentity.AreSameDirectoryPath(firstChild, secondChild));

        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, lowerPath);
        await WaitForIndexAsync(viewModel);
        Assert.Equal(2, viewModel.NotesView.Count);
        Assert.Equal(lowerPath, viewModel.SelectedNote?.SourceFilePath);
        await viewModel.RefreshMarkdownFolderAsync();
        await WaitForIndexAsync(viewModel);
        Assert.Equal(lowerPath, viewModel.SelectedNote?.SourceFilePath);

        var target = viewModel.CreateSelectedNoteOperationTarget()!;
        Assert.True(viewModel.ApplyTagsToNote(target, ["updated"]));
        Assert.Equal("upper note", File.ReadAllText(upperPath));
        Assert.Contains("  - updated", File.ReadAllText(lowerPath));
        await WaitForIndexAsync(viewModel);

        Assert.True(viewModel.TryRenameNoteTarget(target, "Report.md"));
        var renamedLower = Path.Combine(nestedFolder, "Report (1).md");
        Assert.False(File.Exists(lowerPath));
        Assert.Equal("upper note", File.ReadAllText(upperPath));
        Assert.Contains("lower note", File.ReadAllText(renamedLower));
        await WaitForIndexAsync(viewModel);

        Assert.True(await viewModel.DeleteSelectedNoteAsync());
        await WaitForIndexAsync(viewModel);
        Assert.False(File.Exists(renamedLower));
        Assert.Equal("upper note", File.ReadAllText(upperPath));
        Assert.Equal(upperPath, Assert.Single(viewModel.NotesView).SourceFilePath);
    }

    [Fact]
    public async Task LinkedDescendant_IsExcludedAndAnAlreadyLoadedPathCannotMutateItsTarget()
    {
        using var folder = new TemporaryNoteFolder();
        using var outside = new TemporaryNoteFolder();
        var outsideNote = outside.WriteNote("linked.md", "outofvaultword");
        var subfolder = Directory.CreateDirectory(Path.Combine(folder.Path, "nested")).FullName;
        var notePath = Path.Combine(subfolder, "linked.md");
        File.WriteAllText(notePath, "real vault note");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, notePath);
        await WaitForIndexAsync(viewModel);
        var target = viewModel.CreateSelectedNoteOperationTarget()!;
        var note = viewModel.SelectedNote!;
        var deletionTarget = viewModel.CreateSelectedNoteDeletionTarget()!;
        File.Delete(notePath);
        Directory.Delete(subfolder);
        CreateDirectoryLink(subfolder, outside.Path);
        try
        {
            note.PlainTextContent = "local draft";
            Assert.False(viewModel.TrySaveSelectedNote());
            Assert.False(viewModel.TryRenameNoteTarget(target, "renamed"));
            Assert.False(await viewModel.DeleteNoteAsync(deletionTarget));
            Assert.Equal("outofvaultword", File.ReadAllText(outsideNote));
            Assert.False(File.Exists(Path.Combine(outside.Path, "renamed.md")));

            Assert.Empty(MarkdownFolderService.LoadFolder(folder.Path).Notes);
            NoteSearchIndexService.UpdateIndex(folder.Path, progress: null, CancellationToken.None);
            var search = NoteSearchIndexService.Search(folder.Path, "outofvaultword", 10, default);
            Assert.True(search.IsAvailable);
            Assert.Empty(search.Hits);
        }
        finally
        {
            Directory.Delete(subfolder);
        }
    }

    private static void CreateDirectoryLink(string path, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(path, target);
            return;
        }

        using var process = Process.Start(new ProcessStartInfo(
            "cmd.exe", $"/d /c mklink /J \"{path}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        Assert.True(process.WaitForExit(5000));
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task DeleteNoteAsync_WhenSelectionChangesAfterConfirmation_DeletesTheConfirmedNote()
    {
        using var folder = new TemporaryNoteFolder();
        var confirmedPath = folder.WriteNote("alpha.md", "confirmed note");
        var laterSelectionPath = folder.WriteNote("beta.md", "later selection");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, confirmedPath);
        var target = Assert.IsType<MainViewModel.NoteOperationTarget>(
            viewModel.CreateSelectedNoteDeletionTarget());
        var laterSelection = Assert.Single(viewModel.NotesView, note =>
            note.SourceFilePath.Equals(laterSelectionPath, StringComparison.OrdinalIgnoreCase));

        // This simulates changing selection while a confirmation dialog is still open.
        viewModel.SelectedNote = laterSelection;

        Assert.True(await viewModel.DeleteNoteAsync(target));
        Assert.False(File.Exists(confirmedPath));
        Assert.True(File.Exists(laterSelectionPath));
        Assert.Same(laterSelection, viewModel.SelectedNote);
        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task DeleteNoteAsync_WhenConfirmedNoteIsRemovedAndVaultRefreshes_DoesNotDeleteFallbackSelection()
    {
        using var folder = new TemporaryNoteFolder();
        var confirmedPath = folder.WriteNote("alpha.md", "confirmed note");
        var fallbackPath = folder.WriteNote("beta.md", "fallback note");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, confirmedPath);
        await WaitForIndexAsync(viewModel);
        var target = Assert.IsType<MainViewModel.NoteOperationTarget>(
            viewModel.CreateSelectedNoteDeletionTarget());

        // An external deletion followed by a scheduled refresh makes beta the current fallback selection.
        File.Delete(confirmedPath);
        await viewModel.RefreshMarkdownFolderAsync();
        var fallbackNote = Assert.IsType<NoteItem>(viewModel.SelectedNote);
        Assert.Equal(fallbackPath, fallbackNote.SourceFilePath, ignoreCase: true);

        Assert.False(await viewModel.DeleteNoteAsync(target));
        Assert.True(File.Exists(fallbackPath));
        Assert.Contains("no longer exists", viewModel.StatusText, StringComparison.OrdinalIgnoreCase);
        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task DeleteNoteAsync_WhenVaultChangesAfterConfirmation_DoesNotDeleteFromEitherVault()
    {
        using var originalFolder = new TemporaryNoteFolder();
        using var laterFolder = new TemporaryNoteFolder();
        var confirmedPath = originalFolder.WriteNote("alpha.md", "confirmed note");
        var laterVaultPath = laterFolder.WriteNote("beta.md", "later vault note");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(originalFolder.Path, confirmedPath);
        var target = Assert.IsType<MainViewModel.NoteOperationTarget>(
            viewModel.CreateSelectedNoteDeletionTarget());

        // Opening a different vault while the dialog is open must invalidate the original authorization.
        await viewModel.LoadMarkdownFolderAsync(laterFolder.Path, laterVaultPath);

        Assert.False(await viewModel.DeleteNoteAsync(target));
        Assert.True(File.Exists(confirmedPath));
        Assert.True(File.Exists(laterVaultPath));
        Assert.Contains("notes folder changed", viewModel.StatusText, StringComparison.OrdinalIgnoreCase);
        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task ApplyTagsToNote_WhenSelectionChangesAfterDialog_UpdatesTheCapturedNote()
    {
        using var folder = new TemporaryNoteFolder();
        var confirmedPath = folder.WriteNote("alpha.md", "confirmed note");
        var laterSelectionPath = folder.WriteNote("beta.md", "later selection");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, confirmedPath);
        var target = Assert.IsType<MainViewModel.NoteOperationTarget>(
            viewModel.CreateSelectedNoteOperationTarget());
        var laterSelection = Assert.Single(viewModel.NotesView, note =>
            note.SourceFilePath.Equals(laterSelectionPath, StringComparison.OrdinalIgnoreCase));

        // The captured target must survive a selection change while the tags dialog awaits its result.
        viewModel.SelectedNote = laterSelection;

        Assert.True(viewModel.ApplyTagsToNote(target, ["captured-tag"]));
        Assert.Contains("captured-tag", File.ReadAllText(confirmedPath));
        Assert.DoesNotContain("captured-tag", File.ReadAllText(laterSelectionPath));
        Assert.Same(laterSelection, viewModel.SelectedNote);
        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task ApplyTagsToNote_WhenConfirmedNoteIsRenamedAndVaultRefreshes_DoesNotMutateFallbackSelection()
    {
        using var folder = new TemporaryNoteFolder();
        var confirmedPath = folder.WriteNote("alpha.md", "confirmed note");
        var renamedPath = Path.Combine(folder.Path, "renamed.md");
        var fallbackPath = folder.WriteNote("beta.md", "fallback note");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, confirmedPath);
        await WaitForIndexAsync(viewModel);
        var target = Assert.IsType<MainViewModel.NoteOperationTarget>(
            viewModel.CreateSelectedNoteOperationTarget());

        // A rename changes the captured path, and refresh replaces the old note object with the new vault contents.
        File.Move(confirmedPath, renamedPath);
        await viewModel.RefreshMarkdownFolderAsync();
        Assert.Equal(fallbackPath, viewModel.SelectedNote!.SourceFilePath, ignoreCase: true);

        Assert.False(viewModel.ApplyTagsToNote(target, ["captured-tag"]));
        Assert.DoesNotContain("captured-tag", File.ReadAllText(fallbackPath));
        Assert.DoesNotContain("captured-tag", File.ReadAllText(renamedPath));
        Assert.Contains("no longer exists", viewModel.StatusText, StringComparison.OrdinalIgnoreCase);
        await WaitForIndexAsync(viewModel);
    }

    private static async Task WaitForSetAsync(ManualResetEventSlim gate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!gate.IsSet && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.True(gate.IsSet, "The controlled deletion did not remove the file in time.");
    }

    private static async Task WaitForIndexAsync(MainViewModel viewModel)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (viewModel.IsIndexing && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.False(viewModel.IsIndexing);
    }

    private sealed class TemporaryNoteFolder : IDisposable
    {
        public TemporaryNoteFolder()
        {
            Path = Directory.CreateDirectory(System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"NoteManager.App.Tests.{Guid.NewGuid():N}")).FullName;
        }

        public string Path { get; }

        public string WriteNote(string fileName, string content)
        {
            var path = System.IO.Path.Combine(Path, fileName);
            File.WriteAllText(path, content);
            return path;
        }

        public void Dispose()
        {
            // Clear test-owned SQLite handles before deleting this isolated vault.
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
