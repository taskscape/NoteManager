using System.ComponentModel;
using System.Diagnostics;

namespace NoteManager.Plugins;

internal static class PluginProcessCompletion
{
    public static async Task<(string StandardOutput, string StandardError, bool WasCancelled, bool TimedOut)> WaitAsync(
        Process process,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCancellation = new CancellationTokenSource(timeout);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCancellation.Token);
        using var stdout = process.StandardOutput;
        using var stderr = process.StandardError;
        var standardOutput = stdout.ReadToEndAsync(deadline.Token);
        var standardError = stderr.ReadToEndAsync(deadline.Token);
        var completion = Task.WhenAll(
            process.WaitForExitAsync(deadline.Token),
            standardOutput,
            standardError);

        try
        {
            await completion.WaitAsync(deadline.Token);
            return (standardOutput.Result, standardError.Result, false, false);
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
                standardOutput.IsCompletedSuccessfully ? standardOutput.Result : string.Empty,
                standardError.IsCompletedSuccessfully ? standardError.Result : string.Empty,
                wasCancelled,
                !wasCancelled);
        }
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
