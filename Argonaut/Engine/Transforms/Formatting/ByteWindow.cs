using System;
using System.Buffers;
using Argonaut.Engine.Bytes;

namespace Argonaut.Engine.Transforms.Formatting;

/// <summary>Reads a settled source a byte or a search at a time, holding the span last served so
/// that neighbouring reads do not ask the source again.</summary>
public ref struct ByteWindow(IByteSource source)
{
    private const int ReadStride = 64 * 1024;

    private ReadOnlySpan<byte> span;
    private long spanStart;

    /// <summary>The byte at <paramref name="offset"/>, or -1 past the end.</summary>
    public int Peek(long offset) => Load(offset) ? this.span[(int)(offset - this.spanStart)] : -1;

    /// <summary>The first offset at or after <paramref name="from"/> holding one of
    /// <paramref name="wanted"/>, or the end of the document.</summary>
    public long Find(long from, SearchValues<byte> wanted)
    {
        while (Load(from))
        {
            int at = this.span[(int)(from - this.spanStart)..].IndexOfAny(wanted);
            if (at >= 0)
                return from + at;

            from = this.spanStart + this.span.Length;
        }

        return from;
    }

    /// <summary>The first offset at or after <paramref name="from"/> holding none of
    /// <paramref name="skipped"/>, or the end of the document.</summary>
    public long SkipAll(long from, SearchValues<byte> skipped)
    {
        while (Load(from))
        {
            int at = this.span[(int)(from - this.spanStart)..].IndexOfAnyExcept(skipped);
            if (at >= 0)
                return from + at;

            from = this.spanStart + this.span.Length;
        }

        return from;
    }

    private bool Load(long offset)
    {
        if (offset >= this.spanStart && offset - this.spanStart < this.span.Length)
            return true;

        this.span = source.GetContiguousSpan(offset, ReadStride);
        this.spanStart = offset;
        return !this.span.IsEmpty;
    }
}
