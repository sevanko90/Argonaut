using System;
using System.Buffers;
using Argonaut.Engine.Bytes;

namespace Argonaut.Features.Xml.Indexing;

/// <summary>
/// Steps through the attributes of a start tag, one per call and holding none, so a tag of any
/// size costs only the bytes stepped over. Like <see cref="XmlStructuralScanner"/> it advances by
/// what the source returns and requires nothing contiguous, and it does not validate: it reads
/// whatever a damaged tag leaves, and ends exactly where
/// <see cref="XmlStructuralScanner.TagEnd(IByteSource, long, out long)"/> says the tag does, by
/// treating quotes the same way.
/// </summary>
public static class XmlAttributeScanner
{
    private const int ReadStride = 4096;

    private static readonly SearchValues<byte> AttributeNameEnd = SearchValues.Create(" \t\r\n=/>\"'"u8);
    private static readonly SearchValues<byte> UnquotedValueEnd = SearchValues.Create(" \t\r\n>\"'"u8);

    /// <summary>One past the name of the element whose <c>&lt;</c> is at
    /// <paramref name="tagStart"/>: where its attributes are read from.</summary>
    public static long ElementNameEnd(IByteSource source, long tagStart) => Find(source, tagStart + 1, XmlStructuralScanner.NameEnd);

    /// <summary>
    /// Reads the next attribute at or after <paramref name="position"/>, which is the end of the
    /// element's name or of an attribute, and moves <paramref name="position"/> past it. False at
    /// the end of the tag, or of what has arrived of it.
    /// </summary>
    public static bool TryReadNext(IByteSource source, ref long position, out XmlAttribute attribute)
    {
        attribute = default;
        long start = SkipWhitespace(source, position);
        while (Peek(source, start) == '/')
            start = SkipWhitespace(source, start + 1);

        if (Peek(source, start) is -1 or '>')
            return false;

        long nameEnd = Find(source, start, AttributeNameEnd);
        long at = SkipWhitespace(source, nameEnd);
        bool hasEquals = Peek(source, at) == '=';
        if (hasEquals)
            at = SkipWhitespace(source, at + 1);

        int quote = Peek(source, at);
        if (quote is '"' or '\'' && (hasEquals || nameEnd == start))
        {
            long valueEnd = FindByte(source, at + 1, (byte)quote);
            position = Peek(source, valueEnd) < 0 ? valueEnd : valueEnd + 1;
            attribute = new XmlAttribute(start, nameEnd, at + 1, valueEnd, position);
            return true;
        }

        if (!hasEquals)
        {
            position = nameEnd;
            attribute = new XmlAttribute(start, nameEnd, nameEnd, nameEnd, nameEnd);
            return true;
        }

        // Not well-formed: a value with no quotes runs to the next space, or the tag's end.
        long unquotedEnd = Find(source, at, UnquotedValueEnd);
        if (unquotedEnd > at && Peek(source, unquotedEnd) == '>' && Peek(source, unquotedEnd - 1) == '/')
            unquotedEnd--;

        position = unquotedEnd;
        attribute = new XmlAttribute(start, nameEnd, at, unquotedEnd, unquotedEnd);
        return true;
    }

    private static int Peek(IByteSource source, long at) => at < source.AvailableLength ? source.ByteAt(at) : -1;

    private static long Find(IByteSource source, long at, SearchValues<byte> stops)
    {
        while (true)
        {
            var span = source.GetContiguousSpan(at, ReadStride);
            if (span.IsEmpty)
                return at;

            int stop = span.IndexOfAny(stops);
            if (stop >= 0)
                return at + stop;

            at += span.Length;
        }
    }

    private static long FindByte(IByteSource source, long at, byte stop)
    {
        while (true)
        {
            var span = source.GetContiguousSpan(at, ReadStride);
            if (span.IsEmpty)
                return at;

            int found = span.IndexOf(stop);
            if (found >= 0)
                return at + found;

            at += span.Length;
        }
    }

    private static long SkipWhitespace(IByteSource source, long at)
    {
        while (true)
        {
            var span = source.GetContiguousSpan(at, ReadStride);
            if (span.IsEmpty)
                return at;

            int content = span.IndexOfAnyExcept(XmlStructuralScanner.Whitespace);
            if (content >= 0)
                return at + content;

            at += span.Length;
        }
    }
}
