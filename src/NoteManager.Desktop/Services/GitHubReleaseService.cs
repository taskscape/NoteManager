using System.Net;
using System.Text.Json;

namespace NoteManager.Desktop.Services;

internal sealed record GitHubRelease(Version Version, Uri ReleaseUri)
{
    internal bool IsNewerThan(Version installedVersion)
        => NormalizeVersion(Version) > NormalizeVersion(installedVersion);

    private static Version NormalizeVersion(Version version)
        => new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
}

internal sealed class GitHubReleaseService(HttpClient httpClient)
{
    private const string Repository = "taskscape/NoteManager";

    internal static GitHubReleaseService Default { get; } = new(new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(10)
    });

    internal async Task<GitHubRelease?> GetLatestReleaseAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd("NoteManager");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var release = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (release.RootElement.ValueKind != JsonValueKind.Object
            || !release.RootElement.TryGetProperty("tag_name", out var tagName)
            || tagName.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var tag = tagName.GetString()!;
        var versionText = tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? tag[1..] : tag;
        if (!Version.TryParse(versionText, out var releaseVersion) || releaseVersion.Build < 0)
        {
            return null;
        }

        var releaseUri = new Uri($"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(tag)}");
        return new GitHubRelease(releaseVersion, releaseUri);
    }
}
