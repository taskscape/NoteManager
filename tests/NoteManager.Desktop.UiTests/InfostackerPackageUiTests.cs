using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using NoteManager.Desktop.UiTests.Infrastructure;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[Category("EndToEnd")]
[NonParallelizable]
internal sealed class InfostackerPackageUiTests : UiTestBase
{
    [TestCase(false, TestName = "MissingPluginHidesSharingUntilRestored")]
    [TestCase(true, TestName = "CorruptPluginHidesSharingUntilRestored")]
    public async Task BrokenPluginLeavesEditingAvailableAndRepairRestoresSharing(bool corrupt)
    {
        var package = await PublishDesktopAsync();
        var executable = Path.Combine(package, "NoteManager.exe");
        var plugin = Path.Combine(package, "Plugins", "Infostacker", "NoteManager.Plugin.Infostacker.dll");
        Assert.That(File.Exists(plugin), Is.True, "Publish must bundle Infostacker.");
        var original = File.ReadAllBytes(plugin);
        if (corrupt)
        {
            File.WriteAllText(plugin, "invalid assembly");
        }
        else
        {
            File.Delete(plugin);
        }

        const string note = "03 Invoice.md";
        const string draft = "Still editable without Infostacker";
        var app = Launch(enableAutomation: true, executablePath: executable);
        app.SelectNote(note);
        var git = await app.OpenPluginsDialogAsync("Git Integration");
        UiWait.Until(() => git.IsEnabled, "other plugins to remain available");
        var broken = app.WaitForWindow("Plugins").FindFirstDescendant(cf =>
            cf.ByAutomationId("PluginActivationToggle").And(cf.ByName("NoteManager.Plugin.Infostacker")));
        if (corrupt)
        {
            Assert.That(broken?.IsEnabled, Is.False, "An invalid assembly cannot be activated.");
        }
        else
        {
            Assert.That(broken, Is.Null);
        }
        app.WaitForPluginsByAutomationId("ClosePluginsButton").AsButton().Invoke();
        UiWait.Until(() => app.MainWindow.IsEnabled, "Plugins to close");
        AssertSharingControls(app, visible: false);
        Assert.That(await app.OpenShareAsync(), Does.StartWith("ERROR|NotSupportedException|"));
        app.WaitForByAutomationId("NoteEditButton").AsButton().Invoke();
        app.WaitForByAutomationId("MarkdownEditor").AsTextBox().Text = draft;
        app.SelectNote("04 Draft invoice.md");
        Assert.That(File.ReadAllText(Path.Combine(Vault.RootPath, note)), Is.EqualTo(draft));
        app.Dispose();

        File.WriteAllBytes(plugin, original);
        app = Launch(enableAutomation: true, executablePath: executable);
        app.SelectNote(note);
        AssertSharingControls(app, visible: true);
        app.WaitForByAutomationId("ShareToolbarButton").AsButton().Invoke();
        app.WaitForWindow("Share note").Close();
        UiWait.Until(() => app.MainWindow.IsEnabled, "Share to close");
        await app.ToggleInfostackerAsync(enable: false);
        AssertSharingControls(app, visible: false);
    }

    private static void AssertSharingControls(NoteManagerAppSession app, bool visible)
    {
        app.WaitForShareVisibility(visible);
        app.MainWindow.Focus();
        app.WaitForByAutomationId("NoteMenu").Click();
        try
        {
            // Seeing the other command proves the popup is open even when Publish is absent.
            UiWait.UntilNotNull(() => app.FindInOpenWindows("DeleteNoteMenuItem"), "the Note menu", TimeSpan.FromSeconds(5));
            var publish = app.FindInOpenWindows("PublishPublicLinkMenuItem");
            Assert.That(publish is not null, Is.EqualTo(visible));
        }
        finally
        {
            Keyboard.Type(VirtualKeyShort.ESCAPE);
            UiWait.Until(() => app.FindInOpenWindows("DeleteNoteMenuItem") is null, "Note menu to close");
        }
    }

    private async Task<string> PublishDesktopAsync()
    {
        var package = Path.Combine(Vault.WorkspacePath, "package");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = UiTestPaths.RepositoryRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList =
            {
                "publish", "src/NoteManager.Desktop/NoteManager.Desktop.csproj",
                "-c", Environment.GetEnvironmentVariable("NOTEMANAGER_UI_TEST_CONFIGURATION") ?? "Debug",
                "-r", "win-x64", "--self-contained", "true", "-o", package,
                "--artifacts-path", Path.Combine(Vault.WorkspacePath, "build"),
                "-m:1", "/p:UseSharedCompilation=false", "/nr:false"
            }
        };
        using var publish = Process.Start(start)!;
        var output = publish.StandardOutput.ReadToEndAsync();
        var error = publish.StandardError.ReadToEndAsync();
        try
        {
            await publish.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
        }
        finally
        {
            if (!publish.HasExited)
            {
                publish.Kill(entireProcessTree: true);
                publish.WaitForExit();
            }
        }
        Assert.That(publish.ExitCode, Is.Zero, await output + await error);
        return package;
    }
}
