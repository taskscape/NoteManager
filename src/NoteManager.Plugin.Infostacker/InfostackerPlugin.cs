using NoteManager.App.Services;
using NoteManager.Plugins;

namespace NoteManager.Plugin.Infostacker;

internal sealed class InfostackerPlugin : INoteSharingPlugin
{
    private CancellationTokenSource? _session;

    public PluginMetadata Metadata { get; } = new(
        "infostacker",
        "Infostacker Sharing",
        "Publish notes and selected attachments to Infostacker and copy public links.",
        "1.0.0") { EnabledByDefault = true };

    public INotePublisher? Publisher { get; private set; }

    public Task StartAsync(PluginHostContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EndSession();
        _session = new CancellationTokenSource();
        Publisher = new InfostackerPublishingService(baseUri: context.InfostackerBaseUri)
        {
            Lifetime = _session.Token
        };
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        EndSession();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        EndSession();
        return ValueTask.CompletedTask;
    }

    private void EndSession()
    {
        Publisher = null;
        using var session = _session;
        _session = null;
        session?.Cancel();
    }
}
