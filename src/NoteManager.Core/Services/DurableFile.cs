using System.Text;
using NoteManager.Plugins;

namespace NoteManager.App.Services;

internal static class DurableFile
{
    // Publish only a flushed sibling, so a failed settings write leaves the last
    // complete file available. Retry the rename without rebuilding the payload.
    public static void WriteText(string path, string content, bool overwrite = true)
    {
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var temporary = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var writer = new StreamWriter(stream, new UTF8Encoding(false, true), leaveOpen: true);
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            FileRetry.Run(() => File.Move(temporary, path, overwrite));
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A failed cleanup must preserve the outcome of the rename.
            }
        }
    }
}
