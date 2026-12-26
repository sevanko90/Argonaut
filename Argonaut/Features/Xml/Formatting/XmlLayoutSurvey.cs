using System;
using System.Collections.Generic;
using System.Threading;
using Argonaut.Engine.Bytes;
using Argonaut.Features.Xml.Indexing;

namespace Argonaut.Features.Xml.Formatting;

/// <summary>
/// What has to be known about a document before the first line of it is laid out: which elements
/// are kept as written, and where, if anywhere, it can no longer be followed.
/// </summary>
internal sealed class XmlLayoutSurvey
{
    /// <summary>An element copied exactly as written.</summary>
    /// <param name="EndsUnclosed">It has no close tag of its own and ends where an outer
    /// element's begins, so the whitespace there is still its text.</param>
    public readonly record struct KeptElement(long Start, long End, bool EndsUnclosed);

    /// <param name="CopyFrom">Everything from here is copied as it is.</param>
    /// <param name="TroubleAt">What is wrong; at or after <paramref name="CopyFrom"/>.</param>
    public sealed record SurveyStop(long CopyFrom, long TroubleAt, string Reason);

    private struct Element
    {
        public long Start;
        public bool HasText;
        public bool HasMarkup;
        public bool PreservesSpace;

        public readonly bool IsKept => HasText || PreservesSpace;
    }

    private readonly List<KeptElement> kept = [];

    /// <summary>The kept elements in document order, none inside another. One with only text in
    /// it is left out, since the formatter can see that for itself and there may be a great many.</summary>
    public IReadOnlyList<KeptElement> Kept => this.kept;

    public SurveyStop? Stop { get; private set; }

    public static XmlLayoutSurvey Read(IByteSource document, long position, CancellationToken stopping)
    {
        var survey = new XmlLayoutSurvey();
        survey.ReadFrom(document, position, stopping);
        return survey;
    }

    private void ReadFrom(IByteSource document, long position, CancellationToken stopping)
    {
        // The same elements twice: their tags for matching, and what is known of each.
        var open = new XmlOpenElements(document);
        var elements = new List<Element>();
        int sinceCheck = 0;

        while (true)
        {
            if ((++sinceCheck & 0xFFF) == 0)
                stopping.ThrowIfCancellationRequested();

            var piece = XmlPiece.ReadAt(document, position);
            position = piece.End;
            switch (piece.Kind)
            {
                case XmlPieceKind.End:
                    StopInUnclosedText(elements);
                    return;

                case XmlPieceKind.Broken:
                    Stop = new SurveyStop(piece.Start, piece.Start, piece.Trouble!);
                    StopInUnclosedText(elements);
                    return;

                case XmlPieceKind.Text or XmlPieceKind.CData when elements.Count == 0:
                    Stop = new SurveyStop(piece.Start, piece.Start, "there is text outside the root element");
                    return;

                case XmlPieceKind.Text or XmlPieceKind.CData:
                    Mark(elements, text: true);
                    break;

                case XmlPieceKind.StartTag:
                    Mark(elements, text: false);
                    open.Push(piece.Start);
                    elements.Add(new Element { Start = piece.Start, PreservesSpace = PreservesSpace(document, piece.Start) });
                    break;

                case XmlPieceKind.CloseTag:
                    int match = open.FindMatch(piece.Start);
                    if (match < 0)
                    {
                        Mark(elements, text: false);
                        break;
                    }

                    for (int i = elements.Count - 1; i >= match; i--)
                    {
                        var element = elements[i];
                        bool closed = i == match;
                        bool textAlone = closed && !element.HasMarkup && !element.PreservesSpace;
                        if (element.IsKept && !textAlone)
                            Keep(new KeptElement(element.Start, closed ? piece.End : piece.Start, EndsUnclosed: !closed));
                    }

                    open.PopTo(match);
                    elements.RemoveRange(match, elements.Count - match);
                    break;

                default:
                    Mark(elements, text: false);
                    break;
            }
        }
    }

    private static void Mark(List<Element> elements, bool text)
    {
        if (elements.Count == 0)
            return;

        var innermost = elements[^1];
        innermost.HasText |= text;
        innermost.HasMarkup |= !text;
        elements[^1] = innermost;
    }

    /// <summary>Adds an element, in place of those inside it.</summary>
    private void Keep(KeptElement element)
    {
        while (this.kept.Count > 0 && this.kept[^1].Start > element.Start)
            this.kept.RemoveAt(this.kept.Count - 1);

        this.kept.Add(element);
    }

    /// <summary>An element that holds text and is still open at the end takes the rest of the
    /// document with it, since there is no telling where its text stops.</summary>
    private void StopInUnclosedText(List<Element> elements)
    {
        foreach (var element in elements)
        {
            if (!element.IsKept)
                continue;

            Stop = Stop is { } stop
                ? stop with { CopyFrom = element.Start }
                : new SurveyStop(element.Start, element.Start, "the element holds text and is never closed");
            return;
        }
    }

    private static bool PreservesSpace(IByteSource document, long tagStart)
    {
        long position = XmlAttributeScanner.ElementNameEnd(document, tagStart);
        while (XmlAttributeScanner.TryReadNext(document, ref position, out var attribute))
        {
            if (Reads(document, attribute.Start, attribute.NameEnd, "xml:space"u8))
                return Reads(document, attribute.ValueStart, attribute.ValueEnd, "preserve"u8);
        }

        return false;
    }

    private static bool Reads(IByteSource document, long start, long end, ReadOnlySpan<byte> expected)
    {
        Span<byte> actual = stackalloc byte[16];
        return end - start == expected.Length
            && document.CopyTo(start, actual[..expected.Length]) == expected.Length
            && actual[..expected.Length].SequenceEqual(expected);
    }
}
