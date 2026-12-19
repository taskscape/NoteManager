using System.Text.Json;
using Avalonia;

namespace NoteManager.Desktop.Services;

internal sealed class MainWindowSizeStore(string? path = null)
{
    private readonly string _path = Path.GetFullPath(path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NoteManager",
        "main-window-size.json"));

    public PixelSize? Load()
    {
        try
        {
            var size = JsonSerializer.Deserialize<SavedSize>(File.ReadAllText(_path));
            return size is { Width: > 0, Height: > 0 } ? new PixelSize(size.Width, size.Height) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Save(PixelSize size)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".main-window-size.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new SavedSize(size.Width, size.Height)));
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Preserve the original save error if the staging file cannot be removed.
            }
        }
    }

    private sealed record SavedSize(int Width, int Height);
}
