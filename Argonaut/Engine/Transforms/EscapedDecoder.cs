using System;
using System.Buffers;
using System.IO;
using System.Threading;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Progress;

namespace Argonaut.Engine.Transforms;

/// <summary>
/// Decodes a document that is one backslash-escaped string - JSON's escapes (RFC 8259) - into a
/// stream, in fixed-size chunks, so the memory a decode costs is one chunk whatever the size.
/// A wrapping quote pair at the very start and end of the text is removed with the escapes.
///
/// Synchronous and blocking: it belongs on a background thread. Strict as
/// <see cref="TextEscaping.JsonUnescape"/> is: an unknown escape fails, naming its byte offset.
/// </summary>
public static class EscapedDecoder
{
    private static readonly SearchValues<byte> Whitespace = SearchValues.Create(" \t\r\n"u8);

    private const int ChunkBytes = 48 * 1024;

    // The longest escape sequence a chunk must not end inside: a \uXXXX surrogate pair.
    private const int LongestEscape = 12;

    /// <summary>Decodes all of <paramref name="input"/>, which must have finished arriving, into
    /// <paramref name="output"/>.</summary>
    /// <param name="inputIsPrefix">The input is the start of a longer text, as a detection
    /// sniff's is: an escape cut at its end is dropped rather than refused, and the end is not
    /// searched for a closing quote.</param>
    /// <exception cref="TransformException">The text has an escape that is not valid; the message
    /// is for the user and names the byte offset.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="stopping"/> fired.</exception>
    public static void Decode(IByteSource input, Stream output, IProgressReporter? progress, CancellationToken stopping,
        bool inputIsPrefix = false)
    {
        if (!input.LengthSettled)
            throw new InvalidOperationException("A decode runs over a document that has finished arriving.");

        long length = input.AvailableLength;
        long position = 0;
        long end = length;
        if (length > 0 && input.ByteAt(0) == (byte)'"')
        {
            position = 1;
            if (!inputIsPrefix)
                end = WithoutClosingQuote(input, length);
        }

        byte[] window = ArrayPool<byte>.Shared.Rent(ChunkBytes + LongestEscape);
        try
        {
            var decoded = new ArrayBufferWriter<byte>(ChunkBytes);
            int carried = 0;
            long windowStart = position;
            while (true)
            {
                stopping.ThrowIfCancellationRequested();

                int want = (int)Math.Min(ChunkBytes, end - position);
                int read = want > 0 ? input.CopyTo(position, window.AsSpan(carried, want)) : 0;
                if (want > 0 && read == 0)
                    throw new InvalidOperationException($"The document ended at byte {position:N0} of {length:N0}.");

                position += read;
                int total = carried + read;
                bool atEnd = position >= end;
                int cut = atEnd && !inputIsPrefix ? total : CutBeforeUnfinishedEscape(window.AsSpan(0, total));

                decoded.ResetWrittenCount();
                try
                {
                    TextEscaping.JsonUnescape(window.AsSpan(0, cut), decoded);
                }
                catch (TransformException ex)
                {
                    long at = windowStart + FindInvalidEscape(window.AsSpan(0, cut));
                    throw new TransformException($"Byte {at:N0}: the text {ex.Message}.");
                }

                output.Write(decoded.WrittenSpan);

                windowStart += cut;
                carried = total - cut;
                window.AsSpan(cut, carried).CopyTo(window);
                progress?.Report("Unescaping", position, end);
                if (atEnd)
                    break;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(window);
        }
    }

    /// <summary>The end of the text with its closing quote - and the line break after it, if any -
    /// left off, when it has one: the text opened with a quote, so one at the end closes it. A
    /// quote the last backslashes escape is part of the text.</summary>
    private static long WithoutClosingQuote(IByteSource input, long length)
    {
        Span<byte> tail = stackalloc byte[64];
        long tailStart = Math.Max(0, length - tail.Length);
        int count = input.CopyTo(tailStart, tail);
        tail = tail[..count];
        int lastText = tail.LastIndexOfAnyExcept(Whitespace);

        // The opening quote is not also the closing one.
        if (lastText < 0 || tail[lastText] != (byte)'"' || tailStart + lastText == 0)
            return length;

        int backslashes = 0;
        while (backslashes < lastText && tail[lastText - 1 - backslashes] == (byte)'\\')
            backslashes++;

        return backslashes % 2 == 1 ? length : length - (count - lastText);
    }

    /// <summary>How much of <paramref name="text"/> to decode now: all of it, unless it ends inside
    /// an escape - or a high surrogate escape that its low half may follow - which waits for the
    /// next chunk.</summary>
    private static int CutBeforeUnfinishedEscape(ReadOnlySpan<byte> text)
    {
        int from = Math.Max(0, text.Length - LongestEscape);
        for (int at = from; at < text.Length; at++)
        {
            if (text[at] != (byte)'\\')
                continue;

            int backslashes = 0;
            while (backslashes < at && text[at - 1 - backslashes] == (byte)'\\')
                backslashes++;

            if (backslashes % 2 == 1)
                continue; // the second half of an escaped backslash

            int available = text.Length - at;
            if (available < 2)
                return at;

            if (text[at + 1] != (byte)'u')
                continue;

            if (available < 6)
                return at;

            if (IsHighSurrogate(text.Slice(at + 2, 4)) && available < LongestEscape)
                return at;
        }

        return text.Length;
    }

    private static bool IsHighSurrogate(ReadOnlySpan<byte> hex)
    {
        // D800-DBFF.
        return (hex[0] is (byte)'d' or (byte)'D')
            && hex[1] is (byte)'8' or (byte)'9' or (byte)'a' or (byte)'A' or (byte)'b' or (byte)'B';
    }

    /// <summary>Where in <paramref name="text"/> the first escape that is not valid begins - the
    /// end, when it is only cut short.</summary>
    private static int FindInvalidEscape(ReadOnlySpan<byte> text)
    {
        int at = 0;
        while (at < text.Length)
        {
            int slash = text[at..].IndexOf((byte)'\\');
            if (slash < 0)
                break;

            at += slash;
            if (at + 1 >= text.Length)
                return at;

            switch (text[at + 1])
            {
                case (byte)'"' or (byte)'\\' or (byte)'/' or (byte)'n' or (byte)'r' or (byte)'t' or (byte)'b' or (byte)'f':
                    at += 2;
                    break;
                case (byte)'u':
                    if (at + 6 > text.Length)
                        return at;

                    for (int i = 2; i < 6; i++)
                    {
                        if (!Uri.IsHexDigit((char)text[at + i]))
                            return at;
                    }

                    at += 6;
                    break;
                default:
                    return at;
            }
        }

        return Math.Min(at, text.Length);
    }
}
