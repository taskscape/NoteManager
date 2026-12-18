using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace NoteManager.Desktop.UiTests.Infrastructure;

// Only the first successful response is lost. Both multipart uploads go to the real service.
internal sealed class LostPublishResponse : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<(string Key, Guid Id)> _accepted = new();

    public Uri Address => new(_app.Urls.Single());
    public (string Key, Guid Id)[] Accepted => _accepted.ToArray();

    public LostPublishResponse(HttpClient service)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        _app = builder.Build();
        _app.MapPost("/sharing/publish", async (HttpContext context) =>
        {
            var incoming = context.Request;
            using var request = new HttpRequestMessage(HttpMethod.Post, "sharing/publish")
            {
                Content = new StreamContent(incoming.Body)
            };
            request.Content.Headers.TryAddWithoutValidation("Content-Type", incoming.ContentType);
            var key = incoming.Headers["Idempotency-Key"].ToString();
            request.Headers.Add("Idempotency-Key", key);
            request.Headers.Add("Infostacker-Note-Fingerprint", incoming.Headers["Infostacker-Note-Fingerprint"].ToString());
            using var response = await service.SendAsync(request, context.RequestAborted);
            if (response.IsSuccessStatusCode)
            {
                using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
                _accepted.Enqueue((key, body.RootElement.GetProperty("id").GetGuid()));
                if (_accepted.Count == 1)
                {
                    context.Abort();
                    return;
                }
            }
            await ForwardAsync(context, response);
        });
        _app.MapGet("/sharing/{id:guid}", async (Guid id, HttpContext context) =>
        {
            using var response = await service.GetAsync($"sharing/{id:D}", context.RequestAborted);
            await ForwardAsync(context, response);
        });
    }

    public Task StartAsync() => _app.StartAsync();

    private static async Task ForwardAsync(HttpContext context, HttpResponseMessage response)
    {
        context.Response.StatusCode = (int)response.StatusCode;
        context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
        context.Response.Headers.ETag = response.Headers.ETag?.ToString();
        await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
