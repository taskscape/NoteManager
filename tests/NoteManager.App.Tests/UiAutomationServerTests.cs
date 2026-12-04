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

    [Fact]
    public async Task ShowPluginsCommand_InvokesTheDialogCallbackInsteadOfOpeningAFolder()
    {
        var pipeName = $"nm-{Guid.NewGuid():N}"[..15];
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new UiAutomationServer(
            pipeName,
            (_, _) => throw new InvalidOperationException("The command must not request a folder."),
            importPdf: null,
            openShare: null,
            showPlugins: _ =>
            {
                shown.SetResult();
                return Task.CompletedTask;
            });
        server.Start();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var response = await SendCommandAsync(pipeName, "show-plugins", timeout.Token);

        Assert.Equal("OK", response);
        await shown.Task.WaitAsync(timeout.Token);
    }

    [Theory]
    [InlineData("import-pdf|missing.pdf")]
    [InlineData("open-share")]
    [InlineData("show-plugins")]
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
