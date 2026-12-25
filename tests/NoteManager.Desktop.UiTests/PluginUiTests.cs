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
    public async Task InfostackerSharing_DefaultsOnAndFollowsTheCurrentVault()
    {
        var app = Launch(enableAutomation: true);
        app.WaitForByAutomationId("ShareToolbarButton");
        await app.ToggleInfostackerAsync(enable: false);
        Assert.That(await app.OpenShareAsync(), Does.StartWith("ERROR|NotSupportedException|"));

        var other = Directory.CreateDirectory(Path.Combine(Vault.WorkspacePath, "other")).FullName;
        File.WriteAllText(Path.Combine(other, "Note.md"), "Another note");
        Assert.That(await app.ChangeFolderAsync(other), Is.EqualTo("OK"));
        app.WaitForByAutomationId("ShareToolbarButton");
        Assert.That(await app.ChangeFolderAsync(Vault.RootPath), Is.EqualTo("OK"));
        app.WaitForShareVisibility(visible: false);

        await app.ToggleInfostackerAsync(enable: true);
        Assert.That(await app.OpenShareAsync(), Is.EqualTo("OK"));
        app.WaitForWindow("Share note").Close();
    }

    [Test]
    public async Task InfostackerSharing_WithoutALoadedPluginHasNoPublisher()
    {
        var manager = new PluginManager(
            [new DiscoveredPlugin("NoteManager.Plugin.Infostacker.dll", null, "Could not load")],
            (_, _) => Task.FromResult(true), (_, _) => { }, (_, _) => { }, (_, _, _) => { },
            refreshDocumentsAsync: null, activityLog: new ApplicationActivityLog(Vault.WorkspacePath));
        new PluginActivationStore().Save(Vault.RootPath, ["infostacker"]);
        await manager.SetVaultAsync(Vault.RootPath);
        Assert.That(manager.ActivePublisher is null, Is.True);
        Assert.That(manager.Plugins.Single().IsRunning, Is.False);
    }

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

    [Test]
    public async Task SetVaultAsync_FailedPluginStartKeepsTheSavedActivationForRetry()
    {
        var failStart = true;
        var plugin = new ShutdownPlugin("retry", () => Task.CompletedTask,
            () => failStart ? Task.FromException(new IOException("Settings temporarily unavailable.")) : Task.CompletedTask);
        var store = new PluginActivationStore();
        store.Save(Vault.RootPath, [plugin.Metadata.Id]);
        var manager = CreatePluginManager(plugin);
        var entry = manager.Plugins.Single();

        await manager.SetVaultAsync(Vault.RootPath);

        Assert.That(entry.IsEnabled, Is.True);
        Assert.That(entry.IsRunning, Is.False);
        Assert.That(entry.Status, Does.Contain("Settings temporarily unavailable"));
        Assert.That(store.Load(Vault.RootPath), Does.Contain(plugin.Metadata.Id));

        failStart = false;
        await manager.SetVaultAsync(Vault.RootPath);
        Assert.That(entry.IsEnabled, Is.True);
        Assert.That(entry.IsRunning, Is.True);
        await manager.StopAllAsync();
    }

    [Test]
    public async Task SetVaultAsync_FailedStopQuarantinesTheOldRunAndRebindsActivation()
    {
        var failStop = true;
        PluginHostContext? oldContext = null;
        var faulty = new ShutdownPlugin("first",
            () => failStop ? Task.FromException(new IOException("Plugin could not stop.")) : Task.CompletedTask,
            context => oldContext = context);
        var healthy = new ShutdownPlugin("second", () => Task.CompletedTask);
        var store = new PluginActivationStore();
        store.Save(Vault.RootPath, [faulty.Metadata.Id]);
        var next = Directory.CreateDirectory(Path.Combine(Vault.WorkspacePath, "next-vault")).FullName;
        var statuses = new List<string>();
        var manager = new PluginManager(
            [new DiscoveredPlugin("first.dll", faulty, null), new DiscoveredPlugin("second.dll", healthy, null)],
            (_, _) => Task.FromResult(true), (_, status) => statuses.Add(status),
            (_, _) => { }, (_, _, _) => { }, refreshDocumentsAsync: null,
            activityLog: new ApplicationActivityLog(Path.Combine(Vault.WorkspacePath, "plugin-logs")));
        await manager.SetVaultAsync(Vault.RootPath);
        var previousGeneration = manager.ActivationGeneration;

        await manager.SetVaultAsync(next);

        Assert.That(manager.VaultPath, Is.EqualTo(next));
        Assert.That(manager.Plugins[0].IsRunning, Is.False);
        Assert.That(manager.Plugins[0].CanChangeActivation, Is.False);
        Assert.That(manager.Plugins[0].Status, Does.Contain("Plugin could not stop."));
        Assert.That(await oldContext!.SaveActiveNoteAsync(CancellationToken.None), Is.False);
        oldContext.ReportStatus("late status from previous vault");
        Assert.That(statuses, Does.Not.Contain("late status from previous vault"));
        Assert.ThrowsAsync<InvalidOperationException>(async () => await manager.SetEnabledAsync(
            manager.Plugins[1], true, Vault.RootPath, previousGeneration));

        await manager.SetEnabledAsync(manager.Plugins[1], true);

        Assert.That(store.Load(Vault.RootPath), Is.EquivalentTo(new[] { faulty.Metadata.Id }));
        Assert.That(store.Load(next), Is.EquivalentTo(new[] { healthy.Metadata.Id }));
        failStop = false;
        await manager.StopAllAsync();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SetEnabledAsync_IfActivationCannotBeSavedKeepsThePreviousRunningState(bool enable)
    {
        var starts = 0;
        var stops = 0;
        var plugin = new ShutdownPlugin(
            "locked-activation",
            () => { stops++; return Task.CompletedTask; },
            () => { starts++; return Task.CompletedTask; });
        var store = new PluginActivationStore();
        store.Save(Vault.RootPath, enable ? [] : [plugin.Metadata.Id]);
        var manager = CreatePluginManager(plugin);
        await manager.SetVaultAsync(Vault.RootPath);
        var entry = manager.Plugins.Single();

        using (File.Open(store.GetActivationFilePath(Vault.RootPath), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var failure = Assert.CatchAsync(async () => await manager.SetEnabledAsync(entry, enable));
            Assert.That(failure, Is.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
            Assert.That(entry.IsEnabled, Is.EqualTo(!enable));
            Assert.That(entry.IsRunning, Is.EqualTo(!enable));
            Assert.That(store.Load(Vault.RootPath).Contains(entry.Id), Is.EqualTo(!enable));
            Assert.That(starts, Is.EqualTo(enable ? 0 : 1));
            Assert.That(stops, Is.Zero);
        }

        await manager.SetEnabledAsync(entry, enable);
        Assert.That(entry.IsEnabled, Is.EqualTo(enable));
        Assert.That(entry.IsRunning, Is.EqualTo(enable));
        Assert.That(store.Load(Vault.RootPath).Contains(entry.Id), Is.EqualTo(enable));
        await manager.StopAllAsync();
    }

    [Test]
    public async Task SetEnabledAsync_FailedStopRestoresThePreviousActivation()
    {
        var failStop = true;
        var store = new PluginActivationStore();
        PluginHostContext? retained = null;
        var plugin = new ShutdownPlugin("retry-stop", async () =>
        {
            if (failStop)
            {
                await new PluginActivationStore().SetEnabledAsync(Vault.RootPath, "other-plugin", true);
                throw new IOException("Plugin is still working.");
            }
        }, context => retained = context);
        store.Save(Vault.RootPath, [plugin.Metadata.Id]);
        var manager = CreatePluginManager(plugin);
        await manager.SetVaultAsync(Vault.RootPath);
        var entry = manager.Plugins.Single();

        await manager.SetEnabledAsync(entry, false);

        Assert.That(entry.IsEnabled, Is.True);
        Assert.That(entry.IsRunning, Is.True);
        Assert.That(entry.Status, Does.Contain("Plugin is still working"));
        Assert.That(await retained!.SaveActiveNoteAsync(default), Is.True);
        Assert.That(store.Load(Vault.RootPath), Does.Contain(plugin.Metadata.Id));
        Assert.That(store.Load(Vault.RootPath), Does.Contain("other-plugin"));

        failStop = false;
        await manager.SetEnabledAsync(entry, false);
        Assert.That(entry.IsRunning, Is.False);
        Assert.That(store.Load(Vault.RootPath), Does.Not.Contain(plugin.Metadata.Id));
    }

    [Test]
    public async Task ShutdownTimeoutKeepsTheWorkerQuarantinedUntilItDrains()
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopCalls = 0;
        var plugin = new ShutdownPlugin("slow", () =>
        {
            stopCalls++;
            return stopped.Task;
        });
        new PluginActivationStore().Save(Vault.RootPath, [plugin.Metadata.Id]);
        var manager = CreatePluginManager(plugin);
        await manager.SetVaultAsync(Vault.RootPath);
        try
        {
            Assert.That(await manager.TryStopForShutdownAsync(TimeSpan.FromMilliseconds(100)), Is.False);
            Assert.That(manager.Plugins.Single().IsEnabled, Is.True);
            Assert.That(await manager.TryStopForShutdownAsync(TimeSpan.FromMilliseconds(100)), Is.False);
            Assert.That(stopCalls, Is.EqualTo(1), "A second close must join the original stop.");
        }
        finally
        {
            stopped.TrySetResult();
        }
        await manager.SetVaultAsync(Vault.RootPath);
        Assert.That(manager.Plugins.Single().IsRunning, Is.True);
        await manager.StopAllAsync();
    }

    private PluginManager CreatePluginManager(INoteManagerPlugin plugin)
        => new(
            [new DiscoveredPlugin("plugin.dll", plugin, null)],
            (_, _) => Task.FromResult(true), (_, _) => { }, (_, _) => { }, (_, _, _) => { },
            refreshDocumentsAsync: null,
            activityLog: new ApplicationActivityLog(Path.Combine(Vault.WorkspacePath, "plugin-logs")));

    private sealed class ShutdownPlugin(string id, Func<Task> stop, Func<Task>? start = null) : INoteManagerPlugin
    {
        private readonly Action<PluginHostContext>? _captureContext;

        public ShutdownPlugin(string id, Func<Task> stop, Action<PluginHostContext> captureContext)
            : this(id, stop) => _captureContext = captureContext;

        public PluginMetadata Metadata { get; } = new(id, id, "Shutdown fixture", "1.0");

        public Task StartAsync(PluginHostContext context, CancellationToken cancellationToken = default)
        {
            _captureContext?.Invoke(context);
            return start?.Invoke() ?? Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default) => stop();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Test]
    public async Task PluginsDialog_ShowsConfiguredDisabledConverterAsInactive()
    {
        var config = Directory.CreateDirectory(Path.Combine(Vault.RootPath, ".note", "plugins"));
        var converter = Directory.CreateDirectory(Path.Combine(config.FullName, "document-conversion"));
        File.WriteAllText(Path.Combine(config.FullName, "activated.json"), """{"EnabledPluginIds":["document-conversion"]}""");
        File.WriteAllText(Path.Combine(converter.FullName, "settings.json"), """{"Enabled":false}""");

        var app = Launch(enableAutomation: true);
        var toggle = await app.OpenPluginsDialogAsync("Document Conversion");

        Assert.That(toggle.IsChecked, Is.True);
        Assert.That(app.WaitForPluginsByName("Disabled in its settings file"), Is.Not.Null);
        app.WaitForPluginsByAutomationId("ClosePluginsButton").AsButton().Invoke();
    }

    [Test]
    public async Task OpeningAnUnavailableVault_ReportsFailureAndKeepsTheCurrentPluginRunning()
    {
        var config = Directory.CreateDirectory(Path.Combine(Vault.RootPath, ".note", "plugins"));
        File.WriteAllText(Path.Combine(config.FullName, "activated.json"), """{"EnabledPluginIds":["git-integration"]}""");
        var app = Launch(enableAutomation: true);
        app.WaitForGitStatus("GIT pending");

        var response = await app.ChangeFolderAsync(Path.Combine(Vault.WorkspacePath, "missing"));

        Assert.That(response, Does.StartWith("ERROR|").And.Contain("Could not open folder"));
        app.WaitForStatusContaining("Could not open folder");
        app.WaitForGitStatus("GIT pending");
        app.WaitForDisplayedNoteItems(7);
    }

    [Test]
    public async Task PluginsDialog_ListsGitIntegrationAndPersistsActivationInTheVault()
    {
        var app = Launch(enableAutomation: true);

        var toggle = await app.OpenPluginsDialogAsync("Git Integration");
        Assert.That(
            app.WaitForPluginsByName("Git Integration"),
            Is.Not.Null);
        Assert.That(
            app.WaitForPluginsByName("Document Conversion"),
            Is.Not.Null);
        Assert.That(toggle.IsChecked, Is.False);
        Assert.That(
            app.MainWindow.FindFirstDescendant(conditionFactory =>
                conditionFactory.ByAutomationId("GitStatusText")),
            Is.Null,
            "The Git status must be hidden while the plugin is inactive.");

        toggle.Toggle();
        app.WaitForGitStatus("GIT pending");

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
        app.WaitForPluginsByAutomationId("ClosePluginsButton").AsButton().Invoke();
    }
}
