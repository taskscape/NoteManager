using System.Net;
using NoteManager.Desktop.Services;
using NUnit.Framework;

namespace NoteManager.Desktop.UiTests;

[TestFixture]
[Category("Unit")]
internal sealed class GitHubReleaseServiceTests
{
    [TestCase("v1.0.10", "1.0.10", true)]
    [TestCase("1.0.9.1", "1.0.9.1", true)]
    [TestCase("v1.0.9", "1.0.9", false)]
    [TestCase("v1.0.9.0", "1.0.9.0", false)]
    [TestCase("v1.0.8", "1.0.8", false)]
    public async Task LatestInstallerReleaseCanBeComparedWithTheInstalledVersion(
        string tag, string expectedVersion, bool isNewer)
    {
        using var client = new HttpClient(new LatestReleaseHandler(HttpStatusCode.OK, $$"""{"tag_name":"{{tag}}"}"""));
        var service = new GitHubReleaseService(client);

        var release = await service.GetLatestReleaseAsync(CancellationToken.None);

        var expectedRelease = new GitHubRelease(Version.Parse(expectedVersion),
            new Uri($"https://github.com/taskscape/NoteManager/releases/tag/{tag}"));
        Assert.That(release, Is.EqualTo(expectedRelease));
        Assert.That(release!.IsNewerThan(new Version(1, 0, 9, 0)), Is.EqualTo(isNewer));
    }

    [TestCase(HttpStatusCode.NotFound, "")]
    [TestCase(HttpStatusCode.OK, """{"tag_name":"v1.0.10-beta"}""")]
    [TestCase(HttpStatusCode.OK, "{}")]
    public async Task NoComparableReleaseReturnsNoReleaseInformation(HttpStatusCode status, string body)
    {
        using var client = new HttpClient(new LatestReleaseHandler(status, body));
        var service = new GitHubReleaseService(client);

        var release = await service.GetLatestReleaseAsync(CancellationToken.None);

        Assert.That(release, Is.Null);
    }

    [Test]
    public void MissingReleaseClearsCachedLinkWhileInvalidResponseAndTimeoutKeepTheLastCheck()
    {
        var state = new ReleaseCheckState();
        var installed = new Version(1, 0, 0);
        var newer = new GitHubRelease(new Version(2, 0, 0), new Uri("https://example.test/release"));
        var checkedAt = DateTimeOffset.UtcNow;
        Assert.That(state.Apply(new(newer), installed, checkedAt), Is.Null);
        Assert.That(state.Apply(new(null, InvalidResponse: true), installed, checkedAt.AddHours(1)),
            Does.Contain("Last checked"));
        Assert.That(state.Failure("Timeout"), Does.Contain("Last checked"));
        Assert.That(state.Available, Is.EqualTo(newer));
        Assert.That(state.LastVerified, Is.EqualTo(checkedAt));
        Assert.That(state.Apply(new(null), installed, checkedAt.AddHours(2)), Does.Contain("No release"));
        Assert.That(state.Available, Is.Null);
        Assert.That(state.Apply(new(newer with { Version = installed }), installed, checkedAt), Does.Contain("up to date"));
        Assert.That(state.Available, Is.Null);
    }

    [Test]
    public async Task TransientReleaseCheckRetriesWithANewGet()
    {
        var handler = new BusyOnce();
        using var client = new HttpClient(handler);
        var release = await new GitHubReleaseService(client).GetLatestReleaseAsync(default);
        Assert.That(release?.Version, Is.EqualTo(new Version(2, 0, 0)));
        Assert.That(handler.Count, Is.EqualTo(2));
    }

    private sealed class BusyOnce : HttpMessageHandler
    {
        internal int Count;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            return Task.FromResult(++Count == 1
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"tag_name":"v2.0.0"}""") });
        }
    }

    private sealed class LatestReleaseHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(request.RequestUri, Is.EqualTo(new Uri("https://api.github.com/repos/taskscape/NoteManager/releases/latest")));
            Assert.That(request.Headers.UserAgent.ToString(), Is.EqualTo("NoteManager"));

            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}
