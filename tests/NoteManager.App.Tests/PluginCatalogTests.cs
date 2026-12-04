using NoteManager.Plugins;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Unit")]
public sealed class PluginCatalogTests
{
    [Fact]
    public void Discover_APluginIdCanOnlyActivateOneInstanceAcrossDirectoriesAndCasing()
    {
        var application = Directory.CreateDirectory(Path.Combine(
            Path.GetTempPath(), $"NoteManager.PluginCatalog.{Guid.NewGuid():N}"));
        try
        {
            var plugins = application.CreateSubdirectory(PluginCatalog.BinaryFolderName);
            var first = Path.Combine(plugins.CreateSubdirectory("alpha").FullName, "NoteManager.Plugin.Example.dll");
            var second = Path.Combine(plugins.CreateSubdirectory("beta").FullName, "NoteManager.Plugin.Example.dll");
            File.Copy(typeof(PluginCatalogTests).Assembly.Location, first);
            File.Copy(typeof(PluginCatalogTests).Assembly.Location, second);

            var results = new PluginCatalog().Discover(application.FullName);

            var available = Assert.Single(results, result => result.IsAvailable);
            Assert.Equal(first, available.AssemblyPath);
            Assert.Equal(4, results.Count);
            Assert.All(results.Where(result => !result.IsAvailable), result =>
            {
                Assert.Contains("Duplicate plugin ID", result.LoadError);
                Assert.Contains(first, result.LoadError);
            });
        }
        finally
        {
            Directory.Delete(application.FullName, recursive: true);
        }
    }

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

    public class CatalogTestPlugin : INoteManagerPlugin
    {
        public virtual PluginMetadata Metadata => new("catalog-test", "Catalog test plugin", "", "1");

        public Task StartAsync(PluginHostContext context, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public sealed class CaseVariantCatalogTestPlugin : CatalogTestPlugin
    {
        public override PluginMetadata Metadata => base.Metadata with { Id = "CATALOG-TEST" };
    }
}
