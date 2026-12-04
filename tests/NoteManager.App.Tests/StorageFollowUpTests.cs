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
                Assert.True(restored.TrySaveSelectedNote());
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
