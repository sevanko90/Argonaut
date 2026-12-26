using System;
using System.Buffers;
using System.IO;
using System.Threading;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Transforms.Formatting;

namespace Argonaut.Features.Json.Formatting;

/// <summary>
/// Lays out JSON, and JSON with comments, one member or element to a line.
///
/// It does not parse. It reads strings, comments, brackets, commas, colons and <i>bare runs</i>
/// (anything else, up to the next of those or the end of the line), and places each by what came
/// before it, so a missing comma, a stray bracket or a bad literal is laid out like the rest and
/// kept. Nothing stops it. A string may run over several lines, as one copied out of a wrapped page
/// does, and one whose closing quote is missing ends with its line. A line of prose among the JSON,
/// a page header say, is left as written on a line of its own.
/// </summary>
public sealed class JsonFormatter : IDocumentFormatter
{
    private static readonly SearchValues<byte> BareRunStop = SearchValues.Create("{}[],:\"/\r\n"u8);
    private static readonly SearchValues<byte> DoubleQuotedStop = SearchValues.Create("\"\\"u8);
    private static readonly SearchValues<byte> SingleQuotedStop = SearchValues.Create("'\\"u8);
    private static readonly SearchValues<byte> ProseEnd = SearchValues.Create("{}[]\"'\r\n"u8);
    private static readonly SearchValues<byte> Blanks = SearchValues.Create(" \t"u8);
    private static readonly SearchValues<byte> LineBreaks = SearchValues.Create("\r\n"u8);
    private static readonly SearchValues<byte> Star = SearchValues.Create("*"u8);

    private enum Piece
    {
        /// <summary>Before the first piece.</summary>
        Nothing,
        Open,
        Close,
        Comma,
        Colon,

        /// <summary>A string or a bare run.</summary>
        Scalar,
    }

    public string DisplayName => "JSON";

    /// <summary>False for NDJSON, where a line is a record.</summary>
    public bool CanFormat(string? fileName) =>
        Path.GetExtension(fileName)?.ToLowerInvariant() is not (".ndjson" or ".jsonl");

    public FormatResult Format(IByteSource document, LineEndingStyle lineEnding, long trackedOffset,
        IBufferWriter<byte> output, CancellationToken stopping)
    {
        var writer = new IndentedLayoutWriter(document, lineEnding, trackedOffset, output, stopping);
        var window = new ByteWindow(document);

        // The last piece that was not a comment, whether one followed it, and whether the next
        // piece has to start a line because the last one runs to the end of its own.
        var previous = Piece.Nothing;
        bool afterComment = false;
        bool lineIsOver = false;

        while (true)
        {
            long start = window.SkipAll(writer.Position, IndentedLayoutWriter.Whitespace);
            int first = window.Peek(start);
            if (first < 0)
                return writer.Finish();

            if (first == '/' && window.Peek(start + 1) is '/' or '*')
            {
                // One that is never closed is taken to its line's end.
                long blockEnd = window.Peek(start + 1) == '*' ? BlockCommentEnd(ref window, start) : -1;
                bool toLineEnd = blockEnd < 0;
                long commentEnd = toLineEnd ? window.Find(start + 2, LineBreaks) : blockEnd;

                // A comment stays beside what it was written beside.
                bool ownLine = lineIsOver || writer.SeparationBefore(start) == Separation.LineBreak;
                writer.Copy(start, commentEnd, ownLine ? Separation.LineBreak : Separation.Space);
                afterComment = true;
                lineIsOver = toLineEnd;
                continue;
            }

            Piece piece;
            Separation before;
            long end = start + 1;
            bool endsItsLine = false;
            switch (first)
            {
                case '}' or ']':
                    piece = Piece.Close;
                    before = previous == Piece.Open && !afterComment ? Separation.None : Separation.LineBreak;
                    writer.Depth = Math.Max(0, writer.Depth - 1);
                    break;

                case ',':
                    piece = Piece.Comma;
                    before = Separation.None;
                    break;

                case ':':
                    piece = Piece.Colon;
                    before = Separation.None;
                    break;

                case '{' or '[':
                    piece = Piece.Open;
                    before = previous == Piece.Colon ? Separation.Space : Separation.LineBreak;
                    break;

                default:
                    piece = Piece.Scalar;
                    if (first is '"' or '\'')
                    {
                        end = StringEnd(ref window, start, first, out bool closed);
                        endsItsLine = !closed;
                    }
                    else
                    {
                        end = BareRunEnd(ref window, start);
                        bool startsLine = previous == Piece.Nothing || lineIsOver || writer.SeparationBefore(start) == Separation.LineBreak;
                        if (startsLine && ProseLineEnd(ref window, start, end) is var proseEnd and >= 0)
                        {
                            end = proseEnd;
                            endsItsLine = true;
                            before = Separation.LineBreak;
                            break;
                        }
                    }

                    // Touching the scalar before it, it is more likely one value with a stray
                    // quote in it than two with no comma between them.
                    before = previous == Piece.Colon ? Separation.Space
                        : previous == Piece.Scalar && writer.SeparationBefore(start) == Separation.None ? Separation.None
                        : Separation.LineBreak;
                    break;
            }

            writer.Copy(start, end, lineIsOver ? Separation.LineBreak : before);
            if (piece == Piece.Open)
                writer.Depth++;

            previous = piece;
            afterComment = false;
            lineIsOver = endsItsLine;
        }
    }

    /// <summary>
    /// One past the string's closing quote, or the end of its line when that quote is missing.
    ///
    /// JSON strings hold no line breaks, so a quote on a later line either closes a string that
    /// was wrapped or opens the next one. What follows it tells: punctuation or the line's end
    /// follows a closing quote, and text follows an opening one. Single quotes are not JSON, but
    /// JSON5 has them, and what they enclose is no more to be laid out than any other text.
    /// </summary>
    private static long StringEnd(ref ByteWindow window, long start, int quote, out bool closed)
    {
        long quoteAt = start + 1;
        var stops = quote == '"' ? DoubleQuotedStop : SingleQuotedStop;
        while (window.Peek(quoteAt = window.Find(quoteAt, stops)) == '\\')
            quoteAt += 2;

        long lineEnd = window.Find(start + 1, LineBreaks);
        closed = window.Peek(quoteAt) == quote
            && (quoteAt < lineEnd || window.Peek(window.SkipAll(quoteAt + 1, Blanks)) is -1 or ',' or ':' or '}' or ']' or '\r' or '\n');
        return closed ? quoteAt + 1 : lineEnd;
    }

    /// <summary>
    /// The end of the line, if the bare run starting it at <paramref name="start"/> is prose: it
    /// has spaces inside it, which no JSON value outside quotes has, and nothing on the rest of
    /// the line could be structure. Otherwise -1. Its commas and colons are then left alone.
    /// </summary>
    private static long ProseLineEnd(ref ByteWindow window, long start, long runEnd)
    {
        if (window.Find(start, Blanks) >= runEnd)
            return -1;

        long lineEnd = window.Find(runEnd, ProseEnd);
        if (window.Peek(lineEnd) is not (-1 or '\r' or '\n'))
            return -1;

        while (window.Peek(lineEnd - 1) is ' ' or '\t')
            lineEnd--;

        return lineEnd;
    }

    private static long BlockCommentEnd(ref ByteWindow window, long start)
    {
        long at = start + 2;
        while (true)
        {
            at = window.Find(at, Star);
            if (window.Peek(at) < 0)
                return -1;

            if (window.Peek(at + 1) == '/')
                return at + 2;

            at++;
        }
    }

    /// <summary>One past the last byte of the run that is not whitespace.</summary>
    private static long BareRunEnd(ref ByteWindow window, long start)
    {
        long at = start + 1;
        while (true)
        {
            at = window.Find(at, BareRunStop);

            // A slash that opens no comment is part of the run.
            if (window.Peek(at) != '/' || window.Peek(at + 1) is '/' or '*')
                break;

            at++;
        }

        while (at > start + 1 && window.Peek(at - 1) is ' ' or '\t')
            at--;

        return at;
    }
}
