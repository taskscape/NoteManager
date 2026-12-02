using System.IO.Enumeration;

namespace NoteManager.App.Services;

internal static class VaultFileDiscovery
{
    internal const string ConversionStagingPrefix = ".notemanager-doc2md-";

    public static IEnumerable<string> EnumerateFiles(
        string folderPath,
        string pattern,
        EnumerationOptions options,
        CancellationToken cancellationToken = default)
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
                return !IsConversionStage(entry.FileName);
            },
            ShouldIncludePredicate = (ref FileSystemEntry entry) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return !entry.IsDirectory && (useWin32Pattern
                    ? FileSystemName.MatchesWin32Expression(expression, entry.FileName, ignoreCase)
                    : FileSystemName.MatchesSimpleExpression(expression, entry.FileName, ignoreCase));
            }
        };
    }

    private static bool IsConversionStage(ReadOnlySpan<char> name)
        => name.StartsWith(ConversionStagingPrefix, StringComparison.OrdinalIgnoreCase)
           && Guid.TryParseExact(name[ConversionStagingPrefix.Length..], "N", out _);
}
