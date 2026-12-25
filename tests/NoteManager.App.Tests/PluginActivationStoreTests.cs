using NoteManager.Plugins;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Unit")]
public sealed class PluginActivationStoreTests
{
    [Fact]
    public async Task BundledDefaultsRespectLegacyVaultsAndPersistOptOutEvenWhilePluginIsMissing()
    {
        var vault = Directory.CreateTempSubdirectory("NoteManager.Activation.");
        try
        {
            var store = new PluginActivationStore(["infostacker"]);
            Assert.Equal(["infostacker"], store.Load(vault.FullName));
            Assert.False(File.Exists(store.GetActivationFilePath(vault.FullName)));

            var path = store.GetActivationFilePath(vault.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """{"EnabledPluginIds":["git-integration"]}""");
            Assert.Equal(["git-integration", "infostacker"], store.Load(vault.FullName).Order());
            Assert.True(await store.SetEnabledAsync(vault.FullName, "INFOSTACKER", false));

            // A second installation without this DLL may still change other settings.
            await new PluginActivationStore().SetEnabledAsync(vault.FullName, "document-conversion", true);
            var reopened = new PluginActivationStore(["infostacker"]);
            Assert.Equal(["document-conversion", "git-integration"], reopened.Load(vault.FullName).Order());
            Assert.False(await reopened.SetEnabledAsync(vault.FullName, "infostacker", true));
            Assert.Contains("infostacker", store.Load(vault.FullName));
        }
        finally
        {
            vault.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CorruptActivationRecoversTheLastExplicitOptOut()
    {
        var vault = Directory.CreateTempSubdirectory("NoteManager.Activation.");
        try
        {
            var store = new PluginActivationStore(["infostacker"]);
            await store.SetEnabledAsync(vault.FullName, "infostacker", false);
            File.WriteAllText(store.GetActivationFilePath(vault.FullName), "{");
            Assert.Empty(store.LoadWithRecovery(vault.FullName, out var warning));
            Assert.Contains("last valid", warning);
            await store.SetEnabledAsync(vault.FullName, "git-integration", true);
            Assert.Equal(["git-integration"], store.Load(vault.FullName));
        }
        finally
        {
            vault.Delete(recursive: true);
        }
    }

    [Fact]
    public void SaveAndLoad_UsesTheVaultLocalNotePluginFolder()
    {
        var vault = Directory.CreateDirectory(Path.Combine(
            Path.GetTempPath(),
            $"NoteManager.PluginActivation.{Guid.NewGuid():N}"));

        try
        {
            var store = new PluginActivationStore();
            store.Save(vault.FullName, ["git-integration", "git-integration"]);

            Assert.Equal(
                Path.Combine(vault.FullName, ".note", "plugins", "activated.json"),
                store.GetActivationFilePath(vault.FullName));
            Assert.Contains("git-integration", store.Load(vault.FullName));
            Assert.Single(store.Load(vault.FullName));
        }
        finally
        {
            Directory.Delete(vault.FullName, recursive: true);
        }
    }

    [Fact]
    public void PluginConfigurationDirectory_IsContainedByThePluginRoot()
    {
        var store = new PluginActivationStore();
        var vault = Path.Combine(Path.GetTempPath(), "NoteManager.PluginVault");

        var path = store.GetPluginConfigurationDirectory(vault, "git-integration");

        Assert.Equal(
            Path.Combine(vault, ".note", "plugins", "git-integration"),
            path);
        Assert.Throws<ArgumentException>(() =>
            store.GetPluginConfigurationDirectory(vault, "..\\outside"));
        Assert.Throws<ArgumentException>(() =>
            store.GetPluginConfigurationDirectory(vault, ".."));
    }

    [Fact]
    public async Task SetEnabledAsync_AppliesConcurrentChangesToTheLatestActivationFile()
    {
        var vault = Directory.CreateDirectory(Path.Combine(
            Path.GetTempPath(), $"NoteManager.PluginActivation.{Guid.NewGuid():N}"));

        try
        {
            var first = new PluginActivationStore();
            var second = new PluginActivationStore();
            first.Save(vault.FullName, ["initial"]);

            var changes = await Task.WhenAll(
                Task.Run(() => first.SetEnabledAsync(vault.FullName, "first", true)),
                Task.Run(() => second.SetEnabledAsync(vault.FullName, "second", true)),
                Task.Run(() => second.SetEnabledAsync(vault.FullName, "initial", false)));

            Assert.Equal(new[] { false, false, true }, changes);
            Assert.Equal(new[] { "first", "second" }, first.Load(vault.FullName).Order());
        }
        finally
        {
            Directory.Delete(vault.FullName, recursive: true);
        }
    }
}
