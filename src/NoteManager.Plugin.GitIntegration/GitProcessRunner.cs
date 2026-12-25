using System.Diagnostics;
using System.Text;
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

    internal string DescribeFailure()
    {
        if (TimedOut)
        {
            return "command timed out";
        }

        if (WasCancelled)
        {
            return "command was cancelled";
        }

        var diagnostic = StandardError.Trim();
        diagnostic = diagnostic.Length switch
        {
            0 => "no diagnostic output",
            > 1000 => diagnostic[..1000] + "…",
            _ => diagnostic
        };
        return ExitCode == -1
            ? $"could not start the Git executable: {diagnostic}"
            : $"Git exited with code {ExitCode}: {diagnostic}";
    }
}

public sealed class GitProcessRunner(
    string executablePath,
    TimeSpan timeout)
{
    public Task<GitCommandResult> RunAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
        => RunWithIndexAsync(repositoryPath, arguments, indexPath: null, cancellationToken);

    internal async Task<GitCommandResult> RunWithIndexAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        string? indexPath,
        CancellationToken cancellationToken)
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
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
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
        // Keep Git's repository-discovery diagnostic stable across host locales.
        startInfo.Environment["LC_ALL"] = "C";
        if (indexPath is not null)
        {
            startInfo.Environment["GIT_INDEX_FILE"] = indexPath;
        }
        else
        {
            startInfo.Environment.Remove("GIT_INDEX_FILE");
        }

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

        // Reject incomplete path listings before staging or resolving a conflict.
        var limit = arguments[0] is "ls-files" or "diff" or "status" or "merge-tree" ? 64 : 16;
        (string StandardOutput, string StandardError, bool WasCancelled, bool TimedOut) completion;
        try
        {
            completion = await PluginProcessCompletion.WaitAsync(process, timeout, cancellationToken,
                outputLimit: limit * 1024 * 1024);
        }
        catch (InvalidDataException error)
        {
            // A partial listing can hide staged changes or conflicts. Stop before mutation.
            throw new InvalidDataException($"git {arguments[0]} exceeded the {limit} MiB output limit in '{repositoryPath}'. "
                + "The complete listing is required to synchronize safely.", error);
        }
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
