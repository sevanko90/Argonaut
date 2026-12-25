using System;
using System.Buffers;
using System.Linq;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Indexing.Trees;

namespace Argonaut.Features.Json.Indexing;

/// <summary>
/// JSON for <see cref="TreeCursor"/>: finds the next member or element in a container and gets
/// past values without reading them. A member's row starts at its name; its value start - the
/// row's identity - is the value's first byte. Kinds are <see cref="JsonTokenKind"/>.
///
/// It reads what the tree reads - comments are skipped, a trailing comma separates nothing - and
/// does not validate: <see cref="JsonDocumentValidator"/> does that once for the whole document,
/// so reading here stays a scan for the next significant byte.
/// </summary>
public sealed class JsonTreeReader(IByteSource source) : ITreeFormatReader
{
    /// <summary>The document level's kind: outside <see cref="JsonTokenKind"/>'s range.</summary>
    public const byte Document = byte.MaxValue;

    private const int ReadStride = 4096;

    /// <summary>What <see cref="JsonBlockClassifier"/> takes as blank: every byte up to a
    /// space.</summary>
    private static readonly SearchValues<byte> Blank = SearchValues.Create(Enumerable.Range(0, 0x21).Select(b => (byte)b).ToArray());
    private static readonly SearchValues<byte> StringStops = SearchValues.Create("\"\\"u8);

    /// <summary>What may end a bare run: blanks, brackets, a comma, a quote, a slash.</summary>
    private static readonly SearchValues<byte> BareRunStops =
        SearchValues.Create([.. Enumerable.Range(0, 0x21).Select(b => (byte)b), .. ",[]{}\"/"u8]);

    public byte DocumentKind => Document;

    public bool TryReadChild(byte containerKind, ref long position, out TreeNode child, out long closeStart)
    {
        child = default;
        long at = SkipTrivia(position);
        int next = Peek(at);

        // One comma joins two children. More, or a closing bracket with nothing open, are not
        // JSON and hold nothing to show; the index passes over them too.
        while (next == (byte)',' || (containerKind == Document && next is (byte)'}' or (byte)']'))
        {
            at = SkipTrivia(at + 1);
            next = Peek(at);
        }

        closeStart = at;
        if (next is < 0 or (byte)'}' or (byte)']')
            return false;

        long rowStart = at;
        long stringEnd = -1;
        while (next == (byte)'"')
        {
            // Settled first, then the peeks at the end of the data, so a name is only ever left
            // without its colon or its value when nothing more can arrive.
            bool settled = source.LengthSettled;
            stringEnd = StringEnd(at);
            long colon = SkipTrivia(stringEnd);
            int joining = Peek(colon);
            if (joining < 0 && !settled && at == rowStart && containerKind == (byte)JsonTokenKind.StartObject)
                return false;
            if (joining != (byte)':')
                break;

            at = SkipTrivia(colon + 1);
            next = Peek(at);
            if (next < 0 && !settled)
                return false;
        }

        position = at;
        child = next switch
        {
            (byte)'{' => new TreeNode(rowStart, at, -1, IsContainer: true, (byte)JsonTokenKind.StartObject),
            (byte)'[' => new TreeNode(rowStart, at, -1, IsContainer: true, (byte)JsonTokenKind.StartArray),
            (byte)'"' => new TreeNode(rowStart, at, stringEnd, IsContainer: false, (byte)JsonTokenKind.String),

            // A name with nothing after its colon.
            < 0 or (byte)',' or (byte)'}' or (byte)']' => new TreeNode(rowStart, at, at, IsContainer: false, (byte)JsonTokenKind.Invalid),
            _ => BareRun(rowStart, at),
        };
        return true;
    }

    public long FirstChildPosition(long containerStart) => containerStart + 1;

    public long SkipValue(long containerStart) => JsonStructuralScanner.TrySkipValue(source, containerStart, out long end) switch
    {
        JsonSkipOutcome.Skipped => end,

        // Still arriving: the container runs on past everything read so far.
        JsonSkipOutcome.Incomplete => long.MaxValue,

        // Not JSON the scanner can follow. Validation reports the error; the tree treats the
        // rest of the document as this container's.
        _ => source.AvailableLength,
    };

    public long CloseStart(long containerStart, long containerEnd) => containerEnd - 1;

    /// <summary>One past the closing quote of the string whose opening quote is at
    /// <paramref name="quote"/>, or the end of the data for an unterminated one.</summary>
    public long StringEnd(long quote)
    {
        long at = quote + 1;
        while (true)
        {
            var span = source.GetContiguousSpan(at, ReadStride);
            if (span.IsEmpty)
                return at;

            int stop = span.IndexOfAny(StringStops);
            if (stop < 0)
            {
                at += span.Length;
                continue;
            }

            if (span[stop] == (byte)'"')
                return at + stop + 1;

            at += stop + 2; // a backslash and the byte it escapes
        }
    }

    /// <summary>One past the closing quote of a member's name, given where its row and its value
    /// start. Text that is not JSON can join more than one string to a value with colons; all of
    /// them are the name then, so that none of the text goes unshown.</summary>
    public long NameEnd(long rowStart, long valueStart)
    {
        long end = StringEnd(rowStart);
        while (true)
        {
            // Almost every name: nothing but the colon and a space before the value.
            if (valueStart - end <= 2)
                return end;

            long next = SkipTrivia(SkipTrivia(end) + 1);
            if (next >= valueStart)
                return end;

            end = StringEnd(next);
        }
    }

    /// <summary>
    /// The unquoted value starting at <paramref name="start"/>: a number or keyword, or a run of
    /// text that is not JSON, taken whole - words, blanks and all - up to the next string,
    /// bracket or comma. Never empty, so the next read moves on past it.
    /// </summary>
    private TreeNode BareRun(long rowStart, long start)
    {
        long at = start;
        long end;
        while (true)
        {
            var span = source.GetContiguousSpan(at, ReadStride);
            if (span.IsEmpty)
            {
                end = at;
                break;
            }

            int stop = span.IndexOfAny(BareRunStops);
            if (stop < 0)
            {
                at += span.Length;
                continue;
            }

            at += stop;
            if (span[stop] == (byte)'"')
            {
                if (IsEscaped(at, start))
                {
                    at++;
                    continue;
                }

                end = at;
                break;
            }

            if (span[stop] is (byte)',' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}')
            {
                end = at;
                break;
            }

            // Blanks, a comment or a lone slash: the run goes on if more of it follows.
            long next = SkipTrivia(at);
            if (next == at)
            {
                at++;
                continue;
            }

            if (Peek(next) is < 0 or (byte)',' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'"')
            {
                end = at;
                break;
            }

            at = next;
        }

        return new TreeNode(rowStart, start, end, IsContainer: false, (byte)BareKind(start, end));
    }

    /// <summary>Whether an odd run of backslashes stands right before <paramref name="at"/>, as
    /// far back as <paramref name="floor"/>.</summary>
    private bool IsEscaped(long at, long floor)
    {
        long backslash = at;
        while (backslash > floor && source.ByteAt(backslash - 1) == (byte)'\\')
            backslash--;

        return ((at - backslash) & 1) != 0;
    }

    private JsonTokenKind BareKind(long start, long end)
    {
        // A value reaching the end of data still arriving may be cut short, so it is taken for
        // what it begins as.
        if (!source.LengthSettled && end >= source.AvailableLength)
        {
            return source.ByteAt(start) switch
            {
                (byte)'t' => JsonTokenKind.True,
                (byte)'f' => JsonTokenKind.False,
                (byte)'n' => JsonTokenKind.Null,
                (byte)'-' or (>= (byte)'0' and <= (byte)'9') => JsonTokenKind.Number,
                _ => JsonTokenKind.Invalid,
            };
        }

        switch (source.ByteAt(start))
        {
            case (byte)'t':
                return Is(start, end, "true"u8) ? JsonTokenKind.True : JsonTokenKind.Invalid;
            case (byte)'f':
                return Is(start, end, "false"u8) ? JsonTokenKind.False : JsonTokenKind.Invalid;
            case (byte)'n':
                return Is(start, end, "null"u8) ? JsonTokenKind.Null : JsonTokenKind.Invalid;
            default:
                return IsNumber(start, end) ? JsonTokenKind.Number : JsonTokenKind.Invalid;
        }
    }

    private bool Is(long start, long end, ReadOnlySpan<byte> keyword)
        => end - start == keyword.Length && source.RequireContiguous(start, keyword.Length).SequenceEqual(keyword);

    /// <summary>Whether the bytes are a number by JSON's grammar.</summary>
    private bool IsNumber(long start, long end)
    {
        long at = start;
        if (Peek(at) == (byte)'-')
            at++;

        long whole = at;
        at = DigitsEnd(at, end);
        if (at == whole || (at - whole > 1 && source.ByteAt(whole) == (byte)'0'))
            return false;

        if (at < end && source.ByteAt(at) == (byte)'.')
        {
            long fraction = ++at;
            at = DigitsEnd(at, end);
            if (at == fraction)
                return false;
        }

        if (at < end && source.ByteAt(at) is (byte)'e' or (byte)'E')
        {
            at++;
            if (at < end && source.ByteAt(at) is (byte)'+' or (byte)'-')
                at++;
            long exponent = at;
            at = DigitsEnd(at, end);
            if (at == exponent)
                return false;
        }

        return at == end;
    }

    private long DigitsEnd(long at, long end)
    {
        while (at < end && source.ByteAt(at) is >= (byte)'0' and <= (byte)'9')
            at++;

        return at;
    }

    /// <summary>The first byte at or after <paramref name="at"/> that is not whitespace or part
    /// of a comment.</summary>
    private long SkipTrivia(long at)
    {
        while (true)
        {
            var span = source.GetContiguousSpan(at, ReadStride);
            if (span.IsEmpty)
                return at;

            int content = span.IndexOfAnyExcept(Blank);
            if (content < 0)
            {
                at += span.Length;
                continue;
            }

            at += content;
            if (span[content] != (byte)'/')
                return at;

            switch (Peek(at + 1))
            {
                case (byte)'/':
                    at = LineEnd(at + 2);
                    break;
                case (byte)'*':
                    at = BlockCommentEnd(at + 2);
                    break;
                default:
                    return at; // a lone slash: not JSON, and not trivia
            }
        }
    }

    private long LineEnd(long at)
    {
        while (true)
        {
            var span = source.GetContiguousSpan(at, ReadStride);
            if (span.IsEmpty)
                return at;

            int newline = span.IndexOf((byte)'\n');
            if (newline >= 0)
                return at + newline + 1;

            at += span.Length;
        }
    }

    private long BlockCommentEnd(long at)
    {
        // Comments are rare and short; a byte at a time keeps "*/" split across buffers simple.
        for (int previous = -1, current; (current = Peek(at)) >= 0; previous = current, at++)
        {
            if (previous == (byte)'*' && current == (byte)'/')
                return at + 1;
        }

        return at;
    }

    private int Peek(long at) => at < source.AvailableLength ? source.ByteAt(at) : -1;
}
