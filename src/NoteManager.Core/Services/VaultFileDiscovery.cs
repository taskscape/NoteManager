using System.IO.Enumeration;

namespace NoteManager.App.Services;

internal static class VaultFileDiscovery
{
    internal const string ConversionStagingPrefix = ".notemanager-doc2md-";

    internal static EnumerationOptions CreateVaultEnumerationOptions() => new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive,
        AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
    };

    public static IEnumerable<string> EnumerateFiles(
        string folderPath,
        string pattern,
        EnumerationOptions options,
        CancellationToken cancellationToken = default,
        Action<string>? foundStage = null)
    {
        var ignoreCase = options.MatchCasing switch
        {
            MatchCasing.CaseInsensitive => true,
            MatchCasing.CaseSensitive => false,
            _ => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        };
        var useWin32Pattern = options.MatchType == MatchType.Win32;
        var expression = useWin32Pattern ? FileSystemName.TranslateWin32Expression(pattern) : pattern;
        return new FileSystemEnumerable<string>(
            folderPath,
            (ref FileSystemEntry entry) => entry.ToSpecifiedFullPath(),
            options)
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The converter can recover abandoned stages without exposing
                // private input copies or partial results to ordinary vault scans.
                if (IsConversionStage(entry.FileName))
                {
                    foundStage?.Invoke(entry.ToSpecifiedFullPath());
                    return false;
                }
                return !IsInfrastructure(entry.FileName);
            },
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return !entry.IsDirectory && !IsInfrastructure(entry.FileName) && (useWin32Pattern
                    ? FileSystemName.MatchesWin32Expression(expression, entry.FileName, ignoreCase)
                    : FileSystemName.MatchesSimpleExpression(expression, entry.FileName, ignoreCase));
            }
        };
    }

    private static bool IsInfrastructure(ReadOnlySpan<char> name)
        => name.Equals(".git", StringComparison.OrdinalIgnoreCase)
           || name.Equals(".note", StringComparison.OrdinalIgnoreCase)
           || name.Equals(".notes", StringComparison.OrdinalIgnoreCase);

    private static bool IsConversionStage(ReadOnlySpan<char> name)
        => name.StartsWith(ConversionStagingPrefix, StringComparison.OrdinalIgnoreCase)
           && Guid.TryParseExact(name[ConversionStagingPrefix.Length..], "N", out _);
}
