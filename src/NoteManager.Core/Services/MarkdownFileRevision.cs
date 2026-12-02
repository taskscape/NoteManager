using System.Security.Cryptography;
using System.Text;

namespace NoteManager.App.Services;

internal sealed record MarkdownFileRevision(string Content, Encoding Encoding, byte[] Hash)
{
    public static readonly Encoding Utf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
    private static readonly Encoding Utf8Bom = new UTF8Encoding(true, throwOnInvalidBytes: true);
    private static readonly Encoding Utf16LittleEndian = new UnicodeEncoding(false, true, true);
    private static readonly Encoding Utf16BigEndian = new UnicodeEncoding(true, true, true);
    private static readonly Encoding Utf32LittleEndian = new UTF32Encoding(false, true, true);
    private static readonly Encoding Utf32BigEndian = new UTF32Encoding(true, true, true);

    private static readonly Encoding[] BomEncodings =
        [Utf32LittleEndian, Utf32BigEndian, Utf8Bom, Utf16LittleEndian, Utf16BigEndian];

    public static MarkdownFileRevision Read(string path) => Decode(ReadBytes(path));

    public static MarkdownFileRevision Decode(byte[] bytes)
    {
        var (content, encoding) = DecodeContent(bytes);
        return new(content, encoding, SHA256.HashData(bytes));
    }

    public static string ReadContent(string path) => DecodeContent(ReadBytes(path)).Content;

    internal static byte[] ReadBytes(string path)
    {
        using var stream = VaultRegularFile.OpenRead(path);
        var length = stream.Length;
        if (length > Array.MaxLength)
        {
            throw new IOException("The Markdown file is too large to read.");
        }

        var bytes = GC.AllocateUninitializedArray<byte>((int)length);
        stream.ReadExactly(bytes);
        return bytes;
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
