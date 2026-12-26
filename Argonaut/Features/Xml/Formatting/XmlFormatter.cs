using System.Buffers;
using System.Threading;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Transforms.Formatting;
using Argonaut.Features.Xml.Indexing;

namespace Argonaut.Features.Xml.Formatting;

/// <summary>
/// Lays out XML, one element, comment or processing instruction to a line.
///
/// Whitespace beside text is part of the document, so an element that directly holds text is
/// left as written, all of it, as is one marked <c>xml:space="preserve"</c>. Which those are is
/// known only at their ends, so <see cref="XmlLayoutSurvey"/> reads the document first.
///
/// Close tags need not match: one that closes nothing is laid out and changes no indent, and one
/// that closes an outer element closes those inside it.
/// </summary>
public sealed class XmlFormatter : IDocumentFormatter
{
    private static readonly SearchValues<byte> LineBreaks = SearchValues.Create("\r\n"u8);

    public string DisplayName => "XML";

    public bool CanFormat(string? fileName) => true;

    public FormatResult Format(IByteSource document, LineEndingStyle lineEnding, long trackedOffset,
        IBufferWriter<byte> output, CancellationToken stopping)
    {
        var writer = new IndentedLayoutWriter(document, lineEnding, trackedOffset, output, stopping);
        var survey = XmlLayoutSurvey.Read(document, writer.Position, stopping);
        var open = new XmlOpenElements(document);
        int nextKept = 0;
        bool insideUnclosedText = false;

        while (true)
        {
            var piece = XmlPiece.ReadAt(document, writer.Position);
            if (survey.Stop is { } stop && piece.Start >= stop.CopyFrom)
                return writer.StopAt(stop.TroubleAt, stop.Reason);

            if (piece.Kind == XmlPieceKind.End)
                return writer.Finish();

            var before = insideUnclosedText ? Separation.None : Separation.LineBreak;
            insideUnclosedText = false;

            if (nextKept < survey.Kept.Count && survey.Kept[nextKept].Start == piece.Start)
            {
                var kept = survey.Kept[nextKept++];
                writer.Copy(kept.Start, kept.End, before);
                insideUnclosedText = kept.EndsUnclosed;
                continue;
            }

            switch (piece.Kind)
            {
                case XmlPieceKind.StartTag:
                    CopyTag(document, writer, piece, before);
                    if (TextOnlyElementEnd(document, piece) is { } elementEnd)
                    {
                        writer.Copy(piece.End, elementEnd, Separation.None);
                        break;
                    }

                    open.Push(piece.Start);
                    writer.Depth = open.Count;
                    break;

                case XmlPieceKind.EmptyTag:
                    CopyTag(document, writer, piece, before);
                    break;

                case XmlPieceKind.CloseTag:
                    if (open.FindMatch(piece.Start) is var match and >= 0)
                        open.PopTo(match);

                    writer.Depth = open.Count;
                    writer.Copy(piece.Start, piece.End, before);
                    break;

                case XmlPieceKind.Comment when writer.SeparationBefore(piece.Start) == Separation.Space:
                    // A comment stays beside what it was written beside.
                    writer.Copy(piece.Start, piece.End, before == Separation.None ? before : Separation.Space);
                    break;

                default:
                    writer.Copy(piece.Start, piece.End, before);
                    break;
            }
        }
    }

    /// <summary>Copies a start tag with its attributes on the lines they were on, those that began
    /// a line indented one level further than the tag.</summary>
    private static void CopyTag(IByteSource document, IndentedLayoutWriter writer, XmlPiece tag, Separation before)
    {
        long position = XmlAttributeScanner.ElementNameEnd(document, tag.Start);
        writer.Copy(tag.Start, position, before);

        writer.Depth++;
        while (XmlAttributeScanner.TryReadNext(document, ref position, out var attribute))
            writer.Copy(attribute.Start, attribute.End, writer.SeparationBefore(attribute.Start));
        writer.Depth--;

        long closeStart = tag.End - (tag.Kind == XmlPieceKind.EmptyTag ? 2 : 1);
        if (closeStart < writer.Position)
            closeStart = writer.Position;

        bool spaced = tag.Kind == XmlPieceKind.EmptyTag && writer.SeparationBefore(closeStart) != Separation.None;
        writer.Copy(closeStart, tag.End, spaced ? Separation.Space : Separation.None);
    }

    /// <summary>
    /// Where the element <paramref name="tag"/> starts ends, if it holds text alone, or nothing:
    /// its content is copied as it is. Null for one holding markup, and for one holding only
    /// whitespace with a line break in it, which is layout.
    /// </summary>
    private static long? TextOnlyElementEnd(IByteSource document, XmlPiece tag)
    {
        bool hasText = false;
        long at = tag.End;
        while (true)
        {
            var piece = XmlPiece.ReadAt(document, at);
            switch (piece.Kind)
            {
                case XmlPieceKind.Text or XmlPieceKind.CData:
                    hasText = true;
                    at = piece.End;
                    continue;

                case XmlPieceKind.CloseTag when XmlOpenElements.IsClosedBy(document, tag.Start, piece.Start):
                    return hasText || !HasLineBreak(document, tag.End, piece.Start) ? piece.End : null;

                default:
                    return null;
            }
        }
    }

    private static bool HasLineBreak(IByteSource document, long start, long end)
    {
        var window = new ByteWindow(document);
        return window.Find(start, LineBreaks) < end;
    }
}
