using NoteManager.Plugins;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Unit")]
public sealed class PluginCatalogTests
{
    [Fact]
    public void Discover_ReportsAnUnreadableDirectoryAndContinuesInItsSibling()
    {
        var application = Directory.CreateDirectory(Path.Combine(
            Path.GetTempPath(), $"NoteManager.PluginCatalog.{Guid.NewGuid():N}"));
        try
        {
            var plugins = application.CreateSubdirectory(PluginCatalog.BinaryFolderName);
            var denied = plugins.CreateSubdirectory("denied");
            var sibling = plugins.CreateSubdirectory("sibling");
            var discoverableAssembly = Path.Combine(sibling.FullName, "NoteManager.Plugin.Example.dll");
            File.WriteAllText(discoverableAssembly, "A discoverable but malformed test assembly.");
            var catalog = new PluginCatalog(directory => directory.FullName == denied.FullName
                ? throw new UnauthorizedAccessException("Permission denied by fixture.")
                : directory.GetFileSystemInfos());

            var results = catalog.Discover(application.FullName);

            Assert.Contains(results, result => result.AssemblyPath == denied.FullName
                && result.LoadError!.Contains("Permission denied by fixture.", StringComparison.Ordinal));
            Assert.Contains(results, result => result.AssemblyPath == discoverableAssembly);
        }
        finally
        {
            Directory.Delete(application.FullName, recursive: true);
        }
    }
}
