using FlaUI.Core.AutomationElements;
using NoteManager.Desktop.UiTests.Infrastructure;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[Category("EndToEnd")]
[NonParallelizable]
internal sealed class PluginUiTests : UiTestBase
{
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
