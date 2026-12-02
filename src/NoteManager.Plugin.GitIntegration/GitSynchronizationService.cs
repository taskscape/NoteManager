using NoteManager.Plugins;

namespace NoteManager.Plugin.GitIntegration;

public sealed record GitSynchronizationResult(
    bool Succeeded,
    bool Skipped,
    string Message,
    int ChangedPathCount = 0);

internal static class GitSynchronizationIndicators
{
    public const string Pending = "GIT pending";
    public const string Synced = "GIT synced";
    public const string Error = "GIT error";
    public const string Pushing = "GIT pushing";
    public const string Pulling = "GIT pulling";

    public static void ReportPending(PluginHostContext context)
        => Report(context, Pending);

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

        var interruption = await CheckBranchAsync();
        if (interruption is not null)
        {
            return interruption;
        }

        var pullBaseResult = await GetBranchTipAsync();
        if (!pullBaseResult.Succeeded)
        {
            return await FailureAsync(context, "Git could not determine the pull base", pullBaseResult, cancellationToken);
        }

        var pullBase = ReadRevision(pullBaseResult);
        // Check before integration so autostash cannot touch a prohibited pre-staged change.
        var (_, prePullFailure) = await CheckStagedPathsAsync(pullBase);
        if (prePullFailure is not null)
        {
            return prePullFailure;
        }

        GitSynchronizationIndicators.ReportPulling(context);
        context.ReportStatus("Pulling remote Git changes…");
        var pullFailure = await PullSafelyAsync(pullBase);
        if (pullFailure is not null)
        {
            return pullFailure;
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
        var stagingBaseResult = await GetBranchTipAsync();
        if (!stagingBaseResult.Succeeded)
        {
            return await FailureAsync(context, "Git could not determine the staging base", stagingBaseResult,
                cancellationToken);
        }

        var stagingBase = ReadRevision(stagingBaseResult);
        interruption = await CheckBranchAsync();
        if (interruption is not null)
        {
            return interruption;
        }

        // Check the existing index before staging anything so a rejected user change stays intact.
        var existingStagedPaths = await CheckStagedPathsAsync(stagingBase);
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

        var (stagedPaths, stagingFailure) = await CheckStagedPathsAsync(stagingBase);
        if (stagingFailure is not null)
        {
            return stagingFailure;
        }

        if (stagedPaths.Count > 0)
        {
            context.ReportStatus($"Committing {stagedPaths.Count:N0} Git change(s)…");
            interruption = await CheckBranchAsync();
            if (interruption is not null)
            {
                return interruption;
            }

            var commitParentResult = await GetBranchTipAsync();
            if (!commitParentResult.Succeeded)
            {
                return await FailureAsync(context, "Git could not verify the staging base", commitParentResult,
                    cancellationToken);
            }

            if (ReadRevision(commitParentResult) != stagingBase)
            {
                return await InterruptAsync("the current commit changed while local paths were being staged");
            }

            // Revalidate after reporting progress so an external staging change does not bypass the policy.
            (stagedPaths, stagingFailure) = await CheckStagedPathsAsync(stagingBase);
            if (stagingFailure is not null)
            {
                return stagingFailure;
            }

            if (stagedPaths.Count > 0)
            {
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
        }

        var pushSource = await GetBranchTipAsync();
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
        var commitId = ReadRevision(pushSource);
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

        Task<GitCommandResult> GetBranchTipAsync()
            => RunLoggedAsync(context.VaultPath, ["rev-parse", "--verify", $"{branchRef}^{{commit}}"], cancellationToken);

        async Task<GitSynchronizationResult?> PullSafelyAsync(string localRevision)
        {
            // An ordinary concurrent fetch can rewrite FETCH_HEAD and tracking refs. Own a unique ref for this pull.
            var fetchedRef = $"refs/notemanager/fetch/{Guid.NewGuid():N}";
            try
            {
                var fetch = await RunLoggedAsync(context.VaultPath,
                    ["fetch", "--no-write-fetch-head", "--", state.UpstreamRemote, $"{state.UpstreamRef}:{fetchedRef}"],
                    cancellationToken);
                if (!fetch.Succeeded)
                {
                    return await FailureAsync(context, "Git fetch failed", fetch, cancellationToken);
                }

                var upstream = await RunLoggedAsync(context.VaultPath,
                    ["rev-parse", "--verify", $"{fetchedRef}^{{commit}}"], cancellationToken);
                if (!upstream.Succeeded)
                {
                    return await FailureAsync(context, "Git could not pin the fetched upstream", upstream, cancellationToken);
                }

                var upstreamRevision = ReadRevision(upstream);
                var mergeBase = await RunLoggedAsync(context.VaultPath,
                    ["merge-base", "--all", localRevision, upstreamRevision], cancellationToken);
                if (!mergeBase.Succeeded)
                {
                    return await FailureAsync(context, "Git could not determine the shared history", mergeBase, cancellationToken);
                }

                var commonRevisions = mergeBase.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                var alreadyIntegrated = commonRevisions.Contains(upstreamRevision, StringComparer.Ordinal);
                var fastForward = commonRevisions.Contains(localRevision, StringComparer.Ordinal);
                context.ReportStatus("Integrating remote Git changes…");
                var branchFailure = await CheckBranchAsync();
                if (branchFailure is not null)
                {
                    return branchFailure;
                }

                var latest = await GetBranchTipAsync();
                if (!latest.Succeeded)
                {
                    return await FailureAsync(context, "Git could not verify the pull base", latest, cancellationToken);
                }

                if (ReadRevision(latest) != localRevision)
                {
                    return await InterruptAsync("the current commit changed during fetch");
                }

                if (!alreadyIntegrated)
                {
                    var collisionFailure = await CheckIncomingPathsAsync(localRevision, upstreamRevision, fastForward);
                    if (collisionFailure is not null)
                    {
                        return collisionFailure;
                    }
                }

                IReadOnlyList<string> integration = alreadyIntegrated || fastForward
                    ? ["merge", "--ff-only", "--no-overwrite-ignore", "--autostash", upstreamRevision]
                    : ["rebase", "--autostash", upstreamRevision];
                var pull = await RunLoggedAsync(context.VaultPath, integration, cancellationToken);
                if (context.RefreshDocumentsAsync is not null && !cancellationToken.IsCancellationRequested)
                {
                    // A failed integration can leave conflict markers and remote files in the working tree.
                    context.ReportStatus("Refreshing notes after Git pull…");
                    await context.RefreshDocumentsAsync(cancellationToken);
                }

                return pull.Succeeded
                    ? null
                    : await FailureAsync(context, "Git pull failed", pull, cancellationToken);
            }
            finally
            {
                await RunLoggedAsync(context.VaultPath, ["update-ref", "-d", fetchedRef], CancellationToken.None);
            }
        }

        async Task<GitSynchronizationResult?> CheckIncomingPathsAsync(
            string localRevision, string upstreamRevision, bool fastForward)
        {
            var incoming = await RunLoggedAsync(context.VaultPath,
                ["diff", "--name-only", "--no-renames", "--diff-filter=AMT", "-z", localRevision, upstreamRevision, "--"],
                cancellationToken);
            if (!incoming.Succeeded)
            {
                return await FailureAsync(context, "Git could not inspect incoming paths", incoming, cancellationToken);
            }

            var paths = SplitNullDelimited(incoming.StandardOutput).ToList();
            // Autostash resets the index to HEAD before checkout. It can turn an untracked
            // replacement for a staged removal back into a tracked change after it reapplies.
            var stagedRemovals = await RunLoggedAsync(context.VaultPath,
                ["diff", "--cached", "--name-only", "--no-renames", "--diff-filter=D", "-z", localRevision, "--"],
                cancellationToken);
            if (!stagedRemovals.Succeeded)
            {
                return await FailureAsync(context, "Git could not inspect staged removals", stagedRemovals, cancellationToken);
            }

            paths.AddRange(SplitNullDelimited(stagedRemovals.StandardOutput));
            if (!fastForward)
            {
                // A rebase can temporarily materialize a path absent from both tips.
                var replayed = await RunLoggedAsync(context.VaultPath,
                    ["log", "--format=", "--name-only", "--no-renames", "--diff-filter=AMT", "-m", "-z",
                        $"{upstreamRevision}..{localRevision}", "--"], cancellationToken);
                if (!replayed.Succeeded)
                {
                    return await FailureAsync(context, "Git could not inspect paths in commits to rebase", replayed, cancellationToken);
                }

                paths.AddRange(SplitNullDelimited(replayed.StandardOutput));
            }

            var ignoreCase = await RunLoggedAsync(context.VaultPath,
                ["config", "--type=bool", "--default=false", "--get", "core.ignoreCase"], cancellationToken);
            if (!ignoreCase.Succeeded)
            {
                return await FailureAsync(context, "Git could not determine work-tree path casing", ignoreCase, cancellationToken);
            }

            var comparison = ignoreCase.StandardOutput.Trim().Equals("true", StringComparison.Ordinal)
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

            // Inspect the work tree last to reduce the time between the collision check and checkout.
            var otherFiles = await RunLoggedAsync(context.VaultPath,
                ["ls-files", "--others", "-z"], cancellationToken);
            if (!otherFiles.Succeeded)
            {
                return await FailureAsync(context, "Git could not inspect untracked work-tree paths", otherFiles, cancellationToken);
            }

            var collision = FindCollision(SplitNullDelimited(otherFiles.StandardOutput), paths, comparison);
            return collision is null
                ? null
                : await InterruptAsync($"incoming changes would overwrite local untracked path '{collision}'");
        }

        async Task<(IReadOnlyList<string> Paths, GitSynchronizationResult? Failure)> CheckStagedPathsAsync(string baseline)
        {
            var result = await RunLoggedAsync(
                context.VaultPath,
                ["diff", "--cached", "--no-renames", "--name-status", "-z", baseline, "--"],
                cancellationToken);
            if (!result.Succeeded)
            {
                return ([], await FailureAsync(context, "Git could not validate staged paths", result,
                    cancellationToken));
            }

            var fields = SplitNullDelimited(result.StandardOutput);
            if (fields.Count % 2 != 0)
            {
                return ([], await InterruptAsync("Git returned an incomplete staged-path listing"));
            }

            var paths = new List<string>(fields.Count / 2);
            var additions = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < fields.Count; index += 2)
            {
                var path = fields[index + 1];
                paths.Add(path);
                if (fields[index] == "A")
                {
                    additions.Add(path);
                }
            }

            var dotPath = additions.FirstOrDefault(ContainsDotPrefixedSegment);
            if (dotPath is not null)
            {
                return ([], await InterruptAsync($"untracked dot-prefixed path '{dotPath}' was staged"));
            }

            if (additions.Count == 0)
            {
                return (paths, null);
            }

            var ignored = await RunLoggedAsync(context.VaultPath,
                ["ls-files", "--cached", "--ignored", "--exclude-standard", "-z"], cancellationToken);
            if (!ignored.Succeeded)
            {
                return ([], await FailureAsync(context, "Git could not inspect ignored staged paths", ignored, cancellationToken));
            }

            var ignoredPath = SplitNullDelimited(ignored.StandardOutput).FirstOrDefault(additions.Contains);
            return ignoredPath is null
                ? (paths, null)
                : ([], await InterruptAsync($"new ignored path '{ignoredPath}' was staged"));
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
                    : result.DescribeFailure();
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
        var message = $"{operation}: {result.DescribeFailure()}";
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

    private static string ReadRevision(GitCommandResult result)
        => result.StandardOutput.TrimEnd('\r', '\n');

    private static string? FindCollision(
        IReadOnlyList<string> localPaths,
        IEnumerable<string> incomingPaths,
        StringComparer comparer)
    {
        var incomingFiles = new HashSet<string>(incomingPaths, comparer);
        var incomingParents = new HashSet<string>(incomingFiles.SelectMany(ParentPaths), comparer);
        return localPaths.FirstOrDefault(path =>
            incomingFiles.Contains(path)
            || incomingParents.Contains(path)
            || ParentPaths(path).Any(incomingFiles.Contains));
    }

    private static IEnumerable<string> ParentPaths(string path)
    {
        for (var index = path.LastIndexOf('/'); index > 0; index = path.LastIndexOf('/', index - 1))
        {
            yield return path[..index];
        }
    }

    private static bool ContainsDotPrefixedSegment(string path)
    {
        var segments = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(segment =>
            segment.StartsWith(".", StringComparison.Ordinal));
    }

    private static string SanitizeArgument(string argument)
        => argument.Contains(' ') ? "<argument>" : argument;

}
