using System.Collections.ObjectModel;
using NoteManager.App.Infrastructure;
using NoteManager.App.Services;
using NoteManager.Plugins;

namespace NoteManager.Desktop.Services;

public sealed class PluginListItemViewModel : ObservableObject
{
    private bool _isEnabled;
    private bool _isRunning;
    private string _status;

    internal PluginListItemViewModel(DiscoveredPlugin discoveredPlugin)
    {
        DiscoveredPlugin = discoveredPlugin;
        Name = discoveredPlugin.Instance?.Metadata.Name
               ?? Path.GetFileNameWithoutExtension(discoveredPlugin.AssemblyPath);
        Description = discoveredPlugin.Instance?.Metadata.Description
                      ?? "This plugin could not be loaded.";
        Version = discoveredPlugin.Instance?.Metadata.Version ?? string.Empty;
        Id = discoveredPlugin.Instance?.Metadata.Id
             ?? Path.GetFileNameWithoutExtension(discoveredPlugin.AssemblyPath);
        _status = discoveredPlugin.LoadError is null
            ? "Available"
            : $"Load failed: {discoveredPlugin.LoadError}";
    }

    internal DiscoveredPlugin DiscoveredPlugin { get; }

    public string Id { get; }

    public string Name { get; }

    public string Description { get; }

    public string Version { get; }

    public bool IsAvailable => DiscoveredPlugin.IsAvailable;

    public bool IsEnabled
    {
        get => _isEnabled;
        internal set => SetProperty(ref _isEnabled, value);
    }

    public bool IsRunning
    {
        get => _isRunning;
        internal set => SetProperty(ref _isRunning, value);
    }

    public string Status
    {
        get => _status;
        internal set => SetProperty(ref _status, value);
    }

    public bool CanChangeActivation { get; internal set; }
    internal bool StopFailed { get; set; }
    internal Task? PendingStop { get; set; }
    internal long RunId;

    internal void NotifyActivationAvailabilityChanged()
        => OnPropertyChanged(nameof(CanChangeActivation));
}

public sealed class PluginManager
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly PluginActivationStore _activationStore;
    private readonly ApplicationActivityLog _activityLog;
    // Each host callback carries its originating vault so the desktop can reject stale plugin work.
    private readonly Func<string, CancellationToken, Task<bool>> _saveActiveNoteAsync;
    private readonly Func<string, CancellationToken, Task>? _refreshDocumentsAsync;
    private readonly Action<string, string> _reportStatus;
    private readonly Action<string, PluginIndicatorStatus> _reportIndicatorStatus;
    private readonly Action<string, string, bool> _reportIndicatorVisibility;
    private string? _vaultPath;
    private long _activationGeneration;

    public PluginManager(
        string applicationDirectory,
        Func<string, CancellationToken, Task<bool>> saveActiveNoteAsync,
        Action<string, string> reportStatus,
        Action<string, PluginIndicatorStatus> reportIndicatorStatus,
        Action<string, string, bool> reportIndicatorVisibility,
        Func<string, CancellationToken, Task>? refreshDocumentsAsync = null)
        : this(new PluginCatalog().Discover(applicationDirectory),
            saveActiveNoteAsync, reportStatus, reportIndicatorStatus, reportIndicatorVisibility,
            refreshDocumentsAsync, new ApplicationActivityLog())
    {
    }

    internal PluginManager(
        IEnumerable<DiscoveredPlugin> discoveredPlugins,
        Func<string, CancellationToken, Task<bool>> saveActiveNoteAsync,
        Action<string, string> reportStatus,
        Action<string, PluginIndicatorStatus> reportIndicatorStatus,
        Action<string, string, bool> reportIndicatorVisibility,
        Func<string, CancellationToken, Task>? refreshDocumentsAsync,
        ApplicationActivityLog activityLog)
    {
        _activityLog = activityLog;
        _saveActiveNoteAsync = saveActiveNoteAsync;
        _refreshDocumentsAsync = refreshDocumentsAsync;
        _reportStatus = reportStatus;
        _reportIndicatorStatus = reportIndicatorStatus;
        _reportIndicatorVisibility = reportIndicatorVisibility;

        Plugins = new ObservableCollection<PluginListItemViewModel>(
            discoveredPlugins
                .Select(plugin => new PluginListItemViewModel(plugin))
                .OrderBy(plugin => plugin.Name, StringComparer.OrdinalIgnoreCase));
        _activationStore = new PluginActivationStore(Plugins
            .Where(entry => entry.DiscoveredPlugin.Instance?.Metadata.EnabledByDefault == true)
            .Select(entry => entry.Id));
    }

    public ObservableCollection<PluginListItemViewModel> Plugins { get; }

    public string? VaultPath => _vaultPath;
    internal Uri? InfostackerBaseUri { get; init; }
    internal INotePublisher? ActivePublisher { get; private set; }
    internal event Action<string, INotePublisher?>? PublisherChanged;
    internal long ActivationGeneration => Volatile.Read(ref _activationGeneration);

    private void RefreshPublisher()
    {
        var publisher = Plugins
            .Where(entry => entry.IsEnabled && entry.IsRunning)
            .Select(entry => entry.DiscoveredPlugin.Instance)
            .OfType<INoteSharingPlugin>()
            .Select(plugin => plugin.Publisher)
            .FirstOrDefault(service => service is not null);
        if (!ReferenceEquals(publisher, ActivePublisher))
        {
            ActivePublisher = publisher;
            PublisherChanged?.Invoke(_vaultPath ?? string.Empty, publisher);
        }
    }

    public async Task SetVaultAsync(
        string vaultPath,
        CancellationToken cancellationToken = default)
    {
        var targetVault = Path.GetFullPath(vaultPath);
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            var previousVault = _vaultPath;
            _vaultPath = null;
            Interlocked.Increment(ref _activationGeneration);
            foreach (var entry in Plugins)
            {
                entry.CanChangeActivation = false;
                entry.NotifyActivationAvailabilityChanged();
            }

            await StopAllCoreAsync(previousVault, cancellationToken);
            _vaultPath = targetVault;
            IReadOnlySet<string> enabledPluginIds;
            try
            {
                enabledPluginIds = _activationStore.LoadWithRecovery(targetVault, out var warning);
                if (warning is not null)
                {
                    _reportStatus(targetVault, warning);
                    _activityLog.TryWriteOperationFailure("Read plugin activation", new InvalidDataException(warning));
                }
            }
            catch (Exception exception) when (
                exception is IOException
                or UnauthorizedAccessException
                or System.Text.Json.JsonException)
            {
                enabledPluginIds = new HashSet<string>();
                _reportStatus(targetVault, $"Plugin activation configuration could not be read: {exception.Message}");
            }

            foreach (var entry in Plugins)
            {
                _reportIndicatorVisibility(targetVault, entry.Id, false);
                entry.IsEnabled = enabledPluginIds.Contains(entry.Id);
                entry.CanChangeActivation = entry.IsAvailable && !entry.StopFailed;
                entry.NotifyActivationAvailabilityChanged();
                if (!entry.CanChangeActivation)
                {
                    continue;
                }

                entry.Status = entry.IsEnabled ? "Starting…" : "Available";
                if (entry.IsEnabled)
                {
                    await StartEntryAsync(entry, cancellationToken);
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
            RefreshPublisher();
        }
    }

    public Task SetEnabledAsync(
        PluginListItemViewModel entry,
        bool enabled,
        CancellationToken cancellationToken = default)
        => SetEnabledAsync(entry, enabled, _vaultPath, ActivationGeneration, cancellationToken);

    internal async Task SetEnabledAsync(
        PluginListItemViewModel entry,
        bool enabled,
        string? expectedVaultPath,
        long expectedGeneration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            if (_vaultPath is not { } vaultPath
                || !string.Equals(vaultPath, expectedVaultPath, StringComparison.Ordinal)
                || expectedGeneration != ActivationGeneration)
            {
                throw new InvalidOperationException(
                    "Open the Plugins dialog for the current notes folder before changing activation.");
            }

            if (!entry.IsAvailable)
            {
                throw new InvalidOperationException("This plugin could not be loaded.");
            }

            if (entry.StopFailed)
            {
                throw new InvalidOperationException("The plugin could not stop in the previous notes folder.");
            }

            var wasEnabled = await _activationStore.SetEnabledAsync(vaultPath, entry.Id, enabled, cancellationToken);
            entry.IsEnabled = enabled;

            // A failed start keeps the saved intent so reopening the vault can retry it.
            if (enabled)
            {
                if (!entry.IsRunning)
                {
                    entry.Status = "Starting…";
                    await StartEntryAsync(entry, cancellationToken);
                }

                return;
            }

            try
            {
                await StopEntryAsync(entry, cancellationToken);
            }
            catch (Exception exception)
            {
                entry.Status = $"Could not stop: {exception.Message}";
                _activityLog.TryWriteOperationFailure($"Stopping plugin {entry.Id}", exception);
                if (wasEnabled)
                {
                    try
                    {
                        await _activationStore.SetEnabledAsync(vaultPath, entry.Id, enabled: true);
                        entry.IsEnabled = true;
                    }
                    catch (Exception restoreException) when (
                        restoreException is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                    {
                        entry.Status += $". Could not restore the previous activation: {restoreException.Message}";
                        _activityLog.TryWriteOperationFailure($"Restoring activation for {entry.Id}", restoreException);
                    }
                }

                if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                return;
            }

            _reportIndicatorVisibility(vaultPath, entry.Id, false);
            entry.Status = "Available";
        }
        finally
        {
            _lifecycleLock.Release();
            RefreshPublisher();
        }
    }

    internal async Task<bool> TryStopForShutdownAsync(TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            await StopAllAsync(deadline.Token).WaitAsync(deadline.Token);
            return Plugins.All(entry => !entry.IsRunning && !entry.StopFailed);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            _activityLog.TryWriteOperationFailure("Plugin shutdown",
                new TimeoutException("The shutdown deadline elapsed while plugins were still stopping."));
            return false;
        }
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            Interlocked.Increment(ref _activationGeneration);
            await StopAllCoreAsync(_vaultPath, cancellationToken);
        }
        finally
        {
            _lifecycleLock.Release();
            RefreshPublisher();
        }
    }

    public Task<bool> TriggerDocumentConversionAsync(CancellationToken cancellationToken = default)
        => TriggerDocumentConversionAsync(_vaultPath, cancellationToken);

    internal async Task<bool> TriggerDocumentConversionAsync(
        string? expectedVaultPath,
        CancellationToken cancellationToken = default)
    {
        Task conversion;
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            if (expectedVaultPath is null || !string.Equals(_vaultPath, expectedVaultPath, StringComparison.Ordinal))
            {
                return false;
            }

            var converter = Plugins
                .Where(plugin => plugin.IsRunning)
                .Select(plugin => plugin.DiscoveredPlugin.Instance)
                .OfType<IDocumentConversionTrigger>()
                .FirstOrDefault();
            if (converter is null)
            {
                return false;
            }

            // Start registration under the lock, then let lifecycle operations cancel the session.
            conversion = converter.ConvertPendingDocumentsAsync(cancellationToken);
        }
        finally
        {
            _lifecycleLock.Release();
        }

        await conversion;
        return true;
    }

    private async Task StartEntryAsync(
        PluginListItemViewModel entry,
        CancellationToken cancellationToken)
    {
        if (_vaultPath is null || entry.DiscoveredPlugin.Instance is null)
        {
            return;
        }

        try
        {
            // Capture this run's vault because plugin callbacks can outlive a subsequent folder switch.
            var contextVaultPath = _vaultPath;
            var contextGeneration = ActivationGeneration;
            var run = Interlocked.Increment(ref entry.RunId);
            var configurationDirectory = _activationStore
                .GetPluginConfigurationDirectory(contextVaultPath, entry.Id);
            var context = new PluginHostContext(
                contextVaultPath,
                configurationDirectory,
                cancellation => IsCurrentRun()
                    ? _saveActiveNoteAsync(contextVaultPath, cancellation)
                    : Task.FromResult(false),
                message =>
                {
                    if (IsCurrentRun())
                    {
                        _reportStatus(contextVaultPath, message);
                    }
                },
                status =>
                {
                    if (IsCurrentRun())
                    {
                        _reportIndicatorStatus(contextVaultPath, status);
                    }
                },
                _refreshDocumentsAsync is null
                    ? null
                    : cancellation => IsCurrentRun()
                        ? _refreshDocumentsAsync(contextVaultPath, cancellation)
                        : Task.CompletedTask)
            {
                InfostackerBaseUri = InfostackerBaseUri
            };
            await entry.DiscoveredPlugin.Instance.StartAsync(context, cancellationToken);
            var inactiveReason = (entry.DiscoveredPlugin.Instance as INoteManagerPluginState)?.InactiveReason;
            entry.IsRunning = inactiveReason is null;
            entry.Status = inactiveReason ?? "Active";
            _reportIndicatorVisibility(contextVaultPath, entry.Id, entry.IsRunning);

            bool IsCurrentRun() => contextGeneration == ActivationGeneration && run == Volatile.Read(ref entry.RunId);
        }
        catch (Exception exception) when (
            exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            entry.IsRunning = false;
            entry.Status = $"Could not start: {exception.Message}";
            _reportIndicatorVisibility(_vaultPath, entry.Id, false);
            _reportStatus(_vaultPath, $"{entry.Name} could not start: {exception.Message}");
        }
    }

    private static async Task StopEntryAsync(
        PluginListItemViewModel entry,
        CancellationToken cancellationToken)
    {
        if ((!entry.IsRunning && !entry.StopFailed) || entry.DiscoveredPlugin.Instance is null)
        {
            return;
        }

        // A failed manual stop can restore the same running session. Vault
        // changes independently revoke all callbacks via ActivationGeneration.
        entry.Status = "Stopping…";
        try
        {
            // A timeout only ends our wait. Rejoin a non-cooperative stop
            // before starting another instance or invoking StopAsync again.
            entry.PendingStop ??= entry.DiscoveredPlugin.Instance.StopAsync(cancellationToken);
            await entry.PendingStop.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref entry.RunId);
            entry.Status = "Still stopping";
            entry.IsRunning = false;
            entry.StopFailed = true;
            throw;
        }
        finally
        {
            if (entry.PendingStop?.IsCompleted == true)
            {
                entry.PendingStop = null;
            }
        }
        Interlocked.Increment(ref entry.RunId);
        entry.IsRunning = false;
        entry.StopFailed = false;
    }

    private async Task StopAllCoreAsync(string? previousVault, CancellationToken cancellationToken)
    {
        foreach (var entry in Plugins.Where(plugin => plugin.IsRunning || plugin.StopFailed))
        {
            try
            {
                await StopEntryAsync(entry, cancellationToken);
                _reportIndicatorVisibility(previousVault ?? string.Empty, entry.Id, false);
                entry.Status = entry.IsEnabled ? "Inactive" : "Available";
            }
            catch (Exception exception) when (
                exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // A failed old session cannot be reused or manually triggered in a new vault.
                entry.IsRunning = false;
                entry.StopFailed = true;
                entry.CanChangeActivation = false;
                entry.NotifyActivationAvailabilityChanged();
                entry.Status = $"Could not stop: {exception.Message}";
                _reportIndicatorVisibility(previousVault ?? string.Empty, entry.Id, false);
                _activityLog.TryWriteOperationFailure($"Stopping plugin {entry.Id}", exception);
            }
        }
    }
}
