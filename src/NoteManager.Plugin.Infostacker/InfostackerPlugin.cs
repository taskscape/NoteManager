using NoteManager.App.Services;
using NoteManager.Plugins;

namespace NoteManager.Plugin.Infostacker;

internal sealed class InfostackerPlugin : INoteSharingPlugin
{
    private CancellationTokenSource? _session;
    private Task _drain = Task.CompletedTask;

    public PluginMetadata Metadata { get; } = new(
        "infostacker",
        "Infostacker Sharing",
        "Publish notes and selected attachments to Infostacker and copy public links.",
        "1.0.0") { EnabledByDefault = true };

    public INotePublisher? Publisher { get; private set; }

    public async Task StartAsync(PluginHostContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await StopAsync(cancellationToken);
        _session = new CancellationTokenSource();
        Publisher = new InfostackerPublishingService(baseUri: context.InfostackerBaseUri)
        {
            Lifetime = _session.Token
        };
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_session is { } session && Publisher is InfostackerPublishingService service)
        {
            Publisher = null;
            _session = null;
            session.Cancel();
            _drain = FinishSessionAsync(session, service);
        }
        return _drain.WaitAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private static async Task FinishSessionAsync(CancellationTokenSource session, InfostackerPublishingService service)
    {
        // A timed-out caller may stop waiting, but the next start must join the
        // previous upload and its receipt write before creating a new session.
        using (session)
        {
            await service.DrainAsync().ConfigureAwait(false);
        }
    }
}
