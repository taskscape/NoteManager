using NoteManager.App.Services;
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
    public const string Idle = "GIT idle";

    public static void ReportIdle(PluginHostContext context)
        => Report(context, Idle);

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
        var lockPath = Path.Combine(context.ConfigurationDirectory, "synchronization.lock");
        FileStream? synchronizationLock;
        try
        {
            synchronizationLock = await PluginFileLock.TryAcquireAsync(lockPath, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var message = $"Git synchronization could not open its lock at '{lockPath}': {exception.Message}";
            GitSynchronizationIndicators.ReportError(context);
            await LogAndReportAsync(context, message, cancellationToken);
            return new GitSynchronizationResult(false, false, message);
        }

        if (synchronizationLock is null)
        {
            const string message =
                "Another NoteManager process is synchronizing this repository.";
            GitSynchronizationIndicators.ReportError(context);
            context.ReportStatus(message);
            return new GitSynchronizationResult(false, true, message);
        }

        await using var heldSynchronizationLock = synchronizationLock;
        var state = await _inspector.InspectAsync(context.VaultPath, cancellationToken);
        if (state.HasIndexLock && GitIndexTransaction.TryRecoverOwnedLock(state.GitDirectory))
        {
            await log.TryWriteAsync($"Recovered an abandoned NoteManager index lock in '{state.GitDirectory}'.",
                cancellationToken);
            state = await _inspector.InspectAsync(context.VaultPath, cancellationToken);
        }
        if (state.IsOutsideWorkTree)
        {
            GitSynchronizationIndicators.ReportIdle(context);
            return new GitSynchronizationResult(false, true, state.Message);
        }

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
        GitIndexTransaction.Pending? resume = null;
        var journal = Path.Combine(state.GitDirectory, "notemanager-sync.json");
        // Inspect the journal before the normal staging path. A stale live index
        // is not evidence that the user deliberately staged a reversal.
        if (GitIndexTransaction.HasPending(journal))
        {
            var recoveryFailure = await WithCheckoutLockAsync(async transaction =>
            {
                var pending = transaction.ReadPending();
                if (pending is null)
                {
                    return null;
                }

                var branchFailure = await CheckBranchAsync();
                var current = await GetBranchTipAsync();
                if (branchFailure is not null || !current.Succeeded || ReadRevision(current) != pullBase)
                {
                    return branchFailure ?? await InterruptAsync("the branch changed during index recovery");
                }

                if (transaction.CanVerifyRejection(pending, branchRef, pullBase))
                {
                    var prepared = transaction.PreparedPath(pending);
                    var tree = await RunLoggedAsync(context.VaultPath, ["write-tree"], cancellationToken, prepared);
                    var changes = await RunLoggedAsync(context.VaultPath,
                        ["diff", "--quiet", "--ignore-submodules=dirty", "--"], cancellationToken, prepared);
                    var currentHead = await GetBranchTipAsync();
                    if (!tree.Succeeded || ReadRevision(tree) != pending.BeforeTree || !changes.Succeeded
                        || !currentHead.Succeeded || ReadRevision(currentHead) != pullBase
                        || await CheckBranchAsync() is not null || !transaction.CanVerifyRejection(pending, branchRef, pullBase))
                    {
                        return await InterruptAsync($"the interrupted Git operation could not be verified. Review '{journal}'");
                    }

                    resume = transaction.RetireRejected(pending);
                    await log.TryWriteAsync("Recovered a rejected Git operation with unchanged checkout and index.",
                        cancellationToken);
                    return null;
                }

                resume = transaction.Recover(pending, branchRef, pullBase);
                if (pending.IsIntegration)
                {
                    foreach (var resolution in pending.Resolutions)
                    {
                        await log.TryWriteAsync(resolution, CancellationToken.None);
                    }
                }

                return null;
            });
            if (recoveryFailure is not null)
            {
                return recoveryFailure;
            }
        }

        // Reject prohibited pre-staged paths before taking a recovery snapshot or changing the index.
        var (_, prePullFailure) = await CheckStagedPathsAsync(pullBase);
        if (prePullFailure is not null)
        {
            return prePullFailure;
        }

        IReadOnlyList<string> stagedPaths = [];
        var localEditTimes = resume?.EditTimes ?? new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var fetchedTip = string.Empty;
        var needsIntegration = false;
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

        if (GitIndexTransaction.HasPending(journal))
        {
            return await InterruptAsync("an unfinished Git transaction requires recovery before pushing");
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
        var push = await RunNetworkAsync(
            context.VaultPath,
            ["push", "--recurse-submodules=check", "--", state.UpstreamRemote, $"{commitId}:{state.UpstreamRef}"],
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

        async Task<GitCommandResult> RunNetworkAsync(string path, IReadOnlyList<string> arguments, CancellationToken token)
        {
            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                var result = await RunLoggedAsync(path, arguments, token);
                if (attempt >= 2 || !IsTransientNetworkFailure(result))
                {
                    return result;
                }
                // Retry only the transport operation. Recheck the branch and
                // upstream before reusing the pinned ref or non-forcing push.
                context.ReportStatus($"Retrying Git {arguments[0]} after a connection failure…");
                await Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 1 : 3), token);
                var current = await _inspector.InspectAsync(path, token);
                if (!current.CanSynchronize || current.Branch != state.Branch || current.GitDirectory != state.GitDirectory
                    || current.UpstreamRemote != state.UpstreamRemote || current.UpstreamRef != state.UpstreamRef)
                {
                    return new(1, "", "The checkout or upstream changed during the retry.", TimeSpan.Zero, false, false);
                }
            }
        }

        Task<GitCommandResult> GetBranchTipAsync()
            => RunLoggedAsync(context.VaultPath, ["rev-parse", "--verify", $"{branchRef}^{{commit}}"], cancellationToken);

        async Task<GitSynchronizationResult?> StageLocalChangesAsync(string stagingBase)
        {
            context.ReportStatus("Staging local Git changes…");
            return await WithCheckoutLockAsync(transaction => StageWithCheckoutLockAsync(stagingBase, transaction));
        }

        async Task<GitSynchronizationResult?> StageWithCheckoutLockAsync(string stagingBase, GitIndexTransaction transaction)
        {
            var indexPath = transaction.TemporaryIndexPath;
            var stagingBaseResult = await GetBranchTipAsync();
            if (!stagingBaseResult.Succeeded)
            {
                return await FailureAsync(context, "Git could not determine the staging base", stagingBaseResult,
                    cancellationToken);
            }

            if (ReadRevision(stagingBaseResult) != stagingBase)
            {
                return await InterruptAsync("the current commit changed before local paths could be staged");
            }

            var interruption = await CheckBranchAsync();
            if (interruption is not null)
            {
                return interruption;
            }

            // Check the existing index before staging anything so a rejected user change stays intact.
            var existingStagedPaths = await CheckStagedPathsAsync(stagingBase, indexPath);
            if (existingStagedPaths.Failure is not null)
            {
                return existingStagedPaths.Failure;
            }

            var untracked = await RunLoggedAsync(context.VaultPath,
                ["ls-files", "--others", "--exclude-standard", "-z"], cancellationToken, indexPath);
            if (!untracked.Succeeded)
            {
                return await FailureAsync(context, "Git could not check for nested repositories", untracked, cancellationToken);
            }

            var unregistered = SplitNullDelimited(untracked.StandardOutput).FirstOrDefault(path =>
                path.EndsWith('/') && !ContainsDotPrefixedSegment(path)
                && (Directory.Exists(Path.Combine(GetVaultPath(path), ".git"))
                    || File.Exists(Path.Combine(GetVaultPath(path), ".git"))));
            if (unregistered is not null)
            {
                return await InterruptAsync($"'{unregistered.TrimEnd('/')}' is a nested Git repository without a submodule registration");
            }

            var indexedPaths = await RunLoggedAsync(context.VaultPath, ["ls-files", "--stage", "-z"], cancellationToken, indexPath);
            if (!indexedPaths.Succeeded)
            {
                return await FailureAsync(context, "Git could not inspect the index before staging", indexedPaths, cancellationToken);
            }

            var gitlinks = ReadGitlinks(indexedPaths.StandardOutput);
            if (gitlinks.Length > 0)
            {
                var gitlinkChanges = await RunLoggedAsync(context.VaultPath,
                    ["diff", "--name-only", "--no-renames", "--ignore-submodules=dirty", "-z", "--", .. gitlinks.Select(LiteralPathspec)],
                    cancellationToken, indexPath);
                if (!gitlinkChanges.Succeeded)
                {
                    return await FailureAsync(context, "Git could not check submodule checkouts", gitlinkChanges, cancellationToken);
                }

                if (SplitNullDelimited(gitlinkChanges.StandardOutput).FirstOrDefault() is { } changedGitlink)
                {
                    return await InterruptAsync($"submodule '{changedGitlink}' differs from its indexed commit. Update its checkout or explicitly stage its intended revision");
                }
            }

            var excludeGitlinks = gitlinks.Select(path => $":(top,literal,exclude){path}");
            var stagedOnlyGitlinks = existingStagedPaths.Paths.Count > 0
                                    && existingStagedPaths.Paths.All(path => gitlinks.Contains(path, StringComparer.Ordinal));
            var snapshotFailure = await PreserveLocalSnapshotAsync(stagingBase, existingStagedPaths.Paths.Count > 0,
                stagedOnlyGitlinks, indexPath);
            if (snapshotFailure is not null)
            {
                return snapshotFailure;
            }

            interruption = await CheckBranchAsync();
            if (interruption is not null)
            {
                return interruption;
            }

            if (indexedPaths.StandardOutput.Length > 0)
            {
                var updateTracked = await RunLoggedAsync(
                    context.VaultPath,
                    ["add", "-u", "--", ".", .. excludeGitlinks],
                    cancellationToken, indexPath);
                if (!updateTracked.Succeeded)
                {
                    return await FailureAsync(
                        context,
                        "Git could not stage tracked path changes",
                        updateTracked,
                        cancellationToken);
                }
            }

            interruption = await CheckBranchAsync();
            if (interruption is not null)
            {
                return interruption;
            }

            if (SplitNullDelimited(untracked.StandardOutput).Any(path => !ContainsDotPrefixedSegment(path)))
            {
                var addUntracked = await RunLoggedAsync(
                    context.VaultPath,
                    [
                        "add", "-A", "--", ".",
                        ":(exclude,glob).*",
                        ":(exclude,glob)**/.*",
                        ":(exclude,glob).*/**",
                        ":(exclude,glob)**/.*/**",
                        .. excludeGitlinks
                    ],
                    cancellationToken, indexPath);
                if (!addUntracked.Succeeded)
                {
                    return await FailureAsync(
                        context,
                        "Git staging failed",
                        addUntracked,
                        cancellationToken);
                }
            }

            GitSynchronizationResult? stagingFailure;
            (stagedPaths, stagingFailure) = await CheckStagedPathsAsync(stagingBase, indexPath);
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
                (stagedPaths, stagingFailure) = await CheckStagedPathsAsync(stagingBase, indexPath);
                if (stagingFailure is not null)
                {
                    return stagingFailure;
                }

                if (stagedPaths.Count > 0)
                {
                    CaptureEditTimes(stagedPaths);
                    var unstaged = await RunLoggedAsync(context.VaultPath,
                        ["diff", "--name-only", "--no-renames", "--ignore-submodules=dirty", "-z", "--"], cancellationToken, indexPath);
                    if (!unstaged.Succeeded)
                    {
                        return await FailureAsync(context, "Git could not verify the staged work tree", unstaged,
                            cancellationToken);
                    }

                    if (unstaged.StandardOutput.Length > 0)
                    {
                        return await InterruptAsync("local files changed after they were staged");
                    }

                    var message = $"{commitMessagePrefix} {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}";
                    var tree = await RunLoggedAsync(context.VaultPath, ["write-tree"], cancellationToken, indexPath);
                    if (!tree.Succeeded)
                    {
                        return await FailureAsync(context, "Git could not verify the staged tree", tree, cancellationToken);
                    }

                    var transactionRecord = transaction.Begin(branchRef, stagingBase, null, fetchedTip,
                        needsIntegration ? localEditTimes : [], integration: false, [], ReadRevision(tree));
                    var commit = await RunLoggedAsync(
                        context.VaultPath,
                        ["commit", "-m", message],
                        cancellationToken, indexPath);
                    if (!commit.Succeeded)
                    {
                        return await ReportMutationFailureAsync("Git commit failed", commit, transaction);
                    }

                    var committed = await GetBranchTipAsync();
                    if (!committed.Succeeded || ReadRevision(committed) == stagingBase)
                    {
                        return await InterruptAsync($"Git could not confirm the new commit. Review '{journal}'");
                    }

                    var tip = ReadRevision(committed);
                    var identity = await RunLoggedAsync(context.VaultPath,
                        ["rev-parse", $"{tip}^1", $"{tip}^{{tree}}"], cancellationToken);
                    if (!identity.Succeeded || !identity.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                            .SequenceEqual([stagingBase, ReadRevision(tree)]))
                    {
                        return await InterruptAsync($"The automatic commit did not match the prepared tree. Review '{journal}'");
                    }

                    transaction.Complete(transactionRecord, tip);
                    if (needsIntegration)
                    {
                        await log.TryWriteAsync($"Retained local edit times for integration of {tip} and {fetchedTip}.", CancellationToken.None);
                    }
                }
            }

            return null;
        }

        async Task<GitSynchronizationResult?> PreserveLocalSnapshotAsync(
            string baseline, bool hasStagedChanges, bool stagedOnlyGitlinks, string indexPath)
        {
            // A stash-shaped commit preserves the index as its second parent and the current tracked bytes
            // in its own tree. Creating one does not remove changes or touch the user's stash list.
            var snapshot = await RunLoggedAsync(context.VaultPath,
                ["stash", "create", "NoteManager pre-sync recovery snapshot"], cancellationToken, indexPath);
            if (!snapshot.Succeeded)
            {
                return await FailureAsync(context, "Git could not preserve local versions", snapshot, cancellationToken);
            }

            var revision = ReadRevision(snapshot);
            if (revision.Length == 0 && !hasStagedChanges)
            {
                return null;
            }

            if (revision.Length == 0 && stagedOnlyGitlinks)
            {
                // Git stash ignores a gitlink-only change. The child checks established
                // that the selected revisions already match their initialized checkouts.
                var (gitlinkRevision, failure) = await SnapshotStagedGitlinksAsync(baseline, indexPath);
                if (failure is not null)
                {
                    return failure;
                }

                revision = gitlinkRevision;
            }

            if (!GitConflictResolver.IsObjectId(revision))
            {
                return await InterruptAsync("Git did not return a recovery snapshot for the local changes");
            }

            var snapshotBase = await RunLoggedAsync(context.VaultPath, ["rev-parse", "--verify", $"{revision}^1"],
                cancellationToken);
            if (!snapshotBase.Succeeded || ReadRevision(snapshotBase) != baseline)
            {
                return await InterruptAsync("the current commit changed while local versions were being preserved");
            }

            var recoveryRef = $"refs/notemanager/recovery/{DateTimeOffset.UtcNow:yyyyMMddTHHmmssZ}-{Guid.NewGuid():N}";
            var pinned = await RunLoggedAsync(context.VaultPath, ["update-ref", recoveryRef, revision], cancellationToken);
            if (!pinned.Succeeded)
            {
                return await FailureAsync(context, "Git could not retain the local recovery snapshot", pinned,
                    cancellationToken);
            }

            await log.TryWriteAsync($"Git recovery snapshot {recoveryRef} ({revision}). The index is its second parent.",
                CancellationToken.None);
            return null;
        }

        async Task<(string Revision, GitSynchronizationResult? Failure)> SnapshotStagedGitlinksAsync(string baseline, string indexPath)
        {
            var indexTree = await RunLoggedAsync(context.VaultPath, ["write-tree"], cancellationToken, indexPath);
            if (!indexTree.Succeeded)
            {
                return (string.Empty, await FailureAsync(context, "Git could not preserve the staged gitlinks", indexTree, cancellationToken));
            }

            var tree = ReadRevision(indexTree);
            var index = await RunLoggedAsync(context.VaultPath,
                ["commit-tree", tree, "-p", baseline, "-m", "NoteManager staged submodule revisions"], cancellationToken);
            if (!index.Succeeded)
            {
                return (string.Empty, await FailureAsync(context, "Git could not preserve the staged gitlinks", index, cancellationToken));
            }

            var snapshot = await RunLoggedAsync(context.VaultPath,
                ["commit-tree", tree, "-p", baseline, "-p", ReadRevision(index), "-m", "NoteManager pre-sync recovery snapshot"],
                cancellationToken);
            return snapshot.Succeeded
                ? (ReadRevision(snapshot), null)
                : (string.Empty, await FailureAsync(context, "Git could not preserve the local gitlinks", snapshot, cancellationToken));
        }

        void CaptureEditTimes(IReadOnlyList<string> paths)
        {
            var observedAt = DateTimeOffset.UtcNow;
            foreach (var path in paths)
            {
                var fullPath = GetVaultPath(path);
                var file = new FileInfo(fullPath);
                if (!file.Exists)
                {
                    // Git and the filesystem do not expose the time of an uncommitted deletion.
                    localEditTimes[path] = observedAt;
                }
                else if (VaultFilePath.IsUnlinkedDescendant(context.VaultPath, fullPath))
                {
                    localEditTimes[path] = new DateTimeOffset(file.LastWriteTimeUtc);
                }
            }
        }

        string GetVaultPath(string gitPath) => Path.GetFullPath(gitPath.Replace('/', Path.DirectorySeparatorChar),
            Path.GetFullPath(context.VaultPath));

        async Task<GitSynchronizationResult?> PullSafelyAsync(string localRevision)
        {
            // An ordinary concurrent fetch can rewrite FETCH_HEAD and tracking refs. Own a unique ref for this pull.
            var fetchedRef = $"refs/notemanager/fetch/{Guid.NewGuid():N}";
            try
            {
                var fetch = await RunNetworkAsync(context.VaultPath,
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
                fetchedTip = upstreamRevision;
                if (resume is not null && resume.Upstream != upstreamRevision)
                {
                    return await InterruptAsync($"the upstream changed during an unfinished integration. Review '{journal}'");
                }

                var mergeBase = await RunLoggedAsync(context.VaultPath,
                    ["merge-base", "--all", localRevision, upstreamRevision], cancellationToken);
                if (!mergeBase.Succeeded)
                {
                    return await FailureAsync(context, "Git could not determine the shared history", mergeBase, cancellationToken);
                }

                var commonRevisions = mergeBase.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                var alreadyIntegrated = commonRevisions.Contains(upstreamRevision, StringComparer.Ordinal);
                needsIntegration = !alreadyIntegrated;
                var fastForward = commonRevisions.Contains(localRevision, StringComparer.Ordinal);
                context.ReportStatus("Checking incoming Git changes…");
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
                    var collisionFailure = await CheckIncomingPathsAsync(localRevision, upstreamRevision);
                    if (collisionFailure is not null)
                    {
                        return collisionFailure;
                    }
                }

                // The interrupted cycle already committed the captured working copy.
                // Re-staging could give a different revision its predecessor's timestamps.
                if (resume is null)
                {
                    var stagingFailure = await StageLocalChangesAsync(localRevision);
                    if (stagingFailure is not null)
                    {
                        return stagingFailure;
                    }
                }

                if (!alreadyIntegrated)
                {
                    var current = await GetBranchTipAsync();
                    if (!current.Succeeded)
                    {
                        return await FailureAsync(context, "Git could not determine the local merge tip", current,
                            cancellationToken);
                    }

                    var localTip = ReadRevision(current);
                    if (resume is not null && localTip != resume.Target)
                    {
                        return await InterruptAsync("the local tip changed during recovery");
                    }

                    var mergeFailure = await IntegrateAsync(
                        localTip, upstreamRevision, fastForward && localTip == localRevision);
                    if (mergeFailure is not null)
                    {
                        return mergeFailure;
                    }
                }

                if (context.RefreshDocumentsAsync is not null && !cancellationToken.IsCancellationRequested)
                {
                    context.ReportStatus("Refreshing notes after Git pull…");
                    if (!await context.TryRefreshDocumentsAsync(cancellationToken))
                    {
                        return await InterruptAsync("the disk changes were applied but the note list could not be refreshed");
                    }
                }

                return null;
            }
            finally
            {
                await RunLoggedAsync(context.VaultPath, ["update-ref", "-d", fetchedRef], CancellationToken.None);
            }
        }

        async Task<GitSynchronizationResult?> IntegrateAsync(string localTip, string upstreamTip, bool fastForward)
        {
            context.ReportStatus("Integrating remote Git changes…");
            var target = upstreamTip;
            IReadOnlyList<string> resolutions = [];
            if (!fastForward)
            {
                var resolver = new GitConflictResolver((arguments, token, indexPath) =>
                    RunLoggedAsync(context.VaultPath, arguments, token, indexPath));
                try
                {
                    var merge = await resolver.PrepareMergeAsync(
                        state.GitDirectory, localTip, upstreamTip, localEditTimes, cancellationToken);
                    target = merge.Revision;
                    resolutions = merge.Resolutions;
                }
                catch (GitManualConflictException exception)
                {
                    var prefix = $"refs/notemanager/conflicts/{localTip}-{upstreamTip}";
                    foreach (var (side, revision) in new[] { ("local", localTip), ("upstream", upstreamTip) })
                    {
                        var reference = $"{prefix}/{side}";
                        var pinned = await RunLoggedAsync(context.VaultPath, ["update-ref", reference, revision],
                            cancellationToken);
                        if (!pinned.Succeeded)
                        {
                            return await FailureAsync(context, $"{exception.Message} Git could not pin {side} revision {revision}",
                                pinned, cancellationToken);
                        }
                    }

                    return await InterruptAsync($"{exception.Message} Revisions are retained at '{prefix}'");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return await InterruptAsync(exception.Message.TrimEnd('.'));
                }
            }

            var failure = await WithCheckoutLockAsync(transaction => ApplyIntegrationAsync(transaction, localTip, target, resolutions));
            if (failure is not null)
            {
                return failure;
            }

            foreach (var resolution in resolutions)
            {
                await log.TryWriteAsync(resolution, CancellationToken.None);
            }

            if (resolutions.Count > 0)
            {
                context.ReportStatus($"Git resolved {resolutions.Count:N0} conflict(s). Previous versions remain in Git.");
            }

            return null;
        }

        async Task<GitSynchronizationResult?> ApplyIntegrationAsync(
            GitIndexTransaction transaction, string localTip, string target, IReadOnlyList<string> resolutions)
        {
            var indexPath = transaction.TemporaryIndexPath;
            var branchFailure = await CheckBranchAsync();
            if (branchFailure is not null)
            {
                return branchFailure;
            }

            var current = await GetBranchTipAsync();
            if (!current.Succeeded || ReadRevision(current) != localTip)
            {
                return await InterruptAsync("the current commit changed while the merge was being prepared");
            }

            var pending = await RunLoggedAsync(context.VaultPath,
                ["status", "--porcelain", "--untracked-files=no", "--ignore-submodules=dirty", "-z"], cancellationToken, indexPath);
            if (!pending.Succeeded)
            {
                return await FailureAsync(context, "Git could not verify the work tree before applying the merge", pending,
                    cancellationToken);
            }

            if (pending.StandardOutput.Length > 0)
            {
                return await InterruptAsync("tracked files changed while the merge was being prepared");
            }

            context.ReportStatus("Applying the Git fast-forward…");
            var beforeTree = await RunLoggedAsync(context.VaultPath, ["write-tree"], cancellationToken, indexPath);
            if (!beforeTree.Succeeded)
            {
                return await FailureAsync(context, "Git could not record the checkout tree", beforeTree, cancellationToken);
            }
            var transactionRecord = transaction.Begin(branchRef, localTip, target, fetchedTip,
                localEditTimes, integration: true, resolutions.ToArray(), ReadRevision(beforeTree));
            var integration = await RunLoggedAsync(context.VaultPath,
                ["merge", "--ff-only", "--no-overwrite-ignore", "--no-autostash", target], cancellationToken, indexPath);
            if (!integration.Succeeded)
            {
                return await ReportMutationFailureAsync("Git pull failed", integration, transaction);
            }

            var applied = await GetBranchTipAsync();
            if (!applied.Succeeded || ReadRevision(applied) != target)
            {
                return await InterruptAsync($"Git could not confirm the applied revision. Review '{journal}'");
            }

            var appliedTree = await RunLoggedAsync(context.VaultPath, ["write-tree"], cancellationToken, indexPath);
            var expectedTree = await RunLoggedAsync(context.VaultPath, ["rev-parse", $"{target}^{{tree}}"], cancellationToken);
            if (!appliedTree.Succeeded || !expectedTree.Succeeded || ReadRevision(appliedTree) != ReadRevision(expectedTree))
            {
                return await InterruptAsync($"The applied Git index does not match the integrated revision. Review '{journal}'");
            }

            transaction.Complete(transactionRecord, target);
            return null;
        }

        Task<GitSynchronizationResult> ReportMutationFailureAsync(string operation, GitCommandResult result, GitIndexTransaction transaction)
        {
            // Even a nonzero exit can follow a ref or worktree mutation.
            return FailureAsync(context, $"{operation} (recovery index: '{transaction.TemporaryIndexPath}', record: '{journal}')",
                result, cancellationToken);
        }

        async Task<GitSynchronizationResult?> WithCheckoutLockAsync(
            Func<GitIndexTransaction, Task<GitSynchronizationResult?>> operation)
        {
            try
            {
                using var transaction = new GitIndexTransaction(state.GitDirectory);
                return await operation(transaction);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return await InterruptAsync($"Git could not update the checked-out index in '{state.GitDirectory}': {exception.Message}");
            }
        }

        async Task<GitSynchronizationResult?> CheckIncomingPathsAsync(
            string localRevision, string upstreamRevision)
        {
            var incoming = await RunLoggedAsync(context.VaultPath,
                ["diff", "--name-only", "--no-renames", "--diff-filter=AMT", "-z", localRevision, upstreamRevision, "--"],
                cancellationToken);
            if (!incoming.Succeeded)
            {
                return await FailureAsync(context, "Git could not inspect incoming paths", incoming, cancellationToken);
            }

            var paths = SplitNullDelimited(incoming.StandardOutput).ToList();
            // Protect untracked replacements for staged removals before any staging or checkout.
            var stagedRemovals = await RunLoggedAsync(context.VaultPath,
                ["diff", "--cached", "--name-only", "--no-renames", "--diff-filter=D", "-z", localRevision, "--"],
                cancellationToken);
            if (!stagedRemovals.Succeeded)
            {
                return await FailureAsync(context, "Git could not inspect staged removals", stagedRemovals, cancellationToken);
            }

            paths.AddRange(SplitNullDelimited(stagedRemovals.StandardOutput));
            var ignoreCase = await RunLoggedAsync(context.VaultPath,
                ["config", "--type=bool", "--default=false", "--get", "core.ignoreCase"], cancellationToken);
            if (!ignoreCase.Succeeded)
            {
                return await FailureAsync(context, "Git could not determine work-tree path casing", ignoreCase, cancellationToken);
            }

            var comparison = ignoreCase.StandardOutput.Trim().Equals("true", StringComparison.Ordinal)
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal;

            var stageable = await RunLoggedAsync(context.VaultPath,
                ["ls-files", "--others", "--exclude-standard", "-z"], cancellationToken);
            if (!stageable.Succeeded)
            {
                return await FailureAsync(context, "Git could not inspect eligible local additions", stageable,
                    cancellationToken);
            }

            // Same-path additions can be committed and reconciled as add/add conflicts. Outside that
            // case, protect ignored paths, excluded paths, and file/directory collisions from checkout.
            var candidateAdds = SplitNullDelimited(stageable.StandardOutput).ToHashSet(StringComparer.Ordinal);
            var incomingPaths = paths.ToHashSet(StringComparer.Ordinal);
            var otherFiles = await RunLoggedAsync(context.VaultPath,
                ["ls-files", "--others", "-z"], cancellationToken);
            if (!otherFiles.Succeeded)
            {
                return await FailureAsync(context, "Git could not inspect untracked work-tree paths", otherFiles, cancellationToken);
            }

            var protectedPaths = SplitNullDelimited(otherFiles.StandardOutput).Where(path => !CanCommitAddition(path));
            var collision = FindCollision(protectedPaths, paths, comparison);
            return collision is null
                ? null
                : await InterruptAsync($"incoming changes would overwrite local untracked path '{collision}'");

            bool CanCommitAddition(string path)
            {
                if (!incomingPaths.Contains(path) || !candidateAdds.Contains(path) || ContainsDotPrefixedSegment(path))
                {
                    return false;
                }

                var fullPath = GetVaultPath(path);
                return File.Exists(fullPath) && VaultFilePath.IsUnlinkedDescendant(context.VaultPath, fullPath);
            }
        }

        async Task<(IReadOnlyList<string> Paths, GitSynchronizationResult? Failure)> CheckStagedPathsAsync(string baseline, string? indexPath = null)
        {
            var result = await RunLoggedAsync(
                context.VaultPath,
                ["diff", "--cached", "--no-renames", "--name-status", "-z", baseline, "--"],
                cancellationToken, indexPath);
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

            var (hasRegisteredSubmodule, submoduleFailure) = await CheckSubmodulesAsync(indexPath);
            if (submoduleFailure is not null)
            {
                return ([], submoduleFailure);
            }

            var dotPath = additions.FirstOrDefault(path => ContainsDotPrefixedSegment(path)
                && !(path == ".gitmodules" && hasRegisteredSubmodule));
            if (dotPath is not null)
            {
                return ([], await InterruptAsync($"untracked dot-prefixed path '{dotPath}' was staged"));
            }

            if (additions.Count == 0)
            {
                return (paths, null);
            }

            var ignored = await RunLoggedAsync(context.VaultPath,
                ["ls-files", "--cached", "--ignored", "--exclude-standard", "-z"], cancellationToken, indexPath);
            if (!ignored.Succeeded)
            {
                return ([], await FailureAsync(context, "Git could not inspect ignored staged paths", ignored, cancellationToken));
            }

            var ignoredPath = SplitNullDelimited(ignored.StandardOutput).FirstOrDefault(additions.Contains);
            return ignoredPath is null
                ? (paths, null)
                : ([], await InterruptAsync($"new ignored path '{ignoredPath}' was staged"));
        }

        async Task<(bool HasRegisteredSubmodule, GitSynchronizationResult? Failure)> CheckSubmodulesAsync(string? indexPath)
        {
            var listing = await RunLoggedAsync(context.VaultPath, ["ls-files", "--stage", "-z"], cancellationToken, indexPath);
            if (!listing.Succeeded)
            {
                return (false, await FailureAsync(context, "Git could not inspect nested repository entries", listing,
                    cancellationToken));
            }

            var entries = SplitNullDelimited(listing.StandardOutput);
            var gitlinks = ReadGitlinks(listing.StandardOutput);
            if (gitlinks.Length == 0)
            {
                return (false, null);
            }

            if (!entries.Any(entry => IndexedPath(entry) == ".gitmodules"))
            {
                return (false, await InterruptAsync($"'{gitlinks[0]}' is a nested Git repository without a submodule registration"));
            }

            var configuration = await RunLoggedAsync(context.VaultPath,
                ["config", "--blob", ":.gitmodules", "--null", "--get-regexp", "^submodule\\..*\\.(path|url)$"],
                cancellationToken, indexPath);
            if (!configuration.Succeeded && configuration.ExitCode != 1)
            {
                return (false, await FailureAsync(context, "Git could not read staged submodule registrations", configuration,
                    cancellationToken));
            }

            var pairs = SplitNullDelimited(configuration.StandardOutput).Select(entry => entry.Split('\n', 2))
                .Where(entry => entry.Length == 2 && !string.IsNullOrWhiteSpace(entry[1])).ToArray();
            var references = pairs.Where(entry => entry[0].EndsWith(".url", StringComparison.Ordinal))
                .Select(entry => entry[0][..^4]).ToHashSet(StringComparer.Ordinal);
            var registered = pairs.Where(entry => entry[0].EndsWith(".path", StringComparison.Ordinal)
                    && references.Contains(entry[0][..^5]))
                .Select(entry => entry[1]).ToHashSet(StringComparer.Ordinal);
            var missing = gitlinks.FirstOrDefault(path => !registered.Contains(path));
            return missing is null
                ? (true, null)
                : (false, await InterruptAsync($"'{missing}' is a nested Git repository without a submodule registration"));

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

    internal static bool IsTransientNetworkFailure(GitCommandResult result)
    {
        if (result.Succeeded || result.WasCancelled)
        {
            return false;
        }
        var error = result.StandardError;
        bool Contains(string value) => error.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Contains("authentication failed") || Contains("permission denied") || Contains("non-fast-forward")
            || Contains("rejected") || Contains("conflict") || Contains("host key verification failed"))
        {
            return false;
        }

        return result.TimedOut || Contains("could not resolve host") || Contains("connection reset")
            || Contains("connection timed out") || Contains("connection refused") || Contains("early EOF")
            || Contains("ssh_exchange_identification") || Contains("kex_exchange_identification")
            || Contains("returned error: 429") || Contains("returned error: 502") || Contains("returned error: 503");
    }

    private async Task<GitCommandResult> RunLoggedAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        string? indexPath = null)
    {
        GitCommandResult result;
        try
        {
            result = await runner.RunWithIndexAsync(repositoryPath, arguments, indexPath, cancellationToken);
        }
        catch (InvalidDataException exception)
        {
            result = new GitCommandResult(2, string.Empty, exception.Message, TimeSpan.Zero, false, false);
        }
        var command = string.Join(' ', arguments.Select(SanitizeArgument));
        var standardError = result.StandardError.Trim();
        var detail = result switch
        {
            { Succeeded: true } when arguments[0] == "add" && standardError.Length > 0
                => $"success with Git diagnostics: {standardError[..Math.Min(1000, standardError.Length)]}",
            { Succeeded: true } => "success",
            { TimedOut: true } => "timeout",
            { WasCancelled: true } => "cancelled",
            { ExitCode: 1 } when arguments[0] == "merge-tree" => "conflicts found",
            _ => result.DescribeFailure()
        };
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

    private static string[] ReadGitlinks(string entryListing)
        => SplitNullDelimited(entryListing).Where(entry => entry.StartsWith("160000 ", StringComparison.Ordinal))
            .Select(IndexedPath).ToArray();

    private static string IndexedPath(string entry) => entry[(entry.IndexOf('\t') + 1)..];

    private static string LiteralPathspec(string path) => $":(top,literal){path}";

    private static string ReadRevision(GitCommandResult result)
        => result.StandardOutput.TrimEnd('\r', '\n');

    private static string? FindCollision(
        IEnumerable<string> localPaths,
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
