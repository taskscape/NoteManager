using NoteManager.Plugins;

namespace NoteManager.Plugin.GitIntegration;

public sealed record GitSynchronizationResult(
    bool Succeeded,
    bool Skipped,
    string Message,
    int ChangedPathCount = 0);

internal static class GitSynchronizationIndicators
{
    public const string Synced = "GIT synced";
    public const string Error = "GIT error";
    public const string Pushing = "GIT pushing";
    public const string Pulling = "GIT pulling";

    public static void ReportSynced(PluginHostContext context)
        => Report(context, Synced);

    public static void ReportError(PluginHostContext context)
        => Report(context, Error);

    public static void ReportPushing(PluginHostContext context)
        => Report(context, Pushing);

    public static void ReportPulling(PluginHostContext context)
        => Report(context, Pulling);

    private static void Report(PluginHostContext context, string text)
        => context.ReportIndicatorStatus?.Invoke(
            new PluginIndicatorStatus(GitIntegrationPlugin.PluginId, text));
}

public sealed class GitSynchronizationService(
    GitProcessRunner runner,
    GitSynchronizationLog log,
    string commitMessagePrefix = "NoteManager automatic sync")
{
    private readonly GitRepositoryInspector _inspector = new(runner);

    public async Task<GitSynchronizationResult> SynchronizeAsync(
        PluginHostContext context,
        CancellationToken cancellationToken = default)
    {
        FileStream synchronizationLock;
        try
        {
            Directory.CreateDirectory(context.ConfigurationDirectory);
            synchronizationLock = new FileStream(
                Path.Combine(context.ConfigurationDirectory, "synchronization.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None);
        }
        catch (IOException)
        {
            const string message =
                "Another NoteManager process is synchronizing this repository.";
            GitSynchronizationIndicators.ReportError(context);
            context.ReportStatus(message);
            return new GitSynchronizationResult(false, true, message);
        }

        await using var heldSynchronizationLock = synchronizationLock;
        var state = await _inspector.InspectAsync(context.VaultPath, cancellationToken);
        if (!state.CanSynchronize)
        {
            GitSynchronizationIndicators.ReportError(context);
            await LogAndReportAsync(context, $"Git synchronization skipped: {state.Message}", cancellationToken);
            return new GitSynchronizationResult(false, true, state.Message);
        }

        var branchRef = $"refs/heads/{state.Branch}";
        context.ReportStatus("Saving the active note before Git synchronization…");
        if (!await context.SaveActiveNoteAsync(cancellationToken))
        {
            const string message = "The active note could not be saved; Git synchronization stopped.";
            GitSynchronizationIndicators.ReportError(context);
            await LogAndReportAsync(context, message, cancellationToken);
            return new GitSynchronizationResult(false, false, message);
        }

        GitSynchronizationIndicators.ReportPulling(context);
        context.ReportStatus("Pulling remote Git changes…");
        var interruption = await CheckBranchAsync();
        if (interruption is not null)
        {
            return interruption;
        }

        var pull = await RunLoggedAsync(
            context.VaultPath,
            ["pull", "--rebase", "--autostash"],
            cancellationToken);
        if (context.RefreshDocumentsAsync is not null && !cancellationToken.IsCancellationRequested)
        {
            // A failed rebase can leave conflict markers and remote files in the working tree.
            context.ReportStatus("Refreshing notes after Git pull…");
            await context.RefreshDocumentsAsync(cancellationToken);
        }

        if (!pull.Succeeded)
        {
            return await FailureAsync(context, "Git pull failed", pull, cancellationToken);
        }

        var refreshedState = await _inspector.InspectAsync(context.VaultPath, cancellationToken);
        if (!refreshedState.CanSynchronize)
        {
            GitSynchronizationIndicators.ReportError(context);
            await LogAndReportAsync(
                context,
                $"Git synchronization stopped after pull: {refreshedState.Message}",
                cancellationToken);
            return new GitSynchronizationResult(false, false, refreshedState.Message);
        }

        if (refreshedState.Branch != state.Branch || refreshedState.GitDirectory != state.GitDirectory
            || refreshedState.UpstreamRemote != state.UpstreamRemote
            || refreshedState.UpstreamRef != state.UpstreamRef)
        {
            return await InterruptAsync("the checked-out branch, worktree, or upstream changed during pull");
        }

        context.ReportStatus("Staging local Git changes…");
        var stagingBaseResult = await RunLoggedAsync(
            context.VaultPath,
            ["rev-parse", "--verify", $"{branchRef}^{{commit}}"],
            cancellationToken);
        if (!stagingBaseResult.Succeeded)
        {
            return await FailureAsync(context, "Git could not determine the staging base", stagingBaseResult,
                cancellationToken);
        }

        var stagingBase = stagingBaseResult.StandardOutput.TrimEnd('\r', '\n');
        // The committed tree classifies pre-staged additions and deletions using the same baseline.
        var trackedPathsResult = await RunLoggedAsync(
            context.VaultPath,
            ["ls-tree", "-r", "--name-only", "-z", stagingBase],
            cancellationToken);
        if (!trackedPathsResult.Succeeded)
        {
            return await FailureAsync(
                context,
                "Git could not inspect tracked paths",
                trackedPathsResult,
                cancellationToken);
        }

        var trackedPaths = new HashSet<string>(
            SplitNullDelimited(trackedPathsResult.StandardOutput),
            StringComparer.Ordinal);
        interruption = await CheckBranchAsync();
        if (interruption is not null)
        {
            return interruption;
        }

        // Check the existing index before staging anything so a rejected user change stays intact.
        var existingStagedPaths = await CheckStagedPathsAsync();
        if (existingStagedPaths.Failure is not null)
        {
            return existingStagedPaths.Failure;
        }

        var updateTracked = await RunLoggedAsync(
            context.VaultPath,
            ["add", "-u", "--", "."],
            cancellationToken);
        if (!updateTracked.Succeeded)
        {
            return await FailureAsync(
                context,
                "Git could not stage tracked path changes",
                updateTracked,
                cancellationToken);
        }

        interruption = await CheckBranchAsync();
        if (interruption is not null)
        {
            return interruption;
        }

        var addUntracked = await RunLoggedAsync(
            context.VaultPath,
            [
                "add", "-A", "--", ".",
                ":(exclude,glob).*",
                ":(exclude,glob)**/.*",
                ":(exclude,glob).*/**",
                ":(exclude,glob)**/.*/**"
            ],
            cancellationToken);
        if (!addUntracked.Succeeded)
        {
            return await FailureAsync(
                context,
                "Git staging failed",
                addUntracked,
                cancellationToken);
        }

        var (stagedPaths, stagingFailure) = await CheckStagedPathsAsync();
        if (stagingFailure is not null)
        {
            return stagingFailure;
        }

        var hasChanges = await RunLoggedAsync(
            context.VaultPath,
            ["diff", "--cached", "--quiet", stagingBase, "--"],
            cancellationToken);
        if (hasChanges.ExitCode is not (0 or 1)
            || hasChanges.WasCancelled
            || hasChanges.TimedOut)
        {
            return await FailureAsync(
                context,
                "Git could not inspect the staged index",
                hasChanges,
                cancellationToken);
        }

        if (hasChanges.ExitCode == 1)
        {
            context.ReportStatus($"Committing {stagedPaths.Count:N0} Git change(s)…");
            interruption = await CheckBranchAsync();
            if (interruption is not null)
            {
                return interruption;
            }

            var commitParentResult = await RunLoggedAsync(
                context.VaultPath,
                ["rev-parse", "--verify", $"{branchRef}^{{commit}}"],
                cancellationToken);
            if (!commitParentResult.Succeeded)
            {
                return await FailureAsync(context, "Git could not verify the staging base", commitParentResult,
                    cancellationToken);
            }

            if (commitParentResult.StandardOutput.TrimEnd('\r', '\n') != stagingBase)
            {
                return await InterruptAsync("the current commit changed while local paths were being staged");
            }

            var message = $"{commitMessagePrefix} {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}";
            var commit = await RunLoggedAsync(
                context.VaultPath,
                ["commit", "-m", message],
                cancellationToken);
            if (!commit.Succeeded)
            {
                return await FailureAsync(context, "Git commit failed", commit, cancellationToken);
            }
        }

        var pushSource = await RunLoggedAsync(
            context.VaultPath,
            ["rev-parse", "--verify", $"{branchRef}^{{commit}}"],
            cancellationToken);
        if (!pushSource.Succeeded)
        {
            return await FailureAsync(context, "Git could not determine the commit to push", pushSource, cancellationToken);
        }

        GitSynchronizationIndicators.ReportPushing(context);
        context.ReportStatus("Pushing Git changes…");
        interruption = await CheckBranchAsync();
        if (interruption is not null)
        {
            return interruption;
        }

        // A checkout after verification must still be unable to redirect the source of the push.
        var commitId = pushSource.StandardOutput.TrimEnd('\r', '\n');
        var push = await RunLoggedAsync(
            context.VaultPath,
            ["push", "--", state.UpstreamRemote, $"{commitId}:{state.UpstreamRef}"],
            cancellationToken);
        if (!push.Succeeded)
        {
            return await FailureAsync(context, "Git push failed", push, cancellationToken);
        }

        var success = stagedPaths.Count == 0
            ? $"Git synchronization complete on {refreshedState.Branch}; no local changes were committed."
            : $"Git synchronization complete on {refreshedState.Branch}; {stagedPaths.Count:N0} path(s) committed.";
        GitSynchronizationIndicators.ReportSynced(context);
        await LogAndReportAsync(context, success, cancellationToken);
        return new GitSynchronizationResult(true, false, success, stagedPaths.Count);

        async Task<(IReadOnlyList<string> Paths, GitSynchronizationResult? Failure)> CheckStagedPathsAsync()
        {
            var result = await RunLoggedAsync(
                context.VaultPath,
                ["diff", "--cached", "--no-renames", "--name-only", "-z", stagingBase, "--"],
                cancellationToken);
            if (!result.Succeeded)
            {
                return ([], await FailureAsync(context, "Git could not validate staged paths", result,
                    cancellationToken));
            }

            var paths = SplitNullDelimited(result.StandardOutput);
            var prohibitedPath = paths.FirstOrDefault(path =>
                ContainsDotPrefixedSegment(path) && !trackedPaths.Contains(path));
            if (prohibitedPath is null)
            {
                return (paths, null);
            }

            var message =
                $"Git staging was stopped because untracked dot-prefixed path '{prohibitedPath}' was staged.";
            GitSynchronizationIndicators.ReportError(context);
            await LogAndReportAsync(context, message, cancellationToken);
            return ([], new GitSynchronizationResult(false, false, message));
        }

        async Task<GitSynchronizationResult?> CheckBranchAsync()
        {
            var branch = await runner.RunAsync(
                context.VaultPath,
                ["symbolic-ref", "--quiet", "HEAD"],
                cancellationToken);
            if (!branch.Succeeded && branch.ExitCode != 1)
            {
                return await FailureAsync(context, "Git could not verify the checked-out branch", branch, cancellationToken);
            }

            return branch.Succeeded && branch.StandardOutput.TrimEnd('\r', '\n') == branchRef
                ? null
                : await InterruptAsync($"the checked-out branch changed from '{state.Branch}'");
        }

        async Task<GitSynchronizationResult> InterruptAsync(string detail)
        {
            var message = $"Git synchronization interrupted because {detail}.";
            GitSynchronizationIndicators.ReportError(context);
            await LogAndReportAsync(context, message, cancellationToken);
            return new GitSynchronizationResult(false, false, message);
        }
    }

    private async Task<GitCommandResult> RunLoggedAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(repositoryPath, arguments, cancellationToken);
        var command = string.Join(' ', arguments.Select(SanitizeArgument));
        var detail = result.Succeeded
            ? "success"
            : result.TimedOut
                ? "timeout"
                : result.WasCancelled
                    ? "cancelled"
                    : $"exit {result.ExitCode}: {Bound(result.StandardError)}";
        await log.TryWriteAsync(
            $"git {command} -> {detail} ({result.Duration.TotalMilliseconds:N0} ms)",
            CancellationToken.None);
        return result;
    }

    private async Task<GitSynchronizationResult> FailureAsync(
        PluginHostContext context,
        string operation,
        GitCommandResult result,
        CancellationToken cancellationToken)
    {
        var detail = result.TimedOut
            ? "command timed out"
            : result.WasCancelled
                ? "command was cancelled"
                : Bound(result.StandardError);
        var message = $"{operation}: {detail}";
        GitSynchronizationIndicators.ReportError(context);
        await LogAndReportAsync(context, message, CancellationToken.None);
        return new GitSynchronizationResult(false, false, message);
    }

    private async Task LogAndReportAsync(
        PluginHostContext context,
        string message,
        CancellationToken cancellationToken)
    {
        await log.TryWriteAsync(message, cancellationToken);
        context.ReportStatus(message);
    }

    private static IReadOnlyList<string> SplitNullDelimited(string value)
        => value.Split('\0', StringSplitOptions.RemoveEmptyEntries);

    private static bool ContainsDotPrefixedSegment(string path)
    {
        var segments = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(segment =>
            segment.StartsWith(".", StringComparison.Ordinal));
    }

    private static string SanitizeArgument(string argument)
        => argument.Contains(' ') ? "<argument>" : argument;

    private static string Bound(string value)
    {
        var normalized = value.Trim();
        return normalized.Length switch
        {
            0 => "no diagnostic output",
            > 1000 => normalized[..1000] + "…",
            _ => normalized
        };
    }
}
