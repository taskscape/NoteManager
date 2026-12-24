using System.Security.Cryptography;
using System.Text;

namespace NoteManager.App.Services;

internal sealed record MarkdownFileRevision(string Content, Encoding Encoding, byte[] Hash)
{
    internal const int MaximumBytes = 8 * 1024 * 1024;
    public static readonly Encoding Utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf8Bom = new UTF8Encoding(true, throwOnInvalidBytes: true);
    private static readonly Encoding Utf16LittleEndian = new UnicodeEncoding(false, true, true);
    private static readonly Encoding Utf16BigEndian = new UnicodeEncoding(true, true, true);
    private static readonly Encoding Utf32LittleEndian = new UTF32Encoding(false, true, true);
    private static readonly Encoding Utf32BigEndian = new UTF32Encoding(true, true, true);

    private static readonly Encoding[] BomEncodings =
        [Utf32LittleEndian, Utf32BigEndian, Utf8Bom, Utf16LittleEndian, Utf16BigEndian];

    public static MarkdownFileRevision Read(string path) => Decode(ReadBytes(path));

    public static async Task<MarkdownFileRevision> ReadAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = VaultRegularFile.OpenRead(path, asynchronous: true, share: FileShare.Read | FileShare.Delete);
        var length = stream.Length;
        CheckSize(length);

        var bytes = GC.AllocateUninitializedArray<byte>((int)length);
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        return Decode(bytes);
    }

    public static MarkdownFileRevision Decode(byte[] bytes)
    {
        var (content, encoding) = DecodeContent(bytes);
        return new(content, encoding, SHA256.HashData(bytes));
    }

    public static string ReadContent(string path) => DecodeContent(ReadBytes(path)).Content;

    internal static byte[] ReadBytes(string path)
    {
        // A background index read can finish on the old handle during an atomic save.
        using var stream = VaultRegularFile.OpenRead(path, share: FileShare.Read | FileShare.Delete);
        var length = stream.Length;
        CheckSize(length);

        var bytes = GC.AllocateUninitializedArray<byte>((int)length);
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal static void CheckSize(long length)
    {
        if (length > MaximumBytes)
        {
            throw new MarkdownFileTooLargeException();
        }
    }

    private static (string Content, Encoding Encoding) DecodeContent(byte[] bytes)
    {
        var encoding = Utf8;
        var preambleLength = 0;
        foreach (var candidate in BomEncodings)
        {
            if (bytes.AsSpan().StartsWith(candidate.Preamble))
            {
                encoding = candidate;
                preambleLength = candidate.Preamble.Length;
                break;
            }
        }

        try
        {
            return (encoding.GetString(bytes.AsSpan(preambleLength)), encoding);
        }
        catch (DecoderFallbackException exception)
        {
            throw new InvalidMarkdownEncodingException(exception);
        }
    }

    public bool Matches(ReadOnlySpan<byte> hash) => hash.SequenceEqual(Hash);
}

internal sealed class InvalidMarkdownEncodingException(DecoderFallbackException cause)
    : IOException("The note is not valid UTF-8 or BOM-marked UTF-16/UTF-32. Convert it to a supported encoding before editing.", cause);

internal sealed class MarkdownFileTooLargeException()
    : IOException($"This Markdown file exceeds the {MarkdownFileRevision.MaximumBytes / 1024 / 1024} MiB editing and indexing limit.");
