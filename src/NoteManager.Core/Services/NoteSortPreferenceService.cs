using System.Text;
using System.Text.Json;
using NoteManager.App.Models;

namespace NoteManager.App.Services;

public static class NoteSortPreferenceService
{
    public const string SettingsFileName = "settings.json";

    private const string NotesFolderName = ".notes";

    public static NoteSortType Load(string folderPath)
        => Load(folderPath, out _);

    internal static NoteSortType Load(string folderPath, out string? warning)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        warning = null;
        try
        {
            var revision = ReadSettings(folderPath, GetSettingsPath(folderPath));
            if (revision is null)
            {
                return NoteSortType.Updated;
            }

            using var document = ParseSettings(revision.Content);
            var sortType = NoteSortType.Updated;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (IsSortType(property))
                {
                    sortType = property.Value.ValueKind == JsonValueKind.String
                               && Enum.TryParse<NoteSortType>(property.Value.GetString(), true, out var storedType)
                               && Enum.IsDefined(storedType)
                        ? storedType
                        : NoteSortType.Updated;
                }
            }

            return sortType;
        }
        catch (Exception exception) when (
            exception is IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            warning = exception.Message;
            return NoteSortType.Updated;
        }
    }

    public static void Save(string folderPath, NoteSortType sortType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        if (!Enum.IsDefined(sortType))
        {
            throw new ArgumentOutOfRangeException(nameof(sortType));
        }

        var settingsPath = GetSettingsPath(folderPath);
        var existing = ReadSettings(folderPath, settingsPath);
        using var document = existing is null ? null : ParseSettings(existing.Content);
        using var content = new MemoryStream();
        using (var writer = new Utf8JsonWriter(content, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("sortType", sortType.ToString());
            if (document is not null)
            {
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (!IsSortType(property))
                    {
                        property.WriteTo(writer);
                    }
                }
            }

            writer.WriteEndObject();
        }

        var settingsFolder = Path.GetDirectoryName(settingsPath)!;
        Directory.CreateDirectory(settingsFolder);
        VerifySettingsPath(folderPath, settingsPath);
        var updated = Encoding.UTF8.GetString(content.GetBuffer().AsSpan(0, checked((int)content.Length)));
        if (existing is null)
        {
            AtomicNoteFile.CreateIfMissing(settingsPath, updated, MarkdownFileRevision.Utf8);
        }
        else
        {
            AtomicNoteFile.Replace(settingsPath, updated, existing);
        }
    }

    private static MarkdownFileRevision? ReadSettings(string folderPath, string settingsPath)
    {
        var settingsFolder = Path.GetDirectoryName(settingsPath)!;
        VerifySettingsPath(folderPath, settingsFolder);
        if (!Directory.Exists(settingsFolder))
        {
            return null;
        }

        VerifySettingsPath(folderPath, settingsPath);
        try
        {
            return MarkdownFileRevision.Read(settingsPath);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static void VerifySettingsPath(string folderPath, string path)
    {
        if (!VaultFilePath.IsUnlinkedDescendant(folderPath, path, allowMissingFile: true))
        {
            throw new IOException("The note settings path is inaccessible or contains a linked entry.");
        }
    }

    private static JsonDocument ParseSettings(string content)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException exception)
        {
            throw new IOException("The note settings file contains invalid JSON.", exception);
        }

        if (document.RootElement.ValueKind == JsonValueKind.Object)
        {
            return document;
        }

        document.Dispose();
        throw new IOException("The note settings file must contain a JSON object.");
    }

    private static bool IsSortType(JsonProperty property)
        => property.Name.Equals("sortType", StringComparison.OrdinalIgnoreCase);

    public static string GetSettingsPath(string folderPath)
        => Path.Combine(
            Path.GetFullPath(folderPath),
            NotesFolderName,
            SettingsFileName);
}
