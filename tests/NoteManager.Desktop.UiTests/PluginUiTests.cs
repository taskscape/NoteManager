using FlaUI.Core.AutomationElements;
using NoteManager.App.Services;
using NoteManager.Desktop.Services;
using NoteManager.Desktop.UiTests.Infrastructure;
using NoteManager.Plugins;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[Category("EndToEnd")]
[NonParallelizable]
internal sealed class PluginUiTests : UiTestBase
{
    [Test]
    public async Task StopAllAsync_LogsAPluginFailureAndStopsTheRemainingPlugin()
    {
        var stopCalls = new List<string>();
        var faulty = new ShutdownPlugin("first", () =>
        {
            stopCalls.Add("first");
            return Task.FromException(new IOException("Plugin stop failure for this test."));
        });
        var healthy = new ShutdownPlugin("second", () =>
        {
            stopCalls.Add("second");
            return Task.CompletedTask;
        });
        var logDirectory = Path.Combine(Vault.WorkspacePath, "shutdown-logs");
        new PluginActivationStore().Save(Vault.RootPath, [faulty.Metadata.Id, healthy.Metadata.Id]);
        var manager = new PluginManager(
            [new DiscoveredPlugin("first.dll", faulty, null), new DiscoveredPlugin("second.dll", healthy, null)],
            (_, _) => Task.FromResult(true), (_, _) => { }, (_, _) => { }, (_, _, _) => { },
            refreshDocumentsAsync: null, activityLog: new ApplicationActivityLog(logDirectory));
        await manager.SetVaultAsync(Vault.RootPath);
        Assert.That(manager.Plugins.All(plugin => plugin.IsRunning), Is.True);

        await manager.StopAllAsync();

        Assert.That(stopCalls, Is.EqualTo(new[] { "first", "second" }));
        Assert.That(manager.Plugins[0].Status, Does.Contain("Could not stop"));
        Assert.That(manager.Plugins[1].IsRunning, Is.False);
        Assert.That(File.ReadAllText(Directory.GetFiles(logDirectory).Single()),
            Does.Contain("Plugin stop failure for this test."));
    }

    private sealed class ShutdownPlugin(string id, Func<Task> stop) : INoteManagerPlugin
    {
        public PluginMetadata Metadata { get; } = new(id, id, "Shutdown fixture", "1.0");

        public Task StartAsync(PluginHostContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => stop();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Test]
    public void PluginsDialog_ShowsConfiguredDisabledConverterAsInactive()
    {
        var config = Directory.CreateDirectory(Path.Combine(Vault.RootPath, ".note", "plugins"));
        var converter = Directory.CreateDirectory(Path.Combine(config.FullName, "document-conversion"));
        File.WriteAllText(Path.Combine(config.FullName, "activated.json"), """{"EnabledPluginIds":["document-conversion"]}""");
        File.WriteAllText(Path.Combine(converter.FullName, "settings.json"), """{"Enabled":false}""");

        var app = Launch();
        var toggle = app.OpenPluginsDialog("Document Conversion");

        Assert.That(toggle.IsChecked, Is.True);
        Assert.That(app.WaitForDesktopByName("Disabled in its settings file"), Is.Not.Null);
        app.WaitForDesktopByAutomationId("ClosePluginsButton").AsButton().Invoke();
    }

    [Test]
    public async Task OpeningAnUnavailableVault_LeavesTheCurrentVaultAndItsPluginRunning()
    {
        var config = Directory.CreateDirectory(Path.Combine(Vault.RootPath, ".note", "plugins"));
        File.WriteAllText(Path.Combine(config.FullName, "activated.json"), """{"EnabledPluginIds":["git-integration"]}""");
        var app = Launch(enableAutomation: true);
        app.WaitForGitStatus("GIT synced");

        var response = await app.ChangeFolderAsync(Path.Combine(Vault.WorkspacePath, "missing"));

        Assert.That(response, Is.EqualTo("OK"));
        app.WaitForStatusContaining("Could not open folder");
        app.WaitForGitStatus("GIT synced");
        app.WaitForDisplayedNoteItems(7);
    }

    [Test]
    public void PluginsDialog_ListsGitIntegrationAndPersistsActivationInTheVault()
    {
        var app = Launch();

        var toggle = app.OpenPluginsDialog("Git Integration");
        Assert.That(
            app.WaitForDesktopByName("Git Integration"),
            Is.Not.Null);
        Assert.That(
            app.WaitForDesktopByName("Document Conversion"),
            Is.Not.Null);
        Assert.That(toggle.IsChecked, Is.False);
        Assert.That(
            app.MainWindow.FindFirstDescendant(conditionFactory =>
                conditionFactory.ByAutomationId("GitStatusText")),
            Is.Null,
            "The Git status must be hidden while the plugin is inactive.");

        toggle.Toggle();
        app.WaitForGitStatus("GIT synced");

        var activationPath = Path.Combine(
            Vault.RootPath,
            ".note",
            "plugins",
            "activated.json");
        UiWait.Until(
            () => File.Exists(activationPath)
                  && File.ReadAllText(activationPath).Contains(
                      "git-integration",
                      StringComparison.Ordinal),
            "Git Integration activation to be stored in the vault");
        Assert.That(
            Directory.Exists(Path.Combine(
                Vault.RootPath,
                ".note",
                "plugins",
                "git-integration")),
            Is.True);
        app.WaitForDesktopByAutomationId("ClosePluginsButton").AsButton().Invoke();
    }
}
