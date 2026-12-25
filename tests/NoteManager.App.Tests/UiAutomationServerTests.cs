using System.IO.Pipes;
using NoteManager.App.Services;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Contract")]
public sealed class UiAutomationServerTests
{
    [Fact]
    public async Task FolderCommand_RunsAcrossCurrentPlatformNamedPipe()
    {
        var pipeName = $"nm-{Guid.NewGuid():N}"[..15];
        var receivedFolder = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new UiAutomationServer(
            pipeName,
            (folder, _) =>
            {
                receivedFolder.TrySetResult(folder);
                return Task.CompletedTask;
            });
        server.Start();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var expectedFolder = Path.GetFullPath(Path.GetTempPath());
        var response = await SendCommandAsync(pipeName, $"folder|{expectedFolder}", timeout.Token);

        Assert.Equal("OK", response);
        Assert.Equal(
            expectedFolder,
            await receivedFolder.Task.WaitAsync(timeout.Token));
    }

    [Fact]
    public async Task FolderCommand_ExpiredDeadlineNeverInvokesTheCallback()
    {
        var pipeName = $"nm-{Guid.NewGuid():N}"[..15];
        using var server = new UiAutomationServer(pipeName,
            (_, _) => throw new InvalidOperationException("The expired request reached the callback."));
        server.Start();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeMilliseconds();
        var response = await SendCommandAsync(
            pipeName, $"folder-before|{deadline}|{Path.GetTempPath()}", timeout.Token);

        Assert.StartsWith("ERROR|TimeoutException|", response);
    }

    [Fact]
    public async Task FolderCommand_DeadlineCancelsAStartedChangeBeforeItApplies()
    {
        var pipeName = $"nm-{Guid.NewGuid():N}"[..15];
        var opened = false;
        var started = false;
        using var server = new UiAutomationServer(pipeName, async (_, cancellationToken) =>
        {
            started = true;
            await Task.Delay(TimeSpan.FromSeconds(4), cancellationToken);
            opened = true;
        });
        server.Start();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var deadline = DateTimeOffset.UtcNow.AddSeconds(1).ToUnixTimeMilliseconds();
        var response = await SendCommandAsync(
            pipeName, $"folder-before|{deadline}|{Path.GetTempPath()}", timeout.Token);

        Assert.True(started);
        Assert.False(opened);
        Assert.StartsWith("ERROR|TimeoutException|", response);
    }

    [Theory]
    [InlineData("show-plugins")]
    [InlineData("show-pdf-picker")]
    public async Task DialogCommand_InvokesTheRequestedDialogInsteadOfOpeningAFolder(string command)
    {
        var pipeName = $"nm-{Guid.NewGuid():N}"[..15];
        var shown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new UiAutomationServer(
            pipeName,
            (_, _) => throw new InvalidOperationException("The command must not request a folder."),
            importPdf: null,
            openShare: null,
            showPlugins: _ =>
            {
                shown.SetResult("show-plugins");
                return Task.CompletedTask;
            },
            showPdfPicker: _ =>
            {
                shown.SetResult("show-pdf-picker");
                return Task.CompletedTask;
            });
        server.Start();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var response = await SendCommandAsync(pipeName, command, timeout.Token);

        Assert.Equal("OK", response);
        Assert.Equal(command, await shown.Task.WaitAsync(timeout.Token));
    }

    [Theory]
    [InlineData("import-pdf|missing.pdf")]
    [InlineData("open-share")]
    [InlineData("show-plugins")]
    [InlineData("show-pdf-picker")]
    public async Task UnavailableCommand_ReturnsAnErrorInsteadOfSuccessOrFolderChange(string command)
    {
        var pipeName = $"nm-{Guid.NewGuid():N}"[..15];
        using var server = new UiAutomationServer(
            pipeName,
            (_, _) => throw new InvalidOperationException("The command must not request a folder."));
        server.Start();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var response = await SendCommandAsync(pipeName, command, timeout.Token);

        Assert.StartsWith("ERROR|NotSupportedException|", response);
    }

    [Fact]
    public async Task PartialAndOversizedRequests_DoNotBlockTheNextClient()
    {
        var name = $"nm-{Guid.NewGuid():N}"[..15];
        var calls = 0;
        using var server = new UiAutomationServer(name, (_, _) =>
        {
            calls++;
            return Task.CompletedTask;
        }) { ClientTimeout = TimeSpan.FromMilliseconds(300) };
        server.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var partial = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await partial.ConnectAsync(deadline.Token);
        await partial.WriteAsync("folder|"u8.ToArray(), deadline.Token);
        Assert.Equal("OK", await SendCommandAsync(name, $"folder|{Path.GetTempPath()}", deadline.Token));
        Assert.StartsWith("ERROR|InvalidDataException|",
            await SendCommandAsync(name, new string('a', 128 * 1024 + 1), deadline.Token));
        Assert.Equal("OK", await SendCommandAsync(name, $"folder|{Path.GetTempPath()}", deadline.Token));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ListenerRestartsAfterAnUnexpectedAcceptFailure()
    {
        var name = $"nm-{Guid.NewGuid():N}"[..15];
        var attempts = 0;
        using var server = new UiAutomationServer(name, (_, _) => Task.CompletedTask)
        {
            BeforeAccept = _ => ++attempts == 1
                ? Task.FromException(new InvalidOperationException("temporary accept failure"))
                : Task.CompletedTask
        };
        server.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal("OK", await SendCommandAsync(name, $"folder|{Path.GetTempPath()}", deadline.Token));
        Assert.True(attempts >= 2);
    }

    private static async Task<string?> SendCommandAsync(
        string pipeName,
        string command,
        CancellationToken cancellationToken)
    {
        await using var client = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous);
        await client.ConnectAsync(cancellationToken);
        await using var writer = new StreamWriter(client, leaveOpen: true);
        using var reader = new StreamReader(client, leaveOpen: true);
        await writer.WriteLineAsync(command.AsMemory(), cancellationToken);
        await writer.FlushAsync(cancellationToken);
        return await reader.ReadLineAsync(cancellationToken);
    }
}
