using System.ComponentModel;
using System.Diagnostics;

namespace NoteManager.Plugins;

internal static class PluginProcessCompletion
{
    public static async Task<(string StandardOutput, string StandardError, bool WasCancelled, bool TimedOut)> WaitAsync(
        Process process,
        TimeSpan timeout,
        CancellationToken cancellationToken, int outputLimit = 1024 * 1024)
    {
        using var timeoutCancellation = new CancellationTokenSource(timeout);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCancellation.Token);
        using var stdout = process.StandardOutput;
        using var stderr = process.StandardError;
        var standardOutput = ReadBoundedAsync(stdout, outputLimit, keepTail: false, deadline.Token);
        var standardError = ReadBoundedAsync(stderr, 64 * 1024, keepTail: true, deadline.Token);
        var completion = Task.WhenAll(
            process.WaitForExitAsync(deadline.Token),
            standardOutput,
            standardError);

        try
        {
            await completion.WaitAsync(deadline.Token);
            if (standardOutput.Result.Overflow)
            {
                throw new InvalidDataException("The plugin command exceeded its output limit. Its incomplete result was discarded.");
            }

            return (standardOutput.Result.Text, standardError.Result.Text, false, false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            var wasCancelled = cancellationToken.IsCancellationRequested;
            // Descendants can hold the pipes even after the process has exited.
            stdout.Dispose();
            stderr.Dispose();
            _ = ObserveCompletionAsync(completion);
            await TryStopAsync(process);
            return (
                standardOutput.IsCompletedSuccessfully ? standardOutput.Result.Text : string.Empty,
                standardError.IsCompletedSuccessfully ? standardError.Result.Text : string.Empty,
                wasCancelled,
                !wasCancelled);
        }
    }

    internal static async Task<(string Text, bool Overflow)> ReadBoundedAsync(
        TextReader reader, int limit, bool keepTail, CancellationToken token)
    {
        var buffer = new char[8192];
        var text = new System.Text.StringBuilder();
        var overflow = false;
        int count;
        while ((count = await reader.ReadAsync(buffer, token)) != 0)
        {
            // Keep draining both pipes even after overflow so the child cannot block on a full pipe.
            if (text.Length + count > limit)
            {
                overflow = true;
                if (!keepTail)
                {
                    text.Clear();
                    continue;
                }

                text.Remove(0, Math.Min(text.Length, text.Length + count - limit));
            }

            if (!overflow || keepTail)
            {
                text.Append(buffer, Math.Max(0, count - limit), Math.Min(count, limit));
            }
        }

        return (text.ToString(), overflow);
    }

    private static async Task ObserveCompletionAsync(Task completion) =>
        await completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private static async Task TryStopAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await process.WaitForExitAsync(cleanup.Token);
            }
        }
        catch (Exception exception) when (exception is
            InvalidOperationException or Win32Exception or AggregateException or OperationCanceledException)
        {
            // Cleanup can race process exit or fail if a descendant cannot be terminated.
        }
    }
}
