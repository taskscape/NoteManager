using System.Globalization;

namespace NoteManager.Plugin.GitIntegration;

internal sealed class GitManualConflictException(string message) : IOException(message);

internal sealed class GitConflictResolver(
    Func<IReadOnlyList<string>, CancellationToken, string?, Task<GitCommandResult>> run)
{
    internal sealed record Merge(string Revision, IReadOnlyList<string> Resolutions);

    internal async Task<Merge> PrepareMergeAsync(
        string gitDirectory,
        string localRevision,
        string upstreamRevision,
        IReadOnlyDictionary<string, DateTimeOffset> localEditTimes,
        CancellationToken cancellationToken)
    {
        // Compute and resolve the merge outside the live index and worktree.
        var result = await run(["merge-tree", "--write-tree", "--messages", "-z", localRevision, upstreamRevision],
            cancellationToken, null);
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Succeeded && (result.ExitCode != 1 || result.TimedOut || result.WasCancelled))
        {
            throw new IOException($"Git could not prepare a merge. Git 2.38 or later is required. {result.DescribeFailure()}");
        }

        var fields = result.StandardOutput.Split('\0');
        var tree = fields[0];
        if (!IsObjectId(tree))
        {
            throw new IOException($"Git did not return a merge tree. {result.DescribeFailure()}");
        }

        var resolutions = new List<string>();
        if (!result.Succeeded)
        {
            var conflicts = ReadConflicts(fields);
            var indexPath = Path.Combine(gitDirectory, $"notemanager-merge-{Guid.NewGuid():N}.index");
            try
            {
                await RequiredAsync(["read-tree", tree], cancellationToken, indexPath);
                foreach (var (path, stages) in conflicts)
                {
                    var local = await ReadTreeEntryAsync(localRevision, path, cancellationToken);
                    var upstream = await ReadTreeEntryAsync(upstreamRevision, path, cancellationToken);
                    if (local != stages.GetValueOrDefault(2) || upstream != stages.GetValueOrDefault(3))
                    {
                        throw UnsupportedConflict(path);
                    }

                    var localTime = localEditTimes.TryGetValue(path, out var editTime)
                        ? editTime
                        : await ReadCommitTimeAsync(localRevision, path, cancellationToken);
                    var upstreamTime = await ReadCommitTimeAsync(upstreamRevision, path, cancellationToken);
                    var keepLocal = localTime >= upstreamTime;
                    var winner = keepLocal ? local : upstream;
                    await RequiredAsync(winner is null
                            ? ["update-index", "--force-remove", "--", path]
                            : ["update-index", "--add", "--cacheinfo", $"{winner.Mode},{winner.ObjectId},{path}"],
                        cancellationToken, indexPath);
                    var side = keepLocal ? "local" : "upstream";
                    resolutions.Add($"Git conflict '{path}': kept {side} {(winner is null ? "deletion" : "version")} "
                        + $"(local {localTime:O}, upstream {upstreamTime:O}). "
                        + $"Recover versions from {localRevision} and {upstreamRevision}.");
                }

                tree = await RequiredAsync(["write-tree"], cancellationToken, indexPath);
            }
            finally
            {
                TryDelete(indexPath);
                TryDelete(indexPath + ".lock");
            }
        }

        var sign = await RequiredAsync(["config", "--type=bool", "--default=false", "--get", "commit.gpgsign"], cancellationToken);
        string[] commitOptions = sign == "true" ? ["-S"] : [];
        var revision = await RequiredAsync(["commit-tree", tree, "-p", localRevision, "-p", upstreamRevision,
            "-m", "NoteManager automatic sync merge", .. commitOptions], cancellationToken);
        return new Merge(revision, resolutions);
    }

    private async Task<TreeEntry?> ReadTreeEntryAsync(string revision, string path, CancellationToken cancellationToken)
    {
        var listing = await RequiredAsync(["ls-tree", "-z", revision, "--", $":(literal){path}"], cancellationToken);
        if (listing.Length == 0)
        {
            return null;
        }

        var tab = listing.IndexOf('\t');
        if (tab < 0 || !listing.AsSpan(tab + 1).SequenceEqual((path + '\0').AsSpan()))
        {
            throw UnsupportedConflict(path);
        }

        var header = listing[..tab].Split(' ');
        if (header.Length != 3 || !IsRegularFileMode(header[0]) || header[1] != "blob" || !IsObjectId(header[2]))
        {
            throw UnsupportedConflict(path);
        }

        return new TreeEntry(header[0], header[2]);
    }

    private async Task<DateTimeOffset> ReadCommitTimeAsync(string revision, string path, CancellationToken cancellationToken)
    {
        var listing = await RequiredAsync(["log", "-1", "--format=%ct", revision, "--", $":(literal){path}"], cancellationToken);
        if (!long.TryParse(listing, CultureInfo.InvariantCulture, out var seconds)
            || seconds is < 0 or > 253402300799L)
        {
            throw new IOException($"Git could not determine the last change time for '{path}'.");
        }

        return DateTimeOffset.FromUnixTimeSeconds(seconds);
    }

    private async Task<string> RequiredAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken,
        string? indexPath = null)
    {
        var result = await run(arguments, cancellationToken, indexPath);
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Succeeded)
        {
            throw new IOException($"Git {arguments[0]} failed: {result.DescribeFailure()}");
        }

        return result.StandardOutput.TrimEnd('\r', '\n');
    }

    private static Dictionary<string, Dictionary<int, TreeEntry>> ReadConflicts(string[] fields)
    {
        var conflicts = new Dictionary<string, Dictionary<int, TreeEntry>>(StringComparer.Ordinal);
        var index = 1;
        for (; index < fields.Length && fields[index].Length > 0; index++)
        {
            var field = fields[index];
            var tab = field.IndexOf('\t');
            if (tab < 0 || tab == field.Length - 1)
            {
                throw new IOException("Git returned an incomplete merge conflict listing.");
            }

            var path = field[(tab + 1)..];
            var header = field[..tab].Split(' ');
            if (header.Length != 3 || !IsRegularFileMode(header[0]) || !IsObjectId(header[1])
                || !int.TryParse(header[2], out var stage) || stage is < 1 or > 3)
            {
                throw UnsupportedConflict(path);
            }

            if (!conflicts.TryGetValue(path, out var stages))
            {
                stages = new Dictionary<int, TreeEntry>();
                conflicts.Add(path, stages);
            }

            if (!stages.TryAdd(stage, new TreeEntry(header[0], header[1])))
            {
                throw UnsupportedConflict(path);
            }
        }

        var reportedPaths = new HashSet<string>(StringComparer.Ordinal);
        for (index++; index < fields.Length - 1;)
        {
            if (!int.TryParse(fields[index++], out var count) || count < 1 || count > fields.Length - index - 3)
            {
                throw new IOException("Git returned incomplete merge conflict details.");
            }

            var path = fields[index];
            var kind = fields[index + count];
            index += count + 2;
            if (!kind.StartsWith("CONFLICT", StringComparison.Ordinal))
            {
                continue;
            }

            if (count != 1 || kind is not ("CONFLICT (contents)" or "CONFLICT (binary)" or "CONFLICT (modify/delete)"))
            {
                throw UnsupportedConflict(path);
            }

            reportedPaths.Add(path);
        }

        if (conflicts.Count == 0 || !reportedPaths.SetEquals(conflicts.Keys))
        {
            throw new GitManualConflictException("Git reported a conflict without an unambiguous regular file to resolve.");
        }

        return conflicts;
    }

    private static bool IsRegularFileMode(string mode) => mode is "100644" or "100755";

    internal static bool IsObjectId(string value)
        => value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);

    private static GitManualConflictException UnsupportedConflict(string path)
        => new($"Git conflict at '{path}' needs manual resolution. Only regular-file conflicts can be resolved automatically.");

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A leftover isolated index doesn't affect the live repository.
        }
    }

    private sealed record TreeEntry(string Mode, string ObjectId);
}
