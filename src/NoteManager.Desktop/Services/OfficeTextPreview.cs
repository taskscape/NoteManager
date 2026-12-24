using System.Buffers.Binary;
using System.Text;
using NewLife.Office;
using NewLife.Office.Ole2;
using NoteManager.App.Models;
using NoteManager.App.Services;

namespace NoteManager.Desktop.Services;

internal static class OfficeTextPreview
{
    private const int MaximumCharacters = 800;
    private const int MaximumBytes = 32 * 1024 * 1024;
    private static readonly SemaphoreSlim Readers = new(2);

    static OfficeTextPreview()
    {
        // Preview is the desktop's only Office reader. Limit expanded input as well
        // as on-disk size, independent of how large an attachment can be imported.
        OfficeLimits.MaxZipEntryBytes = MaximumBytes;
        OfficeLimits.MaxZipTotalBytes = 2 * MaximumBytes;
        OfficeLimits.MaxXmlCharacters = 8 * 1024 * 1024;
        OfficeLimits.MaxCfbStreamBytes = MaximumBytes;
        OfficeLimits.MaxExcelRows = 10_000;
        OfficeLimits.MaxExcelColumns = 512;
    }

    public static bool Supports(string path)
        => AttachmentDropImportService.IsSupportedPath(path) && !EmbeddedMediaReference.TryGetKind(path, out _);

    public static async Task<string?> ReadAsync(string path, CancellationToken token)
    {
        await Readers.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Read(path), token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // A locked, protected or malformed document still has its filename and Open button.
            return null;
        }
        finally
        {
            Readers.Release();
        }
    }

    private static string? Read(string path)
    {
        using var file = VaultRegularFile.OpenRead(path, share: FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > MaximumBytes)
        {
            return null;
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();
        var text = OfficeFactory.ReadText(file, extension);
        if (extension == ".doc" && string.IsNullOrWhiteSpace(text))
        {
            text = ReadSinglePieceWordText(file);
        }

        text = text?.Trim();
        if (text is null || text.Length <= MaximumCharacters)
        {
            return text;
        }

        var end = char.IsHighSurrogate(text[MaximumCharacters - 1]) ? MaximumCharacters - 1 : MaximumCharacters;
        return text[..end] + "…";
    }

    private static string? ReadSinglePieceWordText(Stream stream)
    {
        // Some LibreOffice DOC exports yield an empty DocReader result. Accept only
        // a single uncompressed Unicode piece covering the main story (MS-DOC FIB/PlcPcd).
        stream.Position = 0;
        using var document = CfbDocument.Open(stream, leaveOpen: true);
        var word = document.GetStreamData("WordDocument").AsSpan();
        if (word.Length < 426 || BinaryPrimitives.ReadUInt16LittleEndian(word) != 0xA5EC
            || (word[11] & 1) != 0 || word[32] != 14 || word[62] != 22)
        {
            return null;
        }

        var table = document.GetStreamData((word[11] & 2) != 0 ? "1Table" : "0Table").AsSpan();
        var count = BinaryPrimitives.ReadInt32LittleEndian(word[76..]);
        var offset = BinaryPrimitives.ReadInt32LittleEndian(word[418..]);
        var length = BinaryPrimitives.ReadInt32LittleEndian(word[422..]);
        if (count <= 0 || length != 21 || offset < 0 || offset > table.Length - length)
        {
            return null;
        }

        var piece = table.Slice(offset, length);
        var start = BinaryPrimitives.ReadInt32LittleEndian(piece[15..]);
        if (piece[0] != 2 || BinaryPrimitives.ReadInt32LittleEndian(piece[1..]) != 16
            || BinaryPrimitives.ReadInt32LittleEndian(piece[5..]) != 0
            || BinaryPrimitives.ReadInt32LittleEndian(piece[9..]) != count
            || start < 0 || start > word.Length || count > (word.Length - start) / 2)
        {
            return null;
        }

        return Encoding.Unicode.GetString(word.Slice(start, Math.Min(count, MaximumCharacters + 1) * 2));
    }
}
