using System.Globalization;
using System.IO.Pipes;
using System.Text;

namespace NoteManager.App.Services;

public sealed class UiAutomationServer : IDisposable
{
    private const string FolderCommandPrefix = "folder|";
    private const string FolderBeforeCommandPrefix = "folder-before|";
    private const string ImportPdfCommandPrefix = "import-pdf|";
    private const string OpenShareCommand = "open-share";
    private const string ShowPluginsCommand = "show-plugins";
    private const string ShowPdfPickerCommand = "show-pdf-picker";

    private const int MaximumCommandBytes = 128 * 1024;
    internal TimeSpan ClientTimeout { get; init; } = TimeSpan.FromSeconds(2);
    private readonly string _pipeName;
    private readonly Func<string, CancellationToken, Task> _changeFolder;
    private readonly Func<string, CancellationToken, Task>? _importPdf;
    private readonly Func<CancellationToken, Task>? _openShare;
    private readonly Func<CancellationToken, Task>? _showPlugins;
    private readonly Func<CancellationToken, Task>? _showPdfPicker;
    private readonly CancellationTokenSource _cancellation = new();
    private Task? _listenerTask;
    private int _disposed;
    internal Func<CancellationToken, Task>? BeforeAccept { get; init; }

    public UiAutomationServer(
        string pipeName,
        Func<string, CancellationToken, Task> changeFolder,
        Func<string, CancellationToken, Task>? importPdf = null,
        Func<CancellationToken, Task>? openShare = null)
        : this(pipeName, changeFolder, importPdf, openShare, showPlugins: null)
    {
    }

    public UiAutomationServer(
        string pipeName,
        Func<string, CancellationToken, Task> changeFolder,
        Func<string, CancellationToken, Task>? importPdf,
        Func<CancellationToken, Task>? openShare,
        Func<CancellationToken, Task>? showPlugins)
        : this(pipeName, changeFolder, importPdf, openShare, showPlugins, showPdfPicker: null)
    {
    }

    public UiAutomationServer(
        string pipeName,
        Func<string, CancellationToken, Task> changeFolder,
        Func<string, CancellationToken, Task>? importPdf,
        Func<CancellationToken, Task>? openShare,
        Func<CancellationToken, Task>? showPlugins,
        Func<CancellationToken, Task>? showPdfPicker)
    {
        _pipeName = pipeName;
        _changeFolder = changeFolder;
        _importPdf = importPdf;
        _openShare = openShare;
        _showPlugins = showPlugins;
        _showPdfPicker = showPdfPicker;
    }

    public void Start()
    {
        if (_listenerTask is not null)
        {
            throw new InvalidOperationException("The folder automation server is already running.");
        }

        var token = _cancellation.Token;
        _listenerTask = Task.Run(() => ListenAsync(token));
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (BeforeAccept is { } beforeAccept)
                {
                    await beforeAccept(cancellationToken);
                }
                await ListenForOneCommandAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A stalled client owns only its connection.
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                if (exception is not IOException)
                {
                    new ApplicationActivityLog().TryWriteOperationFailure("Automation listener", exception);
                }

                // Recreate the pipe after a failed accept without spinning on persistent errors.
                await Task.Delay(100, cancellationToken);
            }
        }
    }

    private async Task ListenForOneCommandAsync(CancellationToken cancellationToken)
    {
        await using var server = new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await server.WaitForConnectionAsync(cancellationToken);

        string response;
        try
        {
            var command = await ReadCommandAsync(server, cancellationToken);
            if (string.IsNullOrWhiteSpace(command))
            {
                return;
            }

            await ExecuteCommandAsync(command, cancellationToken);
            response = "OK";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            response = $"ERROR|{exception.GetType().Name}|{exception.Message.ReplaceLineEndings(" ")}";
        }

        var responseBytes = Encoding.UTF8.GetBytes(response + "\n");
        using var writeDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        writeDeadline.CancelAfter(ClientTimeout);
        await server.WriteAsync(responseBytes, writeDeadline.Token);
        await server.FlushAsync(writeDeadline.Token);
    }

    private async Task<string?> ReadCommandAsync(Stream stream, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ClientTimeout);
        using var line = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, deadline.Token);
            if (count == 0)
            {
                return null;
            }

            var newline = Array.IndexOf(buffer, (byte)'\n', 0, count);
            var length = newline < 0 ? count : newline;
            if (line.Length + length > MaximumCommandBytes)
            {
                throw new InvalidDataException("The automation command is too long.");
            }

            line.Write(buffer, 0, length);
            if (newline >= 0)
            {
                return new UTF8Encoding(false, true).GetString(line.GetBuffer(), 0, (int)line.Length)
                    .TrimStart('\uFEFF').TrimEnd('\r');
            }
        }
    }

    private async Task ExecuteCommandAsync(
        string command,
        CancellationToken cancellationToken)
    {
        if (command.StartsWith(
                ImportPdfCommandPrefix,
                StringComparison.Ordinal))
        {
            if (_importPdf is null)
            {
                throw new NotSupportedException("PDF import is unavailable for this automation server.");
            }

            var pdfPath = command[ImportPdfCommandPrefix.Length..];
            await _importPdf(Path.GetFullPath(pdfPath), cancellationToken);
            return;
        }

        if (command.Equals(OpenShareCommand, StringComparison.Ordinal))
        {
            var openShare = _openShare
                ?? throw new NotSupportedException("Share is unavailable for this automation server.");
            await openShare(cancellationToken);
            return;
        }

        if (command.Equals(ShowPluginsCommand, StringComparison.Ordinal))
        {
            var showPlugins = _showPlugins
                ?? throw new NotSupportedException("The Plugins dialog is unavailable for this automation server.");
            await showPlugins(cancellationToken);
            return;
        }

        if (command.Equals(ShowPdfPickerCommand, StringComparison.Ordinal))
        {
            var showPdfPicker = _showPdfPicker
                ?? throw new NotSupportedException("The PDF document picker is unavailable for this automation server.");
            await showPdfPicker(cancellationToken);
            return;
        }

        if (command.StartsWith(FolderBeforeCommandPrefix, StringComparison.Ordinal))
        {
            var arguments = command[FolderBeforeCommandPrefix.Length..].Split('|', 2);
            if (arguments.Length != 2
                || !long.TryParse(arguments[0], NumberStyles.None, CultureInfo.InvariantCulture, out var deadline))
            {
                throw new ArgumentException("The folder command requires a Unix millisecond deadline and a folder path.");
            }

            var remaining = deadline - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (remaining <= 0)
            {
                throw new TimeoutException("The folder change expired before it could start.");
            }

            // The helper and listener run on the same machine. Refuse an unbounded client deadline.
            if (remaining > 30_000)
            {
                throw new ArgumentException("The folder change deadline is more than 30 seconds away.");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(remaining));
            try
            {
                await _changeFolder(Path.GetFullPath(arguments[1]), timeout.Token);
            }
            catch (OperationCanceledException exception) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The folder change expired before it could finish.", exception);
            }
            return;
        }

        var folderPath = command.StartsWith(
                FolderCommandPrefix,
                StringComparison.Ordinal)
            ? command[FolderCommandPrefix.Length..]
            : command;
        await _changeFolder(Path.GetFullPath(folderPath), cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _cancellation.Cancel();
        // A callback may be waiting for the UI thread that requested disposal.
        // Transfer cleanup to the listener instead of blocking that dispatcher.
        if (_listenerTask is { } listener)
        {
            _ = listener.ContinueWith(task =>
            {
                if (task.Exception is { } error)
                {
                    new ApplicationActivityLog().TryWriteOperationFailure("Automation listener", error);
                }
                _cancellation.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        else
        {
            _cancellation.Dispose();
        }
    }
}
