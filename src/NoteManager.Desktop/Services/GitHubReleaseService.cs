using System.Net;
using System.Text.Json;
using NoteManager.App.Services;

namespace NoteManager.Desktop.Services;

internal sealed record GitHubRelease(Version Version, Uri ReleaseUri)
{
    internal bool IsNewerThan(Version installedVersion)
        => NormalizeVersion(Version) > NormalizeVersion(installedVersion);

    private static Version NormalizeVersion(Version version)
        => new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
}

internal sealed record ReleaseCheckResult(GitHubRelease? Release, bool InvalidResponse = false);

internal sealed class ReleaseCheckState
{
    internal GitHubRelease? Available { get; private set; }
    internal DateTimeOffset? LastVerified { get; private set; }

    internal string? Apply(ReleaseCheckResult result, Version installed, DateTimeOffset now)
    {
        if (result.InvalidResponse)
        {
            return Failure("The release information is invalid. Try again.");
        }

        // A confirmed absence clears the old link everywhere. A transient failure
        // retains the last known release with its verification time.
        LastVerified = now;
        Available = result.Release is { } release && release.IsNewerThan(installed) ? release : null;
        return result.Release is null ? "No release information is available."
            : Available is null ? "You're up to date." : null;
    }

    internal string Failure(string message)
        => Available is not null && LastVerified is { } time
            ? $"{message} Last checked {time.ToLocalTime():g}." : message;
}

internal sealed class GitHubReleaseService(HttpClient httpClient)
{
    private const string Repository = "taskscape/NoteManager";

    internal static GitHubReleaseService Default { get; } = new(new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(10)
    });

    internal async Task<GitHubRelease?> GetLatestReleaseAsync(CancellationToken cancellationToken)
        => (await CheckAsync(cancellationToken).ConfigureAwait(false)).Release;

    internal async Task<ReleaseCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        using var response = await HttpReadRetry.GetAsync(httpClient, () =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
            request.Headers.UserAgent.ParseAdd("NoteManager");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            return request;
        }, cancellationToken, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new(null);
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var release = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (release.RootElement.ValueKind != JsonValueKind.Object
            || !release.RootElement.TryGetProperty("tag_name", out var tagName)
            || tagName.ValueKind != JsonValueKind.String)
        {
            return new(null, InvalidResponse: true);
        }

        var tag = tagName.GetString()!;
        var versionText = tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? tag[1..] : tag;
        if (!Version.TryParse(versionText, out var releaseVersion) || releaseVersion.Build < 0)
        {
            return new(null, InvalidResponse: true);
        }

        var releaseUri = new Uri($"https://github.com/{Repository}/releases/tag/{Uri.EscapeDataString(tag)}");
        return new(new GitHubRelease(releaseVersion, releaseUri));
    }
}
