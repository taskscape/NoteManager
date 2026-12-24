using System.Diagnostics;
using Microsoft.Data.Sqlite;
using NoteManager.App.Models;
using NoteManager.App.Services;
using NoteManager.App.ViewModels;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Database")]
public sealed class PdfDropImportViewModelTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownCancellation_PreservesTheDraftAndDiscardsAnUnfinishedImport(bool importAsDocument)
    {
        var root = CreateTestRoot();
        var vault = Directory.CreateDirectory(Path.Combine(root, "vault")).FullName;
        var notePath = Path.Combine(vault, "plan.md");
        var source = Path.Combine(root, "Report.pdf");
        File.WriteAllText(notePath, "original note");
        File.WriteAllText(source, "PDF content");
        using var copied = new ManualResetEventSlim();
        using var continueImport = new ManualResetEventSlim();
        using var viewModel = new MainViewModel(() =>
        {
            copied.Set();
            continueImport.Wait(TimeSpan.FromSeconds(10));
        });
        Task? import = null;
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vault, notePath);
            await WaitForIndexAsync(viewModel);
            var note = viewModel.SelectedNote!;
            note.PlainTextContent = "draft to preserve";
            import = importAsDocument
                ? viewModel.ImportPdfDocumentsAsync([source])
                : viewModel.TryImportPdfFilesAsync(note, [source], insertionIndex: null);
            Assert.True(copied.Wait(TimeSpan.FromSeconds(10)));

            var drain = viewModel.PauseAndWaitForPdfImportsAsync();
            Assert.True(viewModel.TrySaveVaultDrafts());
            viewModel.CancelPendingPdfImports();
            Assert.False(drain.IsCompleted);
            Assert.Equal("draft to preserve", File.ReadAllText(notePath));

            continueImport.Set();
            await drain.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(File.Exists(Path.Combine(vault, "Report.pdf")));
            Assert.Empty(Directory.EnumerateFiles(vault, ".notemanager-pdf-*.tmp"));
            Assert.Equal("draft to preserve", File.ReadAllText(notePath));
            if (import is Task<bool> embedding)
            {
                Assert.False(await embedding);
            }
        }
        finally
        {
            continueImport.Set();
            if (import is not null)
            {
                await import.WaitAsync(TimeSpan.FromSeconds(10));
            }

            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShutdownDrain_WaitsForImportAndPreventsNewCopies(bool importAsDocument)
    {
        var root = CreateTestRoot();
        var vault = Directory.CreateDirectory(Path.Combine(root, "vault")).FullName;
        var notePath = Path.Combine(vault, "plan.md");
        var source = Path.Combine(root, "Report.pdf");
        var blockedSource = Path.Combine(root, "Late.pdf");
        File.WriteAllText(notePath, "original note");
        File.WriteAllText(source, "PDF content");
        File.WriteAllText(blockedSource, "late PDF content");
        using var copied = new ManualResetEventSlim();
        using var continueImport = new ManualResetEventSlim();
        using var viewModel = new MainViewModel(() =>
        {
            copied.Set();
            continueImport.Wait(TimeSpan.FromSeconds(10));
        });
        Task? import = null;
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vault, notePath);
            await WaitForIndexAsync(viewModel);
            var note = viewModel.SelectedNote!;
            import = importAsDocument
                ? viewModel.ImportPdfDocumentsAsync([source])
                : viewModel.ImportPdfFilesAsync(note, [source], insertionIndex: null);
            Assert.True(copied.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal("original note", File.ReadAllText(notePath));

            var drain = viewModel.PauseAndWaitForPdfImportsAsync();
            Assert.False(drain.IsCompleted);
            Assert.Empty(await viewModel.ImportPdfDocumentsAsync([blockedSource]));
            await viewModel.ImportPdfFilesAsync(note, [blockedSource], insertionIndex: null);
            Assert.False(File.Exists(Path.Combine(vault, "Late.pdf")));

            continueImport.Set();
            await drain.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(viewModel.TrySaveVaultDrafts());
            Assert.True(File.Exists(Path.Combine(vault, "Report.pdf")));
            Assert.Equal(!importAsDocument, File.ReadAllText(notePath).Contains("![[./Report.pdf]]", StringComparison.Ordinal));
            Assert.Empty(Directory.EnumerateFiles(vault, ".notemanager-pdf-*.tmp"));
            await WaitForIndexAsync(viewModel);
        }
        finally
        {
            continueImport.Set();
            if (import is not null)
            {
                await import.WaitAsync(TimeSpan.FromSeconds(10));
            }

            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReloadingConflictedImport_RemovesOnlyTheUnreferencedCopy(bool referencedByAnotherNote)
    {
        var testRoot = CreateTestRoot();
        var vault = Directory.CreateDirectory(Path.Combine(testRoot, "vault")).FullName;
        var source = Path.Combine(testRoot, "Report draft.pdf");
        var copy = Path.Combine(vault, "Report draft.pdf");
        var target = Path.Combine(vault, "target.md");
        File.WriteAllText(source, "PDF content");
        File.WriteAllText(target, "original note");

        using var viewModel = new MainViewModel();
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vault, target);
            await WaitForIndexAsync(viewModel);
            File.WriteAllText(target, "external revision");

            await viewModel.ImportPdfFilesAsync(viewModel.SelectedNote!, [source], insertionIndex: null);
            Assert.True(viewModel.HasPendingSaveConflict);
            Assert.True(File.Exists(copy));
            if (referencedByAnotherNote)
            {
                File.WriteAllText(Path.Combine(vault, "external.md"), "[Report](Report%20draft.pdf)");
            }

            Assert.True(viewModel.TryReloadSelectedNoteAfterSaveConflict());
            await WaitForIndexAsync(viewModel);
            Assert.Equal("external revision", viewModel.SelectedNote!.PlainTextContent);
            Assert.Equal(referencedByAnotherNote, File.Exists(copy));
            Assert.True(File.Exists(source));
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task ImportPdfFilesAsync_UnselectedTarget_EmbedsOnlyInTargetNote()
    {
        var testRoot = CreateTestRoot();
        var vaultRoot = Directory.CreateDirectory(Path.Combine(testRoot, "vault")).FullName;
        var outsideRoot = Directory.CreateDirectory(Path.Combine(testRoot, "outside")).FullName;
        var firstNotePath = Path.Combine(vaultRoot, "first.md");
        var secondNotePath = Path.Combine(vaultRoot, "second.md");
        var sourcePath = Path.Combine(outsideRoot, "Report.pdf");
        File.WriteAllText(firstNotePath, "# First note");
        File.WriteAllText(secondNotePath, "# Second note");
        File.WriteAllText(sourcePath, "dropped PDF");

        using var viewModel = new MainViewModel();
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vaultRoot, firstNotePath);
            await WaitForIndexAsync(viewModel);
            var firstNote = Assert.Single(
                viewModel.NotesView,
                note => note.FileName == "first.md");
            var targetNote = Assert.Single(
                viewModel.NotesView,
                note => note.FileName == "second.md");
            // Select A explicitly so the import exercises the unselected-row target B.
            viewModel.SelectedNote = firstNote;
            Assert.Same(firstNote, viewModel.SelectedNote);

            // A row drop supplies the unselected row and no caret, which appends exactly one embed to it.
            await viewModel.ImportPdfFilesAsync(targetNote, [sourcePath], insertionIndex: null);
            await WaitForIndexAsync(viewModel);

            // Index refresh can rehydrate the item, so assert the selected note's stable file identity.
            Assert.Equal("second.md", viewModel.SelectedNote?.FileName);
            Assert.Equal("# First note", firstNote.PlainTextContent);
            Assert.Equal("# First note", File.ReadAllText(firstNotePath));
            Assert.Equal(1, CountEmbeds(targetNote.PlainTextContent));
            Assert.Equal(1, CountEmbeds(File.ReadAllText(secondNotePath)));
            Assert.Contains("![[./Report.pdf]]", targetNote.PlainTextContent);
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task ImportPdfFilesAsync_UnselectedTargetWithUnsavedConflict_PreservesCurrentDraft()
    {
        var testRoot = CreateTestRoot();
        var vaultRoot = Directory.CreateDirectory(Path.Combine(testRoot, "vault")).FullName;
        var outsideRoot = Directory.CreateDirectory(Path.Combine(testRoot, "outside")).FullName;
        var firstNotePath = Path.Combine(vaultRoot, "first.md");
        var secondNotePath = Path.Combine(vaultRoot, "second.md");
        var sourcePath = Path.Combine(outsideRoot, "Report.pdf");
        File.WriteAllText(firstNotePath, "# First note");
        File.WriteAllText(secondNotePath, "# Second note");
        File.WriteAllText(sourcePath, "dropped PDF");

        using var viewModel = new MainViewModel();
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vaultRoot, firstNotePath);
            await WaitForIndexAsync(viewModel);
            var firstNote = Assert.Single(
                viewModel.NotesView,
                note => note.FileName == "first.md");
            var targetNote = Assert.Single(
                viewModel.NotesView,
                note => note.FileName == "second.md");
            viewModel.SelectedNote = firstNote;
            firstNote.PlainTextContent = "# Unsaved draft";
            // An external revision forces selection to reject saving A before it can switch to B.
            File.WriteAllText(firstNotePath, "# External revision");

            await viewModel.ImportPdfFilesAsync(targetNote, [sourcePath], insertionIndex: null);

            Assert.Same(firstNote, viewModel.SelectedNote);
            Assert.Equal("# Unsaved draft", firstNote.PlainTextContent);
            Assert.Equal("# Second note", File.ReadAllText(secondNotePath));
            Assert.False(File.Exists(Path.Combine(vaultRoot, "Report.pdf")));
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task ImportPdfFilesAsync_SaveDuringPausedImport_EmbedsAndPreservesCopy()
    {
        var testRoot = CreateTestRoot();
        var vaultRoot = Directory.CreateDirectory(Path.Combine(testRoot, "vault")).FullName;
        var outsideRoot = Directory.CreateDirectory(Path.Combine(testRoot, "outside")).FullName;
        var notePath = Path.Combine(vaultRoot, "plan.md");
        var sourcePath = Path.Combine(outsideRoot, "Report.pdf");
        var copiedPath = Path.Combine(vaultRoot, "Report.pdf");
        File.WriteAllText(notePath, "# Original plan");
        File.WriteAllText(sourcePath, "dropped PDF");

        using var postCopyReached = new ManualResetEventSlim();
        using var continueImport = new ManualResetEventSlim();
        var viewModel = new MainViewModel(() =>
        {
            // Pause after the owned file exists to reproduce an index restart before its continuation.
            postCopyReached.Set();
            continueImport.Wait(TimeSpan.FromSeconds(10));
        });
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vaultRoot);
            await WaitForIndexAsync(viewModel);
            var note = Assert.Single(viewModel.NotesView);

            var importTask = viewModel.ImportPdfFilesAsync(note, [sourcePath], insertionIndex: null);
            Assert.True(postCopyReached.Wait(TimeSpan.FromSeconds(10)));

            // An ordinary save restarts indexing but must not make this same-vault import obsolete.
            note.PlainTextContent = "# Saved before import continuation";
            Assert.True(viewModel.TrySaveSelectedNote());
            continueImport.Set();
            await importTask;
            // Wait for the import save's index run before releasing this vault's SQLite files.
            await WaitForIndexAsync(viewModel);

            Assert.True(File.Exists(copiedPath));
            Assert.Contains("![[./Report.pdf]]", note.PlainTextContent);
            Assert.Contains("![[./Report.pdf]]", File.ReadAllText(notePath));
        }
        finally
        {
            // Always release the worker so a failed assertion cannot leave a background task blocked.
            continueImport.Set();
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(testRoot);
        }
    }

    [Fact]
    public async Task ImportPdfFilesAsync_RenameDuringPausedImport_EmbedsInRenamedNote()
    {
        var testRoot = CreateTestRoot();
        var vaultRoot = Directory.CreateDirectory(Path.Combine(testRoot, "vault")).FullName;
        var outsideRoot = Directory.CreateDirectory(Path.Combine(testRoot, "outside")).FullName;
        var sourcePath = Path.Combine(outsideRoot, "Report.pdf");
        var copiedPath = Path.Combine(vaultRoot, "Report.pdf");
        File.WriteAllText(Path.Combine(vaultRoot, "plan.md"), "# Original plan");
        File.WriteAllText(sourcePath, "dropped PDF");

        using var postCopyReached = new ManualResetEventSlim();
        using var continueImport = new ManualResetEventSlim();
        var viewModel = new MainViewModel(() =>
        {
            // Hold the continuation so rename starts its normal background index while the copy is in flight.
            postCopyReached.Set();
            continueImport.Wait(TimeSpan.FromSeconds(10));
        });
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vaultRoot);
            await WaitForIndexAsync(viewModel);
            var note = Assert.Single(viewModel.NotesView);

            var importTask = viewModel.ImportPdfFilesAsync(note, [sourcePath], insertionIndex: null);
            Assert.True(postCopyReached.Wait(TimeSpan.FromSeconds(10)));

            // Renaming keeps the same note object and vault, so it must not discard the import.
            Assert.True(viewModel.TryRenameNote(note, "Renamed plan"));
            continueImport.Set();
            await importTask;
            // Wait for the import save's index run before releasing this vault's SQLite files.
            await WaitForIndexAsync(viewModel);

            var renamedPath = Path.Combine(vaultRoot, "Renamed plan.md");
            Assert.True(File.Exists(copiedPath));
            Assert.True(File.Exists(renamedPath));
            Assert.Contains("![[./Report.pdf]]", note.PlainTextContent);
            Assert.Contains("![[./Report.pdf]]", File.ReadAllText(renamedPath));
        }
        finally
        {
            // Always release the worker so a failed assertion cannot leave a background task blocked.
            continueImport.Set();
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(testRoot);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportPdfFilesAsync_RefreshReplacingAnUnchangedNotePreservesTheEmbed(bool refreshBeforeCopy)
    {
        var root = CreateTestRoot();
        var vault = Directory.CreateDirectory(Path.Combine(root, "vault")).FullName;
        var path = Path.Combine(vault, "Plan.md");
        var source = Path.Combine(root, "Report.pdf");
        const string markdown = "Before\n\nAfter";
        const int caret = 8;
        File.WriteAllText(path, markdown);
        File.WriteAllText(source, "PDF bytes");

        using var copyReached = new ManualResetEventSlim();
        using var finishCopy = new ManualResetEventSlim();
        using var viewModel = new MainViewModel(() =>
        {
            copyReached.Set();
            if (!finishCopy.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new IOException("The PDF import did not resume.");
            }
        });
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vault, path);
            await WaitForIndexAsync(viewModel);
            var original = Assert.IsType<NoteItem>(viewModel.SelectedNote);
            var target = viewModel.CreateSelectedNoteOperationTarget()!;
            if (refreshBeforeCopy)
            {
                await viewModel.RefreshMarkdownFolderAsync();
            }

            var importing = refreshBeforeCopy
                ? viewModel.ImportPdfFilesAsync(target, [source], caret, markdown)
                : viewModel.ImportPdfFilesAsync(original, [source], caret);
            try
            {
                Assert.True(copyReached.Wait(TimeSpan.FromSeconds(10)));
                if (!refreshBeforeCopy)
                {
                    await viewModel.RefreshMarkdownFolderAsync();
                }

                Assert.NotSame(original, viewModel.SelectedNote);
                Assert.Equal(markdown, viewModel.SelectedNote!.PlainTextContent);
            }
            finally
            {
                finishCopy.Set();
                await importing;
            }

            await WaitForIndexAsync(viewModel);
            Assert.Equal("Before\n\n![[./Report.pdf]]\n\nAfter", File.ReadAllText(path));
            Assert.Equal("PDF bytes", File.ReadAllText(Path.Combine(vault, "Report.pdf")));
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task ImportPdfFilesAsync_VaultSwitchDuringPausedImport_RollsBackOwnedCopy()
    {
        var testRoot = CreateTestRoot();
        var firstVaultRoot = Directory.CreateDirectory(Path.Combine(testRoot, "first-vault")).FullName;
        var secondVaultRoot = Directory.CreateDirectory(Path.Combine(testRoot, "second-vault")).FullName;
        var outsideRoot = Directory.CreateDirectory(Path.Combine(testRoot, "outside")).FullName;
        var firstNotePath = Path.Combine(firstVaultRoot, "plan.md");
        var sourcePath = Path.Combine(outsideRoot, "Report.pdf");
        var copiedPath = Path.Combine(firstVaultRoot, "Report.pdf");
        File.WriteAllText(firstNotePath, "# First vault");
        File.WriteAllText(Path.Combine(secondVaultRoot, "other.md"), "# Second vault");
        File.WriteAllText(sourcePath, "dropped PDF");

        using var postCopyReached = new ManualResetEventSlim();
        using var continueImport = new ManualResetEventSlim();
        var viewModel = new MainViewModel(() =>
        {
            // Pause after copying so the completed vault switch is the sole cancellation cause.
            postCopyReached.Set();
            continueImport.Wait(TimeSpan.FromSeconds(10));
        });
        try
        {
            await viewModel.LoadMarkdownFolderAsync(firstVaultRoot);
            await WaitForIndexAsync(viewModel);
            var firstVaultNote = Assert.Single(viewModel.NotesView);

            var importTask = viewModel.ImportPdfFilesAsync(firstVaultNote, [sourcePath], insertionIndex: null);
            Assert.True(postCopyReached.Wait(TimeSpan.FromSeconds(10)));

            // A completed vault transition invalidates the original import and requires cleanup.
            await viewModel.LoadMarkdownFolderAsync(secondVaultRoot);
            await WaitForIndexAsync(viewModel);
            continueImport.Set();
            await importTask;

            Assert.False(File.Exists(copiedPath));
            Assert.DoesNotContain("![[./Report.pdf]]", File.ReadAllText(firstNotePath));
            Assert.Contains("PDF import cancelled because the notes folder", viewModel.StatusText);
        }
        finally
        {
            // Always release the worker so a failed assertion cannot leave a background task blocked.
            continueImport.Set();
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(testRoot);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ImportRollback_KeepsReplacedOrReferencedCopies(bool batchFails, bool replaceCopy)
    {
        var root = CreateTestRoot();
        var vault = Directory.CreateDirectory(Path.Combine(root, "vault")).FullName;
        var firstNote = Path.Combine(vault, "first.md");
        var otherNote = Path.Combine(vault, "other.md");
        var source = Path.Combine(root, "Report draft.pdf");
        var destination = Path.Combine(vault, "Report draft.pdf");
        File.WriteAllText(firstNote, "# First note");
        File.WriteAllText(otherNote, "# Other note");
        File.WriteAllText(source, "original");

        using var copyReached = new ManualResetEventSlim();
        using var finishCopy = new ManualResetEventSlim();
        var viewModel = new MainViewModel(() =>
        {
            copyReached.Set();
            if (!finishCopy.Wait(TimeSpan.FromSeconds(10)) || batchFails)
            {
                throw new IOException("The PDF batch did not complete.");
            }
        });
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vault, firstNote);
            await WaitForIndexAsync(viewModel);
            var importing = viewModel.ImportPdfFilesAsync(viewModel.SelectedNote!, [source], insertionIndex: null);
            Assert.True(copyReached.Wait(TimeSpan.FromSeconds(10)));

            if (replaceCopy)
            {
                var previousWriteTime = File.GetLastWriteTimeUtc(destination);
                var replacement = Path.Combine(vault, "replacement.tmp");
                File.WriteAllText(replacement, "replaced");
                File.SetLastWriteTimeUtc(replacement, previousWriteTime);
                File.Move(replacement, destination, overwrite: true);
            }
            else
            {
                File.WriteAllText(otherNote, "[Report](Report%20draft.pdf)");
            }

            if (!batchFails)
            {
                viewModel.SelectedNote = viewModel.NotesView.Single(note => note.SourceFilePath == otherNote);
            }

            finishCopy.Set();
            await importing;

            Assert.Equal(replaceCopy ? "replaced" : "original", File.ReadAllText(destination));
            Assert.Equal("# First note", File.ReadAllText(firstNote));
            Assert.Contains(batchFails ? "Could not embed" : "PDF import cancelled", viewModel.StatusText);
        }
        finally
        {
            finishCopy.Set();
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(root);
        }
    }

    [Theory]
    [InlineData("Alpha Beta", "Preface\nAlpha Beta", 10)]
    [InlineData("Remove this line\nAlpha Beta", "Alpha Beta", 4)]
    [InlineData("Plain text", "😀 Plain text", 1)]
    public async Task ImportPdfFilesAsync_ChangedTextAppendsAtTheEndOfTheLatestDraft(
        string original, string edited, int insertionIndex)
    {
        var root = CreateTestRoot();
        var vault = Directory.CreateDirectory(Path.Combine(root, "vault")).FullName;
        var notePath = Path.Combine(vault, "note.md");
        var source = Path.Combine(root, "Report.pdf");
        File.WriteAllText(notePath, original);
        File.WriteAllText(source, "PDF");

        using var copyReached = new ManualResetEventSlim();
        using var finishCopy = new ManualResetEventSlim();
        var viewModel = new MainViewModel(() =>
        {
            copyReached.Set();
            if (!finishCopy.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new IOException("The PDF import did not resume.");
            }
        });
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vault, notePath);
            await WaitForIndexAsync(viewModel);
            var note = viewModel.SelectedNote!;
            var importing = viewModel.ImportPdfFilesAsync(note, [source], insertionIndex);
            Assert.True(copyReached.Wait(TimeSpan.FromSeconds(10)));
            note.PlainTextContent = edited;
            finishCopy.Set();
            await importing;
            await WaitForIndexAsync(viewModel);

            var lineEnd = edited.Contains('\n') ? "\n" : Environment.NewLine;
            Assert.Equal($"{edited}{lineEnd}{lineEnd}![[./Report.pdf]]", File.ReadAllText(notePath));
        }
        finally
        {
            finishCopy.Set();
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task ImportPdfFilesAsync_LaterCopyFailureRemovesTheOwnedUnreferencedCopy()
    {
        var root = CreateTestRoot();
        var vault = Directory.CreateDirectory(Path.Combine(root, "vault")).FullName;
        var notePath = Path.Combine(vault, "note.md");
        var first = Path.Combine(root, "first.pdf");
        var second = Path.Combine(root, "second.pdf");
        File.WriteAllText(notePath, "# Note");
        File.WriteAllText(first, "first PDF");
        File.WriteAllText(second, "second PDF");
        var viewModel = new MainViewModel();
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vault, notePath);
            await WaitForIndexAsync(viewModel);
            using (File.Open(second, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                await viewModel.ImportPdfFilesAsync(viewModel.SelectedNote!, [first, second], insertionIndex: null);
            }

            Assert.Empty(Directory.GetFiles(vault, "*.pdf"));
            Assert.Equal("# Note", File.ReadAllText(notePath));
            Assert.Contains("Could not embed", viewModel.StatusText);
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task CaseDistinctPdfs_AreImportedAndBothPreviewed()
    {
        var root = CreateTestRoot();
        var sourceFolder = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var documentVault = Directory.CreateDirectory(Path.Combine(root, "documents")).FullName;
        var noteVault = Directory.CreateDirectory(Path.Combine(root, "notes")).FullName;
        var previewFolder = Directory.CreateDirectory(Path.Combine(noteVault, "attachments")).FullName;
        var notePath = Path.Combine(noteVault, "note.md");
        var sourcePaths = new[] { Path.Combine(sourceFolder, "Report.pdf"), Path.Combine(sourceFolder, "report.pdf") };
        var viewModel = new MainViewModel();
        try
        {
            if (!EnableCaseSensitiveNames(sourceFolder) || !EnableCaseSensitiveNames(previewFolder))
            {
                return;
            }

            File.WriteAllText(sourcePaths[0], "upper PDF");
            File.WriteAllText(sourcePaths[1], "lower PDF");
            File.WriteAllText(notePath, "# Note");
            await viewModel.LoadMarkdownFolderAsync(documentVault);
            await WaitForIndexAsync(viewModel);
            var imported = await viewModel.ImportPdfDocumentsAsync(sourcePaths);
            Assert.Equal(["upper PDF", "lower PDF"], imported.Select(pdf => File.ReadAllText(pdf.DestinationPath)));

            await viewModel.LoadMarkdownFolderAsync(noteVault, notePath);
            await WaitForIndexAsync(viewModel);
            await viewModel.ImportPdfFilesAsync(viewModel.SelectedNote!, sourcePaths, insertionIndex: null);
            await WaitForIndexAsync(viewModel);
            Assert.Equal(2, CountEmbeds(File.ReadAllText(notePath)));
            Assert.Equal(["lower PDF", "upper PDF"], Directory.GetFiles(noteVault, "*.pdf").Select(File.ReadAllText).Order());

            var upper = Path.Combine(previewFolder, "Report.pdf");
            var lower = Path.Combine(previewFolder, "report.pdf");
            File.Move(sourcePaths[0], upper);
            File.Move(sourcePaths[1], lower);
            foreach (var importedPath in Directory.GetFiles(noteVault, "*.pdf"))
            {
                File.Delete(importedPath);
            }

            File.WriteAllText(notePath, "![[Report.pdf]]\n![[report.pdf]]\n![[attachments/Report.pdf]]");
            var preview = Assert.Single(MarkdownFolderService.LoadFolder(noteVault).Notes);
            Assert.Equal([upper, lower], preview.EmbeddedMediaReferences.Select(reference => reference.ResolvedPath));

            var upperFolder = Directory.CreateDirectory(Path.Combine(previewFolder, "Files")).FullName;
            var lowerFolder = Directory.CreateDirectory(Path.Combine(previewFolder, "files")).FullName;
            File.WriteAllText(Path.Combine(upperFolder, "Report.pdf"), "neighbor PDF");
            var intended = Path.Combine(lowerFolder, "Report.pdf");
            File.WriteAllText(intended, "intended PDF");
            var nestedNote = Path.Combine(upperFolder, "nested.md");
            var nestedImport = PdfDropImportService.Import(intended, noteVault, nestedNote);
            File.WriteAllText(nestedNote, nestedImport.MarkdownEmbed);

            var nestedPreview = MarkdownFolderService.LoadFolder(noteVault).Notes.Single(note => note.SourceFilePath == nestedNote);
            Assert.Equal(intended, Assert.Single(nestedPreview.EmbeddedMediaReferences).ResolvedPath);
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task ImportPdfFilesAsync_ExternalCollision_UpdatesAndSavesTargetNote()
    {
        var testRoot = Path.Combine(
            Path.GetTempPath(),
            $"NoteManager.App.Tests.{Guid.NewGuid():N}");
        var vaultRoot = Directory.CreateDirectory(
            Path.Combine(testRoot, "vault")).FullName;
        var noteRoot = Directory.CreateDirectory(
            Path.Combine(vaultRoot, "projects")).FullName;
        var outsideRoot = Directory.CreateDirectory(
            Path.Combine(testRoot, "outside")).FullName;
        var notePath = Path.Combine(noteRoot, "plan.md");
        var sourcePath = Path.Combine(outsideRoot, "Report.pdf");
        var copiedPath = Path.Combine(vaultRoot, "Report (1).pdf");

        File.WriteAllText(notePath, "# Plan");
        File.WriteAllText(Path.Combine(vaultRoot, "Report.pdf"), "existing");
        File.WriteAllText(sourcePath, "dropped");

        using var viewModel = new MainViewModel();
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vaultRoot);
            await WaitForIndexAsync(viewModel);
            var note = Assert.Single(viewModel.NotesView);

            await viewModel.ImportPdfFilesAsync(
                note,
                [sourcePath],
                insertionIndex: null);
            await WaitForIndexAsync(viewModel);

            Assert.True(File.Exists(copiedPath));
            Assert.Equal("dropped", File.ReadAllText(copiedPath));
            Assert.Contains("![[../Report (1).pdf]]", note.PlainTextContent);
            Assert.Contains("![[../Report (1).pdf]]", File.ReadAllText(notePath));
            Assert.Contains(
                note.EmbeddedMediaReferences,
                reference => reference.Kind == EmbeddedMediaKind.Pdf
                             && string.Equals(
                                 reference.ResolvedPath,
                                 copiedPath,
                                 StringComparison.OrdinalIgnoreCase));
            Assert.False(note.IsDirty);
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ImportDroppedAttachmentsAsync_RejectsMissingSourceBeforeCopying()
    {
        var root = CreateTestRoot();
        try
        {
            var vault = Directory.CreateDirectory(Path.Combine(root, "vault")).FullName;
            var note = Path.Combine(vault, "note.md");
            var source = Path.Combine(root, "available.pdf");
            File.WriteAllText(note, "original");
            File.WriteAllText(source, "PDF");
            using var model = new MainViewModel();
            await model.LoadMarkdownFolderAsync(vault, note);
            await WaitForIndexAsync(model);
            await model.ImportDroppedAttachmentsAsync(model.SelectedNote!, [source, Path.Combine(root, "missing.pdf")], 0);
            Assert.Contains("missing.pdf", model.StatusText);
            Assert.False(File.Exists(Path.Combine(vault, "available.pdf")));
            Assert.Equal("original", File.ReadAllText(note));
        }
        finally
        {
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task ImportDroppedAttachmentsAsync_MixedFiles_CopiesBesideNestedNoteInDropOrder()
    {
        var root = CreateTestRoot();
        var vault = Directory.CreateDirectory(Path.Combine(root, "vault")).FullName;
        var projects = Directory.CreateDirectory(Path.Combine(vault, "projects")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(projects, "data")).FullName;
        var notePath = Path.Combine(projects, "plan.md");
        var wordSource = Path.Combine(root, "Brief.docx");
        var pdfSource = Path.Combine(root, "Report.pdf");
        var spreadsheetPath = Path.Combine(data, "Budget.xlsx");
        var existingWordPath = Path.Combine(projects, "Brief.docx");
        var copiedWordPath = Path.Combine(projects, "Brief 1.docx");
        var copiedPdfPath = Path.Combine(projects, "Report.pdf");
        var copiedSpreadsheetPath = Path.Combine(projects, "Budget.xlsx");
        string[] additionalFileNames = ["Legacy.DOC", "Finance.xls", "Pitch.ppt", "Slides.PPTX",
            "Sun.JPG", "Sea.jPeG", "Diagram.PNG", "Animation.GIF"];
        var additionalPaths = additionalFileNames.Select(fileName => Path.Combine(data, fileName)).ToArray();
        File.WriteAllText(notePath, "BeforeAfter");
        File.WriteAllText(wordSource, "dropped Word document");
        File.WriteAllText(pdfSource, "dropped PDF");
        File.WriteAllText(spreadsheetPath, "vault spreadsheet");
        File.WriteAllText(existingWordPath, "existing Word document");
        foreach (var path in additionalPaths)
        {
            File.WriteAllText(path, "vault document");
        }

        using var viewModel = new MainViewModel();
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vault, notePath);
            await WaitForIndexAsync(viewModel);

            await viewModel.ImportDroppedAttachmentsAsync(
                viewModel.SelectedNote!,
                [wordSource, pdfSource, spreadsheetPath, .. additionalPaths],
                insertionIndex: "Before".Length);
            await WaitForIndexAsync(viewModel);

            Assert.Contains("Embedded", viewModel.StatusText);
            Assert.Equal("existing Word document", File.ReadAllText(existingWordPath));
            Assert.Equal("dropped Word document", File.ReadAllText(copiedWordPath));
            Assert.Equal("dropped PDF", File.ReadAllText(copiedPdfPath));
            Assert.Equal("vault spreadsheet", File.ReadAllText(spreadsheetPath));
            Assert.Equal("vault spreadsheet", File.ReadAllText(copiedSpreadsheetPath));
            Assert.Empty(Directory.GetFiles(vault));
            Assert.All(additionalPaths, path => Assert.Equal("vault document", File.ReadAllText(path)));
            var additionalCopies = additionalFileNames.Select(name => Path.Combine(projects, name)).ToArray();
            Assert.All(additionalCopies, path => Assert.Equal("vault document", File.ReadAllText(path)));

            string[] expectedLines =
            [
                "Before", "", "![[./Brief 1.docx]]", "![[./Report.pdf]]", "![[./Budget.xlsx]]",
                .. additionalFileNames.Select(fileName => $"![[./{fileName}]]"), "", "After"
            ];
            var expectedMarkdown = string.Join(Environment.NewLine, expectedLines);
            Assert.Equal(expectedMarkdown, File.ReadAllText(notePath));

            var note = viewModel.SelectedNote!;
            Assert.Equal(expectedMarkdown, note.PlainTextContent);
            Assert.False(note.IsDirty);
            Assert.Equal(
                [copiedWordPath, copiedPdfPath, copiedSpreadsheetPath, .. additionalCopies],
                note.EmbeddedMediaReferences.Select(reference => reference.ResolvedPath));
            Assert.Equal(
                [EmbeddedMediaKind.Document, EmbeddedMediaKind.Pdf, .. Enumerable.Repeat(EmbeddedMediaKind.Document, 5),
                    .. Enumerable.Repeat(EmbeddedMediaKind.Image, 4)],
                note.EmbeddedMediaReferences.Select(reference => reference.Kind));
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task DroppingSameFolderFileAndNamesakesClaimsSuccessiveFreeNamesWithoutReplacingSources()
    {
        var root = CreateTestRoot();
        var vault = Directory.CreateDirectory(Path.Combine(root, "vault")).FullName;
        var notePath = Path.Combine(vault, "plan.md");
        var local = Path.Combine(vault, "map #1.png");
        var external = Path.Combine(root, "map #1.png");
        var other = Path.Combine(vault, "map #1 1.png");
        Directory.CreateDirectory(Path.Combine(vault, "map #1 2.png"));
        File.WriteAllText(notePath, "One\nTwo");
        File.WriteAllText(local, "local");
        File.WriteAllText(external, "external");
        File.WriteAllText(other, "keep");
        using var viewModel = new MainViewModel();
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vault, notePath);
            await WaitForIndexAsync(viewModel);
            await viewModel.ImportDroppedAttachmentsAsync(viewModel.SelectedNote!, [local, external, notePath], 4);
            await WaitForIndexAsync(viewModel);

            Assert.Equal("One\n\n![[./map %231 3.png]]\n![[./map %231 4.png]]\n\nTwo", File.ReadAllText(notePath));
            Assert.Equal("keep", File.ReadAllText(other));
            Assert.Equal("local", File.ReadAllText(local));
            Assert.Equal("external", File.ReadAllText(external));
            var copies = viewModel.SelectedNote!.EmbeddedMediaReferences.Select(media => media.ResolvedPath!).ToArray();
            Assert.Equal([Path.Combine(vault, "map #1 3.png"), Path.Combine(vault, "map #1 4.png")], copies);
            Assert.Equal(["local", "external"], copies.Select(File.ReadAllText));
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(root);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportPickedAttachmentsAsync_SelectionChanges_UsesCapturedNoteAndChecksCaret(bool contentChanged)
    {
        var root = CreateTestRoot();
        var vault = Directory.CreateDirectory(Path.Combine(root, "vault")).FullName;
        var notePath = Path.Combine(vault, "plan.md");
        var otherNotePath = Path.Combine(vault, "other.md");
        const string originalMarkdown = "Before\n\nAfter";
        const string editedMarkdown = "Before\n\nNew paragraph\n\nAfter";
        const int insertionIndex = 8;
        string[] fileNames = ["Brief.DOC", "Notes.docx", "Budget.XLS", "March.xlsx", "Agenda.PpT", "Slides.pptx", "Report.PDF"];
        var sourcePaths = fileNames.Select(fileName => Path.Combine(root, fileName)).ToArray();
        File.WriteAllText(notePath, originalMarkdown);
        File.WriteAllText(otherNotePath, "# Other note");
        foreach (var path in sourcePaths)
        {
            File.WriteAllText(path, Path.GetFileName(path));
        }

        using var viewModel = new MainViewModel();
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vault, notePath);
            await WaitForIndexAsync(viewModel);
            var target = viewModel.CreateSelectedNoteOperationTarget()!;
            if (contentChanged)
            {
                viewModel.SelectedNote!.PlainTextContent = editedMarkdown;
            }

            viewModel.SelectedNote = viewModel.NotesView.Single(note => note.SourceFilePath == otherNotePath);
            Assert.Equal(otherNotePath, viewModel.SelectedNote!.SourceFilePath);

            await viewModel.ImportPickedAttachmentsAsync(target, sourcePaths, insertionIndex, originalMarkdown);
            await WaitForIndexAsync(viewModel);

            var embeds = string.Join("\n", fileNames.Select(fileName => $"![[./{fileName}]]"));
            var expectedMarkdown = contentChanged
                ? $"{editedMarkdown}\n\n{embeds}"
                : $"Before\n\n{embeds}\n\nAfter";
            Assert.Equal(expectedMarkdown, File.ReadAllText(notePath));
            Assert.Equal("# Other note", File.ReadAllText(otherNotePath));
            var note = viewModel.NotesView.Single(note => note.SourceFilePath == notePath);
            Assert.Equal(fileNames, note.EmbeddedMediaReferences.Select(reference => reference.FileName));
            Assert.Equal(
                Enumerable.Repeat(EmbeddedMediaKind.Document, 6).Append(EmbeddedMediaKind.Pdf),
                note.EmbeddedMediaReferences.Select(reference => reference.Kind));
            Assert.All(fileNames, fileName => Assert.Equal(fileName, File.ReadAllText(Path.Combine(vault, fileName))));
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task ImportDroppedAttachmentsAsync_FailedBatch_RemovesOwnedOfficeCopies()
    {
        var root = CreateTestRoot();
        var vault = Directory.CreateDirectory(Path.Combine(root, "vault")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(vault, "projects")).FullName;
        var notePath = Path.Combine(folder, "plan.md");
        var wordSource = Path.Combine(root, "Brief.docx");
        var spreadsheetSource = Path.Combine(root, "Budget.xlsx");
        var copiedWordPath = Path.Combine(folder, "Brief.docx");
        var copiedSpreadsheetPath = Path.Combine(folder, "Budget.xlsx");
        File.WriteAllText(notePath, "# Plan");
        File.WriteAllText(wordSource, "Word document");
        File.WriteAllText(spreadsheetSource, "spreadsheet");

        using var viewModel = new MainViewModel(() =>
        {
            Assert.True(File.Exists(copiedWordPath));
            Assert.True(File.Exists(copiedSpreadsheetPath));
            throw new IOException("The attachment batch did not complete.");
        });
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vault, notePath);
            await WaitForIndexAsync(viewModel);

            await viewModel.ImportDroppedAttachmentsAsync(
                viewModel.SelectedNote!,
                [wordSource, spreadsheetSource],
                insertionIndex: null);

            Assert.Contains("The attachment batch did not complete.", viewModel.StatusText);
            Assert.False(File.Exists(copiedWordPath));
            Assert.False(File.Exists(copiedSpreadsheetPath));
            Assert.True(File.Exists(wordSource));
            Assert.True(File.Exists(spreadsheetSource));
            Assert.Equal("# Plan", File.ReadAllText(notePath));
            Assert.Empty(viewModel.SelectedNote!.EmbeddedMediaReferences);
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            DeleteTestRoot(root);
        }
    }

    [Fact]
    public async Task ImportPdfDocumentsAsync_ExternalPdf_CopiesWithoutChangingTheSelectedNote()
    {
        var testRoot = Path.Combine(
            Path.GetTempPath(),
            $"NoteManager.App.Tests.{Guid.NewGuid():N}");
        var vaultRoot = Directory.CreateDirectory(
            Path.Combine(testRoot, "vault")).FullName;
        var outsideRoot = Directory.CreateDirectory(
            Path.Combine(testRoot, "outside")).FullName;
        var notePath = Path.Combine(vaultRoot, "plan.md");
        var sourcePath = Path.Combine(outsideRoot, "Report.pdf");

        File.WriteAllText(notePath, "# Existing plan");
        File.WriteAllText(sourcePath, "dropped PDF");

        using var viewModel = new MainViewModel();
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vaultRoot);
            await WaitForIndexAsync(viewModel);
            var selectedNote = Assert.Single(viewModel.NotesView);

            var imported = await viewModel.ImportPdfDocumentsAsync([sourcePath]);

            // Document imports leave the current Markdown untouched for the converter to create a separate counterpart.
            var importedPdf = Assert.Single(imported);
            Assert.True(importedPdf.WasCopied);
            Assert.Equal(Path.Combine(vaultRoot, "Report.pdf"), importedPdf.DestinationPath);
            Assert.Equal("# Existing plan", selectedNote.PlainTextContent);
            Assert.Equal("# Existing plan", File.ReadAllText(notePath));
            Assert.Contains("Imported 1 PDF document", viewModel.StatusText);
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ImportPdfFilesAsync_UnvisitedRowLoadsAndEmbedsThePdfInThatRow()
    {
        var vault = CreateTestRoot();
        try
        {
            var selectedPath = Path.Combine(vault, "current.md");
            var unvisitedPath = Path.Combine(vault, "unvisited.md");
            var pdfPath = Path.Combine(vault, "reference.pdf");
            File.WriteAllText(selectedPath, "Current note");
            File.WriteAllText(unvisitedPath, "Target note");
            File.SetLastWriteTimeUtc(unvisitedPath, DateTime.UtcNow.AddDays(-2));
            File.WriteAllText(pdfPath, "PDF fixture");
            using var viewModel = new MainViewModel();
            await viewModel.LoadMarkdownFolderAsync(vault, selectedPath);
            var target = viewModel.NotesView.Single(note => note.SourceFilePath == unvisitedPath);

            Assert.False(target.IsContentLoaded);
            Assert.True(viewModel.CanTargetPdfNote(target));
            await viewModel.ImportPdfFilesAsync(target, [pdfPath], insertionIndex: null);
            await WaitForIndexAsync(viewModel);

            Assert.Same(target, viewModel.SelectedNote);
            Assert.Contains("![[./reference.pdf]]", File.ReadAllText(unvisitedPath));
            Assert.Equal("Current note", File.ReadAllText(selectedPath));
        }
        finally
        {
            DeleteTestRoot(vault);
        }
    }

    [Fact]
    public async Task RefreshMarkdownFolderAsync_AddsConvertedNotesAndPreservesTheUnsavedSelection()
    {
        var testRoot = Path.Combine(
            Path.GetTempPath(),
            $"NoteManager.App.Tests.{Guid.NewGuid():N}");
        var vaultRoot = Directory.CreateDirectory(
            Path.Combine(testRoot, "vault")).FullName;
        var notePath = Path.Combine(vaultRoot, "plan.md");
        File.WriteAllText(notePath, "# Saved plan");

        using var viewModel = new MainViewModel();
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vaultRoot);
            await WaitForIndexAsync(viewModel);
            var selectedNote = Assert.Single(viewModel.NotesView);
            selectedNote.PlainTextContent = "# Unsaved draft";
            File.WriteAllText(
                Path.Combine(vaultRoot, "converted.md"),
                "background conversion search marker");

            await viewModel.RefreshMarkdownFolderAsync();
            await WaitForIndexAsync(viewModel);

            Assert.Same(selectedNote, viewModel.SelectedNote);
            Assert.True(selectedNote.IsDirty);
            Assert.Equal("# Unsaved draft", selectedNote.PlainTextContent);
            Assert.Equal("# Saved plan", File.ReadAllText(notePath));
            Assert.Contains(viewModel.NotesView, note => note.FileName == "converted.md");

            viewModel.SearchText = "background conversion search marker";
            await WaitForSearchAsync(viewModel);
            Assert.Contains(viewModel.NotesView, note => note.FileName == "converted.md");
        }
        finally
        {
            viewModel.Dispose();
            await DeleteIndexedTestRootAsync(testRoot);
        }
    }

    [Fact]
    public async Task EditingMarkdown_RefreshesMixedMediaPreviewsInEncounterOrder()
    {
        var testRoot = Path.Combine(
            Path.GetTempPath(),
            $"NoteManager.App.Tests.{Guid.NewGuid():N}");
        var vaultRoot = Directory.CreateDirectory(
            Path.Combine(testRoot, "vault")).FullName;
        var notePath = Path.Combine(vaultRoot, "plan.md");
        var imagePath = Path.Combine(vaultRoot, "diagram.png");
        var pdfPath = Path.Combine(vaultRoot, "appendix.pdf");
        File.WriteAllText(notePath, "# Plan");
        File.WriteAllText(imagePath, "image");
        File.WriteAllText(pdfPath, "pdf");

        using var viewModel = new MainViewModel();
        try
        {
            await viewModel.LoadMarkdownFolderAsync(vaultRoot);
            await WaitForIndexAsync(viewModel);
            var note = Assert.Single(viewModel.NotesView);

            note.PlainTextContent = "![[diagram.png]]\n![[appendix.pdf]]";
            await WaitForMediaReferencesAsync(note, expectedCount: 2);

            Assert.Equal(
                [EmbeddedMediaKind.Image, EmbeddedMediaKind.Pdf],
                note.EmbeddedMediaReferences.Select(reference => reference.Kind));

            note.PlainTextContent = string.Empty;
            await WaitForMediaReferencesAsync(note, expectedCount: 0);
        }
        finally
        {
            viewModel.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
            }
        }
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

    private static async Task WaitForMediaReferencesAsync(
        NoteManager.App.Models.NoteItem note,
        int expectedCount)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (note.EmbeddedMediaReferences.Length != expectedCount
               && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.Equal(expectedCount, note.EmbeddedMediaReferences.Length);
    }

    private static async Task WaitForSearchAsync(MainViewModel viewModel)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((!viewModel.IsSearchActive || viewModel.IsSearching) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.True(viewModel.IsSearchActive);
        Assert.False(viewModel.IsSearching);
    }

    private static async Task DeleteIndexedTestRootAsync(string testRoot)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            SqliteConnection.ClearAllPools();
            try
            {
                DeleteTestRoot(testRoot);
                return;
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                // A cancelled background query may still be closing its SQLite handle.
                await Task.Delay(50);
            }
        }
    }

    // Counting embeds verifies that a routed drop cannot append the same PDF more than once.
    private static int CountEmbeds(string content)
        => content.Split("![[", StringSplitOptions.None).Length - 1;

    private static bool EnableCaseSensitiveNames(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "fsutil.exe",
                ArgumentList = { "file", "SetCaseSensitiveInfo", path, "enable" },
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            process!.WaitForExit();
        }

        return FileSystemPathIdentity.GetComparer(path) == StringComparer.Ordinal;
    }

    // Shared cleanup keeps each race test isolated even when it creates more than one vault.
    private static string CreateTestRoot()
        => Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(),
                $"NoteManager.App.Tests.{Guid.NewGuid():N}"))
            .FullName;

    // SQLite pools are cleared by callers before removal because index tasks may have touched the vault.
    private static void DeleteTestRoot(string testRoot)
    {
        if (Directory.Exists(testRoot))
        {
            Directory.Delete(testRoot, recursive: true);
        }
    }
}
