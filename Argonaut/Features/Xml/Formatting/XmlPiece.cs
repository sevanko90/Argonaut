using System;
using System.Buffers;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Transforms.Formatting;
using Argonaut.Features.Xml.Indexing;

namespace Argonaut.Features.Xml.Formatting;

internal enum XmlPieceKind
{
    /// <summary>The end of the document.</summary>
    End,
    StartTag,
    EmptyTag,
    CloseTag,
    Comment,
    CData,
    ProcessingInstruction,
    Doctype,
    Text,

    /// <summary>Markup that cannot be followed; <see cref="XmlPiece.Trouble"/> says why.</summary>
    Broken,
}

/// <summary>One tag, comment, run of text or other construct of a settled document, as the
/// formatter lays it out. Text starts at its first byte that is not whitespace.</summary>
internal readonly record struct XmlPiece(XmlPieceKind Kind, long Start, long End, string? Trouble = null)
{
    private const int LongestOpening = 9; // <![CDATA[ and <!DOCTYPE

    private static readonly SearchValues<byte> TagOpening = SearchValues.Create("<"u8);

    /// <summary>The piece at or after <paramref name="position"/>, over any whitespace.</summary>
    public static XmlPiece ReadAt(IByteSource document, long position)
    {
        var window = new ByteWindow(document);
        long start = window.SkipAll(position, IndentedLayoutWriter.Whitespace);
        int first = window.Peek(start);
        if (first < 0)
            return new XmlPiece(XmlPieceKind.End, start, start);

        if (first != '<')
        {
            XmlStructuralScanner.NextMarkup(document, start, out long textEnd);
            return new XmlPiece(XmlPieceKind.Text, start, textEnd);
        }

        Span<byte> buffer = stackalloc byte[LongestOpening];
        ReadOnlySpan<byte> opening = buffer[..document.CopyTo(start, buffer)];

        if (opening.StartsWith("</"u8))
        {
            var resume = XmlScanResume.CloseTag(start);
            var found = XmlStructuralScanner.CloseTagEnd(document, ref resume, out long end);
            return Ended(XmlPieceKind.CloseTag, found, start, end, "the tag is not closed");
        }

        if (opening.StartsWith("<!--"u8))
        {
            var resume = XmlScanResume.Comment(start);
            var found = XmlStructuralScanner.CommentEnd(document, ref resume, out long end);
            return Ended(XmlPieceKind.Comment, found, start, end, "the comment is not closed");
        }

        if (opening.StartsWith("<![CDATA["u8))
        {
            var resume = XmlScanResume.CData(start);
            var found = XmlStructuralScanner.CDataEnd(document, ref resume, out long end);
            return Ended(XmlPieceKind.CData, found, start, end, "the CDATA section is not closed");
        }

        if (opening.StartsWith("<!DOCTYPE"u8))
        {
            var resume = XmlScanResume.Doctype(start);
            var found = XmlStructuralScanner.DoctypeEnd(document, ref resume, out long end);
            return Ended(XmlPieceKind.Doctype, found, start, end, "the DOCTYPE is not closed");
        }

        if (opening.StartsWith("<?"u8))
        {
            var resume = XmlScanResume.ProcessingInstruction(start);
            var found = XmlStructuralScanner.ProcessingInstructionEnd(document, ref resume, out long end);
            return Ended(XmlPieceKind.ProcessingInstruction, found, start, end, "the processing instruction is not closed");
        }

        if (opening.Length < 2 || !CanStartName(opening[1]))
            return new XmlPiece(XmlPieceKind.Broken, start, start, "“<” does not start a tag here; write it as &lt; in text");

        var tag = XmlStructuralScanner.TagEnd(document, start, out long tagEnd);
        if (tag != XmlScanOutcome.Found)
            return new XmlPiece(XmlPieceKind.Broken, start, start, "the tag, or a quote in it, is not closed");

        // XML allows no '<' in a tag. One there means a quote or a '>' is missing, and what
        // follows would be read inside out.
        if (window.Find(start + 1, TagOpening) < tagEnd)
            return new XmlPiece(XmlPieceKind.Broken, start, start, "the tag, or a quote in it, is not closed");

        var kind = XmlStructuralScanner.IsSelfClosing(document, tagEnd) ? XmlPieceKind.EmptyTag : XmlPieceKind.StartTag;
        return new XmlPiece(kind, start, tagEnd);
    }

    private static XmlPiece Ended(XmlPieceKind kind, XmlScanOutcome found, long start, long end, string trouble) =>
        found == XmlScanOutcome.Found
            ? new XmlPiece(kind, start, end)
            : new XmlPiece(XmlPieceKind.Broken, start, start, trouble);

    private static bool CanStartName(byte b) => char.IsAsciiLetter((char)b) || b is (byte)'_' or (byte)':' or >= 0x80;
}
