using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using NoteManager.App.Models;
using NoteManager.App.Services;
using NoteManager.App.ViewModels;
using Xunit;

namespace NoteManager.App.Tests;

public sealed class StorageFollowUpTests
{
    [Theory]
    [InlineData("<!--\nUnfinished comment")]
    [InlineData("<pre>\nUnfinished preformatted example")]
    [InlineData("<script>\nUnfinished script block")]
    [Trait("Category", "Unit")]
    public void InsertionsStayOutsideUnfinishedLiteralBlocks(string literal)
    {
        var source = "Heading.\n\n" + literal;

        var tags = MarkdownTagEditorService.RewriteTagBlocks(source, ["new-tag"]);
        var attachment = AttachmentDropImportService.InsertMarkdownEmbeds(source, ["![[./Report.pdf]]"]);

        Assert.Equal(["new-tag"], MarkdownMetadataParser.ParseTags(tags));
        Assert.Equal(["./Report.pdf"], MarkdownMetadataParser.ParseInlineEmbeddedMediaEmbeds(attachment));
        Assert.EndsWith(literal, tags, StringComparison.Ordinal);
        Assert.EndsWith(literal, attachment, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AssignTagsPreservesAClosedCommentWithAnIllustrativeOpeningFence()
    {
        const string source = "Heading.\n\n<!--\n```\nOpening fence example.\n-->\n\nConclusion.";

        var tags = MarkdownTagEditorService.RewriteTagBlocks(source, ["reviewed"]);

        Assert.Equal(["reviewed"], MarkdownMetadataParser.ParseTags(tags));
        Assert.StartsWith(source, tags, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    public void AssignTagsPreservesAnAdjacentUnindentedMarkdownBullet(bool clearTags)
    {
        const string ordinaryBullet = "- Call Alice to confirm Production access.";
        const string markdown = $"Heading.\n\ntags:\n  - release\n{ordinaryBullet}";
        Assert.Equal(["release"], MarkdownMetadataParser.ParseTags(markdown));

        var updated = MarkdownTagEditorService.RewriteTagBlocks(markdown, clearTags ? [] : ["release", "today"]);

        Assert.EndsWith("\n" + ordinaryBullet, updated, StringComparison.Ordinal);
        Assert.Equal(clearTags ? [] : ["release", "today"], MarkdownMetadataParser.ParseTags(updated));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ImportReusesAnExistingFileReachedThroughACaseAlias()
    {
        using var root = new TestDirectory();
        var vault = Directory.CreateDirectory(Path.Combine(root.Path, "Vault")).FullName;
        var alias = Path.Combine(root.Path, "vault", "existing.pdf");
        var path = Path.Combine(vault, "existing.pdf");
        var note = Path.Combine(vault, "Plan.md");
        File.WriteAllText(path, "original PDF");
        File.WriteAllText(note, "Markdown");
        if (!File.Exists(alias))
        {
            // A case-sensitive host has no alias for this fixture.
            return;
        }

        var imported = AttachmentDropImportService.Import(alias, vault, note, pdfOnly: true);

        Assert.False(imported.WasCopied);
        Assert.Equal(path, imported.DestinationPath);
        Assert.Equal("./existing.pdf", imported.EmbedTarget);
        Assert.Single(Directory.EnumerateFiles(vault, "*.pdf"));
    }

    [Fact]
    [Trait("Category", "Database")]
    public async Task ModalEditsRejectAReplacementEvenWhenTheTagsMatch()
    {
        using var root = new TestDirectory();
        var path = Path.Combine(root.Path, "Plan.md");
        File.WriteAllText(path, "Original plan.");
        using var viewModel = new MainViewModel();
        Assert.True(await viewModel.TryLoadMarkdownFolderAsync(root.Path, path));
        var target = viewModel.CreateSelectedNoteOperationTarget()!;
        var review = viewModel.CreateTagAssignmentContext()!;

        File.WriteAllText(path, "Unrelated replacement.");
        Assert.False(viewModel.TryRenameNoteTarget(target, "Renamed.md"));
        await viewModel.RefreshMarkdownFolderAsync();

        Assert.False(viewModel.ApplyTagsToNote(target, ["private"], review.SelectedTags));
        Assert.False(viewModel.TryRenameNoteTarget(target, "Renamed.md"));
        Assert.Equal("Unrelated replacement.", File.ReadAllText(path));
        Assert.False(File.Exists(Path.Combine(root.Path, "Renamed.md")));
    }

    [Fact]
    [Trait("Category", "Database")]
    public async Task ImportDoesNotAddAnEmbedToANoteReplacedDuringCopy()
    {
        using var root = new TestDirectory();
        var vault = Directory.CreateDirectory(Path.Combine(root.Path, "vault")).FullName;
        var plan = Path.Combine(vault, "Plan.md");
        var attachment = Path.Combine(root.Path, "Report.pdf");
        File.WriteAllText(plan, "Original plan.");
        File.WriteAllText(attachment, "PDF data");
        var copied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        using var viewModel = new MainViewModel(() =>
        {
            copied.SetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new IOException("Fixture timed out after staging the attachment.");
            }
        });
        Assert.True(await viewModel.TryLoadMarkdownFolderAsync(vault, plan));
        var import = viewModel.TryImportPdfFilesAsync(viewModel.SelectedNote!, [attachment], null);
        try
        {
            await copied.Task.WaitAsync(TimeSpan.FromSeconds(10));
            File.WriteAllText(plan, "Unrelated replacement.");
            await viewModel.RefreshMarkdownFolderAsync();
        }
        finally
        {
            resume.Set();
        }

        Assert.False(await import);
        Assert.Equal("Unrelated replacement.", File.ReadAllText(plan));
        Assert.False(File.Exists(Path.Combine(vault, "Report.pdf")));
        Assert.Equal("PDF data", File.ReadAllText(attachment));
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("modified")]
    [InlineData("deleted")]
    [Trait("Category", "Database")]
    public async Task DraftSurvivesAbandonedEditorSessionWithoutReplacingExternalData(string diskChange)
    {
        using var root = new TestDirectory();
        var vault = Directory.CreateDirectory(Path.Combine(root.Path, "vault")).FullName;
        var checkpointRoot = Path.Combine(root.Path, "recovery");
        var path = Path.Combine(vault, "Plan.md");
        File.WriteAllText(path, "Original plan.");
        using var originalStore = new DraftRecoveryStore(checkpointRoot);
        using var original = new MainViewModel(originalStore);
        Assert.True(await original.TryLoadMarkdownFolderAsync(vault, path));
        original.SelectedNote!.PlainTextContent = "Unsaved work.";
        await WaitUntilAsync(() => Directory.Exists(checkpointRoot)
            && Directory.EnumerateFiles(checkpointRoot, "*.json", SearchOption.AllDirectories).Any());
        using var reader = new DraftRecoveryStore(checkpointRoot);
        Assert.Empty(reader.ReadVault(vault));
        Assert.Equal("Original plan.", File.ReadAllText(path));

        // A terminated process releases its owner handle without saving the open note.
        original.SelectedNote.MarkSaved();
        originalStore.Dispose();
        if (diskChange == "modified")
        {
            File.WriteAllText(path, "External revision.");
        }
        else if (diskChange == "deleted")
        {
            File.Delete(path);
        }

        using var restored = new MainViewModel(reader);
        Assert.True(await restored.TryLoadMarkdownFolderAsync(vault));
        Assert.Equal(path, restored.SelectedNote!.SourceFilePath);
        Assert.Equal("Unsaved work.", restored.SelectedNote.PlainTextContent);
        Assert.True(restored.SelectedNote.IsDirty);
        switch (diskChange)
        {
            case "modified":
                Assert.Equal(NoteSaveConflictKind.ExternalModification, restored.PendingSaveConflict!.Kind);
                Assert.Equal("Original plan.", restored.PendingSaveConflict.BaselineContent);
                Assert.Equal("External revision.", restored.PendingSaveConflict.ExternalContent);
                Assert.False(restored.TrySaveSelectedNote());
                Assert.Equal("External revision.", File.ReadAllText(path));
                Assert.True(restored.TryReloadSelectedNoteAfterSaveConflict());
                break;
            case "deleted":
                Assert.Equal(NoteSaveConflictKind.ExternalDeletion, restored.PendingSaveConflict!.Kind);
                Assert.False(File.Exists(path));
                Assert.True(restored.TryOverwriteSelectedNoteAfterSaveConflict());
                Assert.Equal("Unsaved work.", File.ReadAllText(path));
                break;
            default:
                Assert.False(restored.HasPendingSaveConflict);
                Assert.Equal("Original plan.", File.ReadAllText(path));
                Assert.True(restored.TrySaveSelectedNote(), restored.StatusText);
                Assert.Equal("Unsaved work.", File.ReadAllText(path));
                break;
        }

        Assert.Empty(Directory.EnumerateFiles(checkpointRoot, "*.json", SearchOption.AllDirectories));
    }

    [Fact]
    [Trait("Category", "Database")]
    public async Task RefreshResolvesADirtyDraftAttachmentWithoutSavingTheDraft()
    {
        using var root = new TestDirectory();
        var path = Path.Combine(root.Path, "Plan.md");
        var attachment = Path.Combine(root.Path, "late.pdf");
        const string draft = "Draft.\n\n![[./late.pdf]]";
        File.WriteAllText(path, "On disk.");
        using var viewModel = new MainViewModel();
        Assert.True(await viewModel.TryLoadMarkdownFolderAsync(root.Path, path));
        var note = viewModel.SelectedNote!;
        note.PlainTextContent = draft;
        await WaitUntilAsync(() => note.EmbeddedMediaReferences.Any(reference => reference.Issue is not null));

        File.WriteAllText(attachment, "PDF data");
        await viewModel.RefreshMarkdownFolderAsync();
        await WaitUntilAsync(() => note.EmbeddedMediaReferences.Any(reference => reference.ResolvedPath == attachment));

        Assert.Same(note, viewModel.SelectedNote);
        Assert.Equal(draft, note.PlainTextContent);
        Assert.True(note.IsDirty);
        Assert.Equal("On disk.", File.ReadAllText(path));
    }

    [Fact]
    [Trait("Category", "Database")]
    public async Task RefreshDoesNotRetainConflictStateForRetiredCleanNotes()
    {
        using var root = new TestDirectory();
        var path = Path.Combine(root.Path, "Plan.md");
        File.WriteAllText(path, "Original plan.");
        using var viewModel = new MainViewModel();
        Assert.True(await viewModel.TryLoadMarkdownFolderAsync(root.Path, path));
        var conflicts = (System.Collections.IDictionary)typeof(MainViewModel)
            .GetField("_saveConflicts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(viewModel)!;
        for (var revision = 0; revision < 4; revision++)
        {
            File.WriteAllText(path, $"External revision {revision}.");
            Assert.Null(viewModel.CreateSelectedNoteDeletionTarget());
            Assert.Single(conflicts);

            await viewModel.RefreshMarkdownFolderAsync();

            Assert.False(viewModel.HasPendingSaveConflict);
            Assert.Empty(conflicts);
        }
    }

    [Fact]
    [Trait("Category", "Database")]
    public async Task OversizedMarkdownRemainsAnUnavailableRowWhileOtherNotesLoadAndSearch()
    {
        using var root = new TestDirectory();
        var normal = Path.Combine(root.Path, "Normal.md");
        var oversized = Path.Combine(root.Path, "Large.md");
        File.WriteAllText(normal, "wordforsearch");
        using (var large = File.Create(oversized))
        {
            large.SetLength(MarkdownFileRevision.MaximumBytes + 1L);
        }

        using var viewModel = new MainViewModel();
        Assert.True(await viewModel.TryLoadMarkdownFolderAsync(root.Path, oversized));
        Assert.Equal(2, viewModel.NotesView.Count);
        Assert.True(viewModel.SelectedNote!.IsContentUnavailable);
        Assert.Contains("MiB", viewModel.SelectedNote.ContentLoadError, StringComparison.Ordinal);
        await WaitUntilAsync(() => viewModel.IsSearchAvailable && !viewModel.IsIndexing);
        var search = NoteSearchIndexService.Search(root.Path, "wordforsearch", 5, CancellationToken.None);
        Assert.Equal(normal, Assert.Single(search.Hits).Path);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AtomicSaveRefusesToSplitHardLinkedAliases()
    {
        using var root = new TestDirectory();
        var path = Path.Combine(root.Path, "Plan.md");
        var alias = Path.Combine(root.Path, "Alias.md");
        File.WriteAllText(path, "Original plan.");
        var linked = OperatingSystem.IsWindows()
            ? CreateHardLinkWindows(alias, path, IntPtr.Zero)
            : CreateHardLinkUnix(path, alias) == 0;
        Assert.True(linked);
        var original = MarkdownFileRevision.Read(path);

        var failure = Assert.Throws<IOException>(() => AtomicNoteFile.Replace(path, "Edited plan.", original));

        Assert.Contains("hard links", failure.Message, StringComparison.Ordinal);
        Assert.Equal("Original plan.", File.ReadAllText(path));
        Assert.Equal("Original plan.", File.ReadAllText(alias));
    }

    [Fact]
    [Trait("Category", "Database")]
    public async Task ResolvedDraftDoesNotReactivateAnOlderSessionOrLockedCheckpoint()
    {
        using var root = new TestDirectory();
        var vault = Directory.CreateDirectory(Path.Combine(root.Path, "vault")).FullName;
        var store = Path.Combine(root.Path, "drafts");
        var path = Path.Combine(vault, "note.md");
        File.WriteAllText(path, "base");
        var baseline = MarkdownFileRevision.Read(path);
        foreach (var text in new[] { "older", "newest" })
        {
            using var writer = new DraftRecoveryStore(store);
            writer.Write(DraftRecoveryStore.RecoveryDraft.Capture(vault, path, text, baseline), default);
        }

        using (var model = new MainViewModel(new DraftRecoveryStore(store)))
        {
            await model.LoadMarkdownFolderAsync(vault);
            Assert.Equal("newest", model.SelectedNote!.PlainTextContent);
            Assert.Equal("older", Assert.Single(model.OtherDrafts).Text);
            var active = Directory.GetFiles(store, "*.json", SearchOption.AllDirectories)
                .Single(file => file != model.OtherDrafts[0].Path);
            using var held = File.Open(active, FileMode.Open, FileAccess.Read, FileShare.Read);
            Assert.True(model.TrySaveSelectedNote());
            await WaitUntilAsync(() => !model.IsIndexing);
        }

        File.WriteAllText(path, "external");
        using var reopened = new MainViewModel(new DraftRecoveryStore(store));
        await reopened.LoadMarkdownFolderAsync(vault);
        Assert.Equal("external", reopened.SelectedNote!.PlainTextContent);
        Assert.False(reopened.HasPendingSaveConflict);
        var other = Assert.Single(reopened.OtherDrafts);
        Assert.Equal("older", other.Text);
        reopened.DismissReviewedDraft(other);
        Assert.Empty(reopened.OtherDrafts);
        await WaitUntilAsync(() => !reopened.IsIndexing);
    }

    [Fact]
    [Trait("Category", "Database")]
    public async Task CheckpointRetriesWithoutAnotherEditAfterSharingViolation()
    {
        using var root = new TestDirectory();
        var path = Path.Combine(root.Path, "draft.md");
        var recovery = Path.Combine(root.Path, "recovery");
        File.WriteAllText(path, "base");
        using var model = new MainViewModel(new DraftRecoveryStore(recovery));
        await model.LoadMarkdownFolderAsync(root.Path);
        model.SelectedNote!.PlainTextContent = "first";
        await WaitUntilAsync(() => Directory.Exists(recovery)
            && Directory.EnumerateFiles(recovery, "*.json", SearchOption.AllDirectories).Any());
        var checkpoint = Directory.GetFiles(recovery, "*.json", SearchOption.AllDirectories).Single();
        using (var held = File.Open(checkpoint, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            model.SelectedNote.PlainTextContent = "second";
            await Task.Delay(580);
        }

        await WaitUntilAsync(() => File.ReadAllText(checkpoint).Contains("second", StringComparison.Ordinal));
        Assert.True(model.TrySaveSelectedNote());
        await WaitUntilAsync(() => !model.IsIndexing);
        Assert.False(File.Exists(checkpoint));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OversizedEncodedDraftPreservesTheLastReadableCheckpoint()
    {
        using var root = new TestDirectory();
        var path = Path.Combine(root.Path, "note.md");
        File.WriteAllText(path, "base");
        var baseline = MarkdownFileRevision.Read(path);
        using (var writer = new DraftRecoveryStore(root.Path, maximumBytes: 1024))
        {
            writer.Write(DraftRecoveryStore.RecoveryDraft.Capture(root.Path, path, "valid", baseline), default);
            Assert.Throws<DraftRecoveryStore.DraftTooLargeException>(() => writer.Write(
                DraftRecoveryStore.RecoveryDraft.Capture(root.Path, path, new string('中', 256), baseline), default));
        }

        using var reader = new DraftRecoveryStore(root.Path, maximumBytes: 1024);
        Assert.Equal("valid", Assert.Single(reader.ReadVault(root.Path)).Draft.Markdown);
    }

    [Fact]
    [Trait("Category", "Database")]
    public async Task InitiallyLockedNoteCanBeRetriedAndBulkSaveUpdatesTheIndex()
    {
        using var root = new TestDirectory();
        var path = Path.Combine(root.Path, "locked.md");
        File.WriteAllText(path, "needle");
        using var model = new MainViewModel(new DraftRecoveryStore(Path.Combine(root.Path, "recovery")));
        using (var hold = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await model.LoadMarkdownFolderAsync(root.Path);
            await WaitUntilAsync(() => !model.IsIndexing);
            Assert.True(Assert.Single(model.NotesView).IsContentUnavailable);
            Assert.True(model.CanRetrySearchIndex);
            Assert.Contains("Partial", model.SearchIndexStatus);
        }

        model.RetrySearchIndexCommand.Execute(null);
        await WaitUntilAsync(() => !model.IsIndexing);
        Assert.Equal("needle", model.SelectedNote!.PlainTextContent);
        model.SelectedNote.PlainTextContent = "newterm";
        Assert.True(model.TrySaveVaultDrafts());
        await WaitUntilAsync(() => !model.IsIndexing);
        Assert.Single(NoteSearchIndexService.Search(root.Path, "newterm", 10, default).Hits);
        Assert.Empty(NoteSearchIndexService.Search(root.Path, "needle", 10, default).Hits);

        await model.PauseAndWaitForPdfImportsAsync();
        model.SelectedNote.PlainTextContent = "aftercancel";
        Assert.True(model.TrySaveVaultDrafts());
        Assert.False(model.IsIndexing);
        model.ResumePdfImports();
        await WaitUntilAsync(() => !model.IsIndexing);
        Assert.Single(NoteSearchIndexService.Search(root.Path, "aftercancel", 10, default).Hits);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ProcessCaptureRejectsIncompleteListingsAndKeepsDiagnosticTail()
    {
        var input = new string('a', 20000) + "last";
        var listing = await NoteManager.Plugins.PluginProcessCompletion.ReadBoundedAsync(
            new StringReader(input), 64, false, default);
        Assert.True(listing.Overflow);
        Assert.Empty(listing.Text);
        var diagnostic = await NoteManager.Plugins.PluginProcessCompletion.ReadBoundedAsync(
            new StringReader(input), 64, true, default);
        Assert.Equal(input[^64..], diagnostic.Text);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!predicate())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
        }
    }

    private sealed class TestDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("NoteManager.StorageFollowUp.").FullName;

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(Path, recursive: true);
                    return;
                }
                catch (IOException) when (attempt < 5)
                {
                    Thread.Sleep(50);
                }
            }
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkWindows(string alias, string source, IntPtr reserved);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int CreateHardLinkUnix(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string source, [MarshalAs(UnmanagedType.LPUTF8Str)] string alias);
}
