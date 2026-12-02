using System.Diagnostics;
using System.Text.Json;
using NoteManager.Plugins;
using Xunit;

namespace NoteManager.Plugin.GitIntegration.Tests;

[Trait("Category", "Integration")]
public sealed class GitSynchronizationServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SynchronizeAsync_PushesOnlyToTheConfiguredUpstream(bool differentBranchName)
    {
        if (!GitIsAvailable())
        {
            return;
        }

        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var alternate = Path.Combine(repository.Root, "alternate.git");
        RunGit(repository.Root, "init", "--bare", alternate);
        RunGit(repository.WorkingCopy, "remote", "add", "alternate", alternate);
        if (differentBranchName)
        {
            RunGit(repository.WorkingCopy, "branch", "--move", "different-local-branch");
            RunGit(repository.WorkingCopy, "tag", "different-local-branch");
            RunGit(repository.WorkingCopy, "config", "push.default", "simple");
        }
        else
        {
            RunGit(repository.WorkingCopy, "config", "remote.pushDefault", "alternate");
            RunGit(repository.WorkingCopy, "config", "push.default", "current");
        }

        File.WriteAllText(Path.Combine(repository.WorkingCopy, "note.md"), "edited note");
        var configuration = Path.Combine(repository.WorkingCopy, ".note", "plugins", "git-integration");
        var service = new GitSynchronizationService(
            new GitProcessRunner("git", TimeSpan.FromSeconds(30)),
            new GitSynchronizationLog(configuration));
        var context = new PluginHostContext(repository.WorkingCopy, configuration,
            _ => Task.FromResult(true), _ => { });

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(RunGit(repository.WorkingCopy, "rev-parse", "HEAD"), RunGit(repository.BareRemote, "rev-parse", "HEAD"));
        Assert.Empty(RunGit(alternate, "for-each-ref", "refs/heads"));
        repository.CloneForVerification();
        Assert.Equal("edited note", File.ReadAllText(Path.Combine(repository.VerificationCopy, "note.md")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SynchronizeAsync_StopsWhenCheckoutChangesTheBranch(bool switchBeforeStaging)
    {
        if (!GitIsAvailable())
        {
            return;
        }

        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var workingCopy = repository.WorkingCopy;
        var notePath = Path.Combine(workingCopy, "note.md");
        var originalBranch = RunGit(workingCopy, "symbolic-ref", "HEAD");
        var originalTip = RunGit(workingCopy, "rev-parse", "HEAD");
        RunGit(workingCopy, "branch", "draft-branch");
        File.WriteAllText(notePath, "note for the configured upstream");
        var configuration = Path.Combine(workingCopy, ".note", "plugins", "git-integration");
        var service = new GitSynchronizationService(
            new GitProcessRunner("git", TimeSpan.FromSeconds(30)),
            new GitSynchronizationLog(configuration));
        var switchAt = switchBeforeStaging ? "Staging local Git changes" : "Pushing Git changes";
        var draftTip = originalTip;
        var switches = 0;
        var indicators = new List<PluginIndicatorStatus>();
        var context = new PluginHostContext(
            workingCopy, configuration, _ => Task.FromResult(true), status =>
            {
                if (!status.StartsWith(switchAt, StringComparison.Ordinal))
                {
                    return;
                }

                switches++;
                RunGit(workingCopy, "switch", "draft-branch");
                if (!switchBeforeStaging)
                {
                    File.WriteAllText(notePath, "draft commit for the other branch");
                    RunGit(workingCopy, "add", "note.md");
                    RunGit(workingCopy, "commit", "-m", "Unpublished draft");
                    draftTip = RunGit(workingCopy, "rev-parse", "HEAD");
                }

                File.WriteAllText(notePath, "draft staged content");
                RunGit(workingCopy, "add", "note.md");
                File.WriteAllText(notePath, "draft unstaged content");
            }, indicators.Add);

        var result = await service.SynchronizeAsync(context);

        Assert.Equal(1, switches);
        Assert.False(result.Succeeded);
        Assert.Contains("checked-out branch changed", result.Message, StringComparison.Ordinal);
        Assert.Equal("GIT error", indicators.Last().Text);
        Assert.Equal(originalTip, RunGit(repository.BareRemote, "rev-parse", originalBranch));
        Assert.Equal("draft-branch", RunGit(workingCopy, "branch", "--show-current"));
        Assert.Equal(draftTip, RunGit(workingCopy, "rev-parse", "HEAD"));
        Assert.Equal("draft staged content", RunGit(workingCopy, "show", ":note.md"));
        Assert.Equal("draft unstaged content", File.ReadAllText(notePath));
        Assert.Equal(
            switchBeforeStaging ? "initial note" : "note for the configured upstream",
            RunGit(workingCopy, "show", $"{originalBranch}:note.md"));
    }

    [Fact]
    public async Task SynchronizeAsync_PushesThePinnedCommitWhenTheCurrentBranchAdvances()
    {
        if (!GitIsAvailable())
        {
            return;
        }

        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var workingCopy = repository.WorkingCopy;
        var notePath = Path.Combine(workingCopy, "note.md");
        var branchRef = RunGit(workingCopy, "symbolic-ref", "HEAD");
        File.WriteAllText(notePath, "note included in this sync cycle");
        var configuration = Path.Combine(workingCopy, ".note", "plugins", "git-integration");
        var service = new GitSynchronizationService(
            new GitProcessRunner("git", TimeSpan.FromSeconds(30)),
            new GitSynchronizationLog(configuration));
        string? intendedCommit = null;
        var context = new PluginHostContext(
            workingCopy, configuration, _ => Task.FromResult(true), status =>
            {
                if (!status.StartsWith("Pushing Git changes", StringComparison.Ordinal))
                {
                    return;
                }

                intendedCommit = RunGit(workingCopy, "rev-parse", "HEAD");
                File.WriteAllText(notePath, "external edit after the cycle selected its commit");
                RunGit(workingCopy, "add", "note.md");
                RunGit(workingCopy, "commit", "-m", "New external commit");
            });

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(intendedCommit);
        Assert.Equal(intendedCommit, RunGit(repository.BareRemote, "rev-parse", branchRef));
        Assert.NotEqual(intendedCommit, RunGit(workingCopy, "rev-parse", branchRef));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_StopsWaitingForPipesHeldByAnExitedProcessChild(bool cancel)
    {
        if (!GitIsAvailable())
        {
            return;
        }

        using var repository = new DisposableGitRepository();
        using var cancellation = new CancellationTokenSource();
        var deadline = TimeSpan.FromSeconds(2);
        var runner = new GitProcessRunner("git", cancel ? TimeSpan.FromSeconds(15) : deadline);
        if (cancel)
        {
            cancellation.CancelAfter(deadline);
        }

        var result = await runner.RunAsync(
            repository.Root,
            ["-c", "alias.audit-pipe=!sleep 8 &", "audit-pipe"],
            cancellation.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.Succeeded);
        Assert.Equal(cancel, result.WasCancelled);
        Assert.Equal(!cancel, result.TimedOut);
        Assert.True(result.Duration < TimeSpan.FromSeconds(7), $"Process ran for {result.Duration}.");
    }

    [Fact]
    public async Task SynchronizeAsync_SkipsWhenAnotherProcessOwnsTheVaultLock()
    {
        var root = Directory.CreateDirectory(Path.Combine(
            Path.GetTempPath(),
            $"NoteManager.GitLock.{Guid.NewGuid():N}"));
        var configurationDirectory = Directory.CreateDirectory(Path.Combine(
            root.FullName,
            ".note",
            "plugins",
            "git-integration")).FullName;

        try
        {
            await using var competingLock = new FileStream(
                Path.Combine(configurationDirectory, "synchronization.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
            var service = new GitSynchronizationService(
                new GitProcessRunner("git", TimeSpan.FromSeconds(30)),
                new GitSynchronizationLog(configurationDirectory));
            var indicatorUpdates = new List<PluginIndicatorStatus>();
            var context = new PluginHostContext(
                root.FullName,
                configurationDirectory,
                _ => Task.FromResult(true),
                _ => { },
                indicatorUpdates.Add);

            var result = await service.SynchronizeAsync(context);

            Assert.True(result.Skipped);
            Assert.Contains("Another NoteManager", result.Message);
            Assert.Equal("GIT error", Assert.Single(indicatorUpdates).Text);
        }
        finally
        {
            Directory.Delete(root.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task SynchronizeAsync_ExcludesNewDotPathsButUpdatesTrackedDotPaths()
    {
        if (!GitIsAvailable())
        {
            return;
        }

        using var repository = new DisposableGitRepository();
        repository.Initialize();
        File.WriteAllText(Path.Combine(repository.WorkingCopy, "note.md"), "updated note");
        Directory.CreateDirectory(Path.Combine(repository.WorkingCopy, "attachments"));
        File.WriteAllText(
            Path.Combine(repository.WorkingCopy, "attachments", "diagram.txt"),
            "diagram");
        Directory.CreateDirectory(Path.Combine(repository.WorkingCopy, ".note", "plugins"));
        File.WriteAllText(
            Path.Combine(repository.WorkingCopy, ".note", "plugins", "activated.json"),
            "local configuration");
        File.WriteAllText(
            Path.Combine(repository.WorkingCopy, ".obsidian", "workspace.json"),
            "updated tracked workspace");
        File.WriteAllText(
            Path.Combine(repository.WorkingCopy, ".obsidian", "new-local.json"),
            "new untracked workspace file");
        File.WriteAllText(
            Path.Combine(repository.WorkingCopy, ".env"),
            "TRACKED=updated");
        File.Delete(Path.Combine(repository.WorkingCopy, ".obsolete"));
        File.WriteAllText(
            Path.Combine(repository.WorkingCopy, ".new-hidden"),
            "new root dot file");
        Directory.CreateDirectory(Path.Combine(repository.WorkingCopy, "docs"));
        File.WriteAllText(
            Path.Combine(repository.WorkingCopy, "docs", ".draft.md"),
            "new nested dot file");

        var statusUpdates = new List<string>();
        var indicatorUpdates = new List<PluginIndicatorStatus>();
        var configurationDirectory = Path.Combine(
            repository.WorkingCopy,
            ".note",
            "plugins",
            "git-integration");
        var service = new GitSynchronizationService(
            new GitProcessRunner("git", TimeSpan.FromSeconds(30)),
            new GitSynchronizationLog(configurationDirectory));
        var context = new PluginHostContext(
            repository.WorkingCopy,
            configurationDirectory,
            _ => Task.FromResult(true),
            statusUpdates.Add,
            indicatorUpdates.Add);

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Contains(statusUpdates, status =>
            status.Contains("complete", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(
            ["GIT pulling", "GIT pushing", "GIT synced"],
            indicatorUpdates.Select(update => update.Text));

        repository.CloneForVerification();
        Assert.Equal(
            "updated note",
            File.ReadAllText(Path.Combine(repository.VerificationCopy, "note.md")));
        Assert.True(File.Exists(Path.Combine(
            repository.VerificationCopy,
            "attachments",
            "diagram.txt")));
        Assert.False(Directory.Exists(Path.Combine(repository.VerificationCopy, ".note")));
        Assert.Equal(
            "updated tracked workspace",
            File.ReadAllText(Path.Combine(
                repository.VerificationCopy,
                ".obsidian",
                "workspace.json")));
        Assert.False(File.Exists(Path.Combine(
            repository.VerificationCopy,
            ".obsidian",
            "new-local.json")));
        Assert.Equal(
            "TRACKED=updated",
            File.ReadAllText(Path.Combine(repository.VerificationCopy, ".env")));
        Assert.False(File.Exists(Path.Combine(
            repository.VerificationCopy,
            ".obsolete")));
        Assert.False(File.Exists(Path.Combine(
            repository.VerificationCopy,
            ".new-hidden")));
        Assert.False(File.Exists(Path.Combine(
            repository.VerificationCopy,
            "docs",
            ".draft.md")));
    }

    [Theory]
    [InlineData("delete", true)]
    [InlineData("rename-to-visible", true)]
    [InlineData("add", false)]
    [InlineData("rename-to-hidden", false)]
    public async Task SynchronizeAsync_ClassifiesPreStagedDotPathsAgainstTheCommittedTree(
        string change, bool allowed)
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var workingCopy = repository.WorkingCopy;
        var before = RunGit(workingCopy, "rev-parse", "HEAD");
        switch (change)
        {
            case "delete":
                RunGit(workingCopy, "rm", ".obsidian/workspace.json");
                break;
            case "rename-to-visible":
                RunGit(workingCopy, "mv", ".obsidian/workspace.json", "workspace.json");
                break;
            case "add":
                var hiddenAddition = Path.Combine(workingCopy, ".obsidian", "new.json");
                File.WriteAllText(hiddenAddition, "staged revision");
                RunGit(workingCopy, "add", ".obsidian/new.json");
                File.WriteAllText(hiddenAddition, "unstaged revision");
                break;
            case "rename-to-hidden":
                RunGit(workingCopy, "mv", "note.md", ".obsidian/note.md");
                break;
        }

        var beforeIndex = RunGit(workingCopy, "write-tree");
        var config = Path.Combine(workingCopy, ".note", "plugins", "git-integration");
        var service = new GitSynchronizationService(new GitProcessRunner("git", TimeSpan.FromSeconds(30)),
            new GitSynchronizationLog(config));
        var context = new PluginHostContext(workingCopy, config, _ => Task.FromResult(true), _ => { });

        var result = await service.SynchronizeAsync(context);

        var remoteHead = RunGit(repository.BareRemote, "rev-parse", "HEAD");
        if (allowed)
        {
            Assert.True(result.Succeeded, result.Message);
            Assert.NotEqual(before, remoteHead);
            Assert.DoesNotContain(".obsidian/workspace.json",
                RunGit(repository.BareRemote, "ls-tree", "-r", "--name-only", "HEAD"));
        }
        else
        {
            Assert.False(result.Succeeded);
            Assert.Contains("untracked dot-prefixed path", result.Message);
            Assert.Equal(before, remoteHead);
            Assert.Equal(beforeIndex, RunGit(workingCopy, "write-tree"));
        }
    }

    [Fact]
    public async Task SynchronizeAsync_UpdatesTrackedFilesThatNowMatchAnIgnoreRule()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var workingCopy = repository.WorkingCopy;
        File.AppendAllText(Path.Combine(workingCopy, ".git", "info", "exclude"), "\nnote.md\n");
        File.WriteAllText(Path.Combine(workingCopy, "note.md"), "updated tracked note");
        RunGit(workingCopy, "add", "-u", "--", "note.md");

        var (service, context) = CreateSynchronization(workingCopy);
        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("updated tracked note", RunGit(repository.BareRemote, "show", "HEAD:note.md"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SynchronizeAsync_RefusesPreStagedIgnoredFilesBeforeIntegrating(bool ignoreBeforeStaging)
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var workingCopy = repository.WorkingCopy;
        const string relativePath = "private draft.tmp";
        var localPath = Path.Combine(workingCopy, relativePath);
        var excludes = Path.Combine(workingCopy, ".git", "info", "exclude");
        if (ignoreBeforeStaging)
        {
            File.AppendAllText(excludes, $"\n/{relativePath}\n");
        }

        File.WriteAllText(localPath, "staged private revision");
        RunGit(workingCopy, "add", "-f", "--", relativePath);
        if (!ignoreBeforeStaging)
        {
            File.AppendAllText(excludes, $"\n/{relativePath}\n");
        }

        File.WriteAllText(localPath, "unstaged private revision");
        var localTip = RunGit(workingCopy, "rev-parse", "HEAD");
        var indexBeforeSync = RunGit(workingCopy, "write-tree");
        var remoteTip = AddUpstreamFile(repository, "incoming.md");
        var (service, context) = CreateSynchronization(workingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.False(result.Succeeded);
        Assert.Contains($"ignored path '{relativePath}'", result.Message);
        Assert.Equal(localTip, RunGit(workingCopy, "rev-parse", "HEAD"));
        Assert.Equal(indexBeforeSync, RunGit(workingCopy, "write-tree"));
        Assert.Equal("unstaged private revision", File.ReadAllText(localPath));
        Assert.Equal(remoteTip, RunGit(repository.BareRemote, "rev-parse", "HEAD"));
        Assert.DoesNotContain(relativePath, RunGit(repository.BareRemote, "ls-tree", "-r", "--name-only", "HEAD"));
        Assert.False(File.Exists(Path.Combine(workingCopy, "incoming.md")));
    }

    [Theory]
    [InlineData("scratch.md", "scratch.md", false)]
    [InlineData("scratch-dir/local.md", "scratch-dir", false)]
    [InlineData("scratch-dir", "scratch-dir/incoming.md", false)]
    [InlineData("moja notatka żółć.md", "moja notatka żółć.md", true)]
    public async Task SynchronizeAsync_PreservesAnIgnoredPathThatCollidesWithTheUpstream(
        string localRelativePath, string upstreamRelativePath, bool divergent)
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var workingCopy = repository.WorkingCopy;
        if (divergent)
        {
            File.WriteAllText(Path.Combine(workingCopy, "local-only.md"), "local commit");
            RunGit(workingCopy, "add", "local-only.md");
            RunGit(workingCopy, "commit", "-m", "Divergent local commit");
        }

        var localPath = Path.Combine(workingCopy, localRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        File.WriteAllText(localPath, "ignored local contents");
        File.AppendAllText(Path.Combine(workingCopy, ".git", "info", "exclude"), $"\n/{localRelativePath}\n");
        var localTip = RunGit(workingCopy, "rev-parse", "HEAD");
        var remoteTip = AddUpstreamFile(repository, upstreamRelativePath);
        var (service, context) = CreateSynchronization(workingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.False(result.Succeeded);
        Assert.Contains($"overwrite local untracked path '{localRelativePath}'", result.Message);
        Assert.Equal("ignored local contents", File.ReadAllText(localPath));
        Assert.Equal(localTip, RunGit(workingCopy, "rev-parse", "HEAD"));
        Assert.Equal(remoteTip, RunGit(repository.BareRemote, "rev-parse", "HEAD"));
        Assert.Empty(RunGit(workingCopy, "stash", "list"));
        Assert.Empty(RunGit(workingCopy, "for-each-ref", "refs/notemanager/fetch"));
    }

    [Fact]
    public async Task SynchronizeAsync_PreservesAnIgnoredReplacementForAStagedRemoval()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var workingCopy = repository.WorkingCopy;
        const string relativePath = "note.md";
        var localPath = Path.Combine(workingCopy, relativePath);
        RunGit(workingCopy, "rm", "--cached", "--", relativePath);
        File.AppendAllText(Path.Combine(workingCopy, ".git", "info", "exclude"), $"\n/{relativePath}\n");
        File.WriteAllText(localPath, "local-only replacement");
        var localTip = RunGit(workingCopy, "rev-parse", "HEAD");
        var indexBeforeSync = RunGit(workingCopy, "write-tree");
        var remoteTip = AddUpstreamFile(repository, "unrelated.md");
        var (service, context) = CreateSynchronization(workingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.False(result.Succeeded);
        Assert.Contains($"overwrite local untracked path '{relativePath}'", result.Message);
        Assert.Equal("local-only replacement", File.ReadAllText(localPath));
        Assert.Equal(indexBeforeSync, RunGit(workingCopy, "write-tree"));
        Assert.Equal(localTip, RunGit(workingCopy, "rev-parse", "HEAD"));
        Assert.Equal(remoteTip, RunGit(repository.BareRemote, "rev-parse", "HEAD"));
        Assert.Equal("initial note", RunGit(repository.BareRemote, "show", "HEAD:note.md"));
    }

    [Fact]
    public async Task SynchronizeAsync_PreservesAnIgnoredFileAtAnIntermediateRebasePath()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var workingCopy = repository.WorkingCopy;
        const string relativePath = "previous.md";
        var path = Path.Combine(workingCopy, relativePath);
        File.WriteAllText(path, "old version that would reappear during rebase");
        RunGit(workingCopy, "add", relativePath);
        RunGit(workingCopy, "commit", "-m", "Add temporary tracked file");
        RunGit(workingCopy, "rm", relativePath);
        RunGit(workingCopy, "commit", "-m", "Remove temporary tracked file");
        File.AppendAllText(Path.Combine(workingCopy, ".git", "info", "exclude"), $"\n/{relativePath}\n");
        File.WriteAllText(path, "new ignored local bytes");
        var localTip = RunGit(workingCopy, "rev-parse", "HEAD");
        AddUpstreamFile(repository, "far-away.md");
        var (service, context) = CreateSynchronization(workingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.False(result.Succeeded);
        Assert.Contains($"overwrite local untracked path '{relativePath}'", result.Message);
        Assert.Equal("new ignored local bytes", File.ReadAllText(path));
        Assert.Equal(localTip, RunGit(workingCopy, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Plugin_PresentsPendingStateAndRetainsAMissingExecutableDiagnostic()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var workingCopy = repository.WorkingCopy;
        var configuration = Path.Combine(workingCopy, ".note", "plugins", "git-integration");
        Directory.CreateDirectory(configuration);
        var missingExecutable = Path.Combine(repository.Root, "git-missing.exe");
        File.WriteAllText(Path.Combine(configuration, "settings.json"), JsonSerializer.Serialize(
            new GitSynchronizationOptions { GitExecutablePath = missingExecutable }));
        var indicators = new List<string>();
        var (service, context) = CreateSynchronization(workingCopy, missingExecutable);
        context = context with { ReportIndicatorStatus = status => indicators.Add(status.Text) };
        await using var plugin = new GitIntegrationPlugin();

        await plugin.StartAsync(context);

        Assert.Equal(["GIT pending"], indicators);
        var result = await service.SynchronizeAsync(context);
        Assert.True(result.Skipped);
        Assert.Contains("could not start the Git executable", result.Message);
        Assert.Contains("git-missing.exe", result.Message);
        Assert.Equal(["GIT pending", "GIT error"], indicators);
        var log = Assert.Single(Directory.GetFiles(Path.Combine(configuration, "logs")));
        Assert.Contains(result.Message, File.ReadAllText(log));
    }

    [Fact]
    public async Task InspectAsync_DistinguishesANonRepositoryFromAnInterruptedCheck()
    {
        using var repository = new DisposableGitRepository();
        var inspector = new GitRepositoryInspector(new GitProcessRunner("git", TimeSpan.FromSeconds(30)));

        var result = await inspector.InspectAsync(repository.Root);

        Assert.False(result.CanSynchronize);
        Assert.Equal("The selected folder is not a Git work tree.", result.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => inspector.InspectAsync(repository.Root, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task SynchronizeAsync_CompletesWhenItsLogDirectoryIsUnavailable()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        File.WriteAllText(Path.Combine(repository.WorkingCopy, "note.md"), "update despite blocked log");
        var config = Directory.CreateDirectory(Path.Combine(repository.WorkingCopy, ".note", "git-test")).FullName;
        File.WriteAllText(Path.Combine(config, "logs"), "log directory is unavailable");
        var context = new PluginHostContext(repository.WorkingCopy, config, _ => Task.FromResult(true), _ => { });
        var service = new GitSynchronizationService(
            new GitProcessRunner("git", TimeSpan.FromSeconds(30)), new GitSynchronizationLog(config));

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        repository.CloneForVerification();
        Assert.Equal("update despite blocked log", File.ReadAllText(Path.Combine(repository.VerificationCopy, "note.md")));
    }

    [Fact]
    public async Task Scheduler_RetriesAfterARecoverableCycleFailure()
    {
        using var repository = new DisposableGitRepository();
        var config = Directory.CreateDirectory(Path.Combine(repository.WorkingCopy, ".note", "git-test")).FullName;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var statuses = new List<string>();
        var context = new PluginHostContext(repository.WorkingCopy, config, _ => Task.FromResult(true), statuses.Add);
        var cycles = 0;

        await GitIntegrationPlugin.RunCyclesAsync(context, TimeSpan.Zero, _ =>
        {
            if (++cycles == 1)
            {
                throw new IOException("Temporary failure");
            }

            cancellation.Cancel();
            return Task.CompletedTask;
        }, new GitSynchronizationLog(config), cancellation.Token);

        Assert.Equal(2, cycles);
        Assert.Contains("Temporary failure", Assert.Single(statuses));
    }

    [Fact]
    public async Task SynchronizeAsync_RefreshesDocumentsAfterPullBeforeAPushFailure()
    {
        if (!GitIsAvailable())
        {
            return;
        }

        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        File.WriteAllText(
            Path.Combine(repository.RemoteWorkingCopy, "remote-added.md"),
            "remote addition visible after pull");
        RunGit(repository.RemoteWorkingCopy, "add", "remote-added.md");
        RunGit(repository.RemoteWorkingCopy, "commit", "-m", "Remote addition");
        RunGit(repository.RemoteWorkingCopy, "push");

        var refreshCalls = 0;
        var configurationDirectory = Path.Combine(
            repository.WorkingCopy,
            ".note",
            "plugins",
            "git-integration");
        var service = new GitSynchronizationService(
            new GitProcessRunner("git", TimeSpan.FromSeconds(30)),
            new GitSynchronizationLog(configurationDirectory));
        var context = new PluginHostContext(
            repository.WorkingCopy,
            configurationDirectory,
            _ => Task.FromResult(true),
            _ => { },
            RefreshDocumentsAsync: _ =>
            {
                refreshCalls++;
                // Advance the remote during reconciliation to prove refresh happens before the eventual push.
                File.WriteAllText(
                    Path.Combine(repository.RemoteWorkingCopy, "push-race.md"),
                    "remote change after pull");
                RunGit(repository.RemoteWorkingCopy, "add", "push-race.md");
                RunGit(repository.RemoteWorkingCopy, "commit", "-m", "Push race");
                RunGit(repository.RemoteWorkingCopy, "push");
                return Task.CompletedTask;
            });

        var result = await service.SynchronizeAsync(context);

        Assert.False(result.Succeeded);
        Assert.Contains("Git push failed", result.Message);
        Assert.Equal(1, refreshCalls);
        Assert.True(File.Exists(Path.Combine(repository.WorkingCopy, "remote-added.md")));
    }

    [Fact]
    public async Task SynchronizeAsync_RefreshesWorkingTreeBeforeReportingARebaseConflict()
    {
        if (!GitIsAvailable())
        {
            return;
        }

        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var localNote = Path.Combine(repository.WorkingCopy, "note.md");
        File.WriteAllText(localNote, "local changes");
        RunGit(repository.WorkingCopy, "commit", "-am", "Local change");

        File.WriteAllText(Path.Combine(repository.RemoteWorkingCopy, "note.md"), "remote changes");
        File.WriteAllText(Path.Combine(repository.RemoteWorkingCopy, "new.md"), "new note");
        RunGit(repository.RemoteWorkingCopy, "add", "note.md", "new.md");
        RunGit(repository.RemoteWorkingCopy, "commit", "-m", "Conflicting remote change");
        RunGit(repository.RemoteWorkingCopy, "push");

        var configuration = Path.Combine(repository.WorkingCopy, ".note", "plugins", "git-integration");
        var service = new GitSynchronizationService(
            new GitProcessRunner("git", TimeSpan.FromSeconds(30)),
            new GitSynchronizationLog(configuration));
        var statuses = new List<string>();
        var seenChanges = 0;
        var context = new PluginHostContext(repository.WorkingCopy, configuration,
            _ => Task.FromResult(true), statuses.Add,
            RefreshDocumentsAsync: _ =>
            {
                Assert.True(File.Exists(Path.Combine(repository.WorkingCopy, "new.md")));
                Assert.Contains("<<<<<<<", File.ReadAllText(localNote));
                seenChanges++;
                return Task.CompletedTask;
            });

        var result = await service.SynchronizeAsync(context);

        Assert.False(result.Succeeded);
        Assert.Equal(1, seenChanges);
        Assert.StartsWith("Git pull failed", result.Message);
        Assert.Equal(result.Message, statuses[^1]);
    }

    [Fact]
    public async Task InspectAsync_RejectsARepositoryWithoutAnUpstream()
    {
        if (!GitIsAvailable())
        {
            return;
        }

        using var repository = new DisposableGitRepository();
        RunGit(repository.Root, "init", repository.WorkingCopy);
        RunGit(repository.WorkingCopy, "config", "user.name", "NoteManager Tests");
        RunGit(repository.WorkingCopy, "config", "user.email", "tests@example.invalid");
        File.WriteAllText(Path.Combine(repository.WorkingCopy, "note.md"), "note");
        RunGit(repository.WorkingCopy, "add", "note.md");
        RunGit(repository.WorkingCopy, "commit", "-m", "Initial");
        var inspector = new GitRepositoryInspector(
            new GitProcessRunner("git", TimeSpan.FromSeconds(30)));

        var state = await inspector.InspectAsync(repository.WorkingCopy);

        Assert.False(state.CanSynchronize);
        Assert.Contains("upstream", state.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static bool GitIsAvailable()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git", "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            process?.WaitForExit(5000);
            return process?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static (GitSynchronizationService Service, PluginHostContext Context) CreateSynchronization(
        string workingCopy, string executable = "git")
    {
        var configuration = Path.Combine(workingCopy, ".note", "plugins", "git-integration");
        var service = new GitSynchronizationService(
            new GitProcessRunner(executable, TimeSpan.FromSeconds(30)), new GitSynchronizationLog(configuration));
        return (service, new PluginHostContext(workingCopy, configuration, _ => Task.FromResult(true), _ => { }));
    }

    private static string AddUpstreamFile(DisposableGitRepository repository, string relativePath)
    {
        var path = Path.Combine(repository.RemoteWorkingCopy, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "new upstream contents");
        RunGit(repository.RemoteWorkingCopy, "add", "--", relativePath);
        RunGit(repository.RemoteWorkingCopy, "commit", "-m", "Upstream addition");
        RunGit(repository.RemoteWorkingCopy, "push");
        return RunGit(repository.RemoteWorkingCopy, "rev-parse", "HEAD");
    }

    private static string RunGit(string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException("Could not start Git.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(
            process.ExitCode == 0,
            $"git {string.Join(' ', arguments)} failed: {output} {error}");
        return output.Trim();
    }

    private sealed class DisposableGitRepository : IDisposable
    {
        public DisposableGitRepository()
        {
            Root = Directory.CreateDirectory(Path.Combine(
                Path.GetTempPath(),
                $"NoteManager.GitIntegration.{Guid.NewGuid():N}")).FullName;
            BareRemote = Path.Combine(Root, "remote.git");
            WorkingCopy = Path.Combine(Root, "working");
            VerificationCopy = Path.Combine(Root, "verification");
        }

        public string Root { get; }

        public string BareRemote { get; }

        public string WorkingCopy { get; }

        public string VerificationCopy { get; }

        public string RemoteWorkingCopy => Path.Combine(Root, "remote-working");

        public void Initialize()
        {
            RunGit(Root, "init", "--bare", BareRemote);
            RunGit(Root, "clone", BareRemote, WorkingCopy);
            RunGit(WorkingCopy, "config", "user.name", "NoteManager Tests");
            RunGit(WorkingCopy, "config", "user.email", "tests@example.invalid");
            File.WriteAllText(Path.Combine(WorkingCopy, "note.md"), "initial note");
            Directory.CreateDirectory(Path.Combine(WorkingCopy, ".obsidian"));
            File.WriteAllText(
                Path.Combine(WorkingCopy, ".obsidian", "workspace.json"),
                "initial tracked workspace");
            File.WriteAllText(
                Path.Combine(WorkingCopy, ".env"),
                "TRACKED=initial");
            File.WriteAllText(
                Path.Combine(WorkingCopy, ".obsolete"),
                "tracked file to delete");
            RunGit(
                WorkingCopy,
                "add",
                "note.md",
                ".obsidian/workspace.json",
                ".env",
                ".obsolete");
            RunGit(WorkingCopy, "commit", "-m", "Initial");
            RunGit(WorkingCopy, "push", "--set-upstream", "origin", "HEAD");
        }

        public void CloneForVerification()
            => RunGit(Root, "clone", BareRemote, VerificationCopy);

        public void CloneForRemoteChanges()
        {
            // A second clone models a remote NoteManager instance making changes during synchronization.
            RunGit(Root, "clone", BareRemote, RemoteWorkingCopy);
            RunGit(RemoteWorkingCopy, "config", "user.name", "Remote NoteManager Tests");
            RunGit(RemoteWorkingCopy, "config", "user.email", "remote-tests@example.invalid");
        }

        public void Dispose()
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (Directory.Exists(Root))
                    {
                        ClearReadOnlyAttributes(Root);
                        Directory.Delete(Root, recursive: true);
                    }

                    return;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(100);
                }
                catch (UnauthorizedAccessException) when (attempt < 4)
                {
                    Thread.Sleep(100);
                }
            }
        }

        private static void ClearReadOnlyAttributes(string root)
        {
            foreach (var path in Directory.EnumerateFiles(
                         root,
                         "*",
                         SearchOption.AllDirectories))
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }

            foreach (var path in Directory
                         .EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(path => path.Length))
            {
                File.SetAttributes(path, FileAttributes.Directory);
            }
        }
    }
}
