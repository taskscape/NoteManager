using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using NoteManager.App.Services;

namespace NoteManager.Desktop.Controls;

internal static class AttachmentFileLauncher
{
    public static async Task<string?> OpenExternallyAsync(TopLevel? owner, string? path, string kind)
    {
        if (string.IsNullOrEmpty(path))
        {
            return $"{kind} not found: {path}";
        }

        try
        {
            await CheckRegularFileAsync(path);
            return owner?.Launcher is { } launcher && await launcher.LaunchFileInfoAsync(new FileInfo(path))
                ? null
                : $"The operating system could not open this {kind.ToLowerInvariant()}. Check its file association.";
        }
        catch (Exception exception) when (IsFileLaunchFailure(exception))
        {
            return $"Could not open {kind.ToLowerInvariant()}: {exception.Message}";
        }
    }

    public static Task CheckRegularFileAsync(string path)
        => Task.Run(() =>
        {
            using var file = VaultRegularFile.OpenRead(path, share: FileShare.ReadWrite | FileShare.Delete);
        });

    public static Uri CreatePreviewUri(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!OperatingSystem.IsWindows())
        {
            return new Uri("file://" + string.Join('/', fullPath.Split('/').Select(Uri.EscapeDataString)));
        }

        // The Windows file APIs use the extended prefix. WebView expects a drive or UNC file URI.
        const string extendedPrefix = @"\\?\";
        const string extendedUncPrefix = @"\\?\UNC\";
        if (fullPath.StartsWith(extendedUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            fullPath = @"\\" + fullPath[extendedUncPrefix.Length..];
        }
        else if (fullPath.StartsWith(extendedPrefix, StringComparison.Ordinal))
        {
            var drivePath = fullPath[extendedPrefix.Length..];
            if (drivePath.Length < 3 || !char.IsAsciiLetter(drivePath[0]) || drivePath[1] != ':' || drivePath[2] != '\\')
            {
                throw new NotSupportedException("The viewer needs a drive letter or network share for this Windows path.");
            }

            fullPath = drivePath;
        }

        return new Uri(fullPath);
    }

    public static bool IsFileLaunchFailure(Exception exception)
        => exception is IOException or UnauthorizedAccessException or ArgumentException or UriFormatException
            or InvalidOperationException or NotSupportedException or COMException or Win32Exception;
}
