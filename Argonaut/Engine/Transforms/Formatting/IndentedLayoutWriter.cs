using System;
using System.Buffers;
using System.Threading;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;

namespace Argonaut.Engine.Transforms.Formatting;

/// <summary>What goes between two pieces of a formatted document.</summary>
public enum Separation
{
    None,
    Space,

    /// <summary>A line break and the indent. One blank line is kept where the document had any.</summary>
    LineBreak,
}

/// <summary>
/// Writes a document out again piece by piece, replacing the whitespace between the pieces. The
/// formatter decides what is a piece and what goes before it; this owns the indent, the line
/// breaks and the promise that nothing is lost. Pieces are ranges of the document given in
/// order, and anything other than whitespace left out between two of them is copied where it
/// stood, so a formatter's mistake costs layout and never content.
/// </summary>
public sealed class IndentedLayoutWriter
{
    private const int IndentWidth = 2;
    private const int CopyStride = 64 * 1024;

    /// <summary>The bytes treated as whitespace between pieces.</summary>
    public static readonly SearchValues<byte> Whitespace = SearchValues.Create(" \t\r\n"u8);

    private readonly IByteSource document;
    private readonly byte[] lineBreak;
    private readonly long trackedOffset;
    private readonly IBufferWriter<byte> output;
    private readonly CancellationToken stopping;

    private long written;
    private long lineBreaksWritten;
    private long trackedInOutput = -1;
    private bool hasPieces;
    private int piecesSinceCheck;

    public IndentedLayoutWriter(IByteSource document, LineEndingStyle lineEnding, long trackedOffset,
        IBufferWriter<byte> output, CancellationToken stopping)
    {
        this.document = document;
        this.lineBreak = LineEndingBytes.Of(lineEnding).ToArray();
        this.trackedOffset = trackedOffset;
        this.output = output;
        this.stopping = stopping;

        Span<byte> start = stackalloc byte[3];
        if (document.CopyTo(0, start) == 3 && start.SequenceEqual("\uFEFF"u8))
            CopyBytes(3);
    }

    /// <summary>How far into the document has been written.</summary>
    public long Position { get; private set; }

    /// <summary>How many levels in the next line break indents.</summary>
    public int Depth { get; set; }

    /// <summary>How the whitespace before a piece starting at <paramref name="start"/> was
    /// written: none, spaces on the same line, or at least one line break.</summary>
    public Separation SeparationBefore(long start)
    {
        if (start <= Position)
            return Separation.None;

        return MeasureGap(start).LineBreaks > 0 ? Separation.LineBreak : Separation.Space;
    }

    /// <summary>Copies the document's bytes from <paramref name="start"/> to
    /// <paramref name="end"/>, with <paramref name="before"/> in place of the whitespace they
    /// followed. The first piece has nothing before it.</summary>
    public void Copy(long start, long end, Separation before)
    {
        if ((++this.piecesSinceCheck & 0xFFF) == 0)
            this.stopping.ThrowIfCancellationRequested();

        // Text at the end of a piece, with whitespace after it, stays there.
        if (Position == this.trackedOffset)
            Track(this.written);

        var gap = MeasureGap(start);
        if (gap.HasContent)
        {
            CopyBytes(start);
        }
        else
        {
            if (this.hasPieces)
                Separate(before, gap.LineBreaks);

            if (this.trackedOffset > Position && this.trackedOffset < start)
                Track(this.written);
            else if (this.trackedOffset == Position && start == Position)
                this.trackedInOutput = this.written; // between two that touched: with the second

            Position = start;
        }

        CopyBytes(end);
        this.hasPieces = true;
    }

    /// <summary>Ends the output of a document that was laid out to its end.</summary>
    public FormatResult Finish()
    {
        long end = this.document.AvailableLength;
        if (Position == this.trackedOffset)
            Track(this.written);

        var gap = MeasureGap(end);
        if (gap.HasContent || !this.hasPieces)
            CopyBytes(end);
        else if (gap.LineBreaks > 0)
            WriteLineBreak();

        return new FormatResult(this.trackedInOutput >= 0 ? this.trackedInOutput : this.written, null);
    }

    /// <summary>Ends the output by copying everything not yet written exactly as it is, because
    /// of <paramref name="reason"/> at <paramref name="troubleAt"/>.</summary>
    public FormatResult StopAt(long troubleAt, string reason)
    {
        CopyBytes(troubleAt);
        var stop = new FormatStop(reason, this.lineBreaksWritten + 1, this.written);
        CopyBytes(this.document.AvailableLength);
        return new FormatResult(this.trackedInOutput >= 0 ? this.trackedInOutput : this.written, stop);
    }

    private void Separate(Separation separation, long lineBreaksBefore)
    {
        switch (separation)
        {
            case Separation.Space:
                this.output.Write(" "u8);
                this.written++;
                break;

            case Separation.LineBreak:
                WriteLineBreak();
                if (lineBreaksBefore > 1)
                    WriteLineBreak();

                WriteIndent();
                break;
        }
    }

    private void WriteLineBreak()
    {
        this.output.Write(this.lineBreak);
        this.written += this.lineBreak.Length;
        this.lineBreaksWritten++;
    }

    private void WriteIndent()
    {
        long remaining = (long)Depth * IndentWidth;
        this.written += remaining;
        while (remaining > 0)
        {
            var span = this.output.GetSpan();
            int length = (int)Math.Min(span.Length, remaining);
            span[..length].Fill((byte)' ');
            this.output.Advance(length);
            remaining -= length;
        }
    }

    private void Track(long outputOffset)
    {
        if (this.trackedInOutput < 0)
            this.trackedInOutput = outputOffset;
    }

    private void CopyBytes(long end)
    {
        if (this.trackedOffset >= Position && this.trackedOffset <= end)
            Track(this.written + this.trackedOffset - Position);

        while (Position < end)
        {
            this.stopping.ThrowIfCancellationRequested();
            var span = this.document.GetContiguousSpan(Position, (int)Math.Min(CopyStride, end - Position));
            if (span.IsEmpty)
                throw new InvalidOperationException($"The document ended at {Position}, before {end}.");

            this.output.Write(span);
            this.lineBreaksWritten += span.Count((byte)'\n');
            this.written += span.Length;
            Position += span.Length;
        }
    }

    /// <summary>What lies between what has been written and <paramref name="end"/>.</summary>
    private (long LineBreaks, bool HasContent) MeasureGap(long end)
    {
        long lineBreaks = 0;
        bool afterReturn = false;
        long at = Position;
        while (at < end)
        {
            var span = this.document.GetContiguousSpan(at, (int)Math.Min(CopyStride, end - at));
            if (span.IsEmpty)
                break;

            foreach (byte b in span)
            {
                switch (b)
                {
                    case (byte)'\n':
                        if (!afterReturn)
                            lineBreaks++;
                        break;
                    case (byte)'\r':
                        lineBreaks++;
                        break;
                    case (byte)' ' or (byte)'\t':
                        break;
                    default:
                        return (lineBreaks, true);
                }

                afterReturn = b == (byte)'\r';
            }

            at += span.Length;
        }

        return (lineBreaks, false);
    }
}
