using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using NoteManager.App.Models;
using NoteManager.App.Services;
using NoteManager.App.ViewModels;
using Xunit;

namespace NoteManager.App.Tests;

public sealed class ExternalSaveConflictTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptExternalDeletion_RechecksDiskBeforeDiscardingTheDraft(bool reappears)
    {
        using var folder = new TemporaryNoteFolder();
        using var destination = new TemporaryNoteFolder();
        var path = folder.WriteNote("note.md", "original");
        folder.WriteNote("other.md", "another note");
        destination.WriteNote("elsewhere.md", "another vault");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, path);
        await WaitForIndexAsync(viewModel);
        var note = viewModel.SelectedNote!;
        note.PlainTextContent = "local draft";
        File.Delete(path);
        Assert.False(viewModel.TrySaveVaultDrafts());
        var confirmation = Assert.IsType<NoteSaveConflict>(viewModel.PendingSaveConflict);
        Assert.True(viewModel.CanAcceptExternalDeletion);

        if (reappears)
        {
            File.WriteAllText(path, "reappeared");
            Assert.False(viewModel.TryAcceptExternalDeletion(confirmation));
            Assert.Equal("reappeared", File.ReadAllText(path));
            Assert.True(note.IsDirty);
            Assert.Equal("local draft", note.PlainTextContent);
            Assert.Equal("reappeared", viewModel.PendingSaveConflict?.ExternalContent);
            Assert.False(viewModel.TryOverwriteSelectedNoteAfterSaveConflict(confirmation));
            return;
        }

        Assert.True(viewModel.TryAcceptExternalDeletion(confirmation));
        Assert.False(File.Exists(path));
        Assert.Null(viewModel.PendingSaveConflict);
        Assert.Equal("other.md", viewModel.SelectedNote?.FileName);
        Assert.True(viewModel.TrySaveVaultDrafts());
        Assert.True(await viewModel.TryLoadMarkdownFolderAsync(destination.Path));
        await WaitForIndexAsync(viewModel);
    }

    [Fact]
    public async Task SaveConflicts_AreScopedToTheConflictedNoteAndRemovedWithThatNote()
    {
        using var folder = new TemporaryNoteFolder();
        var firstPath = folder.WriteNote("a.md", "first");
        var secondPath = folder.WriteNote("b.md", "second");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, firstPath);
        await WaitForIndexAsync(viewModel);
        var first = viewModel.SelectedNote!;
        var tagTarget = viewModel.CreateSelectedNoteOperationTarget()!;
        viewModel.SelectedNote = viewModel.NotesView.Single(note => note.SourceFilePath == secondPath);
        File.WriteAllText(firstPath, "external replacement");

        Assert.False(viewModel.ApplyTagsToNote(tagTarget, ["tag"]));
        Assert.True(first.IsDirty);
        Assert.Null(viewModel.PendingSaveConflict);
        viewModel.SelectedNote!.PlainTextContent = "second edited";
        Assert.True(viewModel.TrySaveSelectedNote(updateSearchIndex: false));
        viewModel.SelectedNote = first;
        Assert.Equal("external replacement", viewModel.PendingSaveConflict?.ExternalContent);
        Assert.False(await viewModel.DeleteSelectedNoteAsync());
        Assert.Equal("external replacement", File.ReadAllText(firstPath));
        Assert.True(viewModel.TryReloadSelectedNoteAfterSaveConflict());
        Assert.True(await viewModel.DeleteSelectedNoteAsync());
        await WaitForIndexAsync(viewModel);

        Assert.Equal(secondPath, viewModel.SelectedNote?.SourceFilePath);
        Assert.Null(viewModel.PendingSaveConflict);
    }

    [Fact]
    public async Task TrySaveSelectedNote_WhenExternalContentChangesWithMatchingMetadata_PreservesBothRevisions()
    {
        using var folder = new TemporaryNoteFolder();
        var notePath = folder.WriteNote("a.md", "original");
        var originalWriteTime = File.GetLastWriteTimeUtc(notePath);
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, notePath);
        await WaitForIndexAsync(viewModel);

        viewModel.SelectedNote!.PlainTextContent = "original + local edit";
        // Equal length and timestamp prove the guard is content-based instead of metadata-based.
        File.WriteAllText(notePath, "external");
        File.SetLastWriteTimeUtc(notePath, originalWriteTime);

        var saved = viewModel.TrySaveSelectedNote();

        Assert.False(saved);
        Assert.Equal("external", File.ReadAllText(notePath));
        Assert.Equal("original + local edit", viewModel.SelectedNote.PlainTextContent);
        Assert.True(viewModel.SelectedNote.IsDirty);
        Assert.Equal(NoteSaveConflictKind.ExternalModification, viewModel.PendingSaveConflict!.Kind);
        Assert.Equal("external", viewModel.PendingSaveConflict.ExternalContent);
    }

    [Fact]
    public async Task TrySaveSelectedNote_WhenExternalDeletionOccurs_DoesNotRecreateTheFile()
    {
        using var folder = new TemporaryNoteFolder();
        var notePath = folder.WriteNote("a.md", "original");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, notePath);
        await WaitForIndexAsync(viewModel);

        viewModel.SelectedNote!.PlainTextContent = "original + local edit";
        File.Delete(notePath);

        var saved = viewModel.TrySaveSelectedNote();

        Assert.False(saved);
        Assert.False(File.Exists(notePath));
        Assert.Equal("original + local edit", viewModel.SelectedNote.PlainTextContent);
        Assert.True(viewModel.SelectedNote.IsDirty);
        Assert.Equal(NoteSaveConflictKind.ExternalDeletion, viewModel.PendingSaveConflict!.Kind);
    }

    [Fact]
    public async Task DeleteNote_WhenExternalBytesChangedBeforeConfirmation_RequiresReview()
    {
        using var folder = new TemporaryNoteFolder();
        var path = folder.WriteNote("note.md", "reviewed");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, path);
        await WaitForIndexAsync(viewModel);
        File.WriteAllText(path, "unseen version");

        Assert.Null(viewModel.CreateSelectedNoteDeletionTarget());
        Assert.Equal("unseen version", File.ReadAllText(path));
        Assert.Equal("reviewed", viewModel.SelectedNote!.PlainTextContent);
        Assert.Equal("unseen version", viewModel.PendingSaveConflict?.ExternalContent);

        Assert.True(viewModel.TryReloadSelectedNoteAfterSaveConflict());
        Assert.True(await viewModel.DeleteSelectedNoteAsync());
        await WaitForIndexAsync(viewModel);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Save_WhenFileDisappearsAsCleanStateIsPublished_KeepsDraftForRecreate()
    {
        using var folder = new TemporaryNoteFolder();
        var path = folder.WriteNote("note.md", "original");
        folder.WriteNote("other.md", "other");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, path);
        await WaitForIndexAsync(viewModel);
        var note = viewModel.SelectedNote!;
        note.PlainTextContent = "local draft";
        note.PropertyChanged += DeleteOnFirstCleanState;

        Assert.False(viewModel.TrySaveSelectedNote());
        Assert.False(File.Exists(path));
        Assert.True(note.IsDirty);
        Assert.Equal(NoteSaveConflictKind.ExternalDeletion, viewModel.PendingSaveConflict!.Kind);
        var other = viewModel.NotesView.Single(candidate => candidate.FileName == "other.md");
        viewModel.SelectedNote = other;
        Assert.Same(note, viewModel.SelectedNote);

        Assert.True(viewModel.TryOverwriteSelectedNoteAfterSaveConflict(), viewModel.StatusText);
        await WaitForIndexAsync(viewModel);
        Assert.Equal("local draft", File.ReadAllText(path));
        Assert.False(note.IsDirty);
        Assert.Null(viewModel.PendingSaveConflict);

        void DeleteOnFirstCleanState(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(NoteItem.IsDirty) && !note.IsDirty)
            {
                note.PropertyChanged -= DeleteOnFirstCleanState;
                File.Delete(path);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recreate_WhenOriginalFolderWasMoved_RequiresRestorationAndNeverOverwrites(bool fileReappears)
    {
        using var folder = new TemporaryNoteFolder();
        var original = Directory.CreateDirectory(Path.Combine(folder.Path, "original")).FullName;
        var moved = Path.Combine(folder.Path, "moved");
        var path = Path.Combine(original, "note.md");
        File.WriteAllText(path, "external copy");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, path);
        await WaitForIndexAsync(viewModel);
        var note = viewModel.SelectedNote!;
        note.PlainTextContent = "local draft";
        Directory.Move(original, moved);

        Assert.False(viewModel.TrySaveSelectedNote());
        Assert.False(viewModel.TryPrepareSaveConflictWrite());
        Assert.Contains(original, viewModel.ExternalDeletionGuidance);
        Assert.False(viewModel.TryOverwriteSelectedNoteAfterSaveConflict());
        Assert.Contains(original, viewModel.StatusText);
        Assert.True(note.IsDirty);
        Assert.Equal("local draft", note.PlainTextContent);

        Directory.CreateDirectory(original);
        Assert.True(viewModel.TryPrepareSaveConflictWrite());
        if (fileReappears)
        {
            File.WriteAllText(path, "reappeared version");
            Assert.False(viewModel.TryOverwriteSelectedNoteAfterSaveConflict());
            Assert.True(note.IsDirty);
            Assert.Equal("reappeared version", File.ReadAllText(path));
        }
        else
        {
            Assert.True(viewModel.TryOverwriteSelectedNoteAfterSaveConflict(), viewModel.StatusText);
            await WaitForIndexAsync(viewModel);
            Assert.Equal("local draft", File.ReadAllText(path));
        }

        Assert.Equal("external copy", File.ReadAllText(Path.Combine(moved, "note.md")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReloadConflict_AcceptsTheCurrentDiskRevisionAndUpdatesSearch(bool deleted)
    {
        using var folder = new TemporaryNoteFolder();
        var notePath = folder.WriteNote("a.md", "oldsearchtoken\n\ntags:\n  - before");
        var otherPath = folder.WriteNote("b.md", "other note");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, notePath);
        await WaitForIndexAsync(viewModel);
        Assert.Single(NoteSearchIndexService.Search(folder.Path, "oldsearchtoken", 10, default).Hits);

        const string external = "newsearchtoken with a longer body\n\ntags:\n  - after";
        var note = viewModel.SelectedNote!;
        note.PlainTextContent = "local draft";
        if (deleted)
        {
            File.Delete(notePath);
            Assert.False(viewModel.TrySaveSelectedNote());
            Assert.Equal(NoteSaveConflictKind.ExternalDeletion, viewModel.PendingSaveConflict?.Kind);
            Assert.False(viewModel.TryReloadSelectedNoteAfterSaveConflict());
            Assert.Equal("local draft", note.PlainTextContent);
            Assert.True(note.IsDirty);
            File.WriteAllText(notePath, external);
        }
        else
        {
            File.WriteAllText(notePath, external);
            Assert.False(viewModel.TrySaveSelectedNote());
            Assert.Equal(NoteSaveConflictKind.ExternalModification, viewModel.PendingSaveConflict?.Kind);
        }

        Assert.True(viewModel.TryReloadSelectedNoteAfterSaveConflict());
        await WaitForIndexAsync(viewModel);
        Assert.Equal(external, note.PlainTextContent);
        Assert.False(note.IsDirty);
        Assert.Null(viewModel.PendingSaveConflict);
        Assert.Contains(viewModel.NavigationItems, item => item.FilterKey == "after");
        Assert.DoesNotContain(viewModel.NavigationItems, item => item.FilterKey == "before");
        Assert.Empty(NoteSearchIndexService.Search(folder.Path, "oldsearchtoken", 10, default).Hits);
        Assert.Equal(notePath, Assert.Single(NoteSearchIndexService.Search(folder.Path, "newsearchtoken", 10, default).Hits).Path);

        viewModel.SelectedNote = viewModel.NotesView.Single(item => item.SourceFilePath == otherPath);
        Assert.Equal(otherPath, viewModel.SelectedNote?.SourceFilePath);
        Assert.True(viewModel.TrySaveVaultDrafts());
    }

    [Fact]
    public async Task TrySaveSelectedNote_WhenAnotherAppInstanceSavesFirst_PreservesTheFirstInstanceDraft()
    {
        using var folder = new TemporaryNoteFolder();
        var notePath = folder.WriteNote("a.md", "original");
        using var firstViewModel = new MainViewModel();
        using var secondViewModel = new MainViewModel();
        await firstViewModel.LoadMarkdownFolderAsync(folder.Path, notePath);
        await secondViewModel.LoadMarkdownFolderAsync(folder.Path, notePath);
        await WaitForIndexAsync(firstViewModel);
        await WaitForIndexAsync(secondViewModel);

        firstViewModel.SelectedNote!.PlainTextContent = "first instance draft";
        secondViewModel.SelectedNote!.PlainTextContent = "second instance save";
        Assert.True(secondViewModel.TrySaveSelectedNote());
        await WaitForIndexAsync(secondViewModel);

        var firstSave = firstViewModel.TrySaveSelectedNote();

        Assert.False(firstSave);
        Assert.Equal("second instance save", File.ReadAllText(notePath));
        Assert.Equal("first instance draft", firstViewModel.SelectedNote.PlainTextContent);
        Assert.True(firstViewModel.SelectedNote.IsDirty);
        Assert.Equal(NoteSaveConflictKind.ExternalModification, firstViewModel.PendingSaveConflict!.Kind);
    }

    [Fact]
    public async Task TrySaveSelectedNote_WhenGitPullChangesTheSelectedNote_PreservesTheDraftUntilResolved()
    {
        using var folder = new TemporaryNoteFolder();
        var notePath = folder.WriteNote("a.md", "original");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, notePath);
        await WaitForIndexAsync(viewModel);

        viewModel.SelectedNote!.PlainTextContent = "local draft";
        // This write models Git replacing the worktree file during a pull from another NoteManager process.
        File.WriteAllText(notePath, "revision from git pull");

        var saved = viewModel.TrySaveSelectedNote();

        Assert.False(saved);
        Assert.Equal("revision from git pull", File.ReadAllText(notePath));
        Assert.Equal("local draft", viewModel.SelectedNote.PlainTextContent);
        Assert.True(viewModel.HasPendingSaveConflict);
    }

    [Fact]
    public async Task TryOverwriteSelectedNoteAfterSaveConflict_WhenDiskChangesAgain_LeavesTheNewerRevisionUntouched()
    {
        using var folder = new TemporaryNoteFolder();
        var notePath = folder.WriteNote("a.md", "original");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, notePath);
        await WaitForIndexAsync(viewModel);

        viewModel.SelectedNote!.PlainTextContent = "local draft";
        File.WriteAllText(notePath, "first external revision");
        Assert.False(viewModel.TrySaveSelectedNote());
        File.WriteAllText(notePath, "newer external revision");

        var overwritten = viewModel.TryOverwriteSelectedNoteAfterSaveConflict();

        Assert.False(overwritten);
        Assert.Equal("newer external revision", File.ReadAllText(notePath));
        Assert.Equal("local draft", viewModel.SelectedNote.PlainTextContent);
        Assert.True(viewModel.SelectedNote.IsDirty);
    }

    [Fact]
    public void AtomicSave_WhenAnotherWriterReplacesTheCheckedPath_RestoresThatRevision()
    {
        using var folder = new TemporaryNoteFolder();
        var notePath = folder.WriteNote("note.md", "Original");
        var competingPath = folder.WriteNote("external.md", "External update");
        var discardedPath = Path.Combine(folder.Path, "original-copy");
        void ReplaceFromOutside()
        {
            if (OperatingSystem.IsWindows())
            {
                File.Replace(competingPath, notePath, discardedPath);
            }
            else
            {
                File.Move(competingPath, notePath, overwrite: true);
            }
        }

        var conflict = Assert.Throws<NoteSaveConflictException>(() => AtomicNoteFile.Replace(
            notePath, "Local draft", MarkdownFileRevision.Read(notePath), ReplaceFromOutside));

        Assert.Equal(NoteSaveConflictKind.ExternalModification, conflict.Kind);
        Assert.Equal("External update", conflict.ExternalContent);
        Assert.Equal("External update", File.ReadAllText(notePath));
        Assert.Empty(Directory.EnumerateFiles(folder.Path, "*.recovery"));
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)]
    public async Task TrySaveSelectedNote_PreservesUnixFilePermissions(UnixFileMode permissions)
    {
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()))
        {
            return;
        }

        using var folder = new TemporaryNoteFolder();
        var notePath = folder.WriteNote("note.md", "Before editing");
        File.SetUnixFileMode(notePath, permissions);
        if (OperatingSystem.IsMacOS())
        {
            File.SetCreationTimeUtc(notePath, DateTime.UnixEpoch.AddYears(30));
        }

        var originalCreationTime = File.GetCreationTimeUtc(notePath);
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, notePath);
        await WaitForIndexAsync(viewModel);
        viewModel.SelectedNote!.PlainTextContent = "After editing";

        Assert.True(viewModel.TrySaveSelectedNote(), viewModel.StatusText);
        await WaitForIndexAsync(viewModel);
        Assert.Equal("After editing", File.ReadAllText(notePath));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(permissions, File.GetUnixFileMode(notePath));
        }
        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(originalCreationTime, File.GetCreationTimeUtc(notePath));
        }
    }

    [Fact]
    public void AtomicSave_OnLinux_PreservesAnExplicitAccessAcl()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        using var folder = new TemporaryNoteFolder();
        var notePath = folder.WriteNote("note.md", "Before editing");
        const string attributeName = "system.posix_acl_access";
        // Linux's POSIX ACL xattr contains a v2 header followed by entries with
        // a tag, permissions and an ID. The named-user read entry distinguishes it from mode bits.
        byte[] accessAcl =
        [
            2, 0, 0, 0,
            1, 0, 6, 0, 255, 255, 255, 255,
            2, 0, 4, 0, 232, 3, 0, 0,
            4, 0, 0, 0, 255, 255, 255, 255,
            16, 0, 4, 0, 255, 255, 255, 255,
            32, 0, 0, 0, 255, 255, 255, 255
        ];
        Assert.Equal(0, SetExtendedAttribute(notePath, attributeName, accessAcl, (nuint)accessAcl.Length, 0));

        AtomicNoteFile.Replace(notePath, "After editing", MarkdownFileRevision.Read(notePath));

        var savedAcl = new byte[accessAcl.Length];
        Assert.Equal((nint)accessAcl.Length, GetExtendedAttribute(notePath, attributeName, savedAcl, (nuint)savedAcl.Length));
        Assert.Equal(accessAcl, savedAcl);
        Assert.Equal("After editing", File.ReadAllText(notePath));
    }

    [MacFact]
    public void AtomicSave_OnMacOS_PreservesBinaryAndEmptyExtendedAttributes()
    {
        using var folder = new TemporaryNoteFolder();
        var path = folder.WriteNote("note.md", "Before editing");
        const string dataName = "com.notemanager.integration.binary";
        const string emptyName = "com.notemanager.integration.empty";
        byte[] binary = [0, 0xFF, 0xC0, 0, 0x11];
        Assert.Equal(0, SetMacExtendedAttribute(path, dataName, binary, (nuint)binary.Length, 0, 0));
        Assert.Equal(0, SetMacExtendedAttribute(path, emptyName, [], 0, 0, 0));

        AtomicNoteFile.Replace(path, "After editing", MarkdownFileRevision.Read(path));

        var retained = new byte[binary.Length];
        Assert.Equal(binary.Length, GetMacExtendedAttribute(path, dataName, retained, (nuint)retained.Length, 0, 0));
        Assert.Equal(binary, retained);
        Assert.Equal(0, GetMacExtendedAttribute(path, emptyName, null, 0, 0, 0));
        Assert.Equal("After editing", File.ReadAllText(path));
    }

    private sealed class MacFactAttribute : FactAttribute
    {
        public MacFactAttribute()
        {
            if (!OperatingSystem.IsMacOS())
            {
                Skip = "Extended-attribute preservation requires macOS.";
            }
        }
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int SetMacExtendedAttribute(string path, string name, byte[] value, nuint size,
        uint position, int flags);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "getxattr", SetLastError = true)]
    private static extern nint GetMacExtendedAttribute(string path, string name, [Out] byte[]? value, nuint size,
        uint position, int flags);

    [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
    private static extern int SetExtendedAttribute(string path, string name, byte[] value, nuint size, int flags);

    [DllImport("libc", EntryPoint = "getxattr", SetLastError = true)]
    private static extern nint GetExtendedAttribute(string path, string name, [Out] byte[] value, nuint size);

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
            // Test-owned folders are removed after each case to keep filesystem state isolated.
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
