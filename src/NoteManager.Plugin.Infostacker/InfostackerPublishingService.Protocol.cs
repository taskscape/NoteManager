using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using NoteManager.App.Services;

namespace NoteManager.Plugin.Infostacker;

internal sealed partial class InfostackerPublishingService
{
    public Uri NoteUri(Guid id) => new(_baseUri, $"sharing/{id:D}");

    private async Task<PublicationVersion> GetVersionAsync(Guid id, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, NoteUri(id));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw await FailureAsync(response, token).ConfigureAwait(false);
        }

        // GET returns rendered HTML. Only the version header is needed.
        return new(id, RequireVersion(response), NoteUri(id).AbsoluteUri);
    }

    private HttpRequestMessage PublishRequest(
        string location, PublicationState state, string payloadHash, string fingerprint)
    {
        if (state.PendingHash is not null && state.PendingHash != payloadHash)
        {
            throw new PublishingException(
                "A previous upload is unconfirmed. Restore the original text and attachment selection to recover its link.");
        }
        if (state.Key is null && _publications.HasLegacyAttempt(payloadHash))
        {
            throw new PublishingException(
                "An upload from an older NoteManager version is unconfirmed. Check Infostacker before sharing again.",
                outcomeUnknown: true);
        }

        // A crash between sending the body and receiving the ID must leave a replayable key.
        var key = state.Key ?? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _publications.Save(location, new(Key: key, PendingHash: payloadHash));
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, "sharing/publish"));
        request.Headers.Add("Idempotency-Key", key);
        request.Headers.Add("Infostacker-Note-Fingerprint", fingerprint);
        return request;
    }

    private HttpRequestMessage UpdateRequest(Guid id, string? savedTag, PublicationVersion? confirmed)
    {
        var tag = confirmed?.ETag ?? savedTag;
        if ((confirmed is not null && confirmed.Id != id) || !InfostackerPublicationStore.IsStrongTag(tag))
        {
            throw new PublishingException("Review the current public version before updating this link.");
        }
        var request = new HttpRequestMessage(HttpMethod.Put, NoteUri(id));
        request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(tag!));
        return request;
    }

    private async Task<string> SendPublicationAsync(
        HttpRequestMessage request, string location, PublicationState state, string? markerKey,
        CancellationToken token, CancellationToken caller)
    {
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/problem+json"));
        var firstAttempt = state.Id is null && state.PendingHash is null;

        var uncertain = true;
        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                uncertain = response.StatusCode == HttpStatusCode.RequestTimeout
                    || (int)response.StatusCode < 400
                    || (int)response.StatusCode >= 500 && response.StatusCode != HttpStatusCode.ServiceUnavailable;
                if (state.Id is { } existingId && response.StatusCode == HttpStatusCode.PreconditionFailed)
                {
                    // This GET never advances the saved tag. The user must review
                    // the remote version and explicitly confirm a new conditional PUT.
                    response.Dispose();
                    var current = await GetVersionAsync(existingId, token).ConfigureAwait(false);
                    throw new PublishingException(
                        "The public version changed. Open the link below and compare it with your note before replacing it.")
                        { CurrentVersion = current };
                }

                // A server can be busy after staging an upload. Keep its original
                // key across retries, even when the response asks us to wait.
                if (!uncertain && firstAttempt
                    && response.StatusCode is not (HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests))
                {
                    _publications.Save(location, null);
                }
                throw await FailureAsync(response, token).ConfigureAwait(false);
            }

            using var document = await ReadJsonAsync(response, token).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("id", out var element)
                || element.ValueKind != JsonValueKind.String
                || !element.TryGetGuid(out var id) || id == Guid.Empty
                || state.Id is not null && state.Id != id)
            {
                throw new PublishingException("Infostacker returned an invalid publishing response.");
            }

            var version = RequireVersion(response);
            _publications.Save(location, new(Id: id, ETag: version, Key: markerKey));
            return NoteUri(id).AbsoluteUri;
        }
        catch (HttpRequestException exception) when (
            request.Content is PublicationForm { HasStartedWriting: false } && IsProvenConnectionFailure(exception))
        {
            if (firstAttempt)
            {
                _publications.Save(location, null);
            }
            var diagnostic = exception.HttpRequestError == HttpRequestError.NameResolutionError
                ? "Could not resolve Infostacker's address. Retry when the connection is restored."
                : "Infostacker refused the connection. Retry when the service is available.";
            throw new PublishingException(diagnostic, exception);
        }
        catch (OperationCanceledException exception) when (uncertain)
        {
            throw UnknownOutcome(caller.IsCancellationRequested
                ? "Publishing was cancelled after the upload started."
                : "Publishing timed out before Infostacker returned a complete response.", exception);
        }
        catch (PublishingException exception) when (exception.PublicationRemoved)
        {
            // Only a confirmed removal allows the next review to start over.
            // A proxy 404 must never turn an update into a creation.
            _publications.Save(location, null);
            throw;
        }
        catch (PublishingException exception) when (uncertain)
        {
            throw UnknownOutcome(exception.Message, exception);
        }
        catch (Exception exception) when (uncertain && exception is IOException or UnauthorizedAccessException
                                         or HttpRequestException or JsonException)
        {
            throw UnknownOutcome("Failed to publish the note to Infostacker.", exception);
        }
    }

    private static string RequireVersion(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("ETag", out var values)
            && values.ToArray() is [var tag] && InfostackerPublicationStore.IsStrongTag(tag))
        {
            return tag;
        }
        throw new PublishingException(
            "Infostacker did not return a strong ETag. Check that the server and proxy preserve version headers.");
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = await ReadResponseBodyAsync(response, stream, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return JsonDocument.Parse(bytes);
    }

    private static async Task<PublishingException> FailureAsync(HttpResponseMessage response, CancellationToken token)
    {
        string? code = null;
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound
            && string.Equals(response.Content.Headers.ContentType?.MediaType, "application/problem+json",
                StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var problem = await ReadJsonAsync(response, token).ConfigureAwait(false);
                if (problem.RootElement.ValueKind == JsonValueKind.Object
                    && problem.RootElement.TryGetProperty("code", out var property)
                    && property.ValueKind == JsonValueKind.String)
                {
                    code = property.GetString();
                }
            }
            catch (JsonException)
            {
                // A proxy error without a valid code cannot confirm removal or a duplicate.
            }
        }

        if (response.StatusCode == HttpStatusCode.Gone
            || response.StatusCode == HttpStatusCode.NotFound && code == "note_not_found")
        {
            return new PublishingException(
                "This Infostacker publication has been removed. To create a new link, remove any old marker and reopen Share.")
                { PublicationRemoved = true };
        }

        var message = response.StatusCode switch
        {
            HttpStatusCode.Conflict when code == "note_already_published" =>
                "This note was already published. Sync the note with its Infostacker marker from the device that published it.",
            HttpStatusCode.Conflict =>
                "The pending publication key was used for different content. Retry with the original text and attachments.",
            HttpStatusCode.PreconditionRequired =>
                "Infostacker requires a version. Check that the proxy forwards the If-Match header.",
            HttpStatusCode.RequestEntityTooLarge =>
                "Infostacker rejected the upload because it exceeds the 100 MB limit.",
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable =>
                response.Headers.RetryAfter?.Delta is { } delay
                    ? $"Infostacker is busy. Retry after {delay.TotalSeconds:0} seconds."
                    : "Infostacker is busy. Try again later.",
            _ => $"Infostacker returned HTTP {(int)response.StatusCode}."
        };
        return new PublishingException(message);
    }
}
