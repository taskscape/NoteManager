using Microsoft.Data.Sqlite;
using NoteManager.App.Models;
using NoteManager.App.Services;
using NoteManager.App.ViewModels;
using Xunit;

namespace NoteManager.App.Tests;

/// <summary>
/// Covers the guarded hand-off between vaults so a late draft cannot become
/// detached from the folder and collection that own it.
/// </summary>
[Trait("Category", "Database")]
public sealed class FolderLoadTransitionTests
{
    [Fact]
    public async Task TryLoadMarkdownFolderAsync_WhenCancelledDuringScan_DiscardsTheLateSnapshot()
    {
        using var activeFolder = new TemporaryNoteFolder();
        using var requestedFolder = new TemporaryNoteFolder();
        var oldNotePath = activeFolder.WriteNote("active.md", "active note");
        requestedFolder.WriteNote("requested.md", "requested note");
        using var scanStarted = new ManualResetEventSlim();
        using var releaseScan = new ManualResetEventSlim();
        var scanFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var viewModel = new MainViewModel(path =>
        {
            var snapshot = MarkdownFolderService.LoadFolder(path);
            if (path == requestedFolder.Path)
            {
                scanStarted.Set();
                if (!releaseScan.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The test did not release the requested folder scan.");
                }
                scanFinished.SetResult();
            }

            return snapshot;
        });
        await viewModel.LoadMarkdownFolderAsync(activeFolder.Path, oldNotePath);
        await WaitForIndexAsync(viewModel);
        var originalSelection = viewModel.SelectedNote;

        using var cancellation = new CancellationTokenSource();
        var switching = viewModel.TryLoadMarkdownFolderAsync(
            requestedFolder.Path, cancellationToken: cancellation.Token);
        try
        {
            await WaitForSetAsync(scanStarted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => switching.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(viewModel.IsLoadingFolder);
        }
        finally
        {
            releaseScan.Set();
        }

        await scanFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(activeFolder.Path, viewModel.CurrentFolderPath);
        Assert.Same(originalSelection, viewModel.SelectedNote);
        Assert.Equal(oldNotePath, Assert.Single(viewModel.NotesView).SourceFilePath);
    }

    [Fact]
    public async Task ReopeningSameVault_RescansTagsSavedAfterItsFirstSnapshot()
    {
        using var folder = new TemporaryNoteFolder();
        var edited = folder.WriteNote("Edited.md", "tags:\n  - previous\n");
        var other = folder.WriteNote("Other.md", "other note");
        using var snapshotRead = new ManualResetEventSlim();
        using var releaseSnapshot = new ManualResetEventSlim();
        var scans = 0;
        using var viewModel = new MainViewModel(path =>
        {
            var snapshot = MarkdownFolderService.LoadFolder(path);
            if (Interlocked.Increment(ref scans) == 2)
            {
                snapshotRead.Set();
                if (!releaseSnapshot.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The test did not release folder reopening.");
                }
            }

            return snapshot;
        });
        await viewModel.LoadMarkdownFolderAsync(folder.Path, edited);
        await WaitForIndexAsync(viewModel);
        var reopening = viewModel.TryLoadMarkdownFolderAsync(folder.Path, other);
        try
        {
            await WaitForSetAsync(snapshotRead);
            viewModel.SelectedNote!.PlainTextContent = "tags:\n  - saved-after-scan\n";
        }
        finally
        {
            releaseSnapshot.Set();
        }

        Assert.True(await reopening);
        await WaitForIndexAsync(viewModel);
        Assert.Equal(other, viewModel.SelectedNote?.SourceFilePath);
        Assert.Equal(["saved-after-scan"], viewModel.NotesView.Single(note => note.SourceFilePath == edited).Tags);
        Assert.Contains(viewModel.NavigationItems, item => item.FilterKey == "saved-after-scan");
        Assert.DoesNotContain(viewModel.NavigationItems, item => item.FilterKey == "previous");
    }

    [Fact]
    public async Task TryLoadMarkdownFolderAsync_WhenOpenFails_IndexesDraftSavedInTheRetainedVault()
    {
        using var folder = new TemporaryNoteFolder();
        var notePath = folder.WriteNote("note.md", "oldneedle");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, notePath);
        await WaitForIndexAsync(viewModel);
        Assert.Single(NoteSearchIndexService.Search(folder.Path, "oldneedle", 10, default).Hits);

        viewModel.SelectedNote!.PlainTextContent = "newneedle";
        Assert.False(await viewModel.TryLoadMarkdownFolderAsync(Path.Combine(folder.Path, "missing")));
        await WaitForIndexAsync(viewModel);

        Assert.Equal(folder.Path, viewModel.CurrentFolderPath);
        Assert.Equal("newneedle", File.ReadAllText(notePath));
        Assert.False(viewModel.SelectedNote.IsDirty);
        Assert.Contains("Could not open folder", viewModel.StatusText);
        Assert.Empty(NoteSearchIndexService.Search(folder.Path, "oldneedle", 10, default).Hits);
        Assert.Equal(notePath, Assert.Single(NoteSearchIndexService.Search(folder.Path, "newneedle", 10, default).Hits).Path);
    }

    [Fact]
    public async Task LoadMarkdownFolderAsync_WhenLateDraftSaveFails_KeepsTheOldVaultAndDraftUsable()
    {
        using var firstFolder = new TemporaryNoteFolder();
        using var secondFolder = new TemporaryNoteFolder();
        var firstNotePath = firstFolder.WriteNote("first.md", "initial draft");
        secondFolder.WriteNote("second.md", "second vault note");
        using var loadStarted = new ManualResetEventSlim();
        using var allowLoadToFinish = new ManualResetEventSlim();
        using var viewModel = new MainViewModel(path =>
        {
            if (path.Equals(secondFolder.Path, StringComparison.OrdinalIgnoreCase))
            {
                loadStarted.Set();
                allowLoadToFinish.Wait(TimeSpan.FromSeconds(10));
            }

            return MarkdownFolderService.LoadFolder(path);
        });
        await viewModel.LoadMarkdownFolderAsync(firstFolder.Path, firstNotePath);
        var originalNote = Assert.IsType<NoteItem>(viewModel.SelectedNote);

        // Arrange a slow read so the draft mutation occurs after the initial save but before the commit save.
        var switchTask = viewModel.LoadMarkdownFolderAsync(secondFolder.Path);
        await WaitForSetAsync(loadStarted);
        Assert.False(viewModel.CanEditSelectedNote);
        originalNote.PlainTextContent = "late draft";

        // This share mode permits reading but rejects the atomic replacement used by the final save.
        using (var replacementLock = new FileStream(
                   firstNotePath,
                   FileMode.Open,
                   FileAccess.Read,
                   FileShare.Read))
        {
            allowLoadToFinish.Set();
            await switchTask;

            Assert.Equal(Path.GetFullPath(firstFolder.Path), viewModel.CurrentFolderPath);
            Assert.Same(originalNote, viewModel.SelectedNote);
            Assert.Contains(originalNote, viewModel.NotesView);
            Assert.Equal("late draft", originalNote.PlainTextContent);
            Assert.True(originalNote.IsDirty);
        }

        // Releasing the transient lock must leave the retained draft saveable in its original vault.
        Assert.True(viewModel.CanEditSelectedNote);
        Assert.True(viewModel.TrySaveSelectedNote());
        Assert.Equal("late draft", File.ReadAllText(firstNotePath));
        // Wait for the save-triggered index writer before the test folder is disposed.
        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task LoadMarkdownFolderAsync_WhenRequestsCompleteInReverseOrder_AppliesOnlyTheNewestFolder()
    {
        using var firstFolder = new TemporaryNoteFolder();
        using var secondFolder = new TemporaryNoteFolder();
        using var thirdFolder = new TemporaryNoteFolder();
        firstFolder.WriteNote("first.md", "first vault");
        secondFolder.WriteNote("second.md", "second vault");
        var thirdNotePath = thirdFolder.WriteNote("third.md", "third vault");
        using var secondLoadStarted = new ManualResetEventSlim();
        using var thirdLoadStarted = new ManualResetEventSlim();
        using var allowSecondLoadToFinish = new ManualResetEventSlim();
        using var allowThirdLoadToFinish = new ManualResetEventSlim();
        using var viewModel = new MainViewModel(path =>
        {
            if (path.Equals(secondFolder.Path, StringComparison.OrdinalIgnoreCase))
            {
                secondLoadStarted.Set();
                allowSecondLoadToFinish.Wait(TimeSpan.FromSeconds(10));
            }
            else if (path.Equals(thirdFolder.Path, StringComparison.OrdinalIgnoreCase))
            {
                thirdLoadStarted.Set();
                allowThirdLoadToFinish.Wait(TimeSpan.FromSeconds(10));
            }

            return MarkdownFolderService.LoadFolder(path);
        });
        await viewModel.LoadMarkdownFolderAsync(firstFolder.Path);

        // Complete the newest request first, then release the obsolete request to prove it cannot apply late.
        var secondLoad = viewModel.LoadMarkdownFolderAsync(secondFolder.Path);
        await WaitForSetAsync(secondLoadStarted);
        var thirdLoad = viewModel.LoadMarkdownFolderAsync(thirdFolder.Path, thirdNotePath);
        await WaitForSetAsync(thirdLoadStarted);
        allowThirdLoadToFinish.Set();
        await thirdLoad;
        allowSecondLoadToFinish.Set();
        await secondLoad;

        Assert.Equal(Path.GetFullPath(thirdFolder.Path), viewModel.CurrentFolderPath);
        Assert.Equal("third.md", viewModel.SelectedNote!.FileName);
        Assert.Single(viewModel.NotesView);
        Assert.Equal("third.md", viewModel.NotesView[0].FileName);
        Assert.False(viewModel.IsLoadingFolder);
        // The newest folder owns the active index, so let its database handles close before cleanup.
        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task RefreshMarkdownFolderAsync_WhenUserChangesNoteFilterAndDraftDuringRead_KeepsTheLiveState()
    {
        using var folder = new TemporaryNoteFolder();
        var aPath = folder.WriteNote("a.md", "tags:\n  - alpha\n\nA saved content");
        var bPath = folder.WriteNote("b.md", "tags:\n  - beta\n\nB saved content");
        using var refreshStarted = new ManualResetEventSlim();
        using var allowRefreshToFinish = new ManualResetEventSlim();
        var pauseRefresh = 0;
        using var viewModel = new MainViewModel(path =>
        {
            // Pause only the refresh read so the initial folder load establishes the starting selection.
            if (Volatile.Read(ref pauseRefresh) != 0)
            {
                refreshStarted.Set();
                allowRefreshToFinish.Wait(TimeSpan.FromSeconds(10));
            }

            return MarkdownFolderService.LoadFolder(path);
        });
        await viewModel.LoadMarkdownFolderAsync(folder.Path, bPath);

        // Start from B, then make the user changes while the refresh worker is paused.
        // Publish the pause request to the Task.Run loader thread before starting the refresh.
        Volatile.Write(ref pauseRefresh, 1);
        var refreshTask = viewModel.RefreshMarkdownFolderAsync();
        await WaitForSetAsync(refreshStarted);
        var userSelectedNote = viewModel.NotesView.Single(note => note.SourceFilePath == aPath);
        viewModel.SelectedNote = userSelectedNote;
        viewModel.SelectedNavigationItem = viewModel.NavigationItems.Single(item => item.FilterKey == "alpha");
        userSelectedNote.PlainTextContent = "A draft typed during refresh";

        allowRefreshToFinish.Set();
        await refreshTask;
        await WaitForIndexAsync(viewModel);

        Assert.Same(userSelectedNote, viewModel.SelectedNote);
        Assert.Equal("a.md", viewModel.SelectedNote.FileName);
        Assert.Equal("alpha", viewModel.SelectedNavigationItem?.FilterKey);
        Assert.Equal("A draft typed during refresh", viewModel.SelectedNote.PlainTextContent);
        Assert.True(viewModel.SelectedNote.IsDirty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedRowConstructionRollsBackOnlyAnUnchangedEmptyClaim(bool edited)
    {
        using var folder = new TemporaryNoteFolder();
        using var model = new MainViewModel();
        var path = folder.WriteNote("Untitled note.md", "");
        var error = Assert.Throws<IOException>(() => model.LoadClaimedNote(path, () =>
        {
            if (edited)
            {
                File.WriteAllText(path, "concurrent change");
            }
            throw new IOException("Unable to read metadata.");
        }));
        Assert.Equal("Unable to read metadata.", error.Message);
        Assert.Equal(edited, File.Exists(path));
        if (edited)
        {
            Assert.Equal("concurrent change", File.ReadAllText(path));
        }
    }

    [Fact]
    public async Task NewNote_WhenItsCreationFinishesAfterOpeningAnotherVault_LeavesTheNewVaultOpen()
    {
        using var original = new TemporaryNoteFolder();
        using var destination = new TemporaryNoteFolder();
        original.WriteNote("first.md", "First");
        var destinationPath = destination.WriteNote("second.md", "Second");
        using var creationStarted = new ManualResetEventSlim();
        using var continueCreation = new ManualResetEventSlim();
        using var viewModel = new MainViewModel(MarkdownFolderService.LoadFolder, path =>
        {
            creationStarted.Set();
            if (!continueCreation.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("The test did not release note creation.");
            }

            Assert.Equal(original.Path, path);
            return original.WriteNote("Untitled note.md", string.Empty);
        });

        await viewModel.LoadMarkdownFolderAsync(original.Path);
        await WaitForIndexAsync(viewModel);
        var create = viewModel.CreateNewNoteAsync();
        await WaitForSetAsync(creationStarted);
        try
        {
            Assert.True(await viewModel.TryLoadMarkdownFolderAsync(destination.Path));
        }
        finally
        {
            continueCreation.Set();
        }
        await create;

        Assert.Equal(destination.Path, viewModel.CurrentFolderPath);
        Assert.Equal(destinationPath, viewModel.SelectedNote!.SourceFilePath);
        Assert.True(File.Exists(Path.Combine(original.Path, "Untitled note.md")));
        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task NewNote_WhenFolderOpenFails_RemainsVisibleInTheCurrentVault()
    {
        using var folder = new TemporaryNoteFolder();
        folder.WriteNote("first.md", "First");
        var createdPath = Path.Combine(folder.Path, "new.md");
        using var creationStarted = new ManualResetEventSlim();
        using var continueCreation = new ManualResetEventSlim();
        using var viewModel = new MainViewModel(MarkdownFolderService.LoadFolder, _ =>
        {
            creationStarted.Set();
            if (!continueCreation.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("The test did not release note creation.");
            }

            return folder.WriteNote("new.md", "createdduringopen");
        });

        await viewModel.LoadMarkdownFolderAsync(folder.Path);
        await WaitForIndexAsync(viewModel);
        var creation = viewModel.CreateNewNoteAsync();
        try
        {
            await WaitForSetAsync(creationStarted);
            Assert.False(await viewModel.TryLoadMarkdownFolderAsync(Path.Combine(folder.Path, "missing")));
        }
        finally
        {
            continueCreation.Set();
        }

        await creation;
        await WaitForIndexAsync(viewModel);
        Assert.Equal(folder.Path, viewModel.CurrentFolderPath);
        Assert.Equal(createdPath, viewModel.SelectedNote?.SourceFilePath);
        Assert.Contains(viewModel.NotesView, note => note.SourceFilePath == createdPath);
        var result = NoteSearchIndexService.Search(folder.Path, "createdduringopen", 10, default);
        Assert.Equal(createdPath, Assert.Single(result.Hits).Path);
    }

    [Fact]
    public async Task Reopen_WhenCreationFinishesAfterTheScan_KeepsTheNewNote()
    {
        using var folder = new TemporaryNoteFolder();
        folder.WriteNote("first.md", "First");
        var createdPath = Path.Combine(folder.Path, "new.md");
        using var creationStarted = new ManualResetEventSlim();
        using var continueCreation = new ManualResetEventSlim();
        using var snapshotRead = new ManualResetEventSlim();
        using var releaseSnapshot = new ManualResetEventSlim();
        var scans = 0;
        using var viewModel = new MainViewModel(path =>
        {
            var snapshot = MarkdownFolderService.LoadFolder(path);
            if (Interlocked.Increment(ref scans) == 2)
            {
                snapshotRead.Set();
                if (!releaseSnapshot.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The test did not release folder reopening.");
                }
            }

            return snapshot;
        },
        _ =>
        {
            creationStarted.Set();
            if (!continueCreation.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("The test did not release note creation.");
            }

            return folder.WriteNote("new.md", "Created while reopening");
        });

        await viewModel.LoadMarkdownFolderAsync(folder.Path);
        await WaitForIndexAsync(viewModel);
        var creation = viewModel.CreateNewNoteAsync();
        await WaitForSetAsync(creationStarted);
        var reopen = viewModel.TryLoadMarkdownFolderAsync(folder.Path);
        try
        {
            await WaitForSetAsync(snapshotRead);
            continueCreation.Set();
            await creation;
        }
        finally
        {
            continueCreation.Set();
            releaseSnapshot.Set();
        }

        Assert.True(await reopen);
        await WaitForIndexAsync(viewModel);
        Assert.Single(viewModel.NotesView, note => note.SourceFilePath == createdPath);
    }

    [Fact]
    public async Task Refresh_WhenAnOlderSnapshotFinishesLast_KeepsTheNewerSnapshot()
    {
        using var folder = new TemporaryNoteFolder();
        folder.WriteNote("first.md", "First");
        using var oldSnapshotTaken = new ManualResetEventSlim();
        using var releaseOlderSnapshot = new ManualResetEventSlim();
        var scans = 0;
        using var viewModel = new MainViewModel(path =>
        {
            var snapshot = MarkdownFolderService.LoadFolder(path);
            if (Interlocked.Increment(ref scans) == 2)
            {
                oldSnapshotTaken.Set();
                if (!releaseOlderSnapshot.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The test did not release the older refresh.");
                }
            }

            return snapshot;
        });

        await viewModel.LoadMarkdownFolderAsync(folder.Path);
        await WaitForIndexAsync(viewModel);
        var older = viewModel.RefreshMarkdownFolderAsync();
        await WaitForSetAsync(oldSnapshotTaken);
        var newPath = folder.WriteNote("new.md", "New");
        try
        {
            await viewModel.RefreshMarkdownFolderAsync();
        }
        finally
        {
            releaseOlderSnapshot.Set();
        }
        await older;

        Assert.Contains(viewModel.NotesView, note => note.SourceFilePath == newPath);
        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task Refresh_WhenRenameFinishesAfterTheScan_RescansAndIncludesExternalNotes()
    {
        using var folder = new TemporaryNoteFolder();
        var original = folder.WriteNote("first.md", "First");
        using var snapshotRead = new ManualResetEventSlim();
        using var releaseSnapshot = new ManualResetEventSlim();
        var scans = 0;
        using var viewModel = new MainViewModel(path =>
        {
            var snapshot = MarkdownFolderService.LoadFolder(path);
            if (Interlocked.Increment(ref scans) == 2)
            {
                snapshotRead.Set();
                if (!releaseSnapshot.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The test did not release refresh.");
                }
            }

            return snapshot;
        });

        await viewModel.LoadMarkdownFolderAsync(folder.Path, original);
        await WaitForIndexAsync(viewModel);
        var published = folder.WriteNote("external.md", "Published by the plugin");
        var refresh = viewModel.RefreshMarkdownFolderAsync();
        try
        {
            await WaitForSetAsync(snapshotRead);
            Assert.True(viewModel.TryRenameNote(viewModel.SelectedNote!, "renamed.md"));
        }
        finally
        {
            releaseSnapshot.Set();
        }

        await refresh;
        await WaitForIndexAsync(viewModel);
        Assert.Contains(viewModel.NotesView, note => note.SourceFilePath == published);
        Assert.DoesNotContain(viewModel.NotesView, note => note.SourceFilePath == original);
        Assert.Equal(Path.Combine(folder.Path, "renamed.md"), viewModel.SelectedNote?.SourceFilePath);
    }

    [Fact]
    public async Task Refresh_WhenSaveFinishesAfterTheScan_PreservesSavedTagsAndNewNotes()
    {
        using var folder = new TemporaryNoteFolder();
        var notePath = folder.WriteNote("tags.md", "tags:\n  - before\n\nOriginal");
        using var snapshotRead = new ManualResetEventSlim();
        using var releaseSnapshot = new ManualResetEventSlim();
        var scans = 0;
        using var viewModel = new MainViewModel(path =>
        {
            var snapshot = MarkdownFolderService.LoadFolder(path);
            if (Interlocked.Increment(ref scans) == 2)
            {
                snapshotRead.Set();
                if (!releaseSnapshot.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("The test did not release refresh.");
                }
            }

            return snapshot;
        });

        await viewModel.LoadMarkdownFolderAsync(folder.Path, notePath);
        await WaitForIndexAsync(viewModel);
        var original = viewModel.SelectedNote!;
        var newPath = folder.WriteNote("external.md", "Created externally");
        var refresh = viewModel.RefreshMarkdownFolderAsync();
        await WaitForSetAsync(snapshotRead);
        try
        {
            original.PlainTextContent = "tags:\n  - after\n\nSaved edit";
            Assert.True(viewModel.TrySaveSelectedNote());
            await WaitForIndexAsync(viewModel);
        }
        finally
        {
            releaseSnapshot.Set();
        }

        await refresh;
        await WaitForIndexAsync(viewModel);
        Assert.Same(original, viewModel.SelectedNote);
        Assert.Contains(viewModel.NavigationItems, item => item.FilterKey == "after");
        Assert.DoesNotContain(viewModel.NavigationItems, item => item.FilterKey == "before");
        Assert.Contains(viewModel.NotesView, note => note.SourceFilePath == newPath);
    }

    [Fact]
    public async Task Refresh_WhenANoteIsUnreadable_RetriesAndRetainsTheLastGoodRow()
    {
        using var folder = new TemporaryNoteFolder();
        var lockedPath = folder.WriteNote("locked.md", "Initial note");
        var availablePath = folder.WriteNote("other.md", "Other note");
        var scans = 0;
        using var viewModel = new MainViewModel(path =>
        {
            Interlocked.Increment(ref scans);
            return MarkdownFolderService.LoadFolder(path);
        });
        await viewModel.LoadMarkdownFolderAsync(folder.Path, availablePath);
        await WaitForIndexAsync(viewModel);
        var original = viewModel.NotesView.Single(note => note.SourceFilePath == lockedPath);

        using (var exclusive = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await viewModel.RefreshMarkdownFolderAsync();
            await WaitForIndexAsync(viewModel);

            Assert.Equal(3, scans);
            Assert.Contains(original, viewModel.NotesView);
            Assert.Contains("unreadable", viewModel.StatusText);
        }

        File.WriteAllText(lockedPath, "Readable again");
        await viewModel.RefreshMarkdownFolderAsync();
        Assert.NotSame(original, viewModel.NotesView.Single(note => note.SourceFilePath == lockedPath));
        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task PluginRefreshRetriesTheListingWithoutReplayingTheCompletedOperation()
    {
        using var folder = new TemporaryNoteFolder();
        folder.WriteNote("first.md", "first");
        var scans = 0;
        using var model = new MainViewModel(path =>
        {
            if (++scans == 2)
            {
                throw new IOException("Temporary enumeration failure.");
            }
            return MarkdownFolderService.LoadFolder(path);
        });
        await model.LoadMarkdownFolderAsync(folder.Path);
        await WaitForIndexAsync(model);
        folder.WriteNote("incoming.md", "new");
        var context = new NoteManager.Plugins.PluginHostContext(folder.Path, folder.Path,
            _ => Task.FromResult(true), _ => { }, RefreshDocumentsAsync: model.RefreshPluginDocumentsAsync);
        Assert.True(await context.TryRefreshDocumentsAsync(default));
        Assert.Equal(3, scans);
        Assert.False(model.CanRetryFolderRefresh);
        Assert.Contains(model.NotesView, note => note.FileName == "incoming.md");
        await WaitForIndexAsync(model);
    }

    [Fact]
    public async Task DesktopRefresh_PublishesRowsWithTheNewIndexAndKeepsNavigationDuringTheRead()
    {
        using var folder = new TemporaryNoteFolder();
        var first = folder.WriteNote("first.md", "First");
        var second = folder.WriteNote("second.md", "Second");
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var pause = false;
        using var model = new MainViewModel(path =>
        {
            if (pause && path == first)
            {
                started.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
            }
            return MarkdownFileRevision.Read(path);
        });
        model.UseDesktopNavigation();
        await model.LoadMarkdownFolderAsync(folder.Path, first);
        await WaitForIndexAsync(model);
        folder.WriteNote("added.md", "milestones");
        pause = true;
        var refresh = model.RefreshMarkdownFolderAsync();
        try
        {
            await WaitForSetAsync(started);
            // The old index can still be searched while the replacement is staged.
            Assert.Equal(2, model.NotesView.Count);
            var notifications = new List<string?>();
            model.PropertyChanged += (_, args) => notifications.Add(args.PropertyName);
            await model.SelectNoteAsync(model.NotesView.Single(note => note.SourceFilePath == second));
            // The desktop binds to SelectedNote, so a method-name notification is insufficient.
            Assert.Contains(nameof(model.SelectedNote), notifications);
        }
        finally
        {
            release.Set();
        }
        await refresh;
        await WaitForIndexAsync(model);
        Assert.Equal(3, model.NotesView.Count);
        Assert.Equal(second, model.SelectedNote?.SourceFilePath);
        Assert.Equal("Second", model.SelectedNote?.PlainTextContent);
        var results = NoteSearchIndexService.Search(folder.Path, "body:milestones", 10, default);
        Assert.Equal("added.md", Assert.Single(results.Hits).Name);
    }

    private static async Task WaitForSetAsync(ManualResetEventSlim gate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!gate.IsSet && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.True(gate.IsSet, "The controlled folder load did not reach its synchronization point.");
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
            // Clear test-owned SQLite handles before removing the isolated vault directory.
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
