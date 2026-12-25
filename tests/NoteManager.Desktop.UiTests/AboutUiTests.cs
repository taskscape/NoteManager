using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using FlaUI.Core.AutomationElements;
using NoteManager.Desktop.UiTests.Infrastructure;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[Category("EndToEnd")]
internal sealed class AboutUiTests : UiTestBase
{
    [Test]
    public void HelpAboutDisplaysInstalledVersion()
    {
        var app = Launch();
        var dialog = OpenAbout(app);
        var version = UiWait.UntilNotNull(
            () => dialog.FindFirstDescendant(cf => cf.ByAutomationId("InstalledVersionText")),
            "the installed version in About");
        var assemblyPath = Path.ChangeExtension(UiTestPaths.ApplicationExecutable, ".dll");
        var installedVersion = FileVersionInfo.GetVersionInfo(assemblyPath).ProductVersion!.Split('+', 2)[0];
        Assert.That(version.Name, Is.EqualTo($"Version {installedVersion}"));

        CloseAbout(app, dialog);
    }

    [Test]
    public async Task CheckForUpdatesMakesAnotherRequestAndAllowsRetryAfterFailure()
    {
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var app = Launch(httpsProxy: new Uri($"http://{proxy.LocalEndpoint}"));
        // Exhaust the bounded GET retry budget before testing manual retry.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var startupRequest = await proxy.AcceptTcpClientAsync(timeout.Token);
            await RejectUpdateRequestAsync(startupRequest, timeout.Token);
        }

        var dialog = OpenAbout(app);
        var button = UiWait.UntilNotNull(
            () => dialog.FindFirstDescendant(cf => cf.ByAutomationId("CheckForUpdatesButton")),
            "the check for updates button").AsButton();
        string? Status() => dialog.FindFirstDescendant(cf => cf.ByAutomationId("UpdateCheckStatusText"))?.Name;

        const string failureMessage = "Couldn't check for updates. Try again.";
        UiWait.Until(() => button.IsEnabled && Status() == failureMessage, "the startup check to finish");
        button.Invoke();
        using var manualRequest = await proxy.AcceptTcpClientAsync(timeout.Token);
        UiWait.Until(() => !button.IsEnabled && Status() == "Checking for updates…", "the manual check to be in progress");
        await RejectUpdateRequestAsync(manualRequest, timeout.Token);
        for (var attempt = 1; attempt < 3; attempt++)
        {
            using var retry = await proxy.AcceptTcpClientAsync(timeout.Token);
            await RejectUpdateRequestAsync(retry, timeout.Token);
        }
        UiWait.Until(() => button.IsEnabled && Status() == failureMessage, "the manual check to allow retry");
        CloseAbout(app, dialog);
    }

    private static Window OpenAbout(NoteManagerAppSession app)
    {
        app.MainWindow.Focus();
        app.WaitForByAutomationId("HelpMenu").Click();
        UiWait.UntilNotNull(() => app.FindInOpenWindows("AboutMenuItem"), "the About command").Click();
        return app.WaitForWindow("About NoteManager");
    }

    private static void CloseAbout(NoteManagerAppSession app, Window dialog)
    {
        UiWait.UntilNotNull(
            () => dialog.FindFirstDescendant(cf => cf.ByAutomationId("CloseAboutButton")),
            "the About close button").AsButton().Invoke();
        UiWait.Until(() => !app.IsWindowOpen("About NoteManager"), "About to close");
    }

    private static async Task RejectUpdateRequestAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream);
        Assert.That(await reader.ReadLineAsync(cancellationToken), Does.StartWith("CONNECT api.github.com:443 "));
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(cancellationToken)))
        {
        }

        await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
            cancellationToken);
    }
}
