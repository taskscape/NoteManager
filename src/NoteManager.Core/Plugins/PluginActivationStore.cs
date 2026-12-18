using System.Text.Json;

namespace NoteManager.Plugins;

public sealed class PluginActivationStore
{
    public const string VaultMetadataFolderName = ".note";
    public const string PluginConfigurationFolderName = "plugins";
    public const string ActivationFileName = "activated.json";
    private readonly HashSet<string> _defaults;

    public PluginActivationStore() : this([]) { }

    internal PluginActivationStore(IEnumerable<string> defaults)
    {
        _defaults = defaults.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public IReadOnlySet<string> Load(string vaultPath)
        => EffectiveIds(LoadActivation(GetActivationFilePath(vaultPath)));

    private HashSet<string> EffectiveIds(ActivationDocument activation)
    {
        // Older vaults only list opt-in plugins. An absent ID is not a decision
        // to disable a newly bundled default.
        var ids = new HashSet<string>(_defaults, StringComparer.OrdinalIgnoreCase);
        ids.UnionWith(activation.EnabledPluginIds ?? []);
        ids.ExceptWith(activation.DisabledPluginIds ?? []);
        return ids;
    }

    private static ActivationDocument LoadActivation(string activationPath)
    {
        try
        {
            using var stream = new FileStream(activationPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return JsonSerializer.Deserialize<ActivationDocument>(reader.ReadToEnd(), JsonOptions)
                ?? throw new JsonException("Invalid plugin activation document.");
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return new();
        }
    }

    public void Save(string vaultPath, IEnumerable<string> enabledPluginIds)
    {
        ArgumentNullException.ThrowIfNull(enabledPluginIds);

        var activationPath = GetActivationFilePath(vaultPath);
        using var writeLock = AcquireWriteLock(activationPath);
        var enabled = enabledPluginIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        SaveActivation(activationPath, enabled, _defaults.Except(enabled, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Applies a single plugin setting to the latest file and returns its previous value.
    /// </summary>
    public async Task<bool> SetEnabledAsync(string vaultPath, string pluginId, bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        var activationPath = GetActivationFilePath(vaultPath);
        using var writeLock = await AcquireWriteLockAsync(activationPath, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var document = LoadActivation(activationPath);
        var activation = EffectiveIds(document);
        var disabled = new HashSet<string>(document.DisabledPluginIds ?? [], StringComparer.OrdinalIgnoreCase);
        var wasEnabled = activation.Contains(pluginId);
        if (enabled == wasEnabled)
        {
            return wasEnabled;
        }

        if (enabled)
        {
            activation.Add(pluginId);
            disabled.Remove(pluginId);
        }
        else
        {
            activation.Remove(pluginId);
            if (_defaults.Contains(pluginId))
            {
                disabled.Add(pluginId);
            }
        }

        SaveActivation(activationPath, activation, disabled);
        return wasEnabled;
    }

    private static async Task<FileStream> AcquireWriteLockAsync(string activationPath,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return AcquireWriteLock(activationPath);
            }
            catch (IOException) when (attempt < 20)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
            }
        }
    }

    private static FileStream AcquireWriteLock(string activationPath)
    {
        var directory = Path.GetDirectoryName(activationPath)!;
        Directory.CreateDirectory(directory);
        // Keep the lock in place so every process locks the same file, including on Unix.
        return new FileStream(Path.Combine(directory, $".{ActivationFileName}.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
    }

    private static void SaveActivation(string activationPath, IEnumerable<string> enabledPluginIds,
        IEnumerable<string> disabledPluginIds)
    {
        var directory = Path.GetDirectoryName(activationPath)!;
        var document = new ActivationDocument
        {
            EnabledPluginIds = enabledPluginIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            DisabledPluginIds = disabledPluginIds.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray()
        };
        var temporaryPath = Path.Combine(
            directory,
            $".{ActivationFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.WriteAllText(
                temporaryPath,
                JsonSerializer.Serialize(document, JsonOptions));
            File.Move(temporaryPath, activationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public string GetPluginConfigurationDirectory(
        string vaultPath,
        string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        if (pluginId is "." or ".."
            || pluginId.Any(character =>
                !(char.IsAsciiLetterOrDigit(character)
                  || character is '-' or '_' or '.')))
        {
            throw new ArgumentException(
                "Plugin ids may contain only letters, numbers, dots, dashes, and underscores.",
                nameof(pluginId));
        }

        return Path.Combine(GetPluginRoot(vaultPath), pluginId);
    }

    public string GetActivationFilePath(string vaultPath)
        => Path.Combine(GetPluginRoot(vaultPath), ActivationFileName);

    private static string GetPluginRoot(string vaultPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultPath);
        return Path.Combine(
            Path.GetFullPath(vaultPath),
            VaultMetadataFolderName,
            PluginConfigurationFolderName);
    }

    private sealed class ActivationDocument
    {
        public string[] EnabledPluginIds { get; set; } = [];
        public string[] DisabledPluginIds { get; set; } = [];
    }
}
