using NoteManager.Plugins;

namespace NoteManager.Plugin.DocumentConversion;

public sealed class DocumentConversionPlugin : INoteManagerPlugin, INoteManagerPluginState, IDocumentConversionTrigger
{
    public static string DefaultCliExecutablePath
        => GetCliExecutablePath(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));

    internal static string GetCliExecutablePath(string programFilesDirectory)
        => Path.Combine(programFilesDirectory, "Taskscape", "DOC2MD", "DOC2MD.Cli.exe");

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _conversionLock = new(1, 1);
    private readonly HashSet<Task> _manualConversions = [];
    private readonly string? _cliExecutablePath;
    private readonly IDoc2MdProcessRunner? _processRunner;
    private CancellationTokenSource? _cancellation;
    private Task? _scheduler;
    private Task? _drain;
    private PluginHostContext? _context;
    private DocumentConversionService? _service;
    private DocumentConversionLog? _log;

    public DocumentConversionPlugin()
    {
        if (OperatingSystem.IsWindows())
        {
            _cliExecutablePath = DefaultCliExecutablePath;
        }
    }

    internal DocumentConversionPlugin(string cliExecutablePath, IDoc2MdProcessRunner? processRunner = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cliExecutablePath);
        _cliExecutablePath = Path.GetFullPath(cliExecutablePath);
        _processRunner = processRunner;
    }

    public string? InactiveReason { get; private set; }

    public PluginMetadata Metadata { get; } = new(
        "document-conversion",
        "Document Conversion",
        "Creates missing Markdown counterparts for PDFs, Office files, and other supported documents every five minutes.",
        "1.0.0");

    public async Task StartAsync(
        PluginHostContext context,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            await StopCoreAsync(cancellationToken);
            InactiveReason = null;
            if (_cliExecutablePath is null)
            {
                InactiveReason = "Document Conversion requires the Windows DOC2MD application";
                return;
            }

            var options = DocumentConversionOptions.LoadOrCreate(
                context.ConfigurationDirectory);
            if (!options.Enabled)
            {
                InactiveReason = "Disabled in its settings file";
                return;
            }

            options.Validate();
            if (!File.Exists(_cliExecutablePath))
            {
                var message =
                    $"Document Conversion requires DOC2MD to be installed at '{_cliExecutablePath}'. "
                    + "Install DOC2MD in its default location, then restart NoteManager.";
                context.ReportStatus(message);
                throw new FileNotFoundException(message, _cliExecutablePath);
            }

            var log = new DocumentConversionLog(context.ConfigurationDirectory);
            var runner = _processRunner ?? new Doc2MdProcessRunner(_cliExecutablePath, options);
            var service = new DocumentConversionService(runner, log, options);
            _context = context;
            _service = service;
            _log = log;
            _cancellation = new CancellationTokenSource();
            var sessionToken = _cancellation.Token;
            _scheduler = Task.Run(() => RunSchedulerAsync(context, options, service, log, sessionToken));
            context.ReportStatus(
                $"Document conversion scheduled every {options.IntervalMinutes:N0} minute(s). First scan is starting now.");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            await StopCoreAsync(cancellationToken);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task ConvertPendingDocumentsAsync(
        CancellationToken cancellationToken = default)
    {
        Task conversion;
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            if (_context is not { } context || _service is not { } service
                || _log is not { } log || _cancellation is not { } session)
            {
                return;
            }

            // Register the job before releasing the lock so StopAsync can cancel and drain it.
            var linked = CancellationTokenSource.CreateLinkedTokenSource(session.Token, cancellationToken);
            conversion = Task.Run(async () =>
            {
                using (linked)
                {
                    await RunConversionAsync(context, service, log, linked.Token);
                }
            });
            _manualConversions.RemoveWhere(task => task.IsCompleted);
            _manualConversions.Add(conversion);
        }
        finally
        {
            _lifecycleLock.Release();
        }

        await conversion;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        _lifecycleLock.Dispose();
        _conversionLock.Dispose();
    }

    private async Task RunSchedulerAsync(
        PluginHostContext context,
        DocumentConversionOptions options,
        DocumentConversionService service,
        DocumentConversionLog log,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.IntervalMinutes));
            do
            {
                try
                {
                    await RunConversionAsync(context, service, log, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is not OutOfMemoryException)
                {
                    // A failed host callback or lock acquisition must not end the scheduler.
                    await log.TryWriteAsync($"Document conversion cycle failed: {error.Message}", CancellationToken.None);
                }
            } while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Deactivation, a folder switch, or shutdown ends this scheduler.
        }
    }

    private static async Task RunCycleAsync(
        PluginHostContext context,
        DocumentConversionService service,
        DocumentConversionLog log,
        CancellationToken cancellationToken)
    {
        try
        {
            await service.ConvertPendingAsync(context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            var message = $"Document conversion scan failed: {exception.Message}";
            await log.TryWriteAsync(message, CancellationToken.None);
            context.ReportStatus(message);
        }
    }

    private async Task RunConversionAsync(
        PluginHostContext context,
        DocumentConversionService service,
        DocumentConversionLog log,
        CancellationToken cancellationToken)
    {
        await _conversionLock.WaitAsync(cancellationToken);
        try
        {
            // Manual imports and the scheduled scan must not race over the same pending files.
            await RunCycleAsync(context, service, log, cancellationToken);
        }
        finally
        {
            _conversionLock.Release();
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        if (_cancellation is { } cancellation)
        {
            _cancellation = null;
            var operations = _manualConversions.ToList();
            _manualConversions.Clear();
            if (_scheduler is { } scheduler)
            {
                operations.Add(scheduler);
            }

            _scheduler = null;
            _context = null;
            _service = null;
            _log = null;
            _drain = DrainAsync(cancellation, Task.WhenAll(operations));
        }

        // A caller can stop waiting, but the next stop or start must still join the worker.
        if (_drain is { } drain)
        {
            await drain.WaitAsync(cancellationToken);
            _drain = null;
        }
    }

    private static async Task DrainAsync(CancellationTokenSource session, Task workers)
    {
        using (session)
        {
            session.Cancel();
            try
            {
                await workers;
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested)
            {
                // A cancelled worker has finished its cleanup.
            }
        }
    }
}
