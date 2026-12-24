using NoteManager.Plugins;
using Xunit;

namespace NoteManager.Plugin.DocumentConversion.Tests;

[Trait("Category", "Integration")]
public sealed class DocumentConversionPluginTests
{
    [Fact]
    public async Task StartAsync_CreatesConfigurationAndRunsTheFirstScanImmediately()
    {
        using var folder = new TemporaryFolder();
        var configurationDirectory = Path.Combine(
            folder.Path,
            ".note",
            "plugins",
            "document-conversion");
        var firstScan = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new PluginHostContext(
            folder.Path,
            configurationDirectory,
            _ => Task.FromResult(true),
            status =>
            {
                if (status.Contains(
                        "Document conversion complete",
                        StringComparison.Ordinal))
                {
                    firstScan.TrySetResult();
                }
            });
        var cliPath = Path.Combine(folder.Path, "DOC2MD.Cli.exe");
        File.WriteAllText(cliPath, string.Empty);
        await using var plugin = new DocumentConversionPlugin(cliPath);

        await plugin.StartAsync(context);
        await firstScan.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(File.Exists(Path.Combine(
            configurationDirectory,
            "settings.json")));
        Assert.True(Directory.EnumerateFiles(
                Path.Combine(configurationDirectory, "logs"),
                "DocumentConversion-*.log")
            .Any());
    }

    [Fact]
    public async Task StartAsync_FailsWithInstalledPathGuidanceWhenDoc2MdIsMissing()
    {
        using var folder = new TemporaryFolder();
        var missingCliPath = Path.Combine(folder.Path, "missing", "DOC2MD.Cli.exe");
        var statuses = new List<string>();
        var context = new PluginHostContext(
            folder.Path,
            Path.Combine(folder.Path, ".note", "plugins", "document-conversion"),
            _ => Task.FromResult(true),
            statuses.Add);
        await using var plugin = new DocumentConversionPlugin(missingCliPath);

        var exception = await Assert.ThrowsAsync<FileNotFoundException>(
            () => plugin.StartAsync(context));

        Assert.Contains(missingCliPath, exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            statuses,
            status => status.Contains("Install DOC2MD", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DisabledConverterExposesInactiveStateAndManualTriggerIsHarmless()
    {
        using var folder = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "settings.json"), """{"Enabled":false}""");
        await using var plugin = new DocumentConversionPlugin(Path.Combine(folder.Path, "missing.exe"));
        var context = new PluginHostContext(folder.Path, folder.Path, _ => Task.FromResult(true), _ => { });

        await plugin.StartAsync(context);
        await plugin.ConvertPendingDocumentsAsync();

        Assert.Equal("Disabled in its settings file", ((INoteManagerPluginState)plugin).InactiveReason);
    }

    [Fact]
    public async Task StopAsync_CancelsManualConversionAndWaitsForItToDrain()
    {
        using var folder = new TemporaryFolder();
        var cli = Path.Combine(folder.Path, "converter.exe");
        File.WriteAllText(cli, string.Empty);
        var firstScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new CancelableRunner();
        var context = new PluginHostContext(
            folder.Path, Path.Combine(folder.Path, ".note"), _ => Task.FromResult(true),
            status =>
            {
                if (status.StartsWith("Document conversion complete", StringComparison.Ordinal))
                {
                    firstScan.TrySetResult();
                }
            });
        await using var plugin = new DocumentConversionPlugin(cli, runner);
        var deadline = TimeSpan.FromSeconds(10);

        await plugin.StartAsync(context);
        await firstScan.Task.WaitAsync(deadline);
        File.WriteAllText(Path.Combine(folder.Path, "manual.pdf"), "PDF fixture");
        var manual = plugin.ConvertPendingDocumentsAsync();
        await runner.Started.Task.WaitAsync(deadline);
        using var timeout = new CancellationTokenSource();
        var stopping = plugin.StopAsync(timeout.Token);
        try
        {
            await runner.CancellationObserved.Task.WaitAsync(deadline);
            Assert.False(stopping.IsCompleted);
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping);
            stopping = plugin.StopAsync();
            Assert.False(stopping.IsCompleted);
        }
        finally
        {
            runner.AllowExit.TrySetResult();
        }

        await stopping.WaitAsync(deadline);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manual);
        await plugin.ConvertPendingDocumentsAsync();
    }

    private sealed class CancelableRunner : IDoc2MdProcessRunner
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowExit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Doc2MdProcessResult> ConvertFileAsync(
            string inputPath, string outputPath, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("Expected conversion to be canceled.");
            }
            finally
            {
                CancellationObserved.TrySetResult();
                await AllowExit.Task;
            }
        }
    }

    [Fact]
    public void DefaultCliExecutablePath_UsesTheDOC2MDInstallerLocation()
    {
        Assert.Equal(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Taskscape", "DOC2MD", "DOC2MD.Cli.exe"),
            DocumentConversionPlugin.DefaultCliExecutablePath);
    }

    [Fact]
    public async Task StartAsync_UsesDoc2MdBeneathTheResolvedProgramFilesFolder()
    {
        using var folder = new TemporaryFolder();
        var programFiles = Path.Combine(folder.Path, "Alternate Program Files");
        var executable = DocumentConversionPlugin.GetCliExecutablePath(programFiles);
        Assert.Equal(Path.Combine(programFiles, "Taskscape", "DOC2MD", "DOC2MD.Cli.exe"), executable);
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        File.WriteAllText(executable, string.Empty);
        await using var plugin = new DocumentConversionPlugin(executable);

        await plugin.StartAsync(new PluginHostContext(folder.Path, Path.Combine(folder.Path, ".note", "converter"),
            _ => Task.FromResult(true), _ => { }));

        Assert.Null(plugin.InactiveReason);
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = Directory.CreateDirectory(System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"NoteManager.DocumentConversion.{Guid.NewGuid():N}"))
                .FullName;
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
