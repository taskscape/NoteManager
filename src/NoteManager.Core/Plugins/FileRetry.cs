namespace NoteManager.Plugins;

internal static class FileRetry
{
    // Only retry a known pre-commit sharing failure. The operation must recheck
    // its preconditions on every attempt, including the reviewed note revision.
    internal static bool IsTransient(Exception error)
        // A recovery diagnostic may quote the original sharing failure after
        // a move has already committed. Never replay that mutation.
        => error is IOException io and not NoteManager.App.Services.NoteSaveRecoveryException
            and not NoteManager.App.Services.NoteSaveConflictException
            && (PluginFileLock.IsSharingContention(io)
            || io is EndOfStreamException or UnstableMarkdownException);

    private static TimeSpan Delay(int attempt)
        => TimeSpan.FromMilliseconds((40 << attempt) + Random.Shared.Next(15));

    internal static T Run<T>(Func<T> operation, Action? retrying = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return operation();
            }
            catch (IOException error) when (attempt < 3 && IsTransient(error))
            {
                retrying?.Invoke();
                Thread.Sleep(Delay(attempt));
            }
        }
    }

    internal static void Run(Action operation) => Run(() => { operation(); return true; });

    internal static async Task<T> RunAsync<T>(Func<T> operation, CancellationToken token,
        Action? retrying = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await Task.Run(operation, token).ConfigureAwait(false);
            }
            catch (IOException error) when (attempt < 3 && IsTransient(error))
            {
                retrying?.Invoke();
                await Task.Delay(Delay(attempt), token).ConfigureAwait(false);
            }
        }
    }
}

internal sealed class UnstableMarkdownException(Exception? cause = null)
    : IOException("The Markdown file changed while being read. Review the current revision and try again.", cause);
