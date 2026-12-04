using System.IO.Enumeration;
using System.Reflection;
using System.Runtime.Loader;

namespace NoteManager.Plugins;

public sealed record DiscoveredPlugin(
    string AssemblyPath,
    INoteManagerPlugin? Instance,
    string? LoadError)
{
    public bool IsAvailable => Instance is not null;
}

public sealed class PluginCatalog
{
    public const string BinaryFolderName = "Plugins";
    private readonly Func<DirectoryInfo, FileSystemInfo[]> _enumerateDirectory;

    public PluginCatalog() : this(directory => directory.GetFileSystemInfos())
    {
    }

    internal PluginCatalog(Func<DirectoryInfo, FileSystemInfo[]> enumerateDirectory)
    {
        _enumerateDirectory = enumerateDirectory;
    }

    public IReadOnlyList<DiscoveredPlugin> Discover(string applicationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);

        var pluginDirectory = Path.Combine(
            Path.GetFullPath(applicationDirectory),
            BinaryFolderName);
        if (!Directory.Exists(pluginDirectory))
        {
            return [];
        }

        var plugins = new List<DiscoveredPlugin>();
        var candidates = new List<string>();
        var pendingDirectories = new Stack<DirectoryInfo>();
        pendingDirectories.Push(new DirectoryInfo(pluginDirectory));
        while (pendingDirectories.TryPop(out var directory))
        {
            try
            {
                foreach (var entry in _enumerateDirectory(directory))
                {
                    if (entry is DirectoryInfo child)
                    {
                        if ((child.Attributes & FileAttributes.ReparsePoint) == 0)
                        {
                            pendingDirectories.Push(child);
                        }
                    }
                    else if (FileSystemName.MatchesSimpleExpression("NoteManager.Plugin.*.dll", entry.Name,
                                 ignoreCase: OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()))
                    {
                        candidates.Add(entry.FullName);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                plugins.Add(new DiscoveredPlugin(directory.FullName, null,
                    $"Could not inspect plugin directory: {exception.Message}"));
            }
        }

        var acceptedPlugins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var assemblyPath in candidates.OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                     .ThenBy(path => path, StringComparer.Ordinal))
        {
            DiscoverAssembly(assemblyPath, plugins, acceptedPlugins);
        }

        return plugins;
    }

    private static void DiscoverAssembly(
        string assemblyPath,
        ICollection<DiscoveredPlugin> plugins,
        Dictionary<string, string> acceptedPlugins)
    {
        try
        {
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(
                Path.GetFullPath(assemblyPath));
            var pluginTypes = assembly
                .GetTypes()
                .Where(type => !type.IsAbstract
                               && typeof(INoteManagerPlugin).IsAssignableFrom(type))
                .ToArray();

            if (pluginTypes.Length == 0)
            {
                plugins.Add(new DiscoveredPlugin(
                    assemblyPath,
                    null,
                    "The assembly does not contain an INoteManagerPlugin implementation."));
                return;
            }

            foreach (var pluginType in pluginTypes)
            {
                try
                {
                    var instance = Activator.CreateInstance(pluginType)
                                   as INoteManagerPlugin
                                   ?? throw new InvalidOperationException(
                                       $"Could not create {pluginType.FullName}.");
                    var metadata = instance.Metadata;
                    ValidateMetadata(metadata);
                    if (acceptedPlugins.TryAdd(metadata.Id, assemblyPath))
                    {
                        plugins.Add(new DiscoveredPlugin(assemblyPath, instance, null));
                    }
                    else
                    {
                        plugins.Add(new DiscoveredPlugin(
                            assemblyPath, null,
                            $"Duplicate plugin ID '{metadata.Id}'; using '{acceptedPlugins[metadata.Id]}'."));
                    }
                }
                catch (Exception exception)
                {
                    plugins.Add(new DiscoveredPlugin(
                        assemblyPath,
                        null,
                        $"{pluginType.FullName}: {exception.Message}"));
                }
            }
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or BadImageFormatException
            or FileLoadException
            or ReflectionTypeLoadException)
        {
            plugins.Add(new DiscoveredPlugin(
                assemblyPath,
                null,
                exception.Message));
        }
    }

    private static void ValidateMetadata(PluginMetadata metadata)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metadata.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadata.Name);

        if (metadata.Id is "." or ".."
            || metadata.Id.Any(character =>
                !(char.IsAsciiLetterOrDigit(character)
                  || character is '-' or '_' or '.')))
        {
            throw new InvalidOperationException(
                $"Plugin id '{metadata.Id}' contains unsupported characters.");
        }
    }
}
