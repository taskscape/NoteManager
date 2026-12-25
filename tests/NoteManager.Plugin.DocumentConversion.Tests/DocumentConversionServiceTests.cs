using System.Diagnostics;
using System.Text;
using NoteManager.App.Services;
using NoteManager.Plugins;
using Xunit;

namespace NoteManager.Plugin.DocumentConversion.Tests;

[Trait("Category", "Unit")]
public sealed class DocumentConversionServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConvertPendingAsync_EmptyScanHonorsCancellation(bool cancelBeforeStart)
    {
        using var folder = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "existing.md"), "# Existing note");
        using var cancellation = new CancellationTokenSource();
        if (cancelBeforeStart)
        {
            cancellation.Cancel();
        }

        var statuses = new List<string>();
        var context = CreateContext(folder.Path, status =>
        {
            statuses.Add(status);
            if (status.StartsWith("Checking for documents", StringComparison.Ordinal))
            {
                cancellation.Cancel();
            }
        });
        var runner = new StubRunner((_, _) => throw new InvalidOperationException("Nothing should be converted."));
        var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ConvertPendingAsync(context, cancellation.Token));

        Assert.DoesNotContain(statuses, status => status.StartsWith("Document conversion complete", StringComparison.Ordinal));
        if (cancelBeforeStart)
        {
            Assert.Empty(statuses);
            Assert.False(Directory.Exists(context.ConfigurationDirectory));
        }

        // The lock is also released if a scan is cancelled during discovery.
        Assert.True((await service.ConvertPendingAsync(context with { ReportStatus = _ => { } })).Succeeded);
    }

    [Theory]
    [InlineData("EFBBBFFF")]
    [InlineData("FFFE00D8")]
    [InlineData("FFFE000000001100")]
    public async Task ConvertPendingAsync_ContinuesAfterMalformedBomText(string hexadecimalBytes)
    {
        using var folder = new TemporaryFolder();
        var badInput = Path.Combine(folder.Path, "malformed.TXT");
        var goodInput = Path.Combine(folder.Path, "healthy.txt");
        File.WriteAllBytes(badInput, Convert.FromHexString(hexadecimalBytes));
        File.WriteAllText(goodInput, "healthy");
        File.SetLastWriteTimeUtc(goodInput, DateTime.UtcNow.AddMinutes(-1));
        var statuses = new List<string>();
        var context = CreateContext(folder.Path, statuses.Add);
        var runner = new StubRunner((input, output) =>
        {
            Assert.Equal("healthy.txt", Path.GetFileName(input));
            File.WriteAllText(output, "converted");
            return SuccessResult();
        });

        var result = await new DocumentConversionService(
            runner, new DocumentConversionLog(context.ConfigurationDirectory), new()).ConvertPendingAsync(context);

        Assert.False(result.Succeeded);
        Assert.Equal(1, result.Failures);
        Assert.Equal(1, result.Converted);
        Assert.Contains(statuses, status => status.Contains("malformed.TXT") && status.Contains("not valid UTF-8"));
        Assert.False(File.Exists(Path.ChangeExtension(badInput, ".md")));
        Assert.True(File.Exists(Path.ChangeExtension(goodInput, ".md")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConvertPendingAsync_KeepsStagePrivateDuringOverlappingVaultScan(bool publishes)
    {
        using var folder = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "report.txt"), "source");
        var abandoned = Directory.CreateDirectory(Path.Combine(folder.Path, $".notemanager-doc2md-{Guid.NewGuid():N}"));
        File.WriteAllText(Path.Combine(abandoned.FullName, "orphan.txt"), "old converter input");
        File.WriteAllText(Path.Combine(abandoned.FullName, "orphan.md"), "<!-- notemanager-conversion-source: ../report.txt -->");
        var refreshCount = 0;
        var context = CreateContext(folder.Path, refreshDocumentsAsync: _ =>
        {
            refreshCount++;
            Assert.Equal("report.md", Assert.Single(MarkdownFolderService.LoadFolder(folder.Path).Notes).FileName);
            return Task.CompletedTask;
        });
        var runner = new StubRunner((input, output) =>
        {
            Assert.Equal("report.txt", Path.GetFileName(input));
            File.WriteAllText(output, "partial Markdown");
            Assert.Empty(MarkdownFolderService.LoadFolder(folder.Path).Notes);
            return publishes ? SuccessResult() : FailureResult();
        });

        var result = await new DocumentConversionService(
            runner, new DocumentConversionLog(context.ConfigurationDirectory), new()).ConvertPendingAsync(context);

        Assert.Equal(1, result.Total);
        Assert.Equal(publishes, result.Succeeded);
        Assert.Equal(publishes ? 1 : 0, refreshCount);
        Assert.Equal(publishes, File.Exists(Path.Combine(folder.Path, "report.md")));
    }

    [Fact]
    public async Task FindPendingDocuments_PreservesCaseDistinctInputsAndConversionMarkers()
    {
        using var folder = new TemporaryFolder();
        var nested = Directory.CreateDirectory(Path.Combine(folder.Path, "nested")).FullName;
        if (OperatingSystem.IsWindows())
        {
            var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "fsutil.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in new[] { "file", "SetCaseSensitiveInfo", nested, "enable" })
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var enableCaseSensitivity = Process.Start(startInfo);
            enableCaseSensitivity!.WaitForExit();
        }

        if (FileSystemPathIdentity.GetComparer(nested) == StringComparer.OrdinalIgnoreCase)
        {
            return;
        }

        var upper = Path.Combine(nested, "Report.txt");
        var lower = Path.Combine(nested, "report.txt");
        File.WriteAllText(upper, "upper");
        File.WriteAllText(lower, "lower");
        Assert.Equal(2, (await DocumentConversionService.FindPendingDocumentsAsync(folder.Path, recursive: true)).Count);
        var marker = Path.Combine(folder.Path, "Renamed.md");
        File.WriteAllText(marker, "<!-- notemanager-conversion-source: NESTED/report.txt -->");
        if (!File.Exists(Path.Combine(folder.Path, "NESTED", "report.txt")))
        {
            Assert.Equal(2, (await DocumentConversionService.FindPendingDocumentsAsync(folder.Path, recursive: true)).Count);
            File.WriteAllText(marker, "<!-- notemanager-conversion-source: nested/report.txt -->");
        }

        var pending = Assert.Single(await DocumentConversionService.FindPendingDocumentsAsync(folder.Path, recursive: true));

        Assert.Equal(upper, pending.InputPath);
        Assert.Equal(Path.ChangeExtension(upper, ".md"), pending.OutputPath);
        Assert.Equal("upper", File.ReadAllText(pending.InputPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConvertPendingAsync_ContinuesWithUnavailableLog(bool logFailsDuringBatch)
    {
        using var folder = new TemporaryFolder();
        var pendingFailure = Path.Combine(folder.Path, "bad.txt");
        var pendingSuccess = Path.Combine(folder.Path, "good.txt");
        File.WriteAllText(pendingFailure, "bad");
        File.WriteAllText(pendingSuccess, "good");
        File.SetLastWriteTimeUtc(pendingSuccess, DateTime.UtcNow.AddMinutes(-1));
        var statuses = new List<string>();
        var context = CreateContext(folder.Path, statuses.Add);
        Directory.CreateDirectory(context.ConfigurationDirectory);
        var logPath = Path.Combine(context.ConfigurationDirectory, "logs");
        if (!logFailsDuringBatch)
        {
            File.WriteAllText(logPath, "log folder unavailable");
        }

        var runner = new StubRunner((input, output) =>
        {
            if (Path.GetFileName(input) == "bad.txt")
            {
                if (logFailsDuringBatch)
                {
                    Directory.Move(logPath, Path.Combine(context.ConfigurationDirectory, "logs-before-failure"));
                    File.WriteAllText(logPath, "log folder became unavailable");
                }

                return FailureResult();
            }

            File.WriteAllText(output, "converted");
            return SuccessResult();
        });

        var result = await new DocumentConversionService(
            runner, new DocumentConversionLog(context.ConfigurationDirectory), new()).ConvertPendingAsync(context);

        Assert.Equal(1, result.Failures);
        Assert.Equal(1, result.Converted);
        Assert.Contains(statuses, status => status.Contains("failed for 'bad.txt'"));
        Assert.Equal(result.Message, statuses[^1]);
        Assert.True(File.Exists(Path.ChangeExtension(pendingSuccess, ".md")));
    }

    [Fact]
    public async Task ConvertPendingAsync_PreservesSuccessfulOutputAndLeavesSharedTemporaryFilesUntouched()
    {
        using var folder = new TemporaryFolder();
        var olderInput = Path.Combine(folder.Path, "older.txt");
        var newerInput = Path.Combine(folder.Path, "newer.txt");
        File.WriteAllText(olderInput, "older");
        File.WriteAllText(newerInput, "newer");
        File.SetLastWriteTimeUtc(olderInput, DateTime.UtcNow.AddMinutes(-5));
        File.SetLastWriteTimeUtc(newerInput, DateTime.UtcNow);
        var existingTemporaryOutput = Path.Combine(
            folder.Path,
            $".doc2md-{Guid.NewGuid():N}.tmp");
        File.WriteAllText(existingTemporaryOutput, "unrelated");
        var attemptedInputs = new List<string>();
        var runner = new StubRunner((input, output) =>
        {
            attemptedInputs.Add(input);
            // Text sources are staged before conversion, so the filename identifies the source under test.
            if (Path.GetFileName(input).Equals(
                    Path.GetFileName(newerInput),
                    StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllText(output, "converted");
                return SuccessResult();
            }

            File.WriteAllText(output, "partial");
            File.WriteAllText(
                Path.Combine(folder.Path, $".doc2md-{Guid.NewGuid():N}.tmp"),
                "partial");
            return FailureResult();
        });
        var context = CreateContext(folder.Path);

        var result = await new DocumentConversionService(
            runner,
            new DocumentConversionLog(context.ConfigurationDirectory),
            new DocumentConversionOptions()).ConvertPendingAsync(context);

        Assert.False(result.Succeeded);
        Assert.Equal(1, result.Converted);
        Assert.Equal(1, result.Failures);
        Assert.Equal("newer.txt", Path.GetFileName(attemptedInputs[0]));
        // Generated content keeps the converter payload before the durable source marker appended during publication.
        Assert.StartsWith("converted", File.ReadAllText(Path.ChangeExtension(newerInput, ".md")));
        Assert.False(File.Exists(Path.ChangeExtension(olderInput, ".md")));
        Assert.True(File.Exists(existingTemporaryOutput));
        // Shared temporary names do not establish ownership, so both existing and newly appearing files survive.
        Assert.Equal(2, Directory.EnumerateFiles(folder.Path, ".doc2md-*.tmp").Count());
    }

    [Fact]
    public async Task ConvertPendingAsync_ProcessesOtherDocumentsAfterStagingFails()
    {
        using var folder = new TemporaryFolder();
        var stagingParent = Directory.CreateDirectory(Path.Combine(folder.Path, "unavailable")).FullName;
        var affected = Path.Combine(stagingParent, "newest.pdf");
        var unaffected = Path.Combine(folder.Path, "other.pdf");
        File.WriteAllText(affected, "PDF fixture");
        File.WriteAllText(unaffected, "Other PDF fixture");
        File.SetLastWriteTimeUtc(unaffected, DateTime.UtcNow.AddMinutes(-5));
        var context = CreateContext(folder.Path, status =>
        {
            if (status.StartsWith("Converting document 1 ", StringComparison.Ordinal))
            {
                Directory.Move(stagingParent, Path.Combine(folder.Path, "moved"));
                File.WriteAllText(stagingParent, "This path now contains a file");
            }
        });
        var runner = new StubRunner((input, output) =>
        {
            Assert.Equal(Path.GetFileName(unaffected), Path.GetFileName(input));
            Assert.Equal("Other PDF fixture", File.ReadAllText(input));
            File.WriteAllText(output, "converted content");
            return SuccessResult();
        });

        var result = await new DocumentConversionService(
            runner, new DocumentConversionLog(context.ConfigurationDirectory), new DocumentConversionOptions())
            .ConvertPendingAsync(context);

        Assert.Equal(1, result.Failures);
        Assert.Equal(1, result.Converted);
        Assert.StartsWith("converted content", File.ReadAllText(Path.ChangeExtension(unaffected, ".md")));
    }

    [Theory]
    [InlineData("<!-- unfinished")]
    [InlineData("<pre>unfinished")]
    [InlineData("> ```\n> unfinished")]
    public async Task ConvertPendingAsync_UnfinishedMarkupKeepsAnActiveMarkerAfterRename(string unfinished)
    {
        using var folder = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "report.pdf"), "pdf");
        var context = CreateContext(folder.Path);
        var runner = new StubRunner((_, output) =>
        {
            File.WriteAllText(output, "extracted\n\n" + unfinished, Encoding.Unicode);
            return SuccessResult();
        });
        var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());
        var first = await service.ConvertPendingAsync(context);
        Assert.Equal(1, first.Converted);
        var renamed = Path.Combine(folder.Path, "renamed.md");
        File.Move(Path.Combine(folder.Path, "report.md"), renamed);
        var text = File.ReadAllText(renamed);
        Assert.EndsWith(unfinished, text);
        Assert.Equal(["report.pdf"], MarkdownMetadataParser.ParseDocumentConversionSourceReferences(text));
        Assert.Equal(["./report.pdf"], MarkdownMetadataParser.ParseInlineEmbeddedMediaEmbeds(text));
        Assert.Equal(0, (await service.ConvertPendingAsync(context)).Converted);
    }

    [Fact]
    public async Task ConvertPendingAsync_RejectsOversizedTextAndContinues()
    {
        using var folder = new TemporaryFolder();
        using (var large = File.Create(Path.Combine(folder.Path, "large.txt")))
        {
            large.SetLength(64L * 1024 * 1024 + 1);
        }

        File.WriteAllText(Path.Combine(folder.Path, "valid.txt"), "valid");
        var context = CreateContext(folder.Path);
        var runner = new StubRunner((input, output) =>
        {
            Assert.Equal("valid.txt", Path.GetFileName(input));
            File.WriteAllText(output, "converted");
            return SuccessResult();
        });
        var result = await new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new())
            .ConvertPendingAsync(context);
        Assert.Equal(1, result.Failures);
        Assert.Equal(1, result.Converted);
    }

    [Fact]
    public async Task ConvertPendingAsync_AppendsOriginalPdfEmbedAfterExtractedText()
    {
        using var folder = new TemporaryFolder();
        var sourcePath = Path.Combine(folder.Path, "report.pdf");
        File.WriteAllText(sourcePath, "original PDF");
        var runner = new StubRunner((_, output) =>
        {
            File.WriteAllText(output, "Extracted PDF text");
            return SuccessResult();
        });
        var refreshCount = 0;
        var context = CreateContext(
            folder.Path,
            refreshDocumentsAsync: _ =>
            {
                refreshCount++;
                return Task.CompletedTask;
            });

        var result = await new DocumentConversionService(
            runner,
            new DocumentConversionLog(context.ConfigurationDirectory),
            new DocumentConversionOptions()).ConvertPendingAsync(context);

        // The marker suppresses duplicate rescans after rename while the embed preserves the established PDF viewer relationship.
        Assert.Equal(
            $"Extracted PDF text{Environment.NewLine}{Environment.NewLine}"
            + "<!-- notemanager-conversion-source: report.pdf -->"
            + $"{Environment.NewLine}{Environment.NewLine}![[./report.pdf]]",
            File.ReadAllText(Path.ChangeExtension(sourcePath, ".md")));
        Assert.True(File.Exists(sourcePath));
        Assert.Equal(1, result.Converted);
        Assert.Equal(1, refreshCount);
    }

    [Fact]
    public async Task ConvertPendingAsync_PreservesConcurrentDestinationWhenPublishCollides()
    {
        using var folder = new TemporaryFolder();
        var sourcePath = Path.Combine(folder.Path, "source.txt");
        var destinationPath = Path.ChangeExtension(sourcePath, ".md");
        File.WriteAllText(sourcePath, "source");
        var context = CreateContext(folder.Path);
        var runner = new StubRunner((_, stagedOutputPath) =>
        {
            File.WriteAllText(stagedOutputPath, "converted");
            // Simulate an editor creating the final note after discovery but before publication.
            File.WriteAllText(destinationPath, "concurrent note");
            return SuccessResult();
        });

        var result = await new DocumentConversionService(
            runner,
            new DocumentConversionLog(context.ConfigurationDirectory),
            new DocumentConversionOptions()).ConvertPendingAsync(context);

        Assert.False(result.Succeeded);
        Assert.Equal(0, result.Converted);
        Assert.Equal(1, result.Failures);
        Assert.Equal("concurrent note", File.ReadAllText(destinationPath));
        Assert.Empty(Directory.EnumerateDirectories(folder.Path, ".notemanager-doc2md-*"));
    }

    [Fact]
    public async Task ConvertPendingAsync_PreservesConcurrentDestinationAndUnrelatedTempAfterTimeout()
    {
        using var folder = new TemporaryFolder();
        var sourcePath = Path.Combine(folder.Path, "source.txt");
        var destinationPath = Path.ChangeExtension(sourcePath, ".md");
        var unrelatedTemporaryOutput = Path.Combine(
            folder.Path,
            $".doc2md-{Guid.NewGuid():N}.tmp");
        File.WriteAllText(sourcePath, "source");
        var context = CreateContext(folder.Path);
        var runner = new StubRunner((_, _) =>
        {
            // Simulate a writer that arrives while a timed-out converter is being cleaned up.
            File.WriteAllText(destinationPath, "concurrent note");
            File.WriteAllText(unrelatedTemporaryOutput, "unrelated");
            return TimedOutResult();
        });

        var result = await new DocumentConversionService(
            runner,
            new DocumentConversionLog(context.ConfigurationDirectory),
            new DocumentConversionOptions()).ConvertPendingAsync(context);

        Assert.False(result.Succeeded);
        Assert.Equal(1, result.Failures);
        Assert.Equal("concurrent note", File.ReadAllText(destinationPath));
        Assert.True(File.Exists(unrelatedTemporaryOutput));
        Assert.Empty(Directory.EnumerateDirectories(folder.Path, ".notemanager-doc2md-*"));
    }

    [Fact]
    public async Task ConvertPendingAsync_CleansStagedOutputAfterCancellation()
    {
        using var folder = new TemporaryFolder();
        var sourcePath = Path.Combine(folder.Path, "source.txt");
        var destinationPath = Path.ChangeExtension(sourcePath, ".md");
        File.WriteAllText(sourcePath, "source");
        var context = CreateContext(folder.Path);
        var runner = new StubRunner((_, stagedOutputPath) =>
        {
            File.WriteAllText(stagedOutputPath, "converted");
            // The cancellation result arrives after DOC2MD has successfully staged its output.
            return CancelledResult();
        });

        var result = await new DocumentConversionService(
            runner,
            new DocumentConversionLog(context.ConfigurationDirectory),
            new DocumentConversionOptions()).ConvertPendingAsync(context);

        Assert.True(result.Skipped);
        Assert.False(File.Exists(destinationPath));
        Assert.Empty(Directory.EnumerateDirectories(folder.Path, ".notemanager-doc2md-*"));
    }

    [Theory]
    [InlineData("cancelled result")]
    [InlineData("exception")]
    [InlineData("successful result")]
    public async Task ConvertPendingAsync_RefreshesPublishedResultsAfterCancellation(string runnerOutcome)
    {
        using var folder = new TemporaryFolder();
        using var cancellation = new CancellationTokenSource();
        var firstSource = Path.Combine(folder.Path, "first.txt");
        var secondSource = Path.Combine(folder.Path, "second.txt");
        var firstOutput = Path.ChangeExtension(firstSource, ".md");
        var secondOutput = Path.ChangeExtension(secondSource, ".md");
        File.WriteAllText(firstSource, "first document");
        File.WriteAllText(secondSource, "second document");
        File.SetLastWriteTimeUtc(secondSource, DateTime.UtcNow.AddMinutes(-1));
        var refreshCount = 0;
        var context = CreateContext(folder.Path, refreshDocumentsAsync: token =>
        {
            Assert.False(token.IsCancellationRequested);
            Assert.True(File.Exists(firstOutput));
            Assert.False(File.Exists(secondOutput));
            refreshCount++;
            return Task.CompletedTask;
        });
        var convertedItems = 0;
        var runner = new StubRunner((_, stagingPath) =>
        {
            if (++convertedItems == 1)
            {
                File.WriteAllText(stagingPath, "published first document");
                return SuccessResult();
            }

            File.WriteAllText(stagingPath, "second document completed before cancellation");
            cancellation.Cancel();
            if (runnerOutcome == "exception")
            {
                cancellation.Token.ThrowIfCancellationRequested();
            }

            return runnerOutcome == "successful result" ? SuccessResult() : CancelledResult();
        });
        var service = new DocumentConversionService(
            runner, new DocumentConversionLog(context.ConfigurationDirectory), new DocumentConversionOptions());

        if (runnerOutcome == "exception")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => service.ConvertPendingAsync(context, cancellation.Token));
        }
        else
        {
            var result = await service.ConvertPendingAsync(context, cancellation.Token);
            Assert.True(result.Skipped);
            Assert.Equal(1, result.Converted);
        }

        Assert.Equal(1, refreshCount);
        Assert.False(File.Exists(secondOutput));
        Assert.Empty(Directory.EnumerateDirectories(folder.Path, ".notemanager-doc2md-*"));
    }

    [Theory]
    [InlineData(".txt")]
    [InlineData(".pdf")]
    public async Task ConvertPendingAsync_RetriesWhenSourceContentChangesWithSameSizeAndTimestamp(string extension)
    {
        using var folder = new TemporaryFolder();
        var source = Path.Combine(folder.Path, $"source{extension}");
        var destination = Path.ChangeExtension(source, ".md");
        const string originalContents = "original revision";
        const string updatedContents = "modified revision";
        File.WriteAllText(source, originalContents);
        var originalTimestamp = File.GetLastWriteTimeUtc(source);
        var changeSource = true;
        var runner = new StubRunner((inputPath, stagedOutputPath) =>
        {
            File.WriteAllText(stagedOutputPath, File.ReadAllText(inputPath));
            if (changeSource)
            {
                File.WriteAllText(source, updatedContents);
                File.SetLastWriteTimeUtc(source, originalTimestamp);
            }

            return SuccessResult();
        });
        var context = CreateContext(folder.Path);
        var service = new DocumentConversionService(
            runner, new DocumentConversionLog(context.ConfigurationDirectory), new DocumentConversionOptions());

        var firstScan = await service.ConvertPendingAsync(context);

        Assert.Equal(originalContents.Length, new FileInfo(source).Length);
        Assert.Equal(originalTimestamp, File.GetLastWriteTimeUtc(source));
        Assert.Equal(1, firstScan.Failures);
        Assert.Equal(0, firstScan.Converted);
        Assert.False(File.Exists(destination));
        Assert.Empty(Directory.EnumerateDirectories(folder.Path, ".notemanager-doc2md-*"));

        changeSource = false;
        var retry = await service.ConvertPendingAsync(context);

        Assert.True(retry.Succeeded);
        Assert.Equal(1, retry.Converted);
        Assert.StartsWith(updatedContents, File.ReadAllText(destination), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(".pdf")]
    [InlineData(".docx")]
    public async Task ConvertPendingAsync_UsesStableSnapshotWhenLiveSourceChangesAndReverts(string extension)
    {
        using var folder = new TemporaryFolder();
        var source = Path.Combine(folder.Path, "source" + extension);
        const string originalContents = "original revision";
        File.WriteAllText(source, originalContents);
        var runner = new StubRunner((inputPath, stagedOutputPath) =>
        {
            File.WriteAllText(source, "transient revision");
            try
            {
                File.WriteAllText(stagedOutputPath, File.ReadAllText(inputPath));
            }
            finally
            {
                File.WriteAllText(source, originalContents);
            }

            return SuccessResult();
        });
        var context = CreateContext(folder.Path);
        var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());

        var result = await service.ConvertPendingAsync(context);

        Assert.True(result.Succeeded);
        Assert.Equal(1, result.Converted);
        Assert.StartsWith(originalContents, File.ReadAllText(Path.ChangeExtension(source, ".md")));
        Assert.Empty(Directory.EnumerateDirectories(folder.Path, ".notemanager-doc2md-*"));
    }

    [Fact]
    public async Task FindPendingDocuments_OrdersNewestFirstAndPrefersModernSource()
    {
        using var folder = new TemporaryFolder();
        var oldText = Path.Combine(folder.Path, "old.txt");
        var sharedLegacy = Path.Combine(folder.Path, "shared.doc");
        var sharedModern = Path.Combine(folder.Path, "shared.docx");
        File.WriteAllText(oldText, "old");
        File.WriteAllText(sharedLegacy, "legacy");
        File.WriteAllText(sharedModern, "modern");
        File.SetLastWriteTimeUtc(oldText, DateTime.UtcNow.AddHours(-1));
        File.SetLastWriteTimeUtc(sharedLegacy, DateTime.UtcNow);
        File.SetLastWriteTimeUtc(sharedModern, DateTime.UtcNow.AddMinutes(-1));

        var pending = await DocumentConversionService.FindPendingDocumentsAsync(
            folder.Path,
            recursive: true);

        Assert.Equal(2, pending.Count);
        Assert.Equal(sharedModern, pending[0].InputPath);
        Assert.Equal(oldText, pending[1].InputPath);
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("XLSX")]
    [InlineData("pptm")]
    public async Task FindPendingDocuments_ExcludesOnlyOfficeOwnerFiles(string extension)
    {
        using var folder = new TemporaryFolder();
        var temporaryOfficeFile = Path.Combine(folder.Path, $"~$meeting.{extension}");
        var document = Path.Combine(folder.Path, $"~meeting.{extension}");
        File.WriteAllText(temporaryOfficeFile, "Office owner metadata");
        File.WriteAllText(document, "meeting notes");

        var pending = await DocumentConversionService.FindPendingDocumentsAsync(
            folder.Path,
            recursive: true);

        Assert.Single(pending);
        Assert.Equal(document, pending[0].InputPath);
    }

    [Theory]
    [InlineData("invoice.docx")]
    [InlineData("invoice.pdf")]
    [InlineData(" invoice.txt")]
    public async Task ConvertPendingAsync_ConvertedNoteRenamed_DoesNotRegenerateOriginalOutput(
        string sourceName)
    {
        using var folder = new TemporaryFolder();
        var sourcePath = Path.Combine(folder.Path, sourceName);
        var originalOutputPath = Path.ChangeExtension(sourcePath, ".md");
        var renamedOutputPath = Path.Combine(folder.Path, "paid.md");
        File.WriteAllText(sourcePath, "source");
        var conversionCount = 0;
        var runner = new StubRunner((_, output) =>
        {
            conversionCount++;
            File.WriteAllText(output, "converted");
            return SuccessResult();
        });
        var context = CreateContext(folder.Path);
        var service = new DocumentConversionService(
            runner,
            new DocumentConversionLog(context.ConfigurationDirectory),
            new DocumentConversionOptions());

        await service.ConvertPendingAsync(context);
        File.Move(originalOutputPath, renamedOutputPath);
        var rescan = await service.ConvertPendingAsync(context);

        // The marker moves with paid.md, so the surviving source no longer looks pending at invoice.md.
        Assert.Equal(1, conversionCount);
        Assert.Equal(0, rescan.Total);
        Assert.False(File.Exists(originalOutputPath));
        Assert.True(File.Exists(sourcePath));
        Assert.Contains(
            $"notemanager-conversion-source: {Uri.EscapeDataString(Path.GetFileName(sourcePath))}",
            File.ReadAllText(renamedOutputPath));
        if (Path.GetExtension(sourceName).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            // PDF output keeps its authored embed while the marker provides the scan-stable identity.
            Assert.Contains("![[./invoice.pdf]]", File.ReadAllText(renamedOutputPath));
        }
    }

    [Theory]
    [InlineData("report.pdf", "```markdown\n", true)]
    [InlineData("report.docx", "~~~text\n", false)]
    public async Task ConvertPendingAsync_TrailingUnclosedFenceRetainsSourceReferenceAfterRename(
        string sourceName,
        string fence,
        bool hasPdfEmbed)
    {
        using var folder = new TemporaryFolder();
        var source = Path.Combine(folder.Path, sourceName);
        var output = Path.ChangeExtension(source, ".md");
        var renamed = Path.Combine(folder.Path, "renamed.md");
        var extractedFence = fence + "original code example";
        File.WriteAllText(source, "document");
        var conversions = 0;
        var runner = new StubRunner((_, stagedOutput) =>
        {
            conversions++;
            File.WriteAllText(stagedOutput, "# Extracted\n\n" + extractedFence, Encoding.Unicode);
            return SuccessResult();
        });
        var context = CreateContext(folder.Path);
        var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());

        var result = await service.ConvertPendingAsync(context);
        var converted = File.ReadAllText(output);
        File.Move(output, renamed);
        var rescan = await service.ConvertPendingAsync(context);

        Assert.Equal(1, result.Converted);
        Assert.StartsWith("# Extracted\n\n", converted);
        Assert.EndsWith(extractedFence, converted);
        Assert.Equal(sourceName, Assert.Single(MarkdownMetadataParser.ParseDocumentConversionSourceReferences(converted)));
        Assert.Equal(new byte[] { 0xFF, 0xFE }, File.ReadAllBytes(renamed)[..2]);
        if (hasPdfEmbed)
        {
            Assert.Contains("![[./report.pdf]]", converted[..converted.IndexOf(fence, StringComparison.Ordinal)]);
        }

        Assert.Equal(0, rescan.Total);
        Assert.Equal(1, conversions);
        Assert.False(File.Exists(output));
    }

    [Theory]
    [InlineData(".rtf", ".docx", false)]
    [InlineData(".xls", ".xlsx", true)]
    [InlineData(".pptm", ".pptx", false)]
    public async Task ConvertPendingAsync_RenamedLegacyConversion_CoversItsModernizedSibling(
        string legacyExtension, string modernExtension, bool removeLegacySource)
    {
        using var folder = new TemporaryFolder();
        var source = Path.Combine(folder.Path, "report" + legacyExtension);
        var modern = Path.ChangeExtension(source, modernExtension);
        var output = Path.ChangeExtension(source, ".md");
        File.WriteAllText(source, "legacy source");
        var context = CreateContext(folder.Path);
        var runner = new StubRunner((inputPath, outputPath) =>
        {
            Assert.NotEqual(source, inputPath);
            Assert.Equal("legacy source", File.ReadAllText(inputPath));
            File.WriteAllText(Path.ChangeExtension(inputPath, modernExtension), "modernized sibling");
            File.WriteAllText(outputPath, "converted Markdown");
            return SuccessResult();
        });
        var service = new DocumentConversionService(runner,
            new DocumentConversionLog(context.ConfigurationDirectory), new DocumentConversionOptions());

        var result = await service.ConvertPendingAsync(context);
        Assert.True(result.Succeeded);
        Assert.Equal("modernized sibling", File.ReadAllText(modern));
        File.Move(output, Path.Combine(folder.Path, "renamed.md"));
        if (removeLegacySource)
        {
            File.Delete(source);
        }

        Assert.Empty(await DocumentConversionService.FindPendingDocumentsAsync(folder.Path, recursive: true));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task ConvertPendingAsync_UsesConcurrentModernSiblingOnNextScanWithoutOverwritingIt()
    {
        using var folder = new TemporaryFolder();
        var legacySource = Path.Combine(folder.Path, "report.rtf");
        var modernSource = Path.ChangeExtension(legacySource, ".docx");
        var output = Path.ChangeExtension(legacySource, ".md");
        File.WriteAllText(legacySource, "legacy document");
        var runner = new StubRunner((input, stagedOutput) =>
        {
            if (Path.GetExtension(input) == ".rtf")
            {
                File.WriteAllText(Path.ChangeExtension(input, ".docx"), "generated sibling");
                File.WriteAllText(modernSource, "concurrent sibling");
                File.WriteAllText(stagedOutput, "generated conversion");
            }
            else
            {
                File.WriteAllText(stagedOutput, File.ReadAllText(input));
            }

            return SuccessResult();
        });
        var context = CreateContext(folder.Path);
        var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());

        var firstScan = await service.ConvertPendingAsync(context);

        Assert.Equal(1, firstScan.Failures);
        Assert.Equal("concurrent sibling", File.ReadAllText(modernSource));
        Assert.False(File.Exists(output));

        var secondScan = await service.ConvertPendingAsync(context);

        Assert.Equal(1, secondScan.Converted);
        Assert.StartsWith("concurrent sibling", File.ReadAllText(output));
    }

    [Theory]
    [InlineData("\u0060\u0060\u0060markdown\n", "\n\u0060\u0060\u0060")]
    [InlineData("~~~markdown\n", "\n~~~")]
    [InlineData("    ", "")]
    [InlineData("\u0060", "\u0060")]
    public async Task FindPendingDocuments_IgnoresSourceMarkersInCodeExamples(string before, string after)
    {
        using var folder = new TemporaryFolder();
        var exampleSource = Path.Combine(folder.Path, "example.txt");
        File.WriteAllText(exampleSource, "still awaiting conversion");
        File.WriteAllText(Path.Combine(folder.Path, "converted.txt"), "already converted");
        File.WriteAllText(Path.Combine(folder.Path, "renamed.md"), "<!-- notemanager-conversion-source: converted.txt -->");
        File.WriteAllText(
            Path.Combine(folder.Path, "example-notes.md"),
            before + "<!-- notemanager-conversion-source: example.txt -->" + after);

        var pending = await DocumentConversionService.FindPendingDocumentsAsync(folder.Path, recursive: true);

        Assert.Equal(exampleSource, Assert.Single(pending).InputPath);
    }

    [Fact]
    public async Task ConvertPendingAsync_StagesUtf8TextWithByteOrderMark()
    {
        using var folder = new TemporaryFolder();
        const string sourceText = "Zażółć gęślą jaźń";
        var sourcePath = Path.Combine(folder.Path, "utf8.txt");
        File.WriteAllText(sourcePath, sourceText, new UTF8Encoding(false));
        byte[]? converterInput = null;
        var runner = new StubRunner((input, output) =>
        {
            converterInput = File.ReadAllBytes(input);
            File.WriteAllText(output, "converted");
            return SuccessResult();
        });
        var context = CreateContext(folder.Path);

        var result = await new DocumentConversionService(
            runner,
            new DocumentConversionLog(context.ConfigurationDirectory),
            new DocumentConversionOptions()).ConvertPendingAsync(context);

        // A BOM distinguishes UTF-8 text from ASCII for DOC2MD without rewriting the original note source.
        Assert.True(result.Succeeded);
        var capturedInput = Assert.IsType<byte[]>(converterInput);
        Assert.Equal([0xEF, 0xBB, 0xBF], capturedInput[..3]);
        Assert.Equal(sourceText, StrictUtf8Text(capturedInput[3..]));
    }

    [Fact]
    public async Task ConvertPendingAsync_StagesUtf16TextAsUtf8()
    {
        using var folder = new TemporaryFolder();
        const string sourceText = "uniknąć odpowiedzialności karnej";
        var sourcePath = Path.Combine(folder.Path, "utf16.txt");
        File.WriteAllText(sourcePath, sourceText, new UnicodeEncoding(false, true));
        byte[]? converterInput = null;
        var runner = new StubRunner((input, output) =>
        {
            converterInput = File.ReadAllBytes(input);
            File.WriteAllText(output, "converted");
            return SuccessResult();
        });
        var context = CreateContext(folder.Path);

        var result = await new DocumentConversionService(
            runner,
            new DocumentConversionLog(context.ConfigurationDirectory),
            new DocumentConversionOptions()).ConvertPendingAsync(context);

        // Unicode clipboard text is normalized into the same BOM-marked UTF-8 input DOC2MD accepts.
        Assert.True(result.Succeeded);
        var capturedInput = Assert.IsType<byte[]>(converterInput);
        Assert.Equal([0xEF, 0xBB, 0xBF], capturedInput[..3]);
        Assert.Equal(sourceText, StrictUtf8Text(capturedInput[3..]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConvertPendingAsync_SkipsPasswordProtectedPdfAndPreservesDiagnostics(bool existingDiagnostic)
    {
        using var folder = new TemporaryFolder();
        var sourcePath = Path.Combine(folder.Path, "protected.pdf");
        var diagnosticPath = sourcePath + ".ex";
        File.WriteAllText(sourcePath, "encrypted PDF");
        if (existingDiagnostic)
        {
            File.WriteAllText(diagnosticPath, "existing diagnostic");
        }

        var statuses = new List<string>();
        var runner = new StubRunner((input, _) =>
        {
            File.WriteAllText(input + ".ex", "DOC2MD encrypted PDF diagnostic");
            return PasswordProtectedPdfResult();
        });
        var context = CreateContext(folder.Path, statuses.Add);

        var result = await new DocumentConversionService(
            runner,
            new DocumentConversionLog(context.ConfigurationDirectory),
            new DocumentConversionOptions()).ConvertPendingAsync(context);

        // A password prompt is not actionable in the background, but its DOC2MD diagnostic must remain available.
        Assert.True(result.Succeeded);
        Assert.Equal(0, result.Failures);
        Assert.Equal(1, result.ExistingOrSkipped);
        Assert.Equal(existingDiagnostic ? "existing diagnostic" : "DOC2MD encrypted PDF diagnostic",
            File.ReadAllText(diagnosticPath));
        Assert.DoesNotContain(statuses, status => status.Contains(
            "failure(s)",
            StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ConvertPendingAsync_RetriesAProtectedPdfWhenItsRevisionOrSettingsChange()
    {
        using var folder = new TemporaryFolder();
        var source = Path.Combine(folder.Path, "protected.pdf");
        File.WriteAllText(source, "before");
        var statuses = new List<string>();
        var context = CreateContext(folder.Path, statuses.Add);
        var log = new DocumentConversionLog(context.ConfigurationDirectory);
        var calls = 0;
        var runner = new StubRunner((_, _) =>
        {
            calls++;
            return PasswordProtectedPdfResult();
        });
        var service = new DocumentConversionService(runner, log, new());

        Assert.Equal(1, (await service.ConvertPendingAsync(context)).ExistingOrSkipped);
        Assert.Equal(1, (await new DocumentConversionService(runner, log, new()).ConvertPendingAsync(context)).ExistingOrSkipped);
        Assert.Equal(1, calls);
        Assert.Single(statuses, status => status.Contains("password protected", StringComparison.Ordinal));

        File.WriteAllText(source, "after!");
        await service.ConvertPendingAsync(context);
        await new DocumentConversionService(runner, log, new() { OcrLanguages = "eng" }).ConvertPendingAsync(context);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task ConvertPendingAsync_KeepsGeneratedPdfEmbedAtItsExplicitSourcePath()
    {
        using var folder = new TemporaryFolder();
        var nested = Directory.CreateDirectory(Path.Combine(folder.Path, "sub")).FullName;
        var source = Path.Combine(nested, "Report.pdf");
        var sameNamedFile = Path.Combine(folder.Path, "Report.pdf");
        var output = Path.Combine(nested, "Report.md");
        File.WriteAllText(source, "source PDF");
        File.WriteAllText(sameNamedFile, "unrelated PDF");
        File.WriteAllText(Path.ChangeExtension(sameNamedFile, ".md"), "already converted");
        var context = CreateContext(folder.Path);
        var runner = new StubRunner((_, stagedOutput) =>
        {
            File.WriteAllText(stagedOutput, "# Converted PDF");
            return SuccessResult();
        });
        var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());

        Assert.Equal(1, (await service.ConvertPendingAsync(context)).Converted);
        var markdown = File.ReadAllText(output);
        Assert.Contains("![[./Report.pdf]]", markdown);
        File.Delete(source);
        var media = EmbeddedMediaVaultIndex.Create(folder.Path, new EnumerationOptions { RecurseSubdirectories = true });
        var reference = Assert.Single(media.ResolveAll(markdown, output));
        Assert.Null(reference.ResolvedPath);
    }

    [Fact]
    public async Task ConvertPendingAsync_RejectsOutputWhoseMetadataWouldExceedTheSupportedNoteSize()
    {
        using var folder = new TemporaryFolder();
        const int editingLimit = 8 * 1024 * 1024;
        File.WriteAllText(Path.Combine(folder.Path, "source.pdf"), "source PDF");
        var context = CreateContext(folder.Path);
        var runner = new StubRunner((_, stagedOutput) =>
        {
            File.WriteAllText(stagedOutput, new string('a', editingLimit));
            return SuccessResult();
        });
        var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());

        var result = await service.ConvertPendingAsync(context);

        Assert.False(result.Succeeded);
        Assert.Equal(1, result.Failures);
        Assert.False(File.Exists(Path.Combine(folder.Path, "source.md")));
    }

    [Fact]
    public async Task ConvertPendingAsync_ReportsUnrelatedSourcesThatShareACounterpartOnEachScan()
    {
        using var folder = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "Report.pdf"), "PDF");
        File.WriteAllText(Path.Combine(folder.Path, "Report.docx"), "Word");
        var context = CreateContext(folder.Path);
        var runner = new StubRunner((_, stagedOutput) =>
        {
            File.WriteAllText(stagedOutput, "# Converted document");
            return SuccessResult();
        });
        var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());

        foreach (var expectedConverted in new[] { 1, 0 })
        {
            var result = await service.ConvertPendingAsync(context);
            Assert.Equal(expectedConverted, result.Converted);
            Assert.Contains("name collision", result.Message);
            Assert.Contains("Report.pdf", result.Message);
            Assert.Contains("Report.docx", result.Message);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConvertPendingAsync_DistinguishesContentionFromBrokenLockDirectory(bool contention)
    {
        using var folder = new TemporaryFolder();
        var context = CreateContext(folder.Path);
        var lockPath = Path.Combine(context.ConfigurationDirectory, "conversion.lock");
        Directory.CreateDirectory(Path.GetDirectoryName(context.ConfigurationDirectory)!);
        FileStream? heldLock = null;
        if (contention)
        {
            Directory.CreateDirectory(context.ConfigurationDirectory);
            heldLock = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        else
        {
            File.WriteAllText(context.ConfigurationDirectory, "not a directory");
        }

        using (heldLock)
        {
            var runner = new StubRunner((_, _) => throw new InvalidOperationException("Nothing should be converted."));
            var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());
            var result = await service.ConvertPendingAsync(context);

            Assert.False(result.Succeeded);
            Assert.Equal(contention, result.Skipped);
            Assert.Contains(contention ? "Another NoteManager process" : lockPath, result.Message);
        }
    }

    [Theory]
    [InlineData("""{"succeeded":false,"error":"Invalid PDF offset."}""", "")]
    [InlineData("""{"succeeded":false,"stderr":"Invalid PDF offset."}""", "")]
    [InlineData("""{"succeeded":false}""", "Invalid PDF offset.")]
    public async Task ConvertPendingAsync_ReportsTheConverterDiagnosticInTheFinalStatus(string json, string stderr)
    {
        using var folder = new TemporaryFolder();
        File.WriteAllText(Path.Combine(folder.Path, "report.pdf"), "invalid input");
        var statuses = new List<string>();
        var context = CreateContext(folder.Path, statuses.Add);
        var runner = new StubRunner((_, _) => new Doc2MdProcessResult(
            1, json, stderr, TimeSpan.Zero, false, false));
        var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());

        var result = await service.ConvertPendingAsync(context);

        Assert.False(result.Succeeded);
        Assert.Equal(1, result.Failures);
        Assert.Equal("Document conversion failed for 'report.pdf': Invalid PDF offset.", statuses[^1]);
        Assert.Equal(statuses[^1], result.Message);
        Assert.False(File.Exists(Path.Combine(folder.Path, "report.md")));
    }

    [Fact]
    public async Task ConvertPendingAsync_ReportsConvertedSkippedAndFailedItems()
    {
        using var folder = new TemporaryFolder();
        var inputs = new[] { "success.txt", "skipped.txt", "failed.txt" };
        foreach (var input in inputs)
        {
            File.WriteAllText(Path.Combine(folder.Path, input), input);
        }

        var statuses = new List<string>();
        var context = CreateContext(folder.Path, statuses.Add);
        var runner = new StubRunner((input, output) =>
        {
            if (input.EndsWith("success.txt", StringComparison.Ordinal))
            {
                File.WriteAllText(output, "converted");
                return SuccessResult();
            }

            return input.EndsWith("skipped.txt", StringComparison.Ordinal)
                ? SkippedResult()
                : FailureResult();
        });

        var result = await new DocumentConversionService(
            runner,
            new DocumentConversionLog(context.ConfigurationDirectory),
            new DocumentConversionOptions()).ConvertPendingAsync(context);

        Assert.False(result.Succeeded);
        Assert.Equal(3, result.Total);
        Assert.Equal(1, result.Converted);
        Assert.Equal(1, result.ExistingOrSkipped);
        Assert.Equal(1, result.Failures);
        Assert.Contains(statuses, status => status.Contains(
            "Successful outputs were preserved",
            StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("true")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{ \"skipped\": false }")]
    [InlineData("{ \"succeeded\": \"true\", \"skipped\": false }")]
    [InlineData("{ \"succeeded\": true, \"skipped\": 0 }")]
    [InlineData("{ \"succeeded\": true, \"skipped\": null }")]
    [InlineData("{")]
    public async Task ConvertPendingAsync_InvalidJsonResult_FailsOnlyItsDocumentAndContinues(
        string invalidResult)
    {
        using var folder = new TemporaryFolder();
        var invalidInput = Path.Combine(folder.Path, "invalid.txt");
        var validInput = Path.Combine(folder.Path, "valid.txt");
        File.WriteAllText(invalidInput, "invalid");
        File.WriteAllText(validInput, "valid");
        File.SetLastWriteTimeUtc(invalidInput, DateTime.UtcNow);
        File.SetLastWriteTimeUtc(validInput, DateTime.UtcNow.AddMinutes(-1));
        var refreshCount = 0;
        var statuses = new List<string>();
        var context = CreateContext(
            folder.Path,
            statuses.Add,
            _ =>
            {
                refreshCount++;
                return Task.CompletedTask;
            });
        var runner = new StubRunner((input, output) =>
        {
            if (Path.GetFileName(input).Equals("invalid.txt", StringComparison.OrdinalIgnoreCase))
            {
                File.WriteAllText(output, "partial");
                return SuccessfulProcessResult(invalidResult);
            }

            File.WriteAllText(output, "converted");
            return SuccessResult();
        });

        var result = await new DocumentConversionService(
            runner,
            new DocumentConversionLog(context.ConfigurationDirectory),
            new DocumentConversionOptions()).ConvertPendingAsync(context);

        // A bad converter response must not publish its private partial output or halt later conversions.
        Assert.False(result.Succeeded);
        Assert.Equal(1, result.Converted);
        Assert.Equal(1, result.Failures);
        Assert.False(File.Exists(Path.ChangeExtension(invalidInput, ".md")));
        // A later valid output retains its conversion result before the source marker is added.
        Assert.StartsWith("converted", File.ReadAllText(Path.ChangeExtension(validInput, ".md")));
        Assert.Empty(Directory.EnumerateDirectories(folder.Path, ".notemanager-doc2md-*"));
        Assert.Equal(1, refreshCount);
        Assert.Contains(statuses, status => status.Contains(
            "invalid JSON result",
            StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LockedRenamedNoteDefersConversionUntilItsMarkerCanBeRead()
    {
        using var folder = new TemporaryFolder();
        var input = Path.Combine(folder.Path, "invoice.pdf");
        var renamed = Path.Combine(folder.Path, "Paid.md");
        File.WriteAllText(input, "pdf");
        File.WriteAllText(renamed, "Paid\n\n<!-- notemanager-conversion-source: invoice.pdf -->");
        var context = CreateContext(folder.Path);
        var runner = new StubRunner((_, _) => throw new InvalidOperationException("Duplicate conversion"));
        var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());
        using (var held = File.Open(renamed, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = await service.ConvertPendingAsync(context);
            Assert.False(result.Succeeded);
            Assert.Contains("Paid.md", result.Message);
        }
        Assert.True((await service.ConvertPendingAsync(context)).Succeeded);
        Assert.False(File.Exists(Path.ChangeExtension(input, ".md")));
    }

    [Fact]
    public async Task RetryUsesFreshStagingAndRefreshesAnEmptyFollowingScan()
    {
        using var folder = new TemporaryFolder();
        var source = Path.Combine(folder.Path, "report.pdf");
        File.WriteAllText(source, "source");
        var calls = 0;
        var refreshes = 0;
        var context = CreateContext(folder.Path, refreshDocumentsAsync: _ =>
        {
            if (++refreshes <= 3) throw new IOException("temporarily unavailable");
            return Task.CompletedTask;
        });
        var runner = new StubRunner((_, output) =>
        {
            Assert.False(File.Exists(output));
            File.WriteAllText(output, ++calls == 1 ? "partial" : "complete");
            return calls == 1 ? TimedOutResult() : SuccessResult();
        });
        var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());
        var first = await service.ConvertPendingAsync(context);
        Assert.False(first.Succeeded);
        Assert.Equal(1, first.Converted);
        Assert.StartsWith("complete", File.ReadAllText(Path.ChangeExtension(source, ".md")));
        var second = await service.ConvertPendingAsync(context);
        Assert.True(second.Succeeded);
        Assert.Equal(0, second.Converted);
        Assert.Equal(2, calls);
        Assert.Equal(4, refreshes);
    }

    [Fact]
    public async Task CounterpartAppearingDuringRetryDoesNotAffectTheNextDocument()
    {
        using var folder = new TemporaryFolder();
        var first = Path.Combine(folder.Path, "first.pdf");
        var second = Path.Combine(folder.Path, "second.pdf");
        File.WriteAllText(first, "first source");
        File.WriteAllText(second, "second source");
        File.SetLastWriteTimeUtc(second, File.GetLastWriteTimeUtc(first).AddDays(-1));
        var firstOutput = Path.ChangeExtension(first, ".md");
        var context = CreateContext(folder.Path, message =>
        {
            // The note arrives after the timeout schedules a retry, before its next destination check.
            if (message.StartsWith("Retrying conversion of first.pdf", StringComparison.Ordinal))
            {
                File.WriteAllText(firstOutput, "user note");
            }
        });
        var runner = new StubRunner((input, output) =>
        {
            if (Path.GetFileName(input) == "first.pdf")
            {
                return TimedOutResult();
            }

            File.WriteAllText(output, "converted second");
            return SuccessResult();
        });
        var service = new DocumentConversionService(runner, new DocumentConversionLog(context.ConfigurationDirectory), new());
        var result = await service.ConvertPendingAsync(context);

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(1, result.ExistingOrSkipped);
        Assert.Equal(1, result.Converted);
        Assert.Equal("user note", File.ReadAllText(firstOutput));
        Assert.StartsWith("converted second", File.ReadAllText(Path.ChangeExtension(second, ".md")));
    }

    [Fact]
    public async Task ScanRecoversOnlyAbandonedOwnedStages()
    {
        using var folder = new TemporaryFolder();
        string Stage(bool marked)
        {
            var name = ".notemanager-doc2md-" + Guid.NewGuid().ToString("N");
            var directory = Directory.CreateDirectory(Path.Combine(folder.Path, name)).FullName;
            File.WriteAllText(Path.Combine(directory, "partial.md"), "partial");
            if (marked)
            {
                File.WriteAllText(Path.Combine(directory, ".notemanager-stage-owner"), name);
            }
            return directory;
        }

        var abandoned = Stage(true);
        var active = Stage(true);
        var unknown = Stage(false);
        var context = CreateContext(folder.Path);
        var service = new DocumentConversionService(new StubRunner((_, _) => throw new InvalidOperationException()),
            new DocumentConversionLog(context.ConfigurationDirectory), new());
        using (File.Open(Path.Combine(active, ".notemanager-stage-owner"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True((await service.ConvertPendingAsync(context)).Succeeded);
            Assert.False(Directory.Exists(abandoned));
            Assert.True(File.Exists(Path.Combine(active, "partial.md")));
            Assert.True(File.Exists(Path.Combine(unknown, "partial.md")));
        }
        Assert.True((await service.ConvertPendingAsync(context)).Succeeded);
        Assert.False(Directory.Exists(active));
        Assert.True(Directory.Exists(unknown));
    }

    private static PluginHostContext CreateContext(
        string vaultPath,
        Action<string>? reportStatus = null,
        Func<CancellationToken, Task>? refreshDocumentsAsync = null) =>
        new(
            vaultPath,
            Path.Combine(vaultPath, ".note", "plugins", "document-conversion"),
            _ => Task.FromResult(true),
            reportStatus ?? (_ => { }),
            RefreshDocumentsAsync: refreshDocumentsAsync);

    private static Doc2MdProcessResult SuccessResult() =>
        SuccessfulProcessResult("""{ "succeeded": true }""");

    private static Doc2MdProcessResult SuccessfulProcessResult(string standardOutput) =>
        new(0, standardOutput, string.Empty, TimeSpan.FromSeconds(1), false, false);

    private static string StrictUtf8Text(byte[] bytes) =>
        new UTF8Encoding(false, true).GetString(bytes);

    private static Doc2MdProcessResult SkippedResult() =>
        new(
            0,
            """{ "succeeded": false, "skipped": true, "exitCode": 0 }""",
            string.Empty,
            TimeSpan.FromSeconds(1),
            false,
            false);

    private static Doc2MdProcessResult FailureResult() =>
        new(
            1,
            """{ "succeeded": false, "skipped": false, "exitCode": 1 }""",
            "conversion failed",
            TimeSpan.FromSeconds(1),
            false,
            false);

    private static Doc2MdProcessResult PasswordProtectedPdfResult() =>
        new(
            1,
            """{ "succeeded": false, "error": "The document was encrypted and none of the provided passwords were the user or owner password." }""",
            string.Empty,
            TimeSpan.FromSeconds(1),
            false,
            false);

    // This result isolates timeout cleanup behavior without requiring a real external converter process.
    private static Doc2MdProcessResult TimedOutResult() =>
        new(
            -1,
            string.Empty,
            "conversion timed out",
            TimeSpan.FromMinutes(1),
            false,
            true);

    // This result exercises cleanup after a converter has produced a private staged output.
    private static Doc2MdProcessResult CancelledResult() =>
        new(
            -1,
            string.Empty,
            "conversion cancelled",
            TimeSpan.FromMinutes(1),
            true,
            false);

    private sealed class StubRunner(
        Func<string, string, Doc2MdProcessResult> convert)
        : IDoc2MdProcessRunner
    {
        public Task<Doc2MdProcessResult> ConvertFileAsync(
            string inputPath,
            string outputPath,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(convert(inputPath, outputPath));
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public TemporaryFolder()
        {
            Path = Directory.CreateDirectory(System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"NoteManager.DocumentConversion.{Guid.NewGuid():N}"))
                .FullName;
        }

        public string Path { get; }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
