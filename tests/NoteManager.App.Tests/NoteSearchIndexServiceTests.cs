using Microsoft.Data.Sqlite;
using NoteManager.App.Services;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Database")]
public sealed class NoteSearchIndexServiceTests
{
    [Fact]
    public void Search_ExclusiveDatabaseLockIsTemporaryAndDoesNotRequireRebuilding()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("Needle.md", "search needle", modifiedDaysAgo: 0);
        folder.UpdateIndex();
        using (var connection = OpenTestIndex(NoteSearchIndexService.GetDatabasePath(folder.Path)))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode = DELETE; BEGIN EXCLUSIVE;";
            command.ExecuteNonQuery();
            var busy = NoteSearchIndexService.Search(folder.Path, "needle", 100, CancellationToken.None);
            Assert.False(busy.IsAvailable);
            Assert.True(busy.IsTemporarilyUnavailable);
        }

        Assert.Equal(["Needle.md"], SearchPaths(folder.Path, "needle"));
    }

    [Fact]
    public void Search_NormalizesNulSeparatorsWithoutChangingSourceBytes()
    {
        using var folder = new SearchTestFolder();
        const string source = "before\0search needle";
        folder.WriteNote("Needle.md", source, modifiedDaysAgo: 0);
        folder.UpdateIndex();

        Assert.Equal(["Needle.md"], SearchPaths(folder.Path, "needle"));
        Assert.Equal(["Needle.md"], SearchPaths(folder.Path, "\"search needle\""));
        Assert.Equal(source, File.ReadAllText(Path.Combine(folder.Path, "Needle.md")));
    }

    [Fact]
    public void Search_NestedNegationDoesNotAlsoExcludeThePositiveTerm()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("Invoice.md", "invoice", modifiedDaysAgo: 0);
        folder.WriteNote("Receipt.md", "receipt", modifiedDaysAgo: 1);
        folder.UpdateIndex();

        Assert.Equal(["Invoice.md"], SearchPaths(folder.Path, "NOT NOT invoice"));
        Assert.Equal(["Invoice.md"], SearchPaths(folder.Path, "NOT (receipt OR NOT invoice)"));
        Assert.Equal(["Receipt.md"], SearchPaths(folder.Path, "(invoice OR receipt) NOT invoice"));
    }

    [Fact]
    public void UpdateIndex_WhenCancelledAfterCommittedBatch_ReturnsNormally()
    {
        var testRoot = Path.Combine(
            Path.GetTempPath(),
            "NoteManager.App.Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(testRoot);

        try
        {
            for (var index = 0; index < 201; index++)
            {
                File.WriteAllText(
                    Path.Combine(testRoot, $"note-{index:D3}.md"),
                    $"# Note {index}{Environment.NewLine}{Environment.NewLine}searchable content");
            }

            using var cancellation = new CancellationTokenSource();
            var progress = new CancelAfterFirstBatchProgress(cancellation);

            var result = NoteSearchIndexService.UpdateIndex(
                testRoot,
                progress,
                cancellation.Token);

            Assert.True(cancellation.IsCancellationRequested);
            Assert.Equal(201, result.TotalFiles);
            Assert.Equal(200, result.UpdatedFiles);

            var searchResult = NoteSearchIndexService.Search(
                testRoot,
                "searchable",
                maxResults: 1_000,
                CancellationToken.None);
            Assert.True(searchResult.IsAvailable);
            Assert.Equal(200, searchResult.Hits.Count);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void Search_WhenAlreadyCancelled_ReturnsCanceledResultWithoutThrowing()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote(
            "Cancelled.md",
            "search cancellation fixture",
            modifiedDaysAgo: 0);
        folder.UpdateIndex();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = NoteSearchIndexService.Search(
            folder.Path,
            "cancellation",
            maxResults: 100,
            cancellation.Token);

        Assert.True(result.IsCanceled);
        Assert.True(result.IsAvailable);
        Assert.Empty(result.Hits);
    }

    [Fact]
    public void Search_WhenDatabaseIsMissing_ReturnsAnUnavailableDiagnostic()
    {
        // Arrange: create a valid index first so this is a read-time failure, not an initial indexing failure.
        using var folder = new SearchTestFolder();
        folder.WriteNote("Searchable.md", "missing index fixture", modifiedDaysAgo: 0);
        folder.UpdateIndex();
        var databasePath = NoteSearchIndexService.GetDatabasePath(folder.Path);
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);

        // Act
        var result = NoteSearchIndexService.Search(
            folder.Path,
            "missing index",
            maxResults: 100,
            CancellationToken.None);

        // Assert: callers receive an actionable reason instead of an indistinguishable false flag.
        Assert.False(result.IsAvailable);
        Assert.Empty(result.Hits);
        Assert.Contains("missing", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Search_WhenDatabaseIsCorrupt_ReturnsTheSqliteDiagnostic()
    {
        // Arrange: replace a completed index with invalid bytes to exercise SQLite's read failure path.
        using var folder = new SearchTestFolder();
        folder.WriteNote("Searchable.md", "corrupt index fixture", modifiedDaysAgo: 0);
        folder.UpdateIndex();
        var databasePath = NoteSearchIndexService.GetDatabasePath(folder.Path);
        SqliteConnection.ClearAllPools();
        File.WriteAllText(databasePath, "this is not a SQLite database");

        // Act
        var result = NoteSearchIndexService.Search(
            folder.Path,
            "corrupt index",
            maxResults: 100,
            CancellationToken.None);

        // Assert: the SQLite failure remains available for the UI and support diagnostics.
        Assert.False(result.IsAvailable);
        Assert.Empty(result.Hits);
        Assert.Contains("SQLite error", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("note_search_data")]
    [InlineData("note_search_content")]
    public void RebuildIndex_RepairsFtsCorruptionWithoutKeepingStaleTerms(string damagedShadowTable)
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("Updated.md", "oldneedle", modifiedDaysAgo: 0);
        folder.UpdateIndex();
        var databasePath = NoteSearchIndexService.GetDatabasePath(folder.Path);
        using (var connection = OpenTestIndex(databasePath))
        using (var damage = connection.CreateCommand())
        {
            damage.CommandText = $"DELETE FROM {damagedShadowTable};";
            damage.ExecuteNonQuery();
        }

        var failed = NoteSearchIndexService.Search(folder.Path, "oldneedle", 10, default);
        Assert.False(failed.IsAvailable);
        Assert.Contains("SQLite error 11", failed.Error, StringComparison.Ordinal);

        folder.WriteNote("Updated.md", "newneedle", modifiedDaysAgo: 0);
        var rebuild = NoteSearchIndexService.UpdateIndex(folder.Path, null, default, forceRebuild: true);

        Assert.Equal(databasePath, rebuild.DatabasePath);
        Assert.Equal(1, rebuild.UpdatedFiles);
        var current = NoteSearchIndexService.Search(folder.Path, "newneedle", 10, default);
        Assert.True(current.IsAvailable, current.Error);
        Assert.Equal("Updated.md", Assert.Single(current.Hits).Name);
        var stale = NoteSearchIndexService.Search(folder.Path, "oldneedle", 10, default);
        Assert.True(stale.IsAvailable, stale.Error);
        Assert.Empty(stale.Hits);
    }

    [Theory]
    [InlineData("note_search", "needle")]
    [InlineData("note_literal_search", "\"version 1.2\"")]
    public void UpdateIndex_RebuildsWhenAnFtsTableIsMissing(string table, string query)
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("Indexed.md", "needle version 1.2", modifiedDaysAgo: 0);
        folder.UpdateIndex();
        using (var connection = OpenTestIndex(NoteSearchIndexService.GetDatabasePath(folder.Path)))
        using (var damage = connection.CreateCommand())
        {
            damage.CommandText = $"DROP TABLE {table};";
            damage.ExecuteNonQuery();
        }

        folder.UpdateIndex();

        Assert.Equal(["Indexed.md"], SearchPaths(folder.Path, query));
    }

    [Fact]
    public void UpdateIndex_RemovesAnInvalidRevisionAndRebuildsTheReadableNotes()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("Malformed.md", "oldneedle", modifiedDaysAgo: 0);
        folder.WriteNote("Valid.md", "goodneedle", modifiedDaysAgo: 0);
        folder.UpdateIndex();
        var path = Path.Combine(folder.Path, "Malformed.md");
        File.WriteAllBytes(path, [0xC3, 0x28]);

        Assert.Equal(1, NoteSearchIndexService.UpdateIndex(folder.Path, null, default).FailedFiles);
        Assert.Empty(SearchPaths(folder.Path, "oldneedle"));
        Assert.Equal(1, NoteSearchIndexService.UpdateIndex(folder.Path, null, default, forceRebuild: true).FailedFiles);
        Assert.Equal(["Valid.md"], SearchPaths(folder.Path, "goodneedle"));

        File.WriteAllText(path, "repairedneedle");
        folder.UpdateIndex();
        Assert.Equal(["Malformed.md"], SearchPaths(folder.Path, "repairedneedle"));
    }

    [Fact]
    public void VaultAndIndexIncludeHiddenNotesButExcludeInfrastructure()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("Hidden.md", "hiddenneedle", modifiedDaysAgo: 0);
        folder.WriteNote(".notes/cache.md", "hiddenneedle", modifiedDaysAgo: 0);
        folder.WriteNote(".note/plugin.md", "hiddenneedle", modifiedDaysAgo: 0);
        folder.WriteNote(".git/internal.md", "hiddenneedle", modifiedDaysAgo: 0);
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(folder.Path, "Hidden.md");
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
        }

        folder.UpdateIndex();

        Assert.Equal(["Hidden.md"], SearchPaths(folder.Path, "hiddenneedle"));
        Assert.Equal("Hidden.md", Assert.Single(MarkdownFolderService.LoadFolder(folder.Path).Notes).FileName);
    }

    [Fact]
    public void RebuildIndex_PublishesAllChangesWithoutInvalidatingAnOpenReadSnapshot()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("Updated.md", "oldneedle", modifiedDaysAgo: 0);
        folder.UpdateIndex();
        using var reader = OpenTestIndex(NoteSearchIndexService.GetDatabasePath(folder.Path));
        using var snapshot = reader.BeginTransaction(deferred: true);
        using var contents = reader.CreateCommand();
        contents.Transaction = snapshot;
        contents.CommandText = "SELECT content FROM note_search;";
        Assert.Equal("oldneedle", contents.ExecuteScalar());

        folder.WriteNote("Updated.md", "newneedle", modifiedDaysAgo: 0);
        NoteSearchIndexService.UpdateIndex(folder.Path, null, default, forceRebuild: true);

        Assert.Equal("oldneedle", contents.ExecuteScalar());
        Assert.Equal(["Updated.md"], SearchPaths(folder.Path, "newneedle"));
        Assert.Empty(SearchPaths(folder.Path, "oldneedle"));
    }

    [Fact]
    public void Search_StrictMode_RequiresEveryTermAndOrdersByModificationTime()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote(
            "Newest.md",
            "project planning alpha",
            modifiedDaysAgo: 1);
        folder.WriteNote(
            "Older.md",
            "project plan beta",
            modifiedDaysAgo: 3);
        folder.WriteNote(
            "Unrelated.md",
            "cooking notes",
            modifiedDaysAgo: 0);
        folder.UpdateIndex();

        var result = NoteSearchIndexService.Search(
            folder.Path,
            "project plan",
            maxResults: 100,
            CancellationToken.None);

        Assert.True(result.IsAvailable);
        Assert.Equal(NoteSearchMode.Strict, result.Mode);
        Assert.Equal(
            ["Newest.md", "Older.md"],
            result.Hits.Select(hit => hit.Name));
    }

    [Fact]
    public void Search_QuotedPhrasesAndLiteralSeparators_ArePreserved()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote(
            Path.Combine("docs", "search.md"),
            """
            # Search

            The quarterly project plan is stored at docs/search.md.
            """,
            modifiedDaysAgo: 1);
        folder.WriteNote(
            "Separated.md",
            "project status followed later by a plan",
            modifiedDaysAgo: 0);
        folder.UpdateIndex();

        var phraseResult = NoteSearchIndexService.Search(
            folder.Path,
            "\"project plan\"",
            maxResults: 100,
            CancellationToken.None);
        var slashResult = NoteSearchIndexService.Search(
            folder.Path,
            "body:docs/search.md",
            maxResults: 100,
            CancellationToken.None);
        var backslashResult = NoteSearchIndexService.Search(
            folder.Path,
            @"path:docs\search.md",
            maxResults: 100,
            CancellationToken.None);

        Assert.Equal(["search.md"], phraseResult.Hits.Select(hit => hit.Name));
        Assert.Equal(["search.md"], slashResult.Hits.Select(hit => hit.Name));
        Assert.Equal(["search.md"], backslashResult.Hits.Select(hit => hit.Name));
    }

    [Fact]
    public void Search_BestMatch_UsesAnyTermUnlessRequiredAndSupportsMatchAll()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote(
            "Project.md",
            "project overview archived",
            modifiedDaysAgo: 3);
        folder.WriteNote(
            "Detailed.md",
            "project beta implementation",
            modifiedDaysAgo: 2);
        folder.WriteNote(
            "BetaOnly.md",
            "beta reference",
            modifiedDaysAgo: 1);
        folder.WriteNote(
            "Unrelated.md",
            "cooking notes",
            modifiedDaysAgo: 0);
        folder.UpdateIndex();

        var ranked = NoteSearchIndexService.Search(
            folder.Path,
            "~ project beta",
            maxResults: 100,
            CancellationToken.None);
        var required = NoteSearchIndexService.Search(
            folder.Path,
            "~ +project beta",
            maxResults: 100,
            CancellationToken.None);
        var excluded = NoteSearchIndexService.Search(
            folder.Path,
            "~ project -beta",
            maxResults: 100,
            CancellationToken.None);
        var globalExclusion = NoteSearchIndexService.Search(
            folder.Path,
            "~ project beta -archived",
            maxResults: 100,
            CancellationToken.None);
        var allRanked = NoteSearchIndexService.Search(
            folder.Path,
            "~ * project",
            maxResults: 100,
            CancellationToken.None);
        var grouped = NoteSearchIndexService.Search(
            folder.Path,
            "(project OR cooking) NOT archived",
            maxResults: 100,
            CancellationToken.None);

        Assert.Equal(
            ["Detailed.md", "Project.md", "BetaOnly.md"],
            ranked.Hits.Select(hit => hit.Name));
        Assert.Equal(
            ["Detailed.md", "Project.md"],
            required.Hits.Select(hit => hit.Name));
        Assert.Equal(["Project.md"], excluded.Hits.Select(hit => hit.Name));
        Assert.Equal(
            ["Detailed.md", "BetaOnly.md"],
            globalExclusion.Hits.Select(hit => hit.Name));
        Assert.Equal(4, allRanked.Hits.Count);
        Assert.Equal(
            ["Project.md", "Detailed.md", "Unrelated.md", "BetaOnly.md"],
            allRanked.Hits.Select(hit => hit.Name));
        Assert.Equal(
            ["Unrelated.md", "Detailed.md"],
            grouped.Hits.Select(hit => hit.Name));
    }

    [Fact]
    public void Search_FieldOperatorsAndWeights_AffectMembershipAndRanking()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote(
            "Priority.md",
            "ordinary body",
            modifiedDaysAgo: 3);
        folder.WriteNote(
            "Body.md",
            """
            tags:
              - active

            priority details
            """,
            modifiedDaysAgo: 1);
        folder.UpdateIndex();

        var name = NoteSearchIndexService.Search(
            folder.Path,
            "name:prior",
            maxResults: 100,
            CancellationToken.None);
        var titleAlias = NoteSearchIndexService.Search(
            folder.Path,
            "title:prior",
            maxResults: 100,
            CancellationToken.None);
        var tag = NoteSearchIndexService.Search(
            folder.Path,
            "tag:active",
            maxResults: 100,
            CancellationToken.None);
        var ranked = NoteSearchIndexService.Search(
            folder.Path,
            "~ priority",
            maxResults: 100,
            CancellationToken.None);

        Assert.Equal(["Priority.md"], name.Hits.Select(hit => hit.Name));
        Assert.Equal(
            ["Priority.md"],
            titleAlias.Hits.Select(hit => hit.Name));
        Assert.Equal(["Body.md"], tag.Hits.Select(hit => hit.Name));
        Assert.Equal("Priority.md", ranked.Hits[0].Name);
    }

    [Fact]
    public void Search_IsCaseAndDiacriticInsensitive()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote(
            "Unicode.md",
            "A CAFÉ project summary",
            modifiedDaysAgo: 1);
        folder.UpdateIndex();

        var result = NoteSearchIndexService.Search(
            folder.Path,
            "cafe",
            maxResults: 100,
            CancellationToken.None);

        Assert.Equal(["Unicode.md"], result.Hits.Select(hit => hit.Name));
    }

    [Fact]
    public void Search_WordIndexUsesTheSameNormalizationAndBoundariesAsTheQuery()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("Underscore.md", "foo_bar ΑΘΉΝΑ θεός 𐐀𐐁", modifiedDaysAgo: 0);
        folder.WriteNote("Space.md", "foo bar", modifiedDaysAgo: 1);
        folder.WriteNote("Hyphen.md", "foo-bar", modifiedDaysAgo: 2);
        folder.UpdateIndex();

        Assert.Equal(["Underscore.md"], SearchPaths(folder.Path, "body:foo_ba"));
        Assert.Equal(["Space.md", "Hyphen.md"], SearchPaths(folder.Path, "body:bar"));
        Assert.Equal(["Underscore.md"], SearchPaths(folder.Path, "body:αθηνα"));
        Assert.Equal(["Underscore.md"], SearchPaths(folder.Path, "body:ΘΕΌΣ"));
        Assert.Equal(["Underscore.md"], SearchPaths(folder.Path, "body:𐐨"));
        Assert.Equal(["Underscore.md"], SearchPaths(folder.Path, "body:\"Αθήνα\""));
    }

    [Fact]
    public void UpdateIndex_RebuildsOlderWordTokenizersEvenWhenTheNotesHaveNotChanged()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("Unicode.md", "Αθήνα", modifiedDaysAgo: 0);
        folder.UpdateIndex();
        using (var connection = OpenTestIndex(NoteSearchIndexService.GetDatabasePath(folder.Path)))
        using (var oldTokenizer = connection.CreateCommand())
        {
            oldTokenizer.CommandText =
                """
                DROP TABLE note_search;
                CREATE VIRTUAL TABLE note_search USING fts5(
                    path UNINDEXED, title, relative_path, tags, content,
                    tokenize = 'unicode61 remove_diacritics 2'
                );
                INSERT INTO note_search SELECT path, title, relative_path, tags, 'Αθήνα' FROM indexed_notes;
                PRAGMA user_version = 5;
                """;
            oldTokenizer.ExecuteNonQuery();
        }

        folder.UpdateIndex();

        Assert.Equal(["Unicode.md"], SearchPaths(folder.Path, "body:αθηνα"));
    }

    [Fact]
    public void Search_EmptyParsedLiteral_ReturnsAnErrorEvenWhenNegated()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("Unrelated.md", "vault content", modifiedDaysAgo: 0);
        folder.UpdateIndex();
        var term = new NoteSearchTerm(string.Empty, NoteSearchField.Body, IsPhrase: true);
        var query = new ParsedNoteSearchQuery(NoteSearchMode.Strict, new NoteSearchNot(term), [], [], "");

        var result = NoteSearchIndexService.Search(folder.Path, query, maxResults: 100, CancellationToken.None);

        Assert.Empty(result.Hits);
        Assert.Contains("must contain a searchable character", result.Error);
    }

    [Fact]
    public void UpdateIndex_CaseDistinctNotesRemainIndependentOnCaseSensitiveVolumes()
    {
        using var folder = new SearchTestFolder();
        // This regression is meaningful only when the test volume permits two case-distinct paths.
        if (!SupportsCaseDistinctPaths(folder.Path))
        {
            return;
        }

        const string upperRelativePath = "A/Note.md";
        const string lowerRelativePath = "a/note.md";
        folder.WriteNote(upperRelativePath, "alpha only", modifiedDaysAgo: 1);
        folder.WriteNote(lowerRelativePath, "beta only", modifiedDaysAgo: 1);
        folder.UpdateIndex();

        Assert.Equal(
            [upperRelativePath],
            SearchPaths(folder.Path, "alpha only"));
        Assert.Equal(
            [lowerRelativePath],
            SearchPaths(folder.Path, "beta only"));

        // Editing the lower-case note must not replace or reclassify its upper-case sibling.
        folder.WriteNote(lowerRelativePath, "beta revised", modifiedDaysAgo: 0);
        folder.UpdateIndex();
        Assert.Empty(SearchPaths(folder.Path, "beta only"));
        Assert.Equal([upperRelativePath], SearchPaths(folder.Path, "alpha only"));

        const string renamedUpperRelativePath = "A/Renamed.md";
        File.Move(
            Path.Combine(folder.Path, upperRelativePath),
            Path.Combine(folder.Path, renamedUpperRelativePath));
        folder.UpdateIndex();
        Assert.Equal(
            [renamedUpperRelativePath],
            SearchPaths(folder.Path, "alpha only"));

        // Deleting one case-distinct path must leave the independently indexed sibling searchable.
        File.Delete(Path.Combine(folder.Path, lowerRelativePath));
        folder.UpdateIndex();
        Assert.Empty(SearchPaths(folder.Path, "beta revised"));
        Assert.Equal(
            [renamedUpperRelativePath],
            SearchPaths(folder.Path, "alpha only"));
    }

    [Fact]
    public void UpdateIndex_DetectsChangedContentEvenWithUnchangedSizeAndTimestamp()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("revision.md", "alphafact", modifiedDaysAgo: 1);
        var path = Path.Combine(folder.Path, "revision.md");
        var timestamp = File.GetLastWriteTimeUtc(path);
        folder.UpdateIndex();

        File.WriteAllText(path, "betafacts");
        File.SetLastWriteTimeUtc(path, timestamp);
        Assert.Equal(1, NoteSearchIndexService.UpdateIndex(folder.Path, null, default).UpdatedFiles);

        Assert.Empty(NoteSearchIndexService.Search(folder.Path, "alphafact", 10, default).Hits);
        Assert.Equal(path, Assert.Single(NoteSearchIndexService.Search(folder.Path, "betafacts", 10, default).Hits).Path);
        Assert.Equal(0, NoteSearchIndexService.UpdateIndex(folder.Path, null, default).UpdatedFiles);
        Assert.Equal(1, NoteSearchIndexService.UpdateIndex(folder.Path, null, default, forceRebuild: true).UpdatedFiles);
    }

    [Theory]
    [InlineData("Report.md", "report.md")]
    [InlineData("Żółć.md", "żółć.md")]
    public void UpdateIndex_CaseOnlyRenameReplacesBothSearchEntries(
        string originalName,
        string renamedName)
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote(originalName, "obsolete marker", modifiedDaysAgo: 1);
        folder.UpdateIndex();
        var original = Path.Combine(folder.Path, originalName);
        var renamed = Path.Combine(folder.Path, renamedName);
        var intermediate = Path.Combine(folder.Path, "rename.tmp");

        File.Move(original, intermediate);
        File.Move(intermediate, renamed);
        folder.UpdateIndex();
        Assert.Equal([renamedName], SearchPaths(folder.Path, "\"obsolete marker\""));

        File.Move(renamed, intermediate);
        File.Move(intermediate, original);
        File.WriteAllText(original, "current marker");
        folder.UpdateIndex();
        Assert.Empty(SearchPaths(folder.Path, "obsolete"));
        Assert.Empty(SearchPaths(folder.Path, "\"obsolete marker\""));
        Assert.Equal([originalName], SearchPaths(folder.Path, "current"));

        File.Delete(original);
        folder.UpdateIndex();
        Assert.Empty(SearchPaths(folder.Path, "current"));
    }

    [Fact]
    public void ConversionStagingIsExcludedFromVaultAndSearch()
    {
        using var folder = new SearchTestFolder();
        var stage = $".notemanager-doc2md-{Guid.NewGuid():N}";
        folder.WriteNote($"{stage}/Private.md", "temporary pipeline marker", modifiedDaysAgo: 0);
        File.WriteAllText(Path.Combine(folder.Path, stage, "Draft.pdf"), "temporary");
        folder.WriteNote("Visible.MD", "![[Draft.pdf]]\npublished marker", modifiedDaysAgo: 0);
        folder.WriteNote(".notemanager-doc2md-examples/example.md", "example note", modifiedDaysAgo: 0);

        var loaded = MarkdownFolderService.LoadFolder(folder.Path);
        Assert.DoesNotContain(loaded.Notes, note => note.FileName == "Private.md");
        var visible = loaded.Notes.Single(note => note.FileName == "Visible.MD");
        var unresolved = Assert.Single(visible.EmbeddedMediaReferences);
        Assert.Null(unresolved.ResolvedPath);
        Assert.Equal("Draft.pdf", unresolved.FileName);

        var discoveredFiles = VaultFileDiscovery.EnumerateFiles(
            folder.Path,
            "*",
            new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            });
        Assert.Contains(discoveredFiles, path => Path.GetFileName(path) == "example.md");
        Assert.DoesNotContain(discoveredFiles, path => Path.GetFileName(path) == "Private.md");

        folder.UpdateIndex();
        Assert.Empty(SearchPaths(folder.Path, "pipeline"));
        Assert.Equal(["Visible.MD"], SearchPaths(folder.Path, "published"));
    }

    [Fact]
    public void UpdateIndex_RebuildsAnOlderDisposableSchema()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote(
            "Migrated.md",
            "schema migration needle",
            modifiedDaysAgo: 1);
        folder.UpdateIndex();
        var databasePath = NoteSearchIndexService.GetDatabasePath(folder.Path);
        using (var connection = new SqliteConnection(
                   new SqliteConnectionStringBuilder
                   {
                       DataSource = databasePath,
                       Pooling = false
                   }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO note_search (path, title, relative_path, tags, content)
                    SELECT path, title, relative_path, tags, 'obsolete marker' FROM indexed_notes;
                INSERT INTO note_literal_search (path, title, relative_path, tags, content)
                    SELECT path, title, relative_path, tags, 'obsolete marker' FROM indexed_notes;
                PRAGMA user_version = 4;
                """;
            command.ExecuteNonQuery();
        }

        folder.UpdateIndex();

        var result = NoteSearchIndexService.Search(
            folder.Path,
            "migration needle",
            maxResults: 100,
            CancellationToken.None);
        using var verification = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
        verification.Open();
        using var versionCommand = verification.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        using var schemaCommand = verification.CreateCommand();
        schemaCommand.CommandText =
            "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'indexed_notes';";

        Assert.Equal(8L, (long)(versionCommand.ExecuteScalar() ?? -1L));
        Assert.Contains(
            "COLLATE BINARY",
            (string)(schemaCommand.ExecuteScalar() ?? string.Empty),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["Migrated.md"], result.Hits.Select(hit => hit.Name));
        Assert.Empty(SearchPaths(folder.Path, "obsolete"));
        Assert.Empty(SearchPaths(folder.Path, "\"obsolete marker\""));
    }

    [Theory]
    [InlineData("title")]
    [InlineData("content_hash")]
    public void MissingMetadataColumnsTriggerRepairEvenWithMatchingCounts(string column)
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("Plan.md", "needle", 0);
        folder.UpdateIndex();
        using (var connection = OpenTestIndex(NoteSearchIndexService.GetDatabasePath(folder.Path)))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"ALTER TABLE indexed_notes RENAME COLUMN {column} TO old_column";
            command.ExecuteNonQuery();
        }
        folder.UpdateIndex();
        Assert.Equal(["Plan.md"], SearchPaths(folder.Path, "needle"));
    }

    [Fact]
    public void ForcedPartialRebuildRetainsTheLastSearchableRevisionOfALockedNote()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("Plan.md", "needle", 0);
        folder.UpdateIndex();
        var path = Path.Combine(folder.Path, "Plan.md");
        using var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var failure = Assert.Throws<NoteSearchIndexService.IncompleteIndexException>(() =>
            NoteSearchIndexService.UpdateIndex(folder.Path, null, default, forceRebuild: true));
        Assert.Equal(path, Assert.Single(failure.Paths));
        var result = NoteSearchIndexService.UpdateIndex(folder.Path, null, default,
            forceRebuild: true, allowPartialRebuild: true);
        Assert.Equal(path, Assert.Single(result.RetryPaths));
        Assert.Equal(["Plan.md"], SearchPaths(folder.Path, "needle"));
    }

    [Fact]
    public void SearchBoundsResultsAndIsolatesInvalidUnicode()
    {
        using var folder = new SearchTestFolder();
        folder.WriteNote("First.md", "one\ufffeneedle", 1);
        folder.WriteNote("Second.md", "needle", 0);
        folder.UpdateIndex();
        var result = NoteSearchIndexService.Search(folder.Path, "needle", 1, default);
        Assert.True(result.HasMoreResults);
        Assert.Equal("Second.md", Assert.Single(result.Hits).Name);
        Assert.Equal(["Second.md", "First.md"], SearchPaths(folder.Path, "needle"));
        Assert.False(NoteSearchQueryParser.Parse("test \ud800").IsValid);
        Assert.False(NoteSearchQueryParser.Parse("\ufffe").IsValid);
        Assert.True(NoteSearchQueryParser.Parse("🙂").IsValid);
    }

    private static SqliteConnection OpenTestIndex(string databasePath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static string[] SearchPaths(string folderPath, string query)
        => NoteSearchIndexService.Search(
                folderPath,
                query,
                maxResults: 100,
                CancellationToken.None)
            .Hits
            .Select(hit => hit.RelativePath)
            .ToArray();

    private static bool SupportsCaseDistinctPaths(string folderPath)
    {
        var probeName = $"case-probe-{Guid.NewGuid():N}";
        var upperPath = Path.Combine(folderPath, probeName.ToUpperInvariant());
        var lowerPath = Path.Combine(folderPath, probeName.ToLowerInvariant());
        try
        {
            File.WriteAllText(upperPath, "upper");
            File.WriteAllText(lowerPath, "lower");
            // Two directory entries prove both case-distinct files can coexist on this exact test volume.
            return Directory.EnumerateFiles(folderPath)
                .Count(path => Path.GetFileName(path).Equals(probeName, StringComparison.OrdinalIgnoreCase)) == 2;
        }
        finally
        {
            File.Delete(upperPath);
            if (!upperPath.Equals(lowerPath, StringComparison.Ordinal))
            {
                File.Delete(lowerPath);
            }
        }
    }

    private sealed class CancelAfterFirstBatchProgress(
        CancellationTokenSource cancellation) : IProgress<NoteSearchIndexProgress>
    {
        public void Report(NoteSearchIndexProgress value)
        {
            if (value.ProcessedFiles >= 200)
            {
                cancellation.Cancel();
            }
        }
    }

    private sealed class SearchTestFolder : IDisposable
    {
        public SearchTestFolder()
        {
            Path = Directory.CreateDirectory(
                System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(),
                    $"NoteManager.SearchTests.{Guid.NewGuid():N}")).FullName;
        }

        public string Path { get; }

        public void WriteNote(
            string relativePath,
            string content,
            int modifiedDaysAgo)
        {
            var path = System.IO.Path.Combine(Path, relativePath);
            Directory.CreateDirectory(
                System.IO.Path.GetDirectoryName(path)
                ?? throw new InvalidOperationException());
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(
                path,
                DateTime.UtcNow.AddDays(-modifiedDaysAgo));
        }

        public void UpdateIndex()
            => NoteSearchIndexService.UpdateIndex(
                Path,
                progress: null,
                CancellationToken.None);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
