using NoteManager.Plugins;

namespace NoteManager.Plugin.GitIntegration;

public sealed class GitIntegrationPlugin : INoteManagerPlugin, INoteManagerPluginState
{
    internal const string PluginId = "git-integration";

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private CancellationTokenSource? _cancellation;
    private Task? _scheduler;
    private Task? _drain;

    public string? InactiveReason { get; private set; }

    public PluginMetadata Metadata { get; } = new(
        PluginId,
        "Git Integration",
        "Automatically pulls, commits, and pushes an already configured notes repository.",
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
            var options = GitSynchronizationOptions.LoadOrCreate(
                context.ConfigurationDirectory);
            if (!options.Enabled)
            {
                InactiveReason = "Disabled in its settings file";
                return;
            }

            options.Validate();
            _cancellation = new CancellationTokenSource();
            var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                _cancellation.Token);
            // The host marshals editor callbacks. Git inspection and hashing must
            // never inherit the Avalonia dispatcher from activation.
            _scheduler = Task.Run(() => RunSchedulerAsync(context, options, linkedCancellation));
            GitSynchronizationIndicators.ReportPending(context);
            context.ReportStatus(
                $"Git synchronization scheduled every {options.IntervalMinutes:N0} minute(s).");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            GitSynchronizationIndicators.ReportError(context);
            throw;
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

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        _lifecycleLock.Dispose();
    }

    private async Task RunSchedulerAsync(
        PluginHostContext context,
        GitSynchronizationOptions options,
        CancellationTokenSource linkedCancellation)
    {
        using (linkedCancellation)
        {
            var cancellationToken = linkedCancellation.Token;
            var runner = new GitProcessRunner(
                options.GitExecutablePath,
                TimeSpan.FromSeconds(options.CommandTimeoutSeconds));
            var log = new GitSynchronizationLog(context.ConfigurationDirectory);
            var service = new GitSynchronizationService(
                runner,
                log,
                options.CommitMessagePrefix);

            await RunCyclesAsync(
                context,
                TimeSpan.FromMinutes(options.IntervalMinutes),
                token => service.SynchronizeAsync(context, token),
                log,
                cancellationToken);
        }
    }

    internal static async Task RunCyclesAsync(
        PluginHostContext context,
        TimeSpan interval,
        Func<CancellationToken, Task> synchronizeAsync,
        GitSynchronizationLog log,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Delay(interval, cancellationToken);
                try
                {
                    await synchronizeAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    var message = $"Git synchronization failed. The next scheduled cycle will retry. {exception.Message}";
                    GitSynchronizationIndicators.ReportError(context);
                    await log.TryWriteAsync(message, CancellationToken.None);
                    context.ReportStatus(message);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Deactivation, a folder switch, or shutdown ends this scheduler.
        }
    }

    private async Task StopCoreAsync(CancellationToken cancellationToken)
    {
        if (_cancellation is { } cancellation)
        {
            _cancellation = null;
            var scheduler = _scheduler;
            _scheduler = null;
            _drain = DrainAsync(cancellation, scheduler ?? Task.CompletedTask);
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
