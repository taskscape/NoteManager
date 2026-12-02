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

    internal void NotifyActivationAvailabilityChanged()
        => OnPropertyChanged(nameof(CanChangeActivation));
}

public sealed class PluginManager
{
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly PluginActivationStore _activationStore = new();
    private readonly ApplicationActivityLog _activityLog;
    // Each host callback carries its originating vault so the desktop can reject stale plugin work.
    private readonly Func<string, CancellationToken, Task<bool>> _saveActiveNoteAsync;
    private readonly Func<string, CancellationToken, Task>? _refreshDocumentsAsync;
    private readonly Action<string, string> _reportStatus;
    private readonly Action<string, PluginIndicatorStatus> _reportIndicatorStatus;
    private readonly Action<string, string, bool> _reportIndicatorVisibility;
    private HashSet<string> _enabledPluginIds = new(StringComparer.OrdinalIgnoreCase);
    private string? _vaultPath;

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
    }

    public ObservableCollection<PluginListItemViewModel> Plugins { get; }

    public string? VaultPath => _vaultPath;

    public async Task SetVaultAsync(
        string vaultPath,
        CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            await StopAllCoreAsync(cancellationToken);
            _vaultPath = Path.GetFullPath(vaultPath);
            try
            {
                _enabledPluginIds = new HashSet<string>(
                    _activationStore.Load(_vaultPath),
                    StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception exception) when (
                exception is IOException
                or UnauthorizedAccessException
                or System.Text.Json.JsonException)
            {
                _enabledPluginIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // The activation error belongs to the vault being initialized, not a later vault.
                _reportStatus(_vaultPath, $"Plugin activation configuration could not be read: {exception.Message}");
            }

            foreach (var entry in Plugins)
            {
                _reportIndicatorVisibility(_vaultPath, entry.Id, false);
                entry.CanChangeActivation = entry.IsAvailable;
                entry.NotifyActivationAvailabilityChanged();
                entry.IsEnabled = _enabledPluginIds.Contains(entry.Id);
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
        }
    }

    public async Task SetEnabledAsync(
        PluginListItemViewModel entry,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            if (_vaultPath is null)
            {
                throw new InvalidOperationException(
                    "Open a notes folder before changing plugin activation.");
            }

            if (!entry.IsAvailable)
            {
                throw new InvalidOperationException("This plugin could not be loaded.");
            }

            var previousActivation = _enabledPluginIds;
            if (enabled != previousActivation.Contains(entry.Id))
            {
                var activation = new HashSet<string>(previousActivation, previousActivation.Comparer);
                if (enabled)
                {
                    activation.Add(entry.Id);
                }
                else
                {
                    activation.Remove(entry.Id);
                }

                _activationStore.Save(_vaultPath, activation);
                _enabledPluginIds = activation;
                entry.IsEnabled = enabled;
            }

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
                if (previousActivation.Contains(entry.Id))
                {
                    try
                    {
                        _activationStore.Save(_vaultPath, previousActivation);
                        _enabledPluginIds = previousActivation;
                        entry.IsEnabled = true;
                    }
                    catch (Exception restoreException) when (
                        restoreException is IOException or UnauthorizedAccessException)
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

            _reportIndicatorVisibility(_vaultPath, entry.Id, false);
            entry.Status = "Available";
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            await StopAllCoreAsync(cancellationToken, continueOnFailure: true);
        }
        finally
        {
            _lifecycleLock.Release();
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
            var configurationDirectory = _activationStore
                .GetPluginConfigurationDirectory(contextVaultPath, entry.Id);
            var context = new PluginHostContext(
                contextVaultPath,
                configurationDirectory,
                cancellation => _saveActiveNoteAsync(contextVaultPath, cancellation),
                message => _reportStatus(contextVaultPath, message),
                status => _reportIndicatorStatus(contextVaultPath, status),
                _refreshDocumentsAsync is null
                    ? null
                    : cancellation => _refreshDocumentsAsync(contextVaultPath, cancellation));
            await entry.DiscoveredPlugin.Instance.StartAsync(context, cancellationToken);
            var inactiveReason = (entry.DiscoveredPlugin.Instance as INoteManagerPluginState)?.InactiveReason;
            entry.IsRunning = inactiveReason is null;
            entry.Status = inactiveReason ?? "Active";
            _reportIndicatorVisibility(contextVaultPath, entry.Id, entry.IsRunning);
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
        if (!entry.IsRunning || entry.DiscoveredPlugin.Instance is null)
        {
            return;
        }

        await entry.DiscoveredPlugin.Instance.StopAsync(cancellationToken);
        entry.IsRunning = false;
    }

    private async Task StopAllCoreAsync(CancellationToken cancellationToken, bool continueOnFailure = false)
    {
        foreach (var entry in Plugins.Where(plugin => plugin.IsRunning))
        {
            try
            {
                await StopEntryAsync(entry, cancellationToken);
                _reportIndicatorVisibility(_vaultPath ?? string.Empty, entry.Id, false);
                entry.Status = entry.IsEnabled ? "Inactive" : "Available";
            }
            catch (Exception exception) when (continueOnFailure
                && (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
            {
                entry.Status = $"Could not stop: {exception.Message}";
                _activityLog.TryWriteOperationFailure($"Stopping plugin {entry.Id}", exception);
            }
        }
    }
}
