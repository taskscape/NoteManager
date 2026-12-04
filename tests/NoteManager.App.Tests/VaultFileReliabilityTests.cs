using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NoteManager.App.Services;
using Xunit;

namespace NoteManager.App.Tests;

public sealed class VaultFileReliabilityTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task ExclusiveMove_CompetingWritersNeverReplaceTheWinningFile()
    {
        using var root = new TestDirectory();
        var first = Path.Combine(root.Path, "first.md");
        var second = Path.Combine(root.Path, "second.md");
        var destination = Path.Combine(root.Path, "destination.md");
        File.WriteAllText(first, "first revision");
        File.WriteAllText(second, "second revision");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writers = new[] { Move(first), Move(second) };
        start.SetResult();

        var results = await Task.WhenAll(writers);
        var winner = Assert.Single(results, result => result.Moved);
        var remaining = Assert.Single(results, result => !result.Moved);
        Assert.False(File.Exists(winner.Source));
        Assert.Equal(Path.GetFileNameWithoutExtension(winner.Source) + " revision", File.ReadAllText(destination));
        Assert.Equal(Path.GetFileNameWithoutExtension(remaining.Source) + " revision", File.ReadAllText(remaining.Source));

        async Task<(string Source, bool Moved)> Move(string source)
        {
            await start.Task;
            try
            {
                AtomicNoteFile.MoveWithoutReplacement(source, destination);
                return (source, true);
            }
            catch (IOException) when (File.Exists(destination))
            {
                return (source, false);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RegularFileReader_SupportsAsyncReadsAndRespectsExclusiveSharing()
    {
        using var root = new TestDirectory();
        var path = Path.Combine(root.Path, "vault.md");
        File.WriteAllText(path, "complete note");
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => VaultRegularFile.OpenRead(path));
        }

        await using var opened = VaultRegularFile.OpenRead(path, asynchronous: true);
        using var reader = new StreamReader(opened);
        Assert.Equal("complete note", await reader.ReadToEndAsync(CancellationToken.None));
    }

    [UnixFact]
    [Trait("Category", "Database")]
    public async Task VaultLoadRefreshAndSearch_SkipMarkdownPipeWithNoWriter()
    {
        using var root = new TestDirectory();
        var normal = Path.Combine(root.Path, "note.md");
        var pipe = Path.Combine(root.Path, "watcher.md");
        File.WriteAllText(normal, "searchable content");
        Assert.Equal(normal, Assert.Single(MarkdownFolderService.LoadFolder(root.Path).Notes).SourceFilePath);
        var status = OperatingSystem.IsMacOS() ? MkfifoMac(pipe, 0x180) : MkfifoLinux(pipe, 0x180);
        Assert.Equal(0, status);

        var refresh = await CompleteWithoutPipeWriter(
            Task.Run(() => MarkdownFolderService.LoadFolder(root.Path)), pipe);
        Assert.Equal(normal, Assert.Single(refresh.Notes).SourceFilePath);
        Assert.Equal(pipe, Assert.Single(refresh.FailedFilePaths));

        var update = await CompleteWithoutPipeWriter(Task.Run(
            () => NoteSearchIndexService.UpdateIndex(root.Path, null, CancellationToken.None)), pipe);
        Assert.Equal(1, update.UpdatedFiles);
        Assert.Equal(1, update.FailedFiles);
        var search = NoteSearchIndexService.Search(root.Path, "searchable", 5, CancellationToken.None);
        Assert.Equal(normal, Assert.Single(search.Hits).Path);
    }

    [UnixFact]
    [Trait("Category", "Unit")]
    public async Task AttachmentImport_RejectsPipesBeforeCopyOrReuse()
    {
        using var root = new TestDirectory();
        var vault = Directory.CreateDirectory(Path.Combine(root.Path, "Vault")).FullName;
        var note = Path.Combine(vault, "Plan.md");
        File.WriteAllText(note, "Note");

        foreach (var sourceFolder in new[] { root.Path, vault })
        {
            var pipe = Path.Combine(sourceFolder, "Waiting.pdf");
            var status = OperatingSystem.IsMacOS() ? MkfifoMac(pipe, 0x180) : MkfifoLinux(pipe, 0x180);
            Assert.Equal(0, status);

            var import = Task.Run(() => AttachmentDropImportService.Import(pipe, vault, note, pdfOnly: true));
            await Assert.ThrowsAsync<IOException>(() => CompleteWithoutPipeWriter(import, pipe));
            Assert.DoesNotContain(Directory.EnumerateFiles(vault), path => path.EndsWith(".tmp", StringComparison.Ordinal));
        }
    }

    private static async Task<T> CompleteWithoutPipeWriter<T>(Task<T> action, string pipe)
    {
        try
        {
            return await action.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            // Unblock a regressed reader before failing so it cannot retain the index writer semaphore.
            var descriptor = OperatingSystem.IsMacOS() ? OpenMac(pipe, 0x5) : OpenLinux(pipe, 0x801);
            if (descriptor >= 0)
            {
                using var writer = new SafeFileHandle((nint)descriptor, ownsHandle: true);
            }

            await action.WaitAsync(TimeSpan.FromSeconds(5));
            throw;
        }
    }

    public sealed class UnixFactAttribute : FactAttribute
    {
        public UnixFactAttribute()
        {
            if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()))
            {
                Skip = "Requires a POSIX FIFO.";
            }
        }
    }

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("NoteManager.VaultReliability.").FullName;

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "mkfifo")]
    private static extern int MkfifoMac([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MkfifoLinux([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "open")]
    private static extern int OpenMac([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "open")]
    private static extern int OpenLinux([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
}
