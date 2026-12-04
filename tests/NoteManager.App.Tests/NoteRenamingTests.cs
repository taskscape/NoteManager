using NoteManager.App.Services;
using NoteManager.App.ViewModels;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Unit")]
public sealed class NoteRenamingTests
{
    [Fact]
    public async Task CreateNewNote_WhenDefaultNameExists_UsesNumberedSuffix()
    {
        using var folder = new TemporaryNoteFolder();
        folder.WriteNote("Untitled note.md", "existing");

        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path);

        viewModel.NewNoteCommand.Execute(null);
        await WaitForSelectedFileAsync(viewModel, "Untitled note (1).md");

        Assert.True(File.Exists(Path.Combine(folder.Path, "Untitled note (1).md")));
        Assert.Equal("Untitled note (1).md", viewModel.SelectedNote!.FileName);
    }

    [Fact]
    public async Task CreateNewNote_WhenDirectoryUsesDefaultName_UsesNumberedSuffix()
    {
        using var folder = new TemporaryNoteFolder();
        var occupied = Directory.CreateDirectory(Path.Combine(folder.Path, "Untitled note.md")).FullName;
        folder.WriteNote("Untitled note (1).md", "already a note");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path);

        await viewModel.CreateNewNoteAsync();

        Assert.Equal("Untitled note (2).md", viewModel.SelectedNote!.FileName);
        Assert.True(Directory.Exists(occupied));
    }

    [Fact]
    public async Task RenameNote_MovesFileAndUpdatesSelectedNoteIdentity()
    {
        using var folder = new TemporaryNoteFolder();
        var originalPath = folder.WriteNote("Untitled note.md", "draft");

        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, originalPath);

        var renamed = viewModel.TryRenameNote(viewModel.SelectedNote!, "Project plan");

        Assert.True(renamed);
        Assert.False(File.Exists(originalPath));
        Assert.True(File.Exists(Path.Combine(folder.Path, "Project plan.md")));
        Assert.Equal("Project plan.md", viewModel.SelectedNote!.Title);
        Assert.Equal("Project plan.md", viewModel.SelectedNote.FileName);
        Assert.Equal(
            Path.Combine(folder.Path, "Project plan.md"),
            viewModel.SelectedNote.SourceFilePath);
    }

    [Fact]
    public async Task RenameNote_WhenRefreshReplacesTheTarget_UpdatesTheCurrentRow()
    {
        using var folder = new TemporaryNoteFolder();
        var originalPath = folder.WriteNote("original.md", "note");
        var newPath = Path.Combine(folder.Path, "renamed.md");
        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, originalPath);
        var target = viewModel.CreateSelectedNoteOperationTarget()!;
        var original = viewModel.SelectedNote;

        await viewModel.RefreshMarkdownFolderAsync();
        var refreshed = viewModel.SelectedNote!;
        Assert.NotSame(original, refreshed);

        Assert.True(viewModel.TryRenameNoteTarget(target, "renamed"));
        Assert.Same(refreshed, Assert.Single(viewModel.NotesView));
        Assert.Same(refreshed, viewModel.SelectedNote);
        Assert.Equal(newPath, refreshed.SourceFilePath);
        Assert.False(File.Exists(originalPath));
        Assert.True(File.Exists(newPath));
    }

    [Fact]
    public async Task RenameNote_WhenNamesExist_UsesFirstAvailableNumberedSuffix()
    {
        using var folder = new TemporaryNoteFolder();
        var originalPath = folder.WriteNote("Untitled note.md", "draft");
        folder.WriteNote("filename.md", "existing");
        var numberedDirectory = Directory.CreateDirectory(Path.Combine(folder.Path, "filename (1).md")).FullName;

        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, originalPath);

        var renamed = viewModel.TryRenameNote(viewModel.SelectedNote!, "filename.md");

        Assert.True(renamed);
        Assert.True(File.Exists(Path.Combine(folder.Path, "filename (2).md")));
        Assert.True(Directory.Exists(numberedDirectory));
        Assert.Equal("filename (2).md", viewModel.SelectedNote!.FileName);
    }

    [Fact]
    public void NumberedClaim_SkipsAFileAndDirectoryCreatedAfterTheCheck()
    {
        using var folder = new TemporaryNoteFolder();
        var source = folder.WriteNote("source.tmp", "original bytes");
        var calls = 0;

        var claimed = NumberedFileName.Claim(folder.Path, "same.md", path =>
        {
            if (++calls == 1)
            {
                Directory.CreateDirectory(path);
            }
            else if (calls == 2)
            {
                File.WriteAllText(path, "another writer");
            }

            AtomicNoteFile.MoveWithoutReplacement(source, path);
        });

        Assert.Equal("same (2).md", Path.GetFileName(claimed));
        Assert.Equal("original bytes", File.ReadAllText(claimed));
        Assert.Equal("another writer", File.ReadAllText(Path.Combine(folder.Path, "same (1).md")));
        Assert.True(Directory.Exists(Path.Combine(folder.Path, "same.md")));
    }

    [Theory]
    [InlineData(".docx")]
    [InlineData(".pdf")]
    public async Task RenameNote_WithConversionSourceMetadata_PreservesOriginalAttachment(
        string extension)
    {
        using var folder = new TemporaryNoteFolder();
        var sourcePath = Path.Combine(folder.Path, $"invoice{extension}");
        var originalPath = folder.WriteNote(
            "invoice.md",
            $"<!-- notemanager-conversion-source: {Uri.EscapeDataString(Path.GetFileName(sourcePath))} -->");
        File.WriteAllText(sourcePath, "source");

        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, originalPath);

        var renamed = viewModel.TryRenameNote(viewModel.SelectedNote!, "paid");

        // The marker moves with the Markdown file, keeping the untouched source available after the user renames the note.
        Assert.True(renamed);
        Assert.False(File.Exists(originalPath));
        Assert.Equal(
            Path.GetFullPath(sourcePath),
            Assert.Single(viewModel.SelectedNote!.EmbeddedMediaReferences).ResolvedPath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../outside.md")]
    [InlineData("not-markdown.txt")]
    public async Task RenameNote_WithInvalidName_LeavesOriginalFileInPlace(
        string requestedName)
    {
        using var folder = new TemporaryNoteFolder();
        var originalPath = folder.WriteNote("Original.md", "draft");

        using var viewModel = new MainViewModel();
        await viewModel.LoadMarkdownFolderAsync(folder.Path, originalPath);

        var renamed = viewModel.TryRenameNote(viewModel.SelectedNote!, requestedName);

        Assert.False(renamed);
        Assert.True(File.Exists(originalPath));
        Assert.Equal("Original.md", viewModel.SelectedNote!.FileName);
    }

    private sealed class TemporaryNoteFolder : IDisposable
    {
        public TemporaryNoteFolder()
        {
            Path = Directory.CreateDirectory(
                System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(),
                    $"NoteManager.RenamingTests.{Guid.NewGuid():N}"))
                .FullName;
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
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Directory.Exists(Path))
                    {
                        Directory.Delete(Path, recursive: true);
                    }

                    return;
                }
                catch (Exception exception) when (
                    attempt < 4
                    && exception is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(150);
                }
            }
        }
    }

    private static async Task WaitForSelectedFileAsync(
        MainViewModel viewModel,
        string fileName)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (viewModel.SelectedNote?.FileName != fileName
               && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.Equal(fileName, viewModel.SelectedNote?.FileName);
    }
}
