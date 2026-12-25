using System.Security.Cryptography;
using System.Text;
using NoteManager.Plugins;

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

    public static Task<MarkdownFileRevision> ReadAsync(string path, CancellationToken cancellationToken)
        => ReadAsync(() => VaultRegularFile.OpenRead(path, asynchronous: true, share: FileShare.Read | FileShare.Delete),
            cancellationToken);

    // Reopen for every attempt. A stream whose length changed cannot provide
    // a trustworthy baseline for the next save.
    internal static async Task<MarkdownFileRevision> ReadAsync(Func<FileStream> open, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            // Cancel before opening a file or allocating its buffer on every attempt.
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var stream = open();
                var bytes = Allocate(stream);
                await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                CheckLength(stream, bytes);
                return Decode(bytes);
            }
            catch (IOException error) when (FileRetry.IsTransient(error))
            {
                if (attempt >= 3)
                {
                    if (error is EndOfStreamException)
                    {
                        throw new UnstableMarkdownException(error);
                    }
                    throw;
                }

                await Task.Delay(40 << attempt, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public static MarkdownFileRevision Decode(byte[] bytes)
    {
        var (content, encoding) = DecodeContent(bytes);
        return new(content, encoding, SHA256.HashData(bytes));
    }

    public static string ReadContent(string path) => DecodeContent(ReadBytes(path)).Content;

    internal static byte[] ReadBytes(string path)
        => ReadBytes(() => VaultRegularFile.OpenRead(path, share: FileShare.Read | FileShare.Delete));

    internal static byte[] ReadBytes(Func<FileStream> open)
    {
        // A renamed handle can still supply a complete snapshot. A truncated or
        // growing handle cannot, so retry the entire open and length check.
        try
        {
            return FileRetry.Run(() =>
            {
                using var stream = open();
                var bytes = Allocate(stream);
                stream.ReadExactly(bytes);
                CheckLength(stream, bytes);
                return bytes;
            });
        }
        catch (EndOfStreamException error)
        {
            throw new UnstableMarkdownException(error);
        }
    }

    private static byte[] Allocate(FileStream stream)
    {
        var length = stream.Length;
        CheckSize(length);
        return GC.AllocateUninitializedArray<byte>((int)length);
    }

    private static void CheckLength(FileStream stream, byte[] bytes)
    {
        if (stream.Length != bytes.Length)
        {
            throw new UnstableMarkdownException();
        }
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
