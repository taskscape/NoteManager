using System.Diagnostics;
using NoteManager.Plugins;

namespace NoteManager.Plugin.GitIntegration;

public sealed record GitCommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    TimeSpan Duration,
    bool WasCancelled,
    bool TimedOut)
{
    public bool Succeeded => ExitCode == 0 && !WasCancelled && !TimedOut;
}

public sealed class GitProcessRunner(
    string executablePath,
    TimeSpan timeout)
{
    public async Task<GitCommandResult> RunAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return new GitCommandResult(-1, string.Empty, string.Empty, TimeSpan.Zero, true, false);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = repositoryPath
        };
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(repositoryPath);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GCM_INTERACTIVE"] = "Never";

        using var process = new Process { StartInfo = startInfo };
        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("The Git process did not start.");
            }
        }
        catch (Exception exception) when (
            exception is InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            stopwatch.Stop();
            return new GitCommandResult(
                -1,
                string.Empty,
                exception.Message,
                stopwatch.Elapsed,
                false,
                false);
        }

        var completion = await PluginProcessCompletion.WaitAsync(process, timeout, cancellationToken);
        stopwatch.Stop();
        return new GitCommandResult(
            process.HasExited ? process.ExitCode : -1,
            completion.StandardOutput,
            completion.StandardError,
            stopwatch.Elapsed,
            completion.WasCancelled,
            completion.TimedOut);
    }
}
