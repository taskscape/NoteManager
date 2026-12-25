using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace NoteManager.App.Services;

public sealed record NoteSearchIndexProgress(
    int ProcessedFiles,
    int TotalFiles,
    int UpdatedFiles,
    int RemovedFiles,
    int FailedFiles);

public sealed record NoteSearchIndexResult(
    int TotalFiles,
    int UpdatedFiles,
    int RemovedFiles,
    int FailedFiles,
    string DatabasePath)
{
    internal IReadOnlyList<string> RetryPaths { get; init; } = [];
}

public sealed record NoteSearchHit(
    string Path,
    string Name,
    string RelativePath,
    double RelevanceScore,
    int MatchedPositiveTermCount,
    long ModifiedUtcTicks);

public sealed record NoteSearchQueryResult(
    IReadOnlyList<NoteSearchHit> Hits,
    NoteSearchMode Mode,
    bool IsAvailable,
    string? Error = null,
    bool IsCanceled = false)
{
    public bool IsTemporarilyUnavailable { get; init; }
    public bool HasMoreResults { get; init; }
}

public static class NoteSearchIndexService
{
    private const int BatchSize = 200;
    private const int SqliteBusyErrorCode = 5;
    private const int SqliteLockedErrorCode = 6;
    private const int SqliteCorruptDatabaseErrorCode = 11;
    private const int SqliteNotADatabaseErrorCode = 26;
    private const int SchemaVersion = 8;
    private const string IndexFolderName = ".notes";
    private const string DatabaseFileName = "search.db";
    private static readonly SemaphoreSlim IndexWriter = new(1, 1);

    public static string GetDatabasePath(string folderPath)
        => Path.Combine(Path.GetFullPath(folderPath), IndexFolderName, DatabaseFileName);

    public static NoteSearchIndexResult UpdateIndex(
        string folderPath,
        IProgress<NoteSearchIndexProgress>? progress,
        CancellationToken cancellationToken)
        => UpdateIndex(folderPath, progress, cancellationToken, forceRebuild: false);

    internal static NoteSearchIndexResult UpdateIndex(
        string folderPath,
        IProgress<NoteSearchIndexProgress>? progress,
        CancellationToken cancellationToken,
        bool forceRebuild, bool allowPartialRebuild = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);

        var rootFolder = Path.GetFullPath(folderPath);
        if (!Directory.Exists(rootFolder))
        {
            throw new DirectoryNotFoundException($"Folder not found: {rootFolder}");
        }

        var indexFolder = Path.Combine(rootFolder, IndexFolderName);
        Directory.CreateDirectory(indexFolder);
        var databasePath = Path.Combine(indexFolder, DatabaseFileName);
        try
        {
            IndexWriter.Wait(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(0, 0, 0, 0, databasePath);
        }

        try
        {
            var files = VaultFileDiscovery.EnumerateFiles(rootFolder, "*.md", VaultFileDiscovery.CreateVaultEnumerationOptions())
                .TakeWhile(_ => !cancellationToken.IsCancellationRequested).ToArray();
            if (cancellationToken.IsCancellationRequested)
            {
                return new(0, 0, 0, 0, databasePath);
            }

            if (!forceRebuild)
            {
                try
                {
                    if (!File.Exists(databasePath) || IndexIsConsistent(databasePath))
                    {
                        return UpdateIndexFiles(rootFolder, databasePath, files, progress, cancellationToken, out _);
                    }
                }
                catch (SqliteException exception) when (IsDatabaseCorruption(exception))
                {
                    // The damaged index is derived data. Recover from the notes themselves.
                }
            }

            return RebuildIndex(rootFolder, databasePath, files, progress, cancellationToken, allowPartialRebuild);
        }
        finally
        {
            IndexWriter.Release();
        }
    }

    private static NoteSearchIndexResult UpdateIndexFiles(
        string rootFolder,
        string databasePath,
        string[] files,
        IProgress<NoteSearchIndexProgress>? progress,
        CancellationToken cancellationToken,
        out int temporaryFailures)
    {
        temporaryFailures = 0;
        if (cancellationToken.IsCancellationRequested)
        {
            return new(files.Length, 0, 0, 0, databasePath);
        }

        using var connection = OpenConnection(databasePath, readOnly: false);
        InitializeDatabase(connection);

        var indexedFiles = ReadIndexedFiles(connection, cancellationToken);
        if (cancellationToken.IsCancellationRequested)
        {
            return new NoteSearchIndexResult(files.Length, 0, 0, 0, databasePath);
        }

        // Enumeration supplies the stored spelling. A case-only rename removes
        // the old key, and siblings with distinct spellings remain independent.
        var currentPaths = files.ToHashSet(StringComparer.Ordinal);
        var removedPaths = indexedFiles.Keys
            .Where(path => !currentPaths.Contains(path))
            .ToArray();
        var processedFiles = 0;
        var updatedFiles = 0;
        var removedFiles = 0;
        var failedFiles = 0;
        var retryPaths = new List<string>();

        if (removedPaths.Length > 0)
        {
            using var transaction = connection.BeginTransaction();
            using var deleteSearch = CreateDeleteSearchCommand(connection, transaction);
            using var deleteMetadata = CreateDeleteMetadataCommand(connection, transaction);

            foreach (var path in removedPaths)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return new NoteSearchIndexResult(
                        files.Length,
                        updatedFiles,
                        removedFiles,
                        failedFiles,
                        databasePath);
                }

                DeleteIndexedNote(deleteSearch, deleteMetadata, path);
                removedFiles++;
            }

            transaction.Commit();
        }

        progress?.Report(new NoteSearchIndexProgress(
            processedFiles,
            files.Length,
            updatedFiles,
            removedFiles,
            failedFiles));

        foreach (var batch in files.Chunk(BatchSize))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return new NoteSearchIndexResult(
                    files.Length,
                    updatedFiles,
                    removedFiles,
                    failedFiles,
                    databasePath);
            }

            using var transaction = connection.BeginTransaction();
            using var deleteSearch = CreateDeleteSearchCommand(connection, transaction);
            using var deleteMetadata = CreateDeleteMetadataCommand(connection, transaction);
            using var upsertMetadata = CreateUpsertMetadataCommand(connection, transaction);
            using var insertSearch = CreateInsertSearchCommand(connection, transaction);
            using var insertLiteralSearch =
                CreateInsertLiteralSearchCommand(connection, transaction);

            foreach (var path in batch)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return new NoteSearchIndexResult(
                        files.Length,
                        updatedFiles,
                        removedFiles,
                        failedFiles,
                        databasePath);
                }

                processedFiles++;
                MarkdownFileSnapshot file;
                string markdown;
                try
                {
                    var info = new FileInfo(path);
                    file = new MarkdownFileSnapshot(
                        path,
                        Path.GetRelativePath(rootFolder, path),
                        info.Name,
                        info.LastWriteTimeUtc.Ticks,
                        info.Length);
                    markdown = MarkdownFileRevision.ReadContent(path);
                }
                catch (IOException exception) when (exception is InvalidMarkdownEncodingException or MarkdownFileTooLargeException)
                {
                    failedFiles++;
                    if (indexedFiles.ContainsKey(path))
                    {
                        DeleteIndexedNote(deleteSearch, deleteMetadata, path);
                        removedFiles++;
                    }

                    continue;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Retain the last successful result if the existing file is temporarily unreadable.
                    failedFiles++;
                    temporaryFailures++;
                    retryPaths.Add(path);
                    continue;
                }

                var contentHash = SHA256.HashData(MemoryMarshal.AsBytes(markdown.AsSpan()));
                if (indexedFiles.TryGetValue(path, out var indexed)
                    && indexed.ModifiedUtcTicks == file.ModifiedUtcTicks
                    && indexed.Length == file.Length
                    && contentHash.AsSpan().SequenceEqual(indexed.ContentHash))
                {
                    continue;
                }

                var tags = string.Join(' ', MarkdownMetadataParser.ParseTags(markdown));
                DeleteIndexedNote(deleteSearch, deleteMetadata, path);
                UpsertMetadata(upsertMetadata, file, tags, contentHash);
                InsertSearchDocument(insertSearch, insertLiteralSearch, file, tags, markdown);
                updatedFiles++;
            }

            transaction.Commit();
            progress?.Report(new NoteSearchIndexProgress(
                processedFiles,
                files.Length,
                updatedFiles,
                removedFiles,
                failedFiles));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new NoteSearchIndexResult(
                files.Length,
                updatedFiles,
                removedFiles,
                failedFiles,
                databasePath);
        }

        using (var optimize = connection.CreateCommand())
        {
            optimize.CommandText = "PRAGMA optimize;";
            optimize.ExecuteNonQuery();
        }

        return new NoteSearchIndexResult(
            files.Length,
            updatedFiles,
            removedFiles,
            failedFiles,
            databasePath) { RetryPaths = retryPaths };
    }

    private static NoteSearchIndexResult RebuildIndex(
        string rootFolder,
        string databasePath,
        string[] files,
        IProgress<NoteSearchIndexProgress>? progress,
        CancellationToken cancellationToken, bool allowPartialRebuild)
    {
        var stagingPath = Path.Combine(
            Path.GetDirectoryName(databasePath)!,
            $".search-{Guid.NewGuid():N}.rebuild");
        try
        {
            var result = UpdateIndexFiles(rootFolder, stagingPath, files, progress, cancellationToken,
                    out var temporaryFailures)
                with { DatabasePath = databasePath };
            if (cancellationToken.IsCancellationRequested)
            {
                return result;
            }

            if (temporaryFailures > 0 && !allowPartialRebuild)
            {
                // Restart the scan with a fresh snapshot after contention. A caller
                // can explicitly accept a partial index after its retry budget.
                throw new IncompleteIndexException(result.RetryPaths);
            }

            if (temporaryFailures > 0 && File.Exists(databasePath))
            {
                try
                {
                    if (IndexIsConsistent(databasePath))
                    {
                        // A forced rebuild must not discard the last searchable
                        // revision of a locked note in an otherwise usable index.
                        return UpdateIndexFiles(rootFolder, databasePath, files, progress, cancellationToken, out _);
                    }
                }
                catch (SqliteException error) when (IsDatabaseCorruption(error))
                {
                    // The staged subset is preferable to a corrupt database.
                }
            }

            using (var staged = OpenConnection(stagingPath, readOnly: false))
            using (var validate = staged.CreateCommand())
            {
                validate.CommandText = "PRAGMA quick_check;";
                if (!string.Equals(validate.ExecuteScalar() as string, "ok", StringComparison.Ordinal))
                {
                    throw new IOException("The rebuilt search database did not pass SQLite's integrity check.");
                }

                validate.CommandText =
                    """
                    INSERT INTO note_search(note_search) VALUES('integrity-check');
                    INSERT INTO note_literal_search(note_literal_search) VALUES('integrity-check');
                    """;
                validate.ExecuteNonQuery();
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                PublishRebuiltIndex(stagingPath, databasePath);
            }

            return result;
        }
        finally
        {
            foreach (var path in new[] { stagingPath, stagingPath + "-wal", stagingPath + "-shm", stagingPath + "-journal" })
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // A cleanup failure must leave the rebuild or publication result intact.
                }
            }
        }
    }

    internal sealed class IncompleteIndexException(IReadOnlyList<string> paths)
        : IOException($"The index could not be rebuilt because {paths.Count:N0} Markdown file(s) could not be read.")
    {
        internal IReadOnlyList<string> Paths { get; } = paths;
    }

    private static void PublishRebuiltIndex(string stagingPath, string databasePath)
    {
        if (!File.Exists(databasePath))
        {
            if (HasPendingSqliteJournal(databasePath))
            {
                throw new IOException("The missing search database still has a SQLite journal with possible changes.");
            }

            try
            {
                File.Move(stagingPath, databasePath);
                return;
            }
            catch (IOException) when (File.Exists(databasePath))
            {
                // Another process created the destination after the existence check.
            }
        }

        try
        {
            using var staged = OpenConnection(stagingPath, readOnly: true);
            using var destination = OpenConnection(databasePath, readOnly: false);
            // SQLite copies all rebuilt pages in one database transaction and coordinates with live readers.
            staged.BackupDatabase(destination);
        }
        catch (SqliteException exception) when (IsDatabaseCorruption(exception)
                                               && !HasPendingSqliteJournal(databasePath))
        {
            // A malformed database that SQLite cannot open has no usable journal to preserve.
            File.Move(stagingPath, databasePath, overwrite: true);
        }
    }

    private static bool IsDatabaseCorruption(SqliteException exception)
        => exception.SqliteErrorCode is SqliteCorruptDatabaseErrorCode or SqliteNotADatabaseErrorCode;

    private static bool HasPendingSqliteJournal(string path)
    {
        // A read-only connection can leave an empty WAL and shared-memory index behind.
        // Keep those files for SQLite to manage. Only a journal that may contain pages blocks replacement.
        var wal = new FileInfo(path + "-wal");
        return (wal.Exists && wal.Length != 0) || File.Exists(path + "-journal");
    }

    public static NoteSearchQueryResult Search(
        string folderPath,
        string query,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var parseResult = NoteSearchQueryParser.Parse(query);
        if (!parseResult.IsValid)
        {
            return new NoteSearchQueryResult(
                [],
                NoteSearchMode.Strict,
                IsAvailable: true,
                parseResult.Error);
        }

        return Search(
            folderPath,
            parseResult.Query!,
            maxResults,
            cancellationToken);
    }

    public static NoteSearchQueryResult Search(
        string folderPath,
        ParsedNoteSearchQuery query,
        int maxResults,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResults);

        var databasePath = GetDatabasePath(folderPath);
        if (!File.Exists(databasePath))
        {
            // Preserve the concrete recovery reason so callers can distinguish a missing index from an empty search.
            return new NoteSearchQueryResult(
                [],
                query.Mode,
                IsAvailable: false,
                Error: $"Search index database is missing: {databasePath}");
        }

        if (query.IsEmpty)
        {
            return new NoteSearchQueryResult(
                [],
                query.Mode,
                IsAvailable: true);
        }

        try
        {
            using var connection = OpenConnection(databasePath, readOnly: true);
            using var transaction = connection.BeginTransaction(deferred: true);
            var terms = NoteSearchQueryParser.EnumerateTerms(query.Root)
                .Concat(query.RequiredExpressions.SelectMany(expression => NoteSearchQueryParser.EnumerateTerms(expression)))
                .Concat(query.ExcludedExpressions.SelectMany(expression => NoteSearchQueryParser.EnumerateTerms(expression)))
                .Distinct().ToArray();
            if (terms.Any(term => !term.IsMatchAll && term.Text.Length == 0))
            {
                return new([], query.Mode, IsAvailable: true, Error: "A search term must contain a searchable character");
            }

            // Keep term membership in SQLite's private temporary database. This
            // avoids one managed dictionary per term for the entire vault.
            using var insert = CreateSearchCommand(transaction);
            insert.CommandText = """
                CREATE TEMP TABLE matches(path TEXT, term INTEGER, score REAL,
                    PRIMARY KEY(path, term)) WITHOUT ROWID;
                """;
            insert.ExecuteNonQuery();
            insert.CommandText = "INSERT INTO matches VALUES ($path, $term, $score)";
            insert.Parameters.Add("$path", SqliteType.Text);
            insert.Parameters.Add("$term", SqliteType.Integer);
            insert.Parameters.Add("$score", SqliteType.Real);
            for (var index = 0; index < terms.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var term = terms[index];
                if (term.IsMatchAll)
                {
                    continue;
                }

                using var command = CreateSearchCommand(transaction);
                var word = !term.IsPhrase && NoteSearchQueryParser.IsWordTerm(term.Text);
                if (word)
                {
                    command.CommandText = """
                        SELECT path, title, relative_path, tags, content,
                            bm25(note_search, 0.0, 6.0, 2.0, 4.0, 1.0)
                        FROM note_search WHERE note_search MATCH $query;
                        """;
                    command.Parameters.AddWithValue("$query", CreateWordFtsQuery(term));
                }
                else
                {
                    var like = !term.Text.Contains('%') && !term.Text.Contains('_');
                    var conditions = GetColumnNames(term.Field).Select(column => like
                        ? $"{column} LIKE $pattern" : $"instr({column}, $literal) > 0");
                    command.CommandText = "SELECT path, title, relative_path, tags, content FROM note_literal_search WHERE "
                        + string.Join(" OR ", conditions);
                    command.Parameters.AddWithValue("$literal", term.Text);
                    command.Parameters.AddWithValue("$pattern", $"%{term.Text}%");
                }

                using var reader = command.ExecuteReader();
                insert.Parameters["$term"].Value = index;
                while (reader.Read())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var score = word ? ScoreWordMatch(reader, term) : ScoreLiteralMatch(reader, term);
                    if (score <= 0)
                    {
                        continue;
                    }
                    insert.Parameters["$path"].Value = reader.GetString(0);
                    insert.Parameters["$score"].Value = word ? score + Math.Max(0, -reader.GetDouble(5)) : score;
                    insert.ExecuteNonQuery();
                }
            }

            return RankMatches(transaction, query, terms, maxResults, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CanceledSearchResult(query.Mode);
        }
        catch (SqliteException exception)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return CanceledSearchResult(query.Mode);
            }

            return new NoteSearchQueryResult(
                [],
                query.Mode,
                IsAvailable: false,
                Error: $"SQLite error {exception.SqliteErrorCode}: {exception.Message}")
            {
                IsTemporarilyUnavailable = exception.SqliteErrorCode is SqliteBusyErrorCode or SqliteLockedErrorCode
            };
        }
    }

    private static NoteSearchQueryResult CanceledSearchResult(NoteSearchMode mode)
        => new(
            [],
            mode,
            IsAvailable: true,
            IsCanceled: true);

    private static bool IndexIsConsistent(string databasePath)
    {
        using var connection = OpenConnection(databasePath, readOnly: true);
        using var snapshot = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = snapshot;
        command.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt32(command.ExecuteScalar()) != SchemaVersion)
        {
            return false;
        }

        command.CommandText = """
            SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND
                (name = 'indexed_notes' OR
                 (name IN ('note_search', 'note_literal_search') AND sql LIKE '%USING fts5(%'));
            """;
        if (Convert.ToInt32(command.ExecuteScalar()) != 3)
        {
            return false;
        }

        // Verify the exact columns readers and writers depend on before accepting
        // a database with matching version and row counts.
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM pragma_table_info('indexed_notes')
                       WHERE name IN ('path','relative_path','title','tags','modified_utc_ticks','file_length','content_hash')) = 7
               AND (SELECT COUNT(*) FROM pragma_table_info('note_search')
                       WHERE name IN ('path','title','relative_path','tags','content')) = 5
               AND (SELECT COUNT(*) FROM pragma_table_info('note_literal_search')
                       WHERE name IN ('path','title','relative_path','tags','content')) = 5
               AND (SELECT COUNT(*) FROM indexed_notes) = (SELECT COUNT(*) FROM note_search)
               AND (SELECT COUNT(*) FROM indexed_notes) = (SELECT COUNT(*) FROM note_literal_search)
               AND NOT EXISTS (SELECT path FROM indexed_notes EXCEPT SELECT path FROM note_search)
               AND NOT EXISTS (SELECT path FROM indexed_notes EXCEPT SELECT path FROM note_literal_search);
            """;
        try
        {
            return Convert.ToInt32(command.ExecuteScalar()) == 1;
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 1)
        {
            // A malformed derived table may have the expected name but lack the required columns.
            return false;
        }
    }

    private static SqliteConnection OpenConnection(string databasePath, bool readOnly)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            DefaultTimeout = readOnly ? 3 : 5,
            Pooling = false
        };
        var connection = new SqliteConnection(builder.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void InitializeDatabase(SqliteConnection connection)
    {
        using (var configure = connection.CreateCommand())
        {
            configure.CommandText =
                """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 5000;
                """;
            configure.ExecuteNonQuery();
        }

        using var transaction = connection.BeginTransaction();
        using (var versionCommand = connection.CreateCommand())
        {
            versionCommand.Transaction = transaction;
            versionCommand.CommandText = "PRAGMA user_version;";
            var currentVersion = Convert.ToInt32(versionCommand.ExecuteScalar());
            if (currentVersion != SchemaVersion)
            {
                using var rebuild = connection.CreateCommand();
                rebuild.Transaction = transaction;
                rebuild.CommandText =
                    """
                    DROP TABLE IF EXISTS note_search;
                    DROP TABLE IF EXISTS note_literal_search;
                    DROP TABLE IF EXISTS indexed_notes;
                    """;
                rebuild.ExecuteNonQuery();
            }
        }

        using var create = connection.CreateCommand();
        create.Transaction = transaction;
        create.CommandText =
            $"""
            CREATE TABLE IF NOT EXISTS indexed_notes (
                path TEXT PRIMARY KEY COLLATE BINARY,
                relative_path TEXT NOT NULL,
                title TEXT NOT NULL,
                tags TEXT NOT NULL,
                modified_utc_ticks INTEGER NOT NULL,
                file_length INTEGER NOT NULL,
                content_hash BLOB NOT NULL
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS note_search USING fts5(
                path UNINDEXED,
                title,
                relative_path,
                tags,
                content,
                tokenize = "unicode61 remove_diacritics 0 categories 'L* N*' tokenchars '_'"
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS note_literal_search USING fts5(
                path UNINDEXED,
                title,
                relative_path,
                tags,
                content,
                tokenize = 'trigram'
            );

            PRAGMA user_version = {SchemaVersion};
            """;
        create.ExecuteNonQuery();
        transaction.Commit();
    }

    private static Dictionary<string, IndexedFileSnapshot> ReadIndexedFiles(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT path, modified_utc_ticks, file_length, content_hash FROM indexed_notes;";

        var indexed = new Dictionary<string, IndexedFileSnapshot>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            indexed[reader.GetString(0)] = new IndexedFileSnapshot(
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetFieldValue<byte[]>(3));
        }

        return indexed;
    }

    private static SqliteCommand CreateDeleteSearchCommand(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            DELETE FROM note_search WHERE path = $path;
            DELETE FROM note_literal_search WHERE path = $path;
            """;
        command.Parameters.Add("$path", SqliteType.Text);
        return command;
    }

    private static SqliteCommand CreateDeleteMetadataCommand(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM indexed_notes WHERE path = $path;";
        command.Parameters.Add("$path", SqliteType.Text);
        return command;
    }

    private static SqliteCommand CreateUpsertMetadataCommand(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO indexed_notes (
                path,
                relative_path,
                title,
                tags,
                modified_utc_ticks,
                file_length,
                content_hash
            )
            VALUES (
                $path,
                $relativePath,
                $title,
                $tags,
                $modifiedUtcTicks,
                $fileLength,
                $contentHash
            );
            """;
        command.Parameters.Add("$path", SqliteType.Text);
        command.Parameters.Add("$relativePath", SqliteType.Text);
        command.Parameters.Add("$title", SqliteType.Text);
        command.Parameters.Add("$tags", SqliteType.Text);
        command.Parameters.Add("$modifiedUtcTicks", SqliteType.Integer);
        command.Parameters.Add("$fileLength", SqliteType.Integer);
        command.Parameters.Add("$contentHash", SqliteType.Blob);
        return command;
    }

    private static SqliteCommand CreateInsertSearchCommand(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO note_search (
                path,
                title,
                relative_path,
                tags,
                content
            )
            VALUES (
                $path,
                $title,
                $relativePath,
                $tags,
                $content
            );
            """;
        command.Parameters.Add("$path", SqliteType.Text);
        command.Parameters.Add("$title", SqliteType.Text);
        command.Parameters.Add("$relativePath", SqliteType.Text);
        command.Parameters.Add("$tags", SqliteType.Text);
        command.Parameters.Add("$content", SqliteType.Text);
        return command;
    }

    private static SqliteCommand CreateInsertLiteralSearchCommand(
        SqliteConnection connection,
        SqliteTransaction transaction)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO note_literal_search (
                path,
                title,
                relative_path,
                tags,
                content
            )
            VALUES (
                $path,
                $title,
                $relativePath,
                $tags,
                $content
            );
            """;
        command.Parameters.Add("$path", SqliteType.Text);
        command.Parameters.Add("$title", SqliteType.Text);
        command.Parameters.Add("$relativePath", SqliteType.Text);
        command.Parameters.Add("$tags", SqliteType.Text);
        command.Parameters.Add("$content", SqliteType.Text);
        return command;
    }

    private static void DeleteIndexedNote(
        SqliteCommand deleteSearch,
        SqliteCommand deleteMetadata,
        string path)
    {
        deleteSearch.Parameters["$path"].Value = path;
        deleteSearch.ExecuteNonQuery();
        deleteMetadata.Parameters["$path"].Value = path;
        deleteMetadata.ExecuteNonQuery();
    }

    private static void UpsertMetadata(
        SqliteCommand command,
        MarkdownFileSnapshot file,
        string tags,
        byte[] contentHash)
    {
        command.Parameters["$path"].Value = file.FullPath;
        command.Parameters["$relativePath"].Value = file.RelativePath;
        command.Parameters["$title"].Value = file.Title;
        command.Parameters["$tags"].Value = tags;
        command.Parameters["$modifiedUtcTicks"].Value = file.ModifiedUtcTicks;
        command.Parameters["$fileLength"].Value = file.Length;
        command.Parameters["$contentHash"].Value = contentHash;
        command.ExecuteNonQuery();
    }

    private static void InsertSearchDocument(
        SqliteCommand command,
        SqliteCommand literalCommand,
        MarkdownFileSnapshot file,
        string tags,
        string markdown)
    {
        // U+FFFE can be decoded from UTF-8 but rejected by Unicode normalization.
        // Treat it like a separator in the derived index, preserving the source bytes.
        static string Normalize(string value) => NoteSearchQueryParser.NormalizeLiteral(value.Replace('\uFFFE', ' '));
        var title = Normalize(file.Title);
        var relativePath = Normalize(file.RelativePath);
        var normalizedTags = Normalize(tags);
        var content = Normalize(markdown);

        command.Parameters["$path"].Value = file.FullPath;
        command.Parameters["$title"].Value = title;
        command.Parameters["$relativePath"].Value = relativePath;
        command.Parameters["$tags"].Value = normalizedTags;
        command.Parameters["$content"].Value = content;
        command.ExecuteNonQuery();

        literalCommand.Parameters["$path"].Value = file.FullPath;
        literalCommand.Parameters["$title"].Value = title;
        literalCommand.Parameters["$relativePath"].Value = relativePath;
        literalCommand.Parameters["$tags"].Value = normalizedTags;
        literalCommand.Parameters["$content"].Value = content;
        literalCommand.ExecuteNonQuery();
    }

    private static NoteSearchQueryResult RankMatches(SqliteTransaction transaction, ParsedNoteSearchQuery query,
        NoteSearchTerm[] terms, int maxResults, CancellationToken token)
    {
        var positive = NoteSearchQueryParser.EnumerateTerms(query.Root, includeNegated: false)
            .Concat(query.RequiredExpressions.SelectMany(expression =>
                NoteSearchQueryParser.EnumerateTerms(expression, includeNegated: false)))
            .Where(term => !term.IsMatchAll).Distinct().ToArray();
        using var command = CreateSearchCommand(transaction);
        // Negation and match-all can match a note with no positive term rows.
        var join = terms.Any(term => term.IsMatchAll) || query.ExcludedExpressions.Count > 0
            ? "LEFT JOIN" : "INNER JOIN";
        command.CommandText = $"""
            SELECT n.path, n.title, n.relative_path, n.modified_utc_ticks, m.term, m.score
            FROM indexed_notes n {join} matches m ON m.path = n.path
            ORDER BY n.path;
            """;
        using var reader = command.ExecuteReader();
        var scores = new Dictionary<NoteSearchTerm, double>();
        var hits = new SortedSet<NoteSearchHit>(Comparer<NoteSearchHit>.Create(Compare));
        var hasMore = false;
        var hasRow = reader.Read();
        while (hasRow)
        {
            token.ThrowIfCancellationRequested();
            var path = reader.GetString(0);
            var name = reader.GetString(1);
            var relative = reader.GetString(2);
            var modified = reader.GetInt64(3);
            scores.Clear();
            do
            {
                if (!reader.IsDBNull(4))
                {
                    scores[terms[reader.GetInt32(4)]] = reader.GetDouble(5);
                }
                hasRow = reader.Read();
            } while (hasRow && reader.GetString(0) == path);

            if (!Evaluate(query.Root!, scores)
                || query.RequiredExpressions.Any(required => !Evaluate(required, scores))
                || query.ExcludedExpressions.Any(excluded => Evaluate(excluded, scores)))
            {
                continue;
            }

            var matched = 0;
            var relevance = 0d;
            foreach (var term in positive)
            {
                if (scores.TryGetValue(term, out var score))
                {
                    matched++;
                    relevance += score;
                }
            }
            relevance += matched * 10 + CountSatisfiedAndGroups(query.Root!, scores) * 0.25;
            hits.Add(new(path, name, relative, relevance, matched, modified));
            if (hits.Count > maxResults)
            {
                hits.Remove(hits.Max!);
                hasMore = true;
            }
        }

        return new(hits.ToArray(), query.Mode, IsAvailable: true) { HasMoreResults = hasMore };

        int Compare(NoteSearchHit left, NoteSearchHit right)
        {
            var order = 0;
            if (query.Mode == NoteSearchMode.BestMatch)
            {
                order = right.RelevanceScore.CompareTo(left.RelevanceScore);
                if (order == 0)
                {
                    order = right.MatchedPositiveTermCount.CompareTo(left.MatchedPositiveTermCount);
                }
            }
            if (order == 0) order = right.ModifiedUtcTicks.CompareTo(left.ModifiedUtcTicks);
            if (order == 0) order = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            if (order == 0) order = StringComparer.OrdinalIgnoreCase.Compare(left.RelativePath, right.RelativePath);
            // Case-distinct siblings must never collapse in the bounded set.
            return order != 0 ? order : StringComparer.Ordinal.Compare(left.Path, right.Path);
        }
    }

    private static SqliteCommand CreateSearchCommand(SqliteTransaction transaction)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = 3;
        return command;
    }

    private static string CreateWordFtsQuery(NoteSearchTerm term)
    {
        var escaped = term.Text.Replace("\"", "\"\"");
        var expression = $"\"{escaped}\"*";
        var column = GetColumnName(term.Field);
        return column is null
            ? expression
            : $"{column} : {expression}";
    }

    private static double ScoreWordMatch(
        SqliteDataReader reader,
        NoteSearchTerm term)
    {
        var score = 0d;
        foreach (var field in GetFieldValues(reader, term.Field))
        {
            var occurrences = CountWordPrefixOccurrences(field.Text, term.Text, out var hasExactMatch);
            if (occurrences == 0)
            {
                continue;
            }

            var frequencyMultiplier =
                1 + Math.Min(occurrences - 1, 2) * 0.15;
            var exactMultiplier = hasExactMatch ? 1.25 : 1;
            score += field.Weight * frequencyMultiplier * exactMultiplier;
        }

        return score;
    }

    private static double ScoreLiteralMatch(
        SqliteDataReader reader,
        NoteSearchTerm term)
    {
        var score = 0d;
        foreach (var field in GetFieldValues(reader, term.Field))
        {
            var occurrences = CountLiteralOccurrences(field.Text, term.Text);
            if (occurrences == 0)
            {
                continue;
            }

            var frequencyMultiplier =
                1 + Math.Min(occurrences - 1, 2) * 0.15;
            score += field.Weight * frequencyMultiplier;
        }

        return score * (term.IsPhrase ? 2 : 1.5);
    }

    private static int CountWordPrefixOccurrences(
        string text,
        string term,
        out bool hasExactMatch)
    {
        var count = 0;
        hasExactMatch = false;
        var index = 0;
        while (index < text.Length)
        {
            var start = index;
            while (index < text.Length)
            {
                var character = Rune.GetRuneAt(text, index);
                if (!NoteSearchQueryParser.IsWordCharacter(character))
                {
                    break;
                }

                index += character.Utf16SequenceLength;
            }

            var word = text.AsSpan(start, index - start);
            if (word.StartsWith(term, StringComparison.Ordinal))
            {
                count++;
                hasExactMatch |= word.Length == term.Length;
            }

            if (index < text.Length)
            {
                index += Rune.GetRuneAt(text, index).Utf16SequenceLength;
            }
        }

        return count;
    }

    private static int CountLiteralOccurrences(string text, string term)
    {
        var count = 0;
        var start = 0;
        while (start <= text.Length - term.Length)
        {
            var index = text.IndexOf(term, start, StringComparison.Ordinal);
            if (index < 0)
            {
                break;
            }

            count++;
            start = index + term.Length;
        }

        return count;
    }

    private static IReadOnlyList<string> GetColumnNames(NoteSearchField field)
        => field switch
        {
            NoteSearchField.Name => ["title"],
            NoteSearchField.Tag => ["tags"],
            NoteSearchField.Path => ["relative_path"],
            NoteSearchField.Body => ["content"],
            _ => ["title", "relative_path", "tags", "content"]
        };

    private static string? GetColumnName(NoteSearchField field)
        => field switch
        {
            NoteSearchField.Name => "title",
            NoteSearchField.Tag => "tags",
            NoteSearchField.Path => "relative_path",
            NoteSearchField.Body => "content",
            _ => null
        };

    private static IEnumerable<SearchFieldValue> GetFieldValues(
        SqliteDataReader reader,
        NoteSearchField field)
    {
        if (field is NoteSearchField.Any or NoteSearchField.Name)
        {
            yield return new SearchFieldValue(reader.GetString(1), 6);
        }

        if (field is NoteSearchField.Any or NoteSearchField.Path)
        {
            yield return new SearchFieldValue(reader.GetString(2), 2);
        }

        if (field is NoteSearchField.Any or NoteSearchField.Tag)
        {
            yield return new SearchFieldValue(reader.GetString(3), 4);
        }

        if (field is NoteSearchField.Any or NoteSearchField.Body)
        {
            yield return new SearchFieldValue(reader.GetString(4), 1);
        }
    }

    private static bool Evaluate(
        NoteSearchExpression expression,
        IReadOnlyDictionary<NoteSearchTerm, double> matches)
        => expression switch
        {
            NoteSearchTerm term => term.IsMatchAll || matches.ContainsKey(term),
            NoteSearchAnd and => Evaluate(and.Left, matches)
                                 && Evaluate(and.Right, matches),
            NoteSearchOr or => Evaluate(or.Left, matches)
                               || Evaluate(or.Right, matches),
            NoteSearchNot not => !Evaluate(not.Operand, matches),
            _ => false
        };

    private static int CountSatisfiedAndGroups(
        NoteSearchExpression expression,
        IReadOnlyDictionary<NoteSearchTerm, double> matches)
        => expression switch
        {
            NoteSearchAnd and =>
                (Evaluate(and.Left, matches)
                 && Evaluate(and.Right, matches)
                    ? 1
                    : 0)
                + CountSatisfiedAndGroups(and.Left, matches)
                + CountSatisfiedAndGroups(and.Right, matches),
            NoteSearchOr or =>
                CountSatisfiedAndGroups(or.Left, matches)
                + CountSatisfiedAndGroups(or.Right, matches),
            NoteSearchNot not =>
                CountSatisfiedAndGroups(not.Operand, matches),
            _ => 0
        };

    private sealed record MarkdownFileSnapshot(
        string FullPath,
        string RelativePath,
        string Title,
        long ModifiedUtcTicks,
        long Length);

    private sealed record IndexedFileSnapshot(
        long ModifiedUtcTicks,
        long Length,
        byte[] ContentHash);

    private sealed record SearchFieldValue(string Text, double Weight);

}
