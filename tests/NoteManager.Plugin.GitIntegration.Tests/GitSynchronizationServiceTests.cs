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
    public async Task SynchronizeAsync_PreservesAnIgnoredFileAtAPathOnlyInIntermediateHistory()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var workingCopy = repository.WorkingCopy;
        const string relativePath = "previous.md";
        var path = Path.Combine(workingCopy, relativePath);
        File.WriteAllText(path, "old committed version");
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

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("new ignored local bytes", File.ReadAllText(path));
        Assert.Empty(RunGit(repository.BareRemote, "ls-tree", "HEAD", "--", relativePath));
        RunGit(repository.BareRemote, "merge-base", "--is-ancestor", localTip, "HEAD");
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
    public async Task SynchronizeAsync_ReportsAnOrdinaryFolderAsQuietlyInactive()
    {
        using var repository = new DisposableGitRepository();
        var (service, context) = CreateSynchronization(repository.Root);
        var status = new List<string>();
        var indicators = new List<string>();
        context = context with { ReportStatus = status.Add, ReportIndicatorStatus = update => indicators.Add(update.Text) };

        Assert.True((await service.SynchronizeAsync(context)).Skipped);
        Assert.True((await service.SynchronizeAsync(context)).Skipped);
        Assert.Empty(status);
        Assert.Equal(["GIT idle", "GIT idle"], indicators);
        Assert.False(Directory.Exists(Path.Combine(context.ConfigurationDirectory, "logs")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SynchronizeAsync_RefusesUnregisteredNestedRepositoriesWithoutChangingTheIndex(bool alreadyStaged)
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var workingCopy = repository.WorkingCopy;
        RunGit(workingCopy, "clone", repository.BareRemote, "nested");
        if (alreadyStaged)
        {
            RunGit(workingCopy, "add", "nested");
        }

        var index = RunGit(workingCopy, "write-tree");
        var (service, context) = CreateSynchronization(workingCopy);
        var result = await service.SynchronizeAsync(context);

        Assert.False(result.Succeeded);
        Assert.Contains("without a submodule registration", result.Message);
        Assert.Equal(index, RunGit(workingCopy, "write-tree"));
        Assert.True(File.Exists(Path.Combine(workingCopy, "nested", "note.md")));
    }

    [Fact]
    public async Task SynchronizeAsync_PublishesAnExplicitlyRegisteredSubmodule()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var workingCopy = repository.WorkingCopy;
        RunGit(workingCopy, "-c", "protocol.file.allow=always", "submodule", "add", repository.BareRemote, "nested");
        var (service, context) = CreateSynchronization(workingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Contains("160000 commit", RunGit(repository.BareRemote, "ls-tree", "HEAD", "nested"));
        Assert.Contains("path = nested", RunGit(repository.BareRemote, "show", "HEAD:.gitmodules"));
    }

    [Fact]
    public async Task SynchronizeAsync_DoesNotRevertAnIncomingUpdateToAnInitializedSubmodule()
    {
        using var repository = new DisposableGitRepository();
        using var child = new DisposableGitRepository();
        repository.Initialize();
        child.Initialize();
        var workingCopy = repository.WorkingCopy;
        RunGit(workingCopy, "-c", "protocol.file.allow=always", "submodule", "add", child.BareRemote, "nested");
        RunGit(workingCopy, "commit", "-m", "Register child");
        RunGit(workingCopy, "push");
        repository.CloneForRemoteChanges();
        RunGit(repository.RemoteWorkingCopy, "-c", "protocol.file.allow=always", "submodule", "update", "--init");
        var localChild = Path.Combine(workingCopy, "nested");
        var oldChildTip = RunGit(localChild, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(child.WorkingCopy, "note.md"), "updated child");
        RunGit(child.WorkingCopy, "commit", "-am", "Update child");
        RunGit(child.WorkingCopy, "push");
        var newChildTip = RunGit(child.WorkingCopy, "rev-parse", "HEAD");
        RunGit(repository.RemoteWorkingCopy, "-c", "protocol.file.allow=always", "submodule", "update", "--remote");
        RunGit(repository.RemoteWorkingCopy, "commit", "-am", "Publish incoming gitlink");
        RunGit(repository.RemoteWorkingCopy, "push");
        var upstreamTip = RunGit(repository.BareRemote, "rev-parse", "HEAD");
        var (service, context) = CreateSynchronization(workingCopy);

        var firstCycle = await service.SynchronizeAsync(context);
        Assert.True(firstCycle.Succeeded, firstCycle.Message);
        Assert.Equal(oldChildTip, RunGit(localChild, "rev-parse", "HEAD"));
        var secondCycle = await service.SynchronizeAsync(context);

        Assert.False(secondCycle.Succeeded);
        Assert.Contains("submodule 'nested' differs from its indexed commit", secondCycle.Message);
        Assert.Equal(upstreamTip, RunGit(repository.BareRemote, "rev-parse", "HEAD"));
        Assert.Equal(newChildTip, RunGit(workingCopy, "rev-parse", ":nested"));
        RunGit(workingCopy, "-c", "protocol.file.allow=always", "submodule", "update");
        Assert.True((await service.SynchronizeAsync(context)).Succeeded);
    }

    [Fact]
    public async Task SynchronizeAsync_RefusesToPushARegisteredSubmoduleCommitMissingFromItsRemote()
    {
        using var repository = new DisposableGitRepository();
        using var child = new DisposableGitRepository();
        repository.Initialize();
        child.Initialize();
        var workingCopy = repository.WorkingCopy;
        RunGit(workingCopy, "-c", "protocol.file.allow=always", "submodule", "add", child.BareRemote, "nested");
        RunGit(workingCopy, "commit", "-m", "Register child");
        RunGit(workingCopy, "push");
        var childCheckout = Path.Combine(workingCopy, "nested");
        RunGit(childCheckout, "config", "user.name", "NoteManager Tests");
        RunGit(childCheckout, "config", "user.email", "tests@example.invalid");
        File.WriteAllText(Path.Combine(childCheckout, "note.md"), "unpublished child");
        RunGit(childCheckout, "commit", "-am", "Local child revision");
        RunGit(workingCopy, "add", "--", "nested");
        var originalRemote = RunGit(repository.BareRemote, "rev-parse", "HEAD");
        var (service, context) = CreateSynchronization(workingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.False(result.Succeeded);
        Assert.True(result.Message.Contains("push", StringComparison.OrdinalIgnoreCase), result.Message);
        Assert.Equal(originalRemote, RunGit(repository.BareRemote, "rev-parse", "HEAD"));
        var childTip = RunGit(childCheckout, "rev-parse", "HEAD");
        Assert.Equal(childTip, RunGit(workingCopy, "rev-parse", "HEAD:nested"));
        var recoveryReference = RunGit(workingCopy, "for-each-ref", "--format=%(refname)", "refs/notemanager/recovery/");
        Assert.Equal(childTip, RunGit(workingCopy, "rev-parse", $"{recoveryReference}^2:nested"));
    }

    [Fact]
    public async Task SynchronizeAsync_HoldsTheLiveCheckoutLockWhileApplyingTheFastForward()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var workingCopy = repository.WorkingCopy;
        RunGit(workingCopy, "branch", "other");
        var otherTip = RunGit(workingCopy, "rev-parse", "other");
        var upstreamTip = AddUpstreamFile(repository, "incoming.md");
        var (service, context) = CreateSynchronization(workingCopy);
        var runner = new GitProcessRunner("git", TimeSpan.FromSeconds(10));
        GitCommandResult? concurrentCheckout = null;
        context = context with { ReportStatus = status =>
        {
            if (status.StartsWith("Applying the Git fast-forward", StringComparison.Ordinal))
            {
                concurrentCheckout = runner.RunAsync(workingCopy, ["switch", "other"]).GetAwaiter().GetResult();
            }
        } };

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.NotNull(concurrentCheckout);
        Assert.False(concurrentCheckout.Succeeded);
        Assert.Contains("index.lock", concurrentCheckout.StandardError);
        Assert.Equal(otherTip, RunGit(workingCopy, "rev-parse", "other"));
        Assert.Equal(upstreamTip, RunGit(workingCopy, "rev-parse", "HEAD"));
        Assert.Empty(RunGit(workingCopy, "status", "--porcelain", "--untracked-files=no"));
    }

    [Fact]
    public async Task SynchronizeAsync_RetainsThePreparedIndexWhenWindowsBlocksItsReplacement()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var workingCopy = repository.WorkingCopy;
        var gitDirectory = Path.Combine(workingCopy, ".git");
        var upstreamTip = AddUpstreamFile(repository, "incoming.md");
        var (service, context) = CreateSynchronization(workingCopy);
        FileStream? heldIndex = null;
        context = context with { ReportStatus = status =>
        {
            if (status.StartsWith("Applying the Git fast-forward", StringComparison.Ordinal))
            {
                heldIndex = File.Open(Path.Combine(gitDirectory, "index"), FileMode.Open, FileAccess.Read, FileShare.Read);
            }
        } };

        try
        {
            var result = await service.SynchronizeAsync(context);

            Assert.False(result.Succeeded);
            var recoveryIndex = Assert.Single(Directory.GetFiles(gitDirectory, "notemanager-checkout-*.index"));
            Assert.Contains(recoveryIndex, result.Message);
            Assert.Equal(upstreamTip, RunGit(workingCopy, "rev-parse", "HEAD"));
            Assert.True(File.Exists(Path.Combine(workingCopy, "incoming.md")));
        }
        finally
        {
            heldIndex?.Dispose();
        }

        var retry = await CreateSynchronization(workingCopy).Service.SynchronizeAsync(
            context with { ReportStatus = _ => { } });
        Assert.True(retry.Succeeded, retry.Message);
        Assert.Empty(RunGit(workingCopy, "status", "--porcelain", "--untracked-files=no"));
        Assert.False(File.Exists(Path.Combine(gitDirectory, "notemanager-sync.json")));
    }

    [Fact]
    public async Task SynchronizeAsync_DoesNotReplaceLaterStagingDuringRecovery()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var working = repository.WorkingCopy;
        var note = Path.Combine(working, "note.md");
        File.WriteAllText(note, "automatic commit");
        var (service, context) = CreateSynchronization(working);
        FileStream? block = null;
        try
        {
            var result = await service.SynchronizeAsync(context with
            {
                ReportStatus = message =>
                {
                    if (message.StartsWith("Committing ", StringComparison.Ordinal))
                    {
                        block = File.Open(Path.Combine(working, ".git", "index"), FileMode.Open,
                            FileAccess.Read, FileShare.Read);
                    }
                }
            });
            Assert.False(result.Succeeded);
        }
        finally
        {
            block?.Dispose();
        }

        File.WriteAllText(note, "later user staging");
        RunGit(working, "add", "note.md");
        var retry = await CreateSynchronization(working).Service.SynchronizeAsync(context);
        Assert.False(retry.Succeeded);
        Assert.Contains("live Git index changed", retry.Message);
        Assert.Equal("later user staging", RunGit(working, "show", ":note.md"));
        Assert.Equal("initial note", RunGit(repository.BareRemote, "show", "HEAD:note.md"));
        Assert.Single(Directory.GetFiles(Path.Combine(working, ".git"), "notemanager-checkout-*.index"));
    }

    [Fact]
    public async Task SynchronizeAsync_CommitsAStagedDeletionWithAnEmptyIndex()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var working = repository.WorkingCopy;
        RunGit(working, "rm", "-r", "--", ".");
        var (service, context) = CreateSynchronization(working);

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Empty(RunGit(repository.BareRemote, "ls-tree", "HEAD"));
        Assert.NotEmpty(RunGit(working, "for-each-ref", "refs/notemanager/recovery"));
        Assert.True((await service.SynchronizeAsync(context)).Succeeded);
    }

    [Theory]
    [InlineData(10, "remote changes")]
    [InlineData(20, "local changes")]
    [InlineData(30, "local changes")]
    public async Task SynchronizeAsync_ResumesWithTheOriginalEditTime(int second, string expected)
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var working = repository.WorkingCopy;
        var note = Path.Combine(working, "note.md");
        File.WriteAllText(note, "local changes");
        File.SetLastWriteTimeUtc(note, ConflictTime(second).UtcDateTime);
        var remote = repository.RemoteWorkingCopy;
        File.WriteAllText(Path.Combine(remote, "note.md"), "remote changes");
        RunGit(remote, "add", "note.md");
        var upstream = CommitAt(remote, "Remote edit", 20);
        RunGit(remote, "push");
        var (service, context) = CreateSynchronization(working);
        var indexLock = Path.Combine(working, ".git", "index.lock");
        var interrupted = await service.SynchronizeAsync(context with
        {
            ReportStatus = message =>
            {
                if (message.StartsWith("Integrating remote", StringComparison.Ordinal))
                {
                    File.WriteAllText(indexLock, "busy");
                }
            }
        });
        Assert.False(interrupted.Succeeded);
        File.Delete(indexLock);
        var local = RunGit(working, "rev-parse", "HEAD");
        var restarted = await CreateSynchronization(working).Service.SynchronizeAsync(context);

        Assert.True(restarted.Succeeded, restarted.Message);
        Assert.Equal(expected, File.ReadAllText(note));
        Assert.Equal(expected, RunGit(repository.BareRemote, "show", "HEAD:note.md"));
        Assert.Equal(local, RunGit(working, "rev-parse", "HEAD^1"));
        Assert.Equal(upstream, RunGit(working, "rev-parse", "HEAD^2"));
        Assert.False(File.Exists(Path.Combine(working, ".git", "notemanager-sync.json")));
    }

    [Fact]
    public async Task SynchronizeAsync_LeavesTheLocalBranchUnchangedWhenMergeSigningFails()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var workingCopy = repository.WorkingCopy;
        File.WriteAllText(Path.Combine(workingCopy, "local.md"), "local");
        RunGit(workingCopy, "add", "local.md");
        RunGit(workingCopy, "commit", "-m", "Local revision");
        var localTip = RunGit(workingCopy, "rev-parse", "HEAD");
        var upstreamTip = AddUpstreamFile(repository, "incoming.md");
        RunGit(workingCopy, "config", "commit.gpgsign", "true");
        RunGit(workingCopy, "config", "gpg.format", "openpgp");
        RunGit(workingCopy, "config", "gpg.program", Path.Combine(repository.Root, "missing-signer"));
        var (service, context) = CreateSynchronization(workingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.False(result.Succeeded);
        Assert.Contains("Git commit-tree failed", result.Message);
        Assert.Equal(localTip, RunGit(workingCopy, "rev-parse", "HEAD"));
        Assert.Equal(upstreamTip, RunGit(repository.BareRemote, "rev-parse", "HEAD"));
        Assert.False(File.Exists(Path.Combine(workingCopy, "incoming.md")));
    }

    [Fact]
    public async Task SynchronizeAsync_ReportsTheActualPathWhenItsLockDirectoryIsAFile()
    {
        using var repository = new DisposableGitRepository();
        var (service, context) = CreateSynchronization(repository.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(context.ConfigurationDirectory)!);
        File.WriteAllText(context.ConfigurationDirectory, "not a directory");

        var result = await service.SynchronizeAsync(context);

        Assert.False(result.Succeeded);
        Assert.False(result.Skipped);
        Assert.Contains(Path.Combine(context.ConfigurationDirectory, "synchronization.lock"), result.Message);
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

    [Theory]
    [InlineData(10, 20, "remote changes")]
    [InlineData(20, 10, "local changes")]
    [InlineData(20, 20, "local changes")]
    public async Task SynchronizeAsync_PrefersTheNewestConflictingCommitAndPreservesBothHistories(
        int localSecond, int upstreamSecond, string expectedContents)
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
        RunGit(repository.WorkingCopy, "add", "note.md");
        var localNoteCommit = CommitAt(repository.WorkingCopy, "Local change", localSecond);

        File.WriteAllText(Path.Combine(repository.RemoteWorkingCopy, "note.md"), "remote changes");
        File.WriteAllText(Path.Combine(repository.RemoteWorkingCopy, "new.md"), "new note");
        RunGit(repository.RemoteWorkingCopy, "add", "note.md", "new.md");
        var upstreamNoteCommit = CommitAt(repository.RemoteWorkingCopy, "Conflicting remote change", upstreamSecond);
        RunGit(repository.RemoteWorkingCopy, "push");

        // A later unrelated commit must not reset the clock for note.md.
        File.WriteAllText(Path.Combine(repository.WorkingCopy, "unrelated.md"), "local addition");
        RunGit(repository.WorkingCopy, "add", "unrelated.md");
        var localTip = CommitAt(repository.WorkingCopy, "Later unrelated local change", 40);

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
                Assert.Equal(expectedContents, File.ReadAllText(localNote));
                seenChanges++;
                return Task.CompletedTask;
            });

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(1, seenChanges);
        Assert.Equal(result.Message, statuses[^1]);
        Assert.Empty(RunGit(repository.WorkingCopy, "status", "--porcelain", "--untracked-files=no"));
        Assert.Equal(expectedContents, RunGit(repository.BareRemote, "show", "HEAD:note.md"));
        RunGit(repository.BareRemote, "merge-base", "--is-ancestor", localTip, "HEAD");
        RunGit(repository.BareRemote, "merge-base", "--is-ancestor", upstreamNoteCommit, "HEAD");
        Assert.Equal("local changes", RunGit(repository.BareRemote, "show", $"{localNoteCommit}:note.md"));
        Assert.Equal("remote changes", RunGit(repository.BareRemote, "show", $"{upstreamNoteCommit}:note.md"));
    }

    [Fact]
    public async Task SynchronizeAsync_PreservesAFileAddedOnlyByALocalMerge()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var workingCopy = repository.WorkingCopy;
        var branch = RunGit(workingCopy, "symbolic-ref", "--short", "HEAD");
        RunGit(workingCopy, "checkout", "-b", "local-side");
        File.WriteAllText(Path.Combine(workingCopy, "side.md"), "side branch note");
        RunGit(workingCopy, "add", "side.md");
        CommitAt(workingCopy, "Local side branch", 10);
        RunGit(workingCopy, "checkout", branch);
        RunGit(workingCopy, "merge", "--no-ff", "--no-commit", "local-side");
        File.WriteAllText(Path.Combine(workingCopy, "merge-note.md"), "written during the merge");
        RunGit(workingCopy, "add", "merge-note.md");
        var localMerge = CommitAt(workingCopy, "Local merge with a new note", 20);
        var upstreamTip = AddUpstreamFile(repository, "remote-note.md");
        var (service, context) = CreateSynchronization(workingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("written during the merge", RunGit(repository.BareRemote, "show", "HEAD:merge-note.md"));
        RunGit(repository.BareRemote, "merge-base", "--is-ancestor", localMerge, "HEAD");
        RunGit(repository.BareRemote, "merge-base", "--is-ancestor", upstreamTip, "HEAD");
    }

    [Fact]
    public async Task SynchronizeAsync_CombinesChangesThatGitCanMergeCleanly()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var workingCopy = repository.WorkingCopy;
        const string middle = "\nseparate paragraph\nwith unchanged text\nand several lines\n";
        File.WriteAllText(Path.Combine(workingCopy, "note.md"), "first" + middle + "last");
        RunGit(workingCopy, "add", "note.md");
        CommitAt(workingCopy, "Base with separate paragraphs", 5);
        RunGit(workingCopy, "push");
        repository.CloneForRemoteChanges();

        File.WriteAllText(Path.Combine(workingCopy, "note.md"), "edited first" + middle + "last");
        RunGit(workingCopy, "add", "note.md");
        CommitAt(workingCopy, "Edit first paragraph", 10);
        var upstream = repository.RemoteWorkingCopy;
        File.WriteAllText(Path.Combine(upstream, "note.md"), "first" + middle + "edited last");
        RunGit(upstream, "add", "note.md");
        CommitAt(upstream, "Edit last paragraph", 20);
        RunGit(upstream, "push");
        var (service, context) = CreateSynchronization(workingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("edited first" + middle + "edited last", RunGit(repository.BareRemote, "show", "HEAD:note.md"));
    }

    [Fact]
    public async Task SynchronizeAsync_KeepsAnIndexOnlyDraftReachableForRecovery()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var workingCopy = repository.WorkingCopy;
        var path = Path.Combine(workingCopy, "note.md");
        File.WriteAllText(path, "index-only draft");
        RunGit(workingCopy, "add", "note.md");
        var stagedBlob = RunGit(workingCopy, "rev-parse", ":note.md");
        File.WriteAllText(path, "initial note");
        var (service, context) = CreateSynchronization(workingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("initial note", RunGit(repository.BareRemote, "show", "HEAD:note.md"));
        var backups = RunGit(workingCopy, "for-each-ref", "--format=%(refname)", "refs/notemanager/recovery");
        var recoveryRef = Assert.Single(backups.Split('\n', StringSplitOptions.RemoveEmptyEntries)).TrimEnd('\r');
        RunGit(workingCopy, "gc", "--prune=now");
        Assert.Equal("index-only draft", RunGit(workingCopy, "show", $"{recoveryRef}^2:note.md"));
        AssertBlobIsReachable(workingCopy, stagedBlob, "index-only draft");
        Assert.DoesNotContain(stagedBlob, RunGit(repository.BareRemote, "rev-list", "--all", "--objects"));
    }

    [Theory]
    [InlineData(10, "remote changes")]
    [InlineData(30, "uncommitted local changes")]
    public async Task SynchronizeAsync_UsesLocalFileTimeAndRetainsUncommittedConflictVersions(
        int localSecond, string expectedContents)
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var workingCopy = repository.WorkingCopy;
        var localNote = Path.Combine(workingCopy, "note.md");
        File.WriteAllText(localNote, "previously staged local changes");
        RunGit(workingCopy, "add", "note.md");
        var stagedBlob = RunGit(workingCopy, "rev-parse", ":note.md");
        File.WriteAllText(localNote, "uncommitted local changes");
        File.SetLastWriteTimeUtc(localNote, ConflictTime(localSecond).UtcDateTime);
        var localBlob = RunGit(workingCopy, "hash-object", "--", "note.md");
        File.WriteAllText(Path.Combine(repository.RemoteWorkingCopy, "note.md"), "remote changes");
        RunGit(repository.RemoteWorkingCopy, "add", "note.md");
        var upstreamCommit = CommitAt(repository.RemoteWorkingCopy, "Conflicting remote change", 20);
        RunGit(repository.RemoteWorkingCopy, "push");
        var (service, context) = CreateSynchronization(workingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(expectedContents, File.ReadAllText(localNote));
        Assert.Equal(expectedContents, RunGit(repository.BareRemote, "show", "HEAD:note.md"));
        RunGit(repository.BareRemote, "merge-base", "--is-ancestor", upstreamCommit, "HEAD");
        AssertBlobIsReachable(workingCopy, localBlob, "uncommitted local changes");
        AssertBlobIsReachable(workingCopy, stagedBlob, "previously staged local changes");
        Assert.DoesNotContain(stagedBlob, RunGit(repository.BareRemote, "rev-list", "--all", "--objects"));
    }

    [Theory]
    [InlineData(10, "upstream addition")]
    [InlineData(30, "local addition")]
    public async Task SynchronizeAsync_ResolvesEligibleUntrackedFileAddedByBothSides(int localSecond, string winner)
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        const string relativePath = "new [layout] żółć.md";
        var localPath = Path.Combine(repository.WorkingCopy, relativePath);
        File.WriteAllText(localPath, "local addition");
        File.SetLastWriteTimeUtc(localPath, ConflictTime(localSecond).UtcDateTime);
        File.WriteAllText(Path.Combine(repository.RemoteWorkingCopy, relativePath), "upstream addition");
        RunGit(repository.RemoteWorkingCopy, "add", "--", relativePath);
        CommitAt(repository.RemoteWorkingCopy, "Add a new note upstream", 20);
        RunGit(repository.RemoteWorkingCopy, "push");
        var (service, context) = CreateSynchronization(repository.WorkingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(winner, File.ReadAllText(localPath));
        Assert.Equal(winner, RunGit(repository.BareRemote, "show", $"HEAD:{relativePath}"));
        Assert.Equal("local addition", RunGit(repository.BareRemote, "show", $"HEAD^1:{relativePath}"));
        Assert.Equal("upstream addition", RunGit(repository.BareRemote, "show", $"HEAD^2:{relativePath}"));
    }

    [Theory]
    [InlineData(true, 10, false)]
    [InlineData(true, 30, true)]
    [InlineData(false, 10, true)]
    [InlineData(false, 30, false)]
    public async Task SynchronizeAsync_UsesTheNewestCommittedRevisionForModifyDeleteConflicts(
        bool localDeletes, int localSecond, bool expectDeletion)
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var localCopy = repository.WorkingCopy;
        var upstreamCopy = repository.RemoteWorkingCopy;
        var deletionCopy = localDeletes ? localCopy : upstreamCopy;
        var modificationCopy = localDeletes ? upstreamCopy : localCopy;
        RunGit(deletionCopy, "rm", "note.md");
        var deletionCommit = CommitAt(deletionCopy, "Remove note", localDeletes ? localSecond : 20);
        File.WriteAllText(Path.Combine(modificationCopy, "note.md"), "edited note");
        RunGit(modificationCopy, "add", "note.md");
        var modificationCommit = CommitAt(modificationCopy, "Edit note", localDeletes ? 20 : localSecond);
        RunGit(upstreamCopy, "push");
        var (service, context) = CreateSynchronization(localCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(!expectDeletion, File.Exists(Path.Combine(localCopy, "note.md")));
        var remote = repository.BareRemote;
        if (expectDeletion)
        {
            Assert.Empty(RunGit(remote, "ls-tree", "HEAD", "--", "note.md"));
        }
        else
        {
            Assert.Equal("edited note", RunGit(remote, "show", "HEAD:note.md"));
        }

        RunGit(remote, "merge-base", "--is-ancestor", deletionCommit, "HEAD");
        RunGit(remote, "merge-base", "--is-ancestor", modificationCommit, "HEAD");
        Assert.Equal("edited note", RunGit(remote, "show", $"{modificationCommit}:note.md"));
    }

    [Fact]
    public async Task SynchronizeAsync_LeavesAPreexistingUnmergedIndexForManualResolution()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var workingCopy = repository.WorkingCopy;
        var localNote = Path.Combine(workingCopy, "note.md");
        var baseCommit = RunGit(workingCopy, "rev-parse", "HEAD");
        File.WriteAllText(localNote, "local changes");
        RunGit(workingCopy, "add", "note.md");
        var localTip = CommitAt(workingCopy, "Local change", 10);
        File.WriteAllText(Path.Combine(repository.RemoteWorkingCopy, "note.md"), "remote changes");
        RunGit(repository.RemoteWorkingCopy, "add", "note.md");
        var upstreamTip = CommitAt(repository.RemoteWorkingCopy, "Remote change", 20);
        RunGit(repository.RemoteWorkingCopy, "push");
        RunGit(workingCopy, "fetch", "origin");
        RunGit(workingCopy, "read-tree", "-m", baseCommit, localTip, upstreamTip);
        var unmerged = RunGit(workingCopy, "ls-files", "--unmerged");
        Assert.NotEmpty(unmerged);
        var (service, context) = CreateSynchronization(workingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.False(result.Succeeded);
        Assert.Equal(unmerged, RunGit(workingCopy, "ls-files", "--unmerged"));
        Assert.Equal("local changes", File.ReadAllText(localNote));
        Assert.Equal(localTip, RunGit(workingCopy, "rev-parse", "HEAD"));
        Assert.Equal(upstreamTip, RunGit(repository.BareRemote, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task SynchronizeAsync_LeavesAnAmbiguousRenameConflictOutOfTheLiveIndex()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        const string localName = "local.md";
        const string upstreamName = "upstream.md";
        RunGit(repository.WorkingCopy, "mv", "note.md", localName);
        var localTip = CommitAt(repository.WorkingCopy, "Rename note locally", 10);
        RunGit(repository.RemoteWorkingCopy, "mv", "note.md", upstreamName);
        var upstreamTip = CommitAt(repository.RemoteWorkingCopy, "Rename note upstream", 20);
        RunGit(repository.RemoteWorkingCopy, "push");
        var (service, context) = CreateSynchronization(repository.WorkingCopy);

        var result = await service.SynchronizeAsync(context);

        Assert.False(result.Succeeded);
        Assert.Contains("needs manual resolution", result.Message);
        Assert.Equal(localTip, RunGit(repository.WorkingCopy, "rev-parse", "HEAD"));
        Assert.Equal(upstreamTip, RunGit(repository.BareRemote, "rev-parse", "HEAD"));
        var recoveryPrefix = $"refs/notemanager/conflicts/{localTip}-{upstreamTip}";
        Assert.Equal(localTip, RunGit(repository.WorkingCopy, "rev-parse", $"{recoveryPrefix}/local"));
        Assert.Equal(upstreamTip, RunGit(repository.WorkingCopy, "rev-parse", $"{recoveryPrefix}/upstream"));
        Assert.Empty(RunGit(repository.WorkingCopy, "ls-files", "--unmerged"));
        Assert.Equal("initial note", File.ReadAllText(Path.Combine(repository.WorkingCopy, localName)));
        Assert.False(File.Exists(Path.Combine(repository.WorkingCopy, upstreamName)));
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

    [Fact]
    public async Task RejectedCommitCanBeRetriedWithoutDiscardingTheDraft()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var working = repository.WorkingCopy;
        var git = Path.Combine(working, ".git");
        var hook = Path.Combine(git, "hooks", "pre-commit");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, "#!/bin/sh\nexit 1\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        File.WriteAllText(Path.Combine(working, "note.md"), "draft");
        var (service, context) = CreateSynchronization(working);
        Assert.False((await service.SynchronizeAsync(context)).Succeeded);
        Assert.True(File.Exists(Path.Combine(git, "notemanager-sync.json")));
        File.Delete(hook);

        var retry = await CreateSynchronization(working).Service.SynchronizeAsync(context);
        Assert.True(retry.Succeeded, retry.Message);
        Assert.Equal("draft", RunGit(repository.BareRemote, "show", "HEAD:note.md"));
        Assert.NotEmpty(RunGit(working, "for-each-ref", "refs/notemanager/recovery"));
        Assert.False(File.Exists(Path.Combine(git, "notemanager-sync.json")));
    }

    [Fact]
    public async Task RejectedCommitWithLaterChangesKeepsTheRecoveryJournalAndBothVersions()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var working = repository.WorkingCopy;
        var git = Path.Combine(working, ".git");
        var hook = Path.Combine(git, "hooks", "pre-commit");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        File.WriteAllText(hook, "#!/bin/sh\nexit 1\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        var path = Path.Combine(working, "note.md");
        File.WriteAllText(path, "first draft");
        var (service, context) = CreateSynchronization(working);
        Assert.False((await service.SynchronizeAsync(context)).Succeeded);
        File.Delete(hook);
        File.WriteAllText(path, "later revision");
        var head = RunGit(working, "rev-parse", "HEAD");
        var result = await CreateSynchronization(working).Service.SynchronizeAsync(context);
        Assert.False(result.Succeeded);
        Assert.Equal(head, RunGit(working, "rev-parse", "HEAD"));
        Assert.Equal("later revision", File.ReadAllText(path));
        Assert.True(File.Exists(Path.Combine(git, "notemanager-sync.json")));
        var snapshot = RunGit(working, "for-each-ref", "--format=%(refname)", "refs/notemanager/recovery");
        Assert.Equal("first draft", RunGit(working, "show", snapshot + ":note.md"));
    }

    [Fact]
    public async Task RejectedFastForwardCanResumeAfterCollisionIsRemoved()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        repository.CloneForRemoteChanges();
        var working = repository.WorkingCopy;
        var tip = AddUpstreamFile(repository, "incoming.md");
        var (service, context) = CreateSynchronization(working);
        var path = Path.Combine(working, "incoming.md");
        var rejected = await service.SynchronizeAsync(context with
        {
            ReportStatus = status =>
            {
                if (status.StartsWith("Applying the Git fast-forward", StringComparison.Ordinal))
                {
                    File.WriteAllText(path, "new local file");
                }
            }
        });
        Assert.False(rejected.Succeeded);
        Assert.Equal("new local file", File.ReadAllText(path));
        File.Move(path, Path.Combine(repository.Root, "preserved.md"));
        var retry = await CreateSynchronization(working).Service.SynchronizeAsync(context);
        Assert.True(retry.Succeeded, retry.Message);
        Assert.Equal(tip, RunGit(working, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task OnlyAnAbandonedNoteManagerLockIsRecoverable()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var working = repository.WorkingCopy;
        var git = Path.Combine(working, ".git");
        var path = Path.Combine(git, "index.lock");
        var (service, context) = CreateSynchronization(working);
        File.WriteAllText(path, "foreign lock");
        Assert.False((await service.SynchronizeAsync(context)).Succeeded);
        Assert.Equal("foreign lock", File.ReadAllText(path));
        File.Delete(path);

        byte[] marker;
        using (var transaction = new GitIndexTransaction(git))
        {
            Assert.False((await service.SynchronizeAsync(context)).Succeeded);
            Assert.True(File.Exists(path));
        }
        // A crash leaves the complete ownership marker without an open handle.
        marker = "NoteManager checkout lock v1\n"u8.ToArray();
        File.WriteAllBytes(path, marker);
        var result = await service.SynchronizeAsync(context);
        Assert.True(result.Succeeded, result.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task TransientPushFailureRetriesTheSameCommitWithoutRestaging()
    {
        using var repository = new DisposableGitRepository();
        repository.Initialize();
        var working = repository.WorkingCopy;
        var hook = Path.Combine(working, ".git", "hooks", "pre-push");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        // A temporary local hook simulates a transport failure once. The
        // remote repository and the complete retry path still use real Git.
        File.WriteAllText(hook, """
            #!/bin/sh
            echo "$1" >> .git/attempts
            if ! test -f .git/failed-once; then
              touch .git/failed-once
              echo 'connection reset by peer' >&2
              exit 1
            fi
            """.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        var original = RunGit(working, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(working, "note.md"), "save once");
        var (service, context) = CreateSynchronization(working);
        var result = await service.SynchronizeAsync(context);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(2, File.ReadAllLines(Path.Combine(working, ".git", "attempts")).Length);
        Assert.Equal("1", RunGit(working, "rev-list", "--count", original + "..HEAD"));
        Assert.Equal(RunGit(working, "rev-parse", "HEAD"), RunGit(repository.BareRemote, "rev-parse", "HEAD"));
    }

    [Theory]
    [InlineData("Could not resolve host", true)]
    [InlineData("connection reset by peer", true)]
    [InlineData("The requested URL returned error: 503", true)]
    [InlineData("Authentication failed", false)]
    [InlineData("non-fast-forward", false)]
    [InlineData("Permission denied (publickey)", false)]
    public void OnlyTransientNetworkFailuresAreRetried(string diagnostic, bool retry)
    {
        var failure = new GitCommandResult(128, "", diagnostic, TimeSpan.Zero, false, false);
        Assert.Equal(retry, GitSynchronizationService.IsTransientNetworkFailure(failure));
        Assert.False(GitSynchronizationService.IsTransientNetworkFailure(failure with { WasCancelled = true }));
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

    private static DateTimeOffset ConflictTime(int second)
        => new(2026, 1, 1, 12, 0, second, TimeSpan.Zero);

    private static string CommitAt(string workingDirectory, string message, int second)
    {
        var timestamp = ConflictTime(second).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        RunGit(workingDirectory, timestamp, ["commit", "-m", message]);
        return RunGit(workingDirectory, "rev-parse", "HEAD");
    }

    private static void AssertBlobIsReachable(string workingDirectory, string blob, string contents)
    {
        var reachableObjects = RunGit(workingDirectory, "rev-list", "--all", "--objects").Split('\n');
        Assert.Contains(reachableObjects, line => line.StartsWith(blob + " ", StringComparison.Ordinal));
        Assert.Equal(contents, RunGit(workingDirectory, "cat-file", "blob", blob));
    }

    private static string RunGit(string workingDirectory, params string[] arguments)
        => RunGit(workingDirectory, null, arguments);

    private static string RunGit(string workingDirectory, string? commitTimestamp, string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (commitTimestamp is not null)
        {
            startInfo.Environment["GIT_AUTHOR_DATE"] = commitTimestamp;
            startInfo.Environment["GIT_COMMITTER_DATE"] = commitTimestamp;
        }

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
