using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NoteManager.App.Services;

namespace NoteManager.Plugin.DocumentConversion;

internal sealed class ProtectedPdfResults(string configurationDirectory, DocumentConversionOptions options)
{
    private readonly string _directory = Path.Combine(configurationDirectory, "protected-pdfs");
    private readonly string _settings = JsonSerializer.Serialize(new { options.PdfProcessing, options.OcrLanguages });

    public async Task<bool> MatchesAsync(string sourcePath, string relativePath, CancellationToken cancellationToken)
    {
        string previous;
        try
        {
            previous = await File.ReadAllTextAsync(GetRecordPath(relativePath), cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        if (!previous.EndsWith($"\n{_settings}", StringComparison.Ordinal))
        {
            return false;
        }

        using var source = VaultRegularFile.OpenRead(sourcePath, asynchronous: true);
        var revision = await SHA256.HashDataAsync(source, cancellationToken);
        return previous.Equals(FormatRecord(revision), StringComparison.Ordinal);
    }

    public async Task TryRememberAsync(string relativePath, byte[] revision, CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(_directory);
            // This cache is optional. A partial write cannot match a complete revision and settings record.
            await File.WriteAllTextAsync(GetRecordPath(relativePath), FormatRecord(revision), cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Keep the original diagnostic even if the cache cannot be saved.
        }
    }

    private string FormatRecord(byte[] revision) => $"{Convert.ToHexString(revision)}\n{_settings}";

    private string GetRecordPath(string relativePath)
        => Path.Combine(_directory, $"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(relativePath)))}.txt");
}
