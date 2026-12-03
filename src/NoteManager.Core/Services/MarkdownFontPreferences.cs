using System.Text.Json;

namespace NoteManager.App.Services;

/// <summary>Specifies the fixed-width font for Markdown source text.</summary>
/// <param name="FontFamily">The installed font family name.</param>
/// <param name="SizeInPoints">The font size in typographic points.</param>
public sealed record MarkdownFontPreferences(string FontFamily, decimal SizeInPoints)
{
    /// <summary>The smallest supported editor size in points.</summary>
    public const decimal MinimumSizeInPoints = 6m;

    /// <summary>The largest supported editor size in points.</summary>
    public const decimal MaximumSizeInPoints = 72m;

    /// <summary>The initial Markdown font for the current desktop platform.</summary>
    public static MarkdownFontPreferences PlatformDefault { get; } = OperatingSystem.IsWindows()
        ? new("Courier New", 8m)
        : OperatingSystem.IsMacOS() ? new("Menlo", 11m) : new("DejaVu Sans Mono", 11m);

    // Validate saved data as well as picker input because settings may be edited outside the app.
    internal bool IsValid => !string.IsNullOrWhiteSpace(FontFamily)
        && SizeInPoints is >= MinimumSizeInPoints and <= MaximumSizeInPoints;
}

/// <summary>Stores Markdown font preferences per user, across all vaults.</summary>
public sealed class MarkdownFontPreferenceStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string settingsPath;

    /// <summary>Uses the local NoteManager settings folder unless a path is supplied.</summary>
    public MarkdownFontPreferenceStore(string? settingsPath = null)
    {
        this.settingsPath = Path.GetFullPath(settingsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NoteManager",
            "markdown-font.json"));
    }

    /// <summary>Reads valid settings, or returns null so the caller can use platform defaults.</summary>
    public MarkdownFontPreferences? Load()
    {
        try
        {
            var preferences = JsonSerializer.Deserialize<MarkdownFontPreferences>(
                File.ReadAllText(settingsPath), SerializerOptions);
            return preferences is { IsValid: true } ? preferences : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Replaces the saved settings after the new file has been written.</summary>
    public void Save(MarkdownFontPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        if (!preferences.IsValid)
        {
            throw new ArgumentException("The Markdown font or size is invalid.", nameof(preferences));
        }

        var folder = Path.GetDirectoryName(settingsPath)
            ?? throw new IOException("The Markdown preferences folder could not be resolved.");
        Directory.CreateDirectory(folder);

        // Keep the staging file beside the settings so the rename stays on the same volume.
        var temporaryPath = Path.Combine(folder, $".markdown-font.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(preferences, SerializerOptions));
            File.Move(temporaryPath, settingsPath, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Preserve the original save error if the staging file cannot be removed.
            }

            throw;
        }
    }
}
