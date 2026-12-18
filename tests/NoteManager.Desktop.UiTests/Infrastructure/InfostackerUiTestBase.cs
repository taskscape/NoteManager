using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests.Infrastructure;

internal abstract class InfostackerUiTestBase : UiTestBase
{
    protected static HttpClient CreateReader(Uri endpoint)
        => new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = endpoint,
            Timeout = TimeSpan.FromSeconds(10)
        };

    protected static void RemoveReceipt(Uri endpoint, string path)
    {
        // The desktop stores receipts outside the temporary vaults.
        var key = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(endpoint.AbsoluteUri + "\0" + path)));
        var receipt = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NoteManager", "publications", "pending", key);
        File.Delete(receipt + ".json");
        File.Delete(receipt + ".lock");
    }

    protected static (Window Dialog, Button Submit) OpenShare(
        NoteManagerAppSession app, string? existingLink = null, string? action = null)
    {
        app.WaitForByAutomationId("ShareToolbarButton").AsButton().Invoke();
        var dialog = app.WaitForWindow("Share note");
        action ??= existingLink is null ? "Publish and copy public link" : "Update and copy public link";
        var submit = UiWait.UntilNotNull(
            () => dialog.FindFirstDescendant(cf => cf.ByName(action))?.AsButton(), action);
        if (existingLink is not null)
        {
            var current = UiWait.UntilNotNull(
                () => dialog.FindFirstDescendant(cf => cf.ByName("Current public version"))?.AsTextBox(),
                "the existing public link before updating");
            Assert.That(current.Text, Is.EqualTo(existingLink));
        }
        else
        {
            Assert.That(dialog.FindFirstDescendant(cf => cf.ByName("Current public version")), Is.Null);
        }
        Assert.That(submit.IsEnabled, Is.True);
        return (dialog, submit);
    }

    protected static string Submit(NoteManagerAppSession app, string? existingLink = null)
    {
        var (dialog, submit) = OpenShare(app, existingLink);
        var url = Publish(dialog, submit);
        CloseShare(app, dialog);
        return url;
    }

    protected static string Publish(Window dialog, Button submit)
    {
        submit.Invoke();
        return UiWait.UntilNotNull(
            () => dialog.FindFirstDescendant(cf => cf.ByAutomationId("PublishedPublicUrl"))?.AsTextBox().Text
                is { Length: > 0 } text ? text : null, "the published public link");
    }

    protected static void CloseShare(NoteManagerAppSession app, Window dialog)
    {
        dialog.Close();
        UiWait.Until(() => app.MainWindow.IsEnabled, "Share dialog to close");
    }

    protected sealed record PublicPage(string Html, string ETag);

    protected static async Task<PublicPage> ReadPageAsync(HttpClient reader, string link, string text)
    {
        Assert.That(link, Does.StartWith(reader.BaseAddress!.AbsoluteUri + "sharing/"));
        using var response = await reader.GetAsync(link);
        response.EnsureSuccessStatusCode();
        Assert.That(response.Headers.ETag, Is.Not.Null);
        Assert.That(response.Headers.ETag!.IsWeak, Is.False);
        var html = await response.Content.ReadAsStringAsync();
        Assert.That(html, Does.Contain(text));
        return new(html, response.Headers.ETag.Tag);
    }

    protected static string AttachmentUrl(string link, string html, string kind)
    {
        var page = new Uri(link);
        var prefix = new Uri(page, $"{kind}/{page.Segments[^1]}/").AbsoluteUri;
        var match = Regex.Match(html, "src=\"(" + Regex.Escape(prefix) + "[^\"]+)\"");
        Assert.That(match.Success, Is.True, $"Missing {kind} link for the published note.");
        return match.Groups[1].Value;
    }
}
