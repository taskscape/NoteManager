using System.Net;

namespace NoteManager.App.Services;

internal static class HttpReadRetry
{
    // Only GET is repeatable without knowing the outcome of an earlier request.
    internal static async Task<HttpResponseMessage> GetAsync(HttpClient client, Func<HttpRequestMessage> create,
        CancellationToken token, HttpCompletionOption completion = HttpCompletionOption.ResponseHeadersRead)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var request = create();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var delay = TimeSpan.FromMilliseconds(200 * (attempt + 1));
            try
            {
                var response = await client.SendAsync(request, completion, timeout.Token).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (attempt >= 2 || status is not (408 or 429) && status < 500)
                {
                    return response;
                }

                var retry = response.Headers.RetryAfter;
                var wait = retry?.Delta ?? retry?.Date - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.FromSeconds(15))
                {
                    // A long server deadline belongs to the next user or scheduled check.
                    return response;
                }
                if (wait > delay)
                {
                    delay = wait.Value;
                }
                response.Dispose();
            }
            catch (Exception error) when (attempt < 2 && !token.IsCancellationRequested
                && error is HttpRequestException or IOException or OperationCanceledException)
            {
                // Transport failures are safe to retry with a new GET request.
            }
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
    }
}
