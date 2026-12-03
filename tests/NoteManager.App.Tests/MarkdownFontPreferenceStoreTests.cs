using System.Text.Json;
using NoteManager.App.Services;
using Xunit;

namespace NoteManager.App.Tests;

[Trait("Category", "Unit")]
public sealed class MarkdownFontPreferenceStoreTests : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory(
        "NoteManager.MarkdownFontPreferences.");

    [Fact]
    public void SaveAndLoad_PreservesTheLatestFontAndFractionalPointSize()
    {
        var path = Path.Combine(folder.FullName, "preferences", "markdown-font.json");
        var store = new MarkdownFontPreferenceStore(path);
        var original = new MarkdownFontPreferences("Courier New", 8m);
        var updated = new MarkdownFontPreferences("Cascadia Mono", 14.5m);

        store.Save(original);
        Assert.Equal(original, new MarkdownFontPreferenceStore(path).Load());

        store.Save(updated);
        Assert.Equal(updated, new MarkdownFontPreferenceStore(path).Load());
        using var settings = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(updated.FontFamily, settings.RootElement.GetProperty("fontFamily").GetString());
        Assert.Equal(updated.SizeInPoints, settings.RootElement.GetProperty("sizeInPoints").GetDecimal());
    }

    [Fact]
    public void Load_ReturnsNullWhenTheSettingsFileIsMissing()
    {
        var path = Path.Combine(folder.FullName, "markdown-font.json");

        Assert.Null(new MarkdownFontPreferenceStore(path).Load());
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"sizeInPoints": 8}""")]
    [InlineData("""{"fontFamily": "   ", "sizeInPoints": 8}""")]
    [InlineData("""{"fontFamily": "Courier New"}""")]
    [InlineData("""{"fontFamily": "Courier New", "sizeInPoints": 5}""")]
    [InlineData("""{"fontFamily": "Courier New", "sizeInPoints": 73}""")]
    public void Load_ReturnsNullWhenTheSavedFontIsInvalid(string contents)
    {
        var path = Path.Combine(folder.FullName, "markdown-font.json");
        File.WriteAllText(path, contents);

        Assert.Null(new MarkdownFontPreferenceStore(path).Load());
    }

    [Theory]
    [InlineData(" ", 8)]
    [InlineData("Courier New", 5)]
    [InlineData("Courier New", 73)]
    public void Save_RejectsAnInvalidFontWithoutOverwritingTheLastValue(string fontFamily, int sizeInPoints)
    {
        var store = new MarkdownFontPreferenceStore(Path.Combine(folder.FullName, "markdown-font.json"));
        var original = new MarkdownFontPreferences("Courier New", 8m);
        store.Save(original);

        Assert.ThrowsAny<ArgumentException>(() => store.Save(new(fontFamily, sizeInPoints)));
        Assert.Equal(original, store.Load());
    }

    [Fact]
    public void PlatformDefault_UsesTheDesktopPlatformFont()
    {
        var preferences = MarkdownFontPreferences.PlatformDefault;

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(new MarkdownFontPreferences("Courier New", 8m), preferences);
        }
        else if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(new MarkdownFontPreferences("Menlo", 11m), preferences);
        }

        Assert.False(string.IsNullOrWhiteSpace(preferences.FontFamily));
        Assert.InRange(
            preferences.SizeInPoints,
            MarkdownFontPreferences.MinimumSizeInPoints,
            MarkdownFontPreferences.MaximumSizeInPoints);
    }

    public void Dispose()
    {
        // Each test owns a unique temporary directory and never touches the user's settings.
        folder.Delete(recursive: true);
    }
}
