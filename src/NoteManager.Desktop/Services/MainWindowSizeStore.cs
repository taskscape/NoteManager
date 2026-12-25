using System.Text.Json;
using Avalonia;
using NoteManager.App.Services;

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
        DurableFile.WriteText(_path, JsonSerializer.Serialize(new SavedSize(size.Width, size.Height)));
    }

    private sealed record SavedSize(int Width, int Height);
}
