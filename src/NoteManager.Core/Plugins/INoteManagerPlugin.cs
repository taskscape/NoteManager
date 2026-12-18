using NoteManager.App.Services;

namespace NoteManager.Plugins;

public interface INoteManagerPlugin : IAsyncDisposable
{
    PluginMetadata Metadata { get; }

    Task StartAsync(
        PluginHostContext context,
        CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Distinguishes a configured inactive plugin from a plugin that started successfully.
/// </summary>
public interface INoteManagerPluginState
{
    string? InactiveReason { get; }
}

/// <summary>
/// Lets the desktop request an immediate conversion after it imports a document.
/// </summary>
public interface IDocumentConversionTrigger
{
    Task ConvertPendingDocumentsAsync(
        CancellationToken cancellationToken = default);
}

internal interface INoteSharingPlugin : INoteManagerPlugin
{
    INotePublisher? Publisher { get; }
}

public sealed record PluginMetadata(
    string Id,
    string Name,
    string Description,
    string Version)
{
    internal bool EnabledByDefault { get; init; }
}

public sealed record PluginIndicatorStatus(
    string PluginId,
    string Text);

public sealed record PluginHostContext(
    string VaultPath,
    string ConfigurationDirectory,
    Func<CancellationToken, Task<bool>> SaveActiveNoteAsync,
    Action<string> ReportStatus,
    Action<PluginIndicatorStatus>? ReportIndicatorStatus = null,
    Func<CancellationToken, Task>? RefreshDocumentsAsync = null)
{
    internal Uri? InfostackerBaseUri { get; init; }
}
