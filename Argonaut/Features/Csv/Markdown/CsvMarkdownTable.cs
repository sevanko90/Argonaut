using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Indexing.Lines;

namespace Argonaut.Features.Csv.Markdown;

/// <summary>
/// Writes a CSV or TSV document as a GitHub-flavoured Markdown table: a header row, the
/// <c>| --- |</c> row under it, and one row per line.
///
/// Bytes go to bytes. The document is UTF-8 and so is the table, so a field is copied across with
/// only its quoting undone and its pipes escaped - nothing is decoded, and a multi-GB document is
/// written in two passes over its lines without allocating per field or per line.
///
/// Fields split the way the grid splits them (<see cref="CsvFieldReader"/>): a <c>"</c> toggles
/// quoting for the rest of the line, a delimiter inside quotes is not a split, and a field wrapped
/// in a pair of quotes loses them and has its doubled <c>""</c> made single. The table is as wide
/// as the widest line, found by the first pass, so a line with more fields than the header keeps
/// them rather than having Markdown drop them; a shorter line's missing cells are empty.
/// </summary>
public static class CsvMarkdownTable
{
    private const int ScanChunk = 1 << 20;
    private const int OutputBuffer = 1 << 16;

    /// <summary>
    /// Writes <paramref name="source"/> to <paramref name="output"/> as a table.
    /// </summary>
    /// <param name="names">The column names when they do not come from the document's first line -
    /// an excerpt's borrowed header, or none when every line is data - and then every line is a
    /// row; columns past the names are numbered "Column N". Null takes the first line as the
    /// header.</param>
    /// <exception cref="InvalidOperationException">The document is still arriving: a table is only
    /// written from a whole one.</exception>
    public static void Write(IByteSource source, byte delimiter, string[]? names, Stream output, CancellationToken stopping)
    {
        if (!source.LengthSettled)
            throw new InvalidOperationException("A Markdown table is written from a document that has finished arriving.");

        int columns = Math.Max(1, names?.Length ?? 0);
        foreach (var line in Lines(source, stopping))
            columns = Math.Max(columns, CountFields(Row(source, line), delimiter));

        using var writer = new ChunkedWriter(output);
        bool headerPending = names is null;
        if (names is not null)
            WriteNames(writer, names, columns);

        foreach (var line in Lines(source, stopping))
        {
            WriteRow(writer, Row(source, line), delimiter, columns);
            if (headerPending)
            {
                WriteRule(writer, columns);
                headerPending = false;
            }
        }

        // A document with no lines at all still has a table to write: one empty column.
        if (headerPending)
        {
            WriteRow(writer, [], delimiter, columns);
            WriteRule(writer, columns);
        }
    }

    /// <summary>The fields a line splits into, under the same quote rule as the grid.</summary>
    internal static int CountFields(ReadOnlySpan<byte> row, byte delimiter)
    {
        int count = 1;
        bool inQuotes = false;
        foreach (byte b in row)
        {
            if (b == (byte)'"')
                inQuotes = !inQuotes;
            else if (!inQuotes && b == delimiter)
                count++;
        }

        return count;
    }

    private static ReadOnlySpan<byte> Row(IByteSource source, FileLineSpan line)
    {
        var trimmed = LineReader.TrimTrailingNewline(source, line);
        return trimmed.Length == 0 ? [] : source.RequireContiguous(trimmed.Offset, trimmed.Length);
    }

    /// <summary>Every line of <paramref name="source"/>, its newline included; a last line with
    /// none is a line, and the nothing after a final newline is not.</summary>
    private static IEnumerable<FileLineSpan> Lines(IByteSource source, CancellationToken stopping)
    {
        long length = source.AvailableLength;
        long start = 0;
        while (start < length)
        {
            stopping.ThrowIfCancellationRequested();
            long newline = FindNewline(source, start, length);
            long end = newline < 0 ? length : newline + 1;
            yield return new FileLineSpan(start, checked((int)(end - start)));
            start = end;
        }
    }

    /// <summary>The offset of the first <c>\n</c> at or after <paramref name="from"/>, or -1.
    /// Advances by what each read returned, so a source split across buffers is read whole.</summary>
    private static long FindNewline(IByteSource source, long from, long length)
    {
        long at = from;
        while (at < length)
        {
            var chunk = source.GetContiguousSpan(at, (int)Math.Min(ScanChunk, length - at));
            if (chunk.IsEmpty)
                return -1;

            int found = chunk.IndexOf((byte)'\n');
            if (found >= 0)
                return at + found;

            at += chunk.Length;
        }

        return -1;
    }

    private static void WriteNames(ChunkedWriter writer, string[] names, int columns)
    {
        Span<byte> encoded = stackalloc byte[256];
        writer.Write("|"u8);
        for (int c = 0; c < columns; c++)
        {
            string name = c < names.Length ? names[c] : $"Column {c + 1}";
            byte[]? rented = null;
            int needed = Encoding.UTF8.GetMaxByteCount(name.Length);
            Span<byte> buffer = needed <= encoded.Length ? encoded : (rented = ArrayPool<byte>.Shared.Rent(needed));
            int written = Encoding.UTF8.GetBytes(name, buffer);
            writer.Write(" "u8);
            WriteEscaped(writer, buffer[..written]);
            writer.Write(" |"u8);
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented);
        }

        writer.Write("\n"u8);
        WriteRule(writer, columns);
    }

    private static void WriteRule(ChunkedWriter writer, int columns)
    {
        writer.Write("|"u8);
        for (int c = 0; c < columns; c++)
            writer.Write(" --- |"u8);
        writer.Write("\n"u8);
    }

    private static void WriteRow(ChunkedWriter writer, ReadOnlySpan<byte> row, byte delimiter, int columns)
    {
        writer.Write("|"u8);
        int written = 0;
        int fieldStart = 0;
        bool inQuotes = false;
        for (int i = 0; i <= row.Length; i++)
        {
            if (i < row.Length)
            {
                byte b = row[i];
                if (b == (byte)'"')
                {
                    inQuotes = !inQuotes;
                    continue;
                }

                if (inQuotes || b != delimiter)
                    continue;
            }

            writer.Write(" "u8);
            WriteField(writer, row[fieldStart..i]);
            writer.Write(" |"u8);
            written++;
            fieldStart = i + 1;
        }

        for (; written < columns; written++)
            writer.Write("  |"u8);
        writer.Write("\n"u8);
    }

    /// <summary>One field as a cell: a quoted field unquoted, its <c>""</c> made <c>"</c>.</summary>
    private static void WriteField(ChunkedWriter writer, ReadOnlySpan<byte> field)
    {
        if (field.Length < 2 || field[0] != (byte)'"' || field[^1] != (byte)'"')
        {
            WriteEscaped(writer, field);
            return;
        }

        var inner = field[1..^1];
        while (inner.IndexOf("\"\""u8) is var doubled and >= 0)
        {
            WriteEscaped(writer, inner[..(doubled + 1)]);
            inner = inner[(doubled + 2)..];
        }

        WriteEscaped(writer, inner);
    }

    /// <summary>Text as cell content: a <c>|</c> would end the cell, so it is written <c>\|</c>.</summary>
    private static void WriteEscaped(ChunkedWriter writer, ReadOnlySpan<byte> text)
    {
        while (text.IndexOf((byte)'|') is var pipe and >= 0)
        {
            writer.Write(text[..pipe]);
            writer.Write("\\|"u8);
            text = text[(pipe + 1)..];
        }

        writer.Write(text);
    }

    /// <summary>Gathers the many small writes a table is made of into pooled chunks, so the
    /// stream sees few large writes. Flushes what it holds on dispose; leaves the stream open.</summary>
    private sealed class ChunkedWriter(Stream output) : IDisposable
    {
        private byte[] buffer = ArrayPool<byte>.Shared.Rent(OutputBuffer);
        private int filled;

        public void Write(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty)
            {
                if (this.filled == this.buffer.Length)
                    Flush();

                int count = Math.Min(bytes.Length, this.buffer.Length - this.filled);
                bytes[..count].CopyTo(this.buffer.AsSpan(this.filled));
                this.filled += count;
                bytes = bytes[count..];
            }
        }

        private void Flush()
        {
            output.Write(this.buffer, 0, this.filled);
            this.filled = 0;
        }

        public void Dispose()
        {
            if (this.buffer.Length == 0)
                return;

            Flush();
            ArrayPool<byte>.Shared.Return(this.buffer);
            this.buffer = [];
        }
    }
}
