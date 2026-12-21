using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Images;
using Argonaut.Engine.Transforms;

namespace Argonaut.Engine.Detection;

public static class FileTypeDetector
{
    public enum FileKind
    {
        /// <summary>
        /// Used to signify that we should auto-detect the file type.
        /// </summary>
        Unknown,

        /// <summary>
        /// File type cannot be identified after auto-detection.
        /// </summary>
        Unidentified,
        /// <summary>
        /// JSON File.
        /// </summary>
        Json,
        /// <summary>
        /// NDJson file.
        /// </summary>
        Ndjson,
        /// <summary>
        /// CSV file.
        /// </summary>
        Csv,
        /// <summary>
        /// TSV file.
        /// </summary>
        Tsv,
        /// <summary>
        /// XML file.
        /// </summary>
        Xml,
        /// <summary>
        /// Any document's bytes as a hex dump - what binary data, which no text view can draw, is
        /// detected as, and a view any document can be switched to.
        /// </summary>
        Hex,
        /// <summary>
        /// A PNG, JPEG, GIF or WebP image, shown as the picture - what binary data whose header
        /// reads as one of those is detected as. Its bytes are a switch away, in the hex view.
        /// </summary>
        Image,
    }

    private const int ChunkSize = 64 * 1024;

    // How far IsPlausibleFor will scan a first line that never ends. See the CSV/TSV case.
    private const int PreflightScanLimit = 1024 * 1024;

    private static readonly SearchValues<byte> Whitespace = SearchValues.Create(" \t\r\n"u8);

    // How much of the start of a file XML detection reads: enough to walk past a long comment
    // or DOCTYPE to the first element, which is where HTML gives itself away.
    private const int XmlPrefixLimit = 64 * 1024;

    /// <summary>
    /// Detect whether a file is structurally JSON or NDJson
    /// </summary>
    /// <param name="origin">The document to inspect.</param>
    /// <returns>The detected type of the file</returns>
    /// <remarks>Should handle multi-gb file by scanning bytes rather than trying to parse data</remarks>
    public static FileKind DetectFileType(IByteOrigin origin)
    {
        var mmap = origin.Open();
        try
        {
            if (!IsBinary(origin.MediaType, mmap))
                return Detect(mmap);

            return IsImage(mmap) ? FileKind.Image : FileKind.Hex;
        }
        finally
        {
            mmap.Release();
        }
    }

    /// <summary>What a document is: its kind, and whether it is that kind only once unescaped -
    /// <see cref="IsEscaped"/> - in which case <see cref="Kind"/> is what the decoded text is.</summary>
    public readonly record struct DetectedContent(bool IsEscaped, FileKind Kind);

    /// <summary>
    /// <see cref="DetectFileType"/> that first asks whether the document is one backslash-escaped
    /// string (<see cref="EscapedText"/>) - which has to come before, because an escaped XML
    /// document starts with <c>&lt;</c> and an escaped JSON one with <c>{</c>, so plain detection
    /// would call them XML and JSON and the parse would fail. When it is, the start is decoded and
    /// detected: a structured kind makes it escaped; anything else is left as plain text.
    /// </summary>
    public static DetectedContent DetectContent(IByteOrigin origin)
    {
        var source = origin.Open();
        try
        {
            if (!IsBinary(origin.MediaType, source) && InnerKindIfEscaped(source) is { } inner)
                return new DetectedContent(true, inner);
        }
        finally
        {
            source.Release();
        }

        return new DetectedContent(false, DetectFileType(origin));
    }

    private static FileKind? InnerKindIfEscaped(IByteSource source)
    {
        long length = source.AvailableLength;
        int prefixLength = (int)Math.Min(length, EscapedText.PrefixLength);
        if (prefixLength == 0)
            return null;

        byte[] prefix = new byte[prefixLength];
        prefixLength = source.CopyTo(0, prefix);
        bool whole = prefixLength == length;
        if (!EscapedText.LooksEscaped(prefix.AsSpan(0, prefixLength), whole))
            return null;

        var decoded = new MemoryStream(prefixLength);
        try
        {
            EscapedDecoder.Decode(new MemoryByteSource(prefix, 0, prefixLength), decoded, progress: null, CancellationToken.None,
                inputIsPrefix: !whole);
        }
        catch (TransformException)
        {
            // An escape JSON does not have - a regex, a path - so this is plain text with a
            // backslash-quote in it.
            return null;
        }

        var kind = Detect(new MemoryByteSource(decoded.GetBuffer(), 0, (int)decoded.Length));
        return kind is FileKind.Json or FileKind.Ndjson or FileKind.Xml or FileKind.Csv or FileKind.Tsv ? kind : null;
    }

    /// <summary>The media type decides when it is decisive; otherwise the first bytes do. The
    /// prefix is whatever is contiguous at the start, which is all a sniff needs.</summary>
    private static bool IsBinary(string? mediaType, IByteSource source)
        => BinaryContent.IsBinaryMediaType(mediaType)
            ?? BinaryContent.LooksBinary(source.GetContiguousSpan(0, (int)Math.Min(source.AvailableLength, BinaryContent.SniffLength)));

    /// <summary>Whether the document starts with an image header the image view can size - read
    /// from what is contiguous at the start, up to <see cref="ImageHeader.PrefixLength"/>.</summary>
    private static bool IsImage(IByteSource source)
        => ImageHeader.TryRead(source.GetContiguousSpan(0, (int)Math.Min(source.AvailableLength, ImageHeader.PrefixLength)), out _);

    private static FileKind Detect(IByteSource mmap)
    {
        long length = mmap.AvailableLength;
        if (length == 0)
            return FileKind.Unidentified;

        // 1. Find first non-whitespace character for future detection.
        long firstCharOffset = FindNonWhitespace(mmap, 0, length);
        if (firstCharOffset < 0)
            return FileKind.Unidentified;

        byte firstChar = mmap.ByteAt(firstCharOffset);
        if ((firstChar == (byte)'<' || firstChar == Utf8Bom[0]) && LooksLikeXml(mmap, length))
            return FileKind.Xml;

        // 2. JSON Starts with { or [. If it's not that, check for CSV/TSV, or default to unidentified. 
        // fast early-out, before bothering to read for the json/ndjson distinction.
        if (firstChar is not (byte)'{' and not (byte)'[')
            return DetectDelimitedOrUnknown(mmap, length);

        // An INI or TOML file opens with a [section] header, which is a bracket too.
        if (firstChar == (byte)'[' && !OpensJsonArray(mmap, firstCharOffset + 1, length))
            return DetectDelimitedOrUnknown(mmap, length);

        // 3. Probably JSON, but could be NDJSON. Read second line to check
        long firstLineEnd = FindNewline(mmap, firstCharOffset, length);
        if (firstLineEnd < 0)
            return FileKind.Json; // single-line file

        byte lastCharFirstLine = LastNonWhitespaceBefore(mmap, firstCharOffset, firstLineEnd);

        // 4. Find the first character of the next non-empty line.
        long secondLineStart = FindNonWhitespace(mmap, firstLineEnd + 1, length);
        if (secondLineStart < 0)
            return FileKind.Json;

        byte secondFirstChar = mmap.ByteAt(secondLineStart);

        // 5. NDJSON rule: first line ends with } and the second line starts with {.
        return lastCharFirstLine == (byte)'}' && secondFirstChar == (byte)'{'
            ? FileKind.Ndjson
            : FileKind.Json;
    }

    /// <summary>
    /// Cheap pre-flight check for whether <paramref name="path"/> is plausibly a
    /// <paramref name="kind"/> file, without running a full background index. Used when the
    /// user forces a view onto a file detection didn't pick, to reject obvious mismatches
    /// (e.g. forcing JSON onto a CSV file) instantly instead of waiting for the indexer to
    /// fail partway through.
    /// </summary>
    /// <param name="kind">The view the user is forcing.</param>
    /// <param name="origin">The document to inspect.</param>
    /// <param name="reason">Set to a human-readable explanation when this returns false.</param>
    public static bool IsPlausibleFor(FileKind kind, IByteOrigin origin, out string reason)
    {
        var mmap = origin.Open();
        try
        {
            return IsPlausible(kind, mmap, out reason);
        }
        finally
        {
            mmap.Release();
        }
    }

    private static bool IsPlausible(FileKind kind, IByteSource mmap, out string reason)
    {
        long length = mmap.AvailableLength;

        switch (kind)
        {
            case FileKind.Hex:
                // Showing bytes as bytes never fails.
                reason = "";
                return true;

            case FileKind.Image:
                if (IsImage(mmap))
                {
                    reason = "";
                    return true;
                }

                reason = "This isn't a PNG, JPEG, GIF or WebP image, or its header doesn't say how large it is.";
                return false;

            case FileKind.Unidentified:
                // Raw is the guaranteed-safe fallback - always plausible.
                reason = "";
                return true;

            case FileKind.Json:
            case FileKind.Ndjson:
            {
                long firstCharOffset = FindNonWhitespace(mmap, 0, length);
                if (firstCharOffset < 0)
                {
                    reason = "The file is empty or contains only whitespace.";
                    return false;
                }

                byte firstChar = mmap.ByteAt(firstCharOffset);
                if (firstChar is (byte)'{' or (byte)'[')
                {
                    reason = "";
                    return true;
                }

                reason = $"Expected the first non-whitespace byte to be '{{' or '[', but found '{(char)firstChar}' at byte offset {firstCharOffset}.";
                return false;
            }

            case FileKind.Xml:
            {
                var prefix = mmap.RequireContiguous(0, (int)Math.Min(length, XmlPrefixLimit));
                int first = SkipBomAndWhitespace(prefix);
                if (first < prefix.Length && prefix[first] == (byte)'<')
                {
                    reason = "";
                    return true;
                }

                reason = first >= prefix.Length
                    ? "The file is empty or contains only whitespace."
                    : $"Expected the first non-whitespace byte to be '<', but found '{(char)prefix[first]}' at byte offset {first}.";
                return false;
            }

            case FileKind.Csv:
            case FileKind.Tsv:
            {
                // Inspect at most a prefix of the first line. This runs on the UI thread before
                // any background indexing starts, and CountUnquotedDelimiter is a byte-at-a-time
                // scan - on a file with no newline at all (a minified JSON document forced into
                // this view) the "first line" is the entire file, so an uncapped scan would
                // freeze the UI for the whole pre-flight. A prefix is enough either way: one
                // delimiter is all this check looks for.
                long firstLineEnd = FindNewline(mmap, 0, Math.Min(length, PreflightScanLimit));
                long firstLineLength = firstLineEnd < 0 ? Math.Min(length, PreflightScanLimit) : firstLineEnd;
                var firstLine = mmap.RequireContiguous(0, checked((int)firstLineLength));

                byte delimiter = kind == FileKind.Csv ? (byte)',' : (byte)'\t';
                if (CountUnquotedDelimiter(firstLine, delimiter) > 0)
                {
                    reason = "";
                    return true;
                }

                reason = firstLineEnd < 0 && length > PreflightScanLimit
                    ? $"The first {PreflightScanLimit / 1024:N0} KB contain no line break and no unquoted '{(char)delimiter}' delimiter."
                    : $"The first line contains no unquoted '{(char)delimiter}' delimiter.";
                return false;
            }

            default:
                reason = $"Unsupported file kind: {kind}.";
                return false;
        }
    }

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// XML rule, on a prefix of at most <see cref="XmlPrefixLimit"/> bytes: after an optional
    /// UTF-8 BOM and whitespace, an XML declaration decides at once. Otherwise the document must
    /// open with markup - a comment, a processing instruction, a DOCTYPE or a start tag - and
    /// leading comments and processing instructions are walked past to whichever of the last two
    /// comes first, since that is where HTML gives itself away: a DOCTYPE or first element naming
    /// html is not XML. Markup that runs past the prefix before deciding is taken as XML.
    /// </summary>
    private static bool LooksLikeXml(IByteSource file, long length)
    {
        var prefix = file.RequireContiguous(0, (int)Math.Min(length, XmlPrefixLimit));
        int at = SkipBomAndWhitespace(prefix);
        if (StartsWith(prefix, at, "<?xml"u8) && at + 5 < prefix.Length && Whitespace.Contains(prefix[at + 5]))
            return true;

        while (true)
        {
            if (at >= prefix.Length || prefix[at] != (byte)'<' || at + 1 >= prefix.Length)
                return false;

            byte next = prefix[at + 1];
            int end;
            if (next == (byte)'?')
            {
                end = IndexAfter(prefix, at + 2, "?>"u8);
            }
            else if (StartsWith(prefix, at, "<!--"u8))
            {
                end = IndexAfter(prefix, at + 4, "-->"u8);
            }
            else if (StartsWithIgnoringCase(prefix, at, "<!DOCTYPE"u8))
            {
                int name = at + 9;
                while (name < prefix.Length && Whitespace.Contains(prefix[name]))
                    name++;
                return !IsNamed(prefix, name, "html"u8);
            }
            else if (IsNameStart(next))
            {
                return !IsNamed(prefix, at + 1, "html"u8);
            }
            else
            {
                return false;
            }

            if (end < 0)
                return true; // markup still open where the prefix ends
            at = end;
            while (at < prefix.Length && Whitespace.Contains(prefix[at]))
                at++;
            if (at >= prefix.Length)
                return true;
        }
    }

    private static int SkipBomAndWhitespace(ReadOnlySpan<byte> prefix)
    {
        int at = prefix.StartsWith(Utf8Bom) ? Utf8Bom.Length : 0;
        int content = prefix[at..].IndexOfAnyExcept(Whitespace);
        return content < 0 ? prefix.Length : at + content;
    }

    /// <summary>A name may start with a letter, an underscore, a colon or any non-ASCII
    /// character; the multi-byte ones are not told apart here.</summary>
    private static bool IsNameStart(byte b) => b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or (byte)'_' or (byte)':' or >= 0x80;

    /// <summary>Whether the name at <paramref name="at"/> is <paramref name="name"/> in any case,
    /// and ends there.</summary>
    private static bool IsNamed(ReadOnlySpan<byte> prefix, int at, ReadOnlySpan<byte> name)
    {
        if (!StartsWithIgnoringCase(prefix, at, name))
            return false;
        int after = at + name.Length;
        return after >= prefix.Length || prefix[after] is (byte)'>' or (byte)'/' or (byte)'[' || Whitespace.Contains(prefix[after]);
    }

    private static bool StartsWith(ReadOnlySpan<byte> prefix, int at, ReadOnlySpan<byte> text)
        => at <= prefix.Length && prefix[at..].StartsWith(text);

    private static bool StartsWithIgnoringCase(ReadOnlySpan<byte> prefix, int at, ReadOnlySpan<byte> text)
        => at + text.Length <= prefix.Length && Ascii.EqualsIgnoreCase(prefix.Slice(at, text.Length), text);

    /// <summary>One past the end of <paramref name="terminator"/> at or after
    /// <paramref name="from"/>, or -1 when the prefix does not hold it.</summary>
    private static int IndexAfter(ReadOnlySpan<byte> prefix, int from, ReadOnlySpan<byte> terminator)
    {
        int found = prefix[from..].IndexOf(terminator);
        return found < 0 ? -1 : from + found + terminator.Length;
    }

    /// <summary>
    /// CSV/TSV rule: not JSON/NDJSON, but the first two physical lines have an equal, non-zero
    /// count of unquoted commas (or, failing that, unquoted tabs). Comma is checked first as
    /// the tie-break for the rare file where both counts happen to match.
    /// </summary>
    private static FileKind DetectDelimitedOrUnknown(IByteSource file, long length)
    {
        long firstLineEnd = FindNewline(file, 0, length);
        if (firstLineEnd < 0)
            return FileKind.Unidentified; // single-line file: nothing to compare against

        long secondLineStart = firstLineEnd + 1;
        if (secondLineStart >= length)
            return FileKind.Unidentified;

        long secondLineEnd = FindNewline(file, secondLineStart, length);
        if (secondLineEnd < 0)
            secondLineEnd = length;

        var line1 = file.RequireContiguous(0, checked((int)firstLineEnd));
        var line2 = file.RequireContiguous(secondLineStart, checked((int)(secondLineEnd - secondLineStart)));

        int commas1 = CountUnquotedDelimiter(line1, (byte)',');
        int commas2 = CountUnquotedDelimiter(line2, (byte)',');
        if (commas1 > 0 && commas1 == commas2)
            return FileKind.Csv;

        int tabs1 = CountUnquotedDelimiter(line1, (byte)'\t');
        int tabs2 = CountUnquotedDelimiter(line2, (byte)'\t');
        if (tabs1 > 0 && tabs1 == tabs2)
            return FileKind.Tsv;

        return FileKind.Unidentified;
    }

    /// <summary>
    /// Counts occurrences of <paramref name="delimiter"/> in <paramref name="line"/>, ignoring
    /// any that fall inside a quoted span. Quote state resets at the start of every call (i.e.
    /// per line) - an unterminated quote doesn't carry over to the next line.
    /// </summary>
    private static int CountUnquotedDelimiter(ReadOnlySpan<byte> line, byte delimiter)
    {
        int count = 0;
        bool inQuotes = false;
        foreach (byte b in line)
        {
            if (b == (byte)'"')
                inQuotes = !inQuotes;
            else if (!inQuotes && b == delimiter)
                count++;
        }

        return count;
    }

    // The chunked-scan loops in these three helpers (and in FileOffsetIndex/SearchSession)
    // are deliberately duplicated, not abstracted: they're hot paths, and the indirection an
    // abstraction would add costs more than the ~15 shared lines save.
    /// <summary>
    /// Whether what follows an opening <c>[</c> at <paramref name="start"/> begins a JSON array:
    /// past blanks, a value - an object, an array, a string, a number - or the array's end, or a
    /// whole <c>true</c>, <c>false</c> or <c>null</c>. A name, as in <c>[service]</c> or
    /// <c>[nullable]</c>, is a section header instead. Nothing after the bracket yet is given the
    /// benefit of the doubt.
    /// </summary>
    private static bool OpensJsonArray(IByteSource file, long start, long end)
    {
        long at = FindNonWhitespace(file, start, end);
        if (at < 0)
            return true;

        byte next = file.ByteAt(at);
        if (next is (byte)'{' or (byte)'[' or (byte)'"' or (byte)']' or (byte)'-' or >= (byte)'0' and <= (byte)'9')
            return true;

        foreach (var literal in (ReadOnlySpan<string>)["true", "false", "null"])
        {
            if (!MatchesAt(file, at, end, literal))
                continue;

            long after = at + literal.Length;
            return after >= end || file.ByteAt(after) is (byte)',' or (byte)']' or (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';
        }

        return false;
    }

    private static bool MatchesAt(IByteSource file, long at, long end, string text)
    {
        if (at + text.Length > end)
            return false;

        for (int i = 0; i < text.Length; i++)
        {
            if (file.ByteAt(at + i) != text[i])
                return false;
        }

        return true;
    }

    private static long FindNonWhitespace(IByteSource file, long start, long end)
    {
        for (long offset = start; offset < end;)
        {
            var chunk = file.GetContiguousSpan(offset, (int)Math.Min(ChunkSize, end - offset));
            if (chunk.IsEmpty)
                break;

            int i = chunk.IndexOfAnyExcept(Whitespace);
            if (i >= 0)
                return offset + i;

            offset += chunk.Length;
        }

        return -1;
    }

    private static long FindNewline(IByteSource file, long start, long end)
    {
        for (long offset = start; offset < end;)
        {
            var chunk = file.GetContiguousSpan(offset, (int)Math.Min(ChunkSize, end - offset));
            if (chunk.IsEmpty)
                break;

            int i = chunk.IndexOf((byte)'\n');
            if (i >= 0)
                return offset + i;

            offset += chunk.Length;
        }

        return -1;
    }

    /// <summary>
    /// Scans backwards, so unlike the forward loops it cannot simply take whatever the source
    /// serves: a short return would leave the tail of the chunk unexamined and the answer would
    /// be the wrong byte. It walks forward within each chunk window instead, which is correct
    /// whatever the source hands back.
    /// </summary>
    private static byte LastNonWhitespaceBefore(IByteSource file, long start, long endExclusive)
    {
        for (long offset = endExclusive; offset > start;)
        {
            long windowStart = offset - Math.Min(ChunkSize, offset - start);
            byte found = 0;
            bool any = false;

            for (long at = windowStart; at < offset;)
            {
                var chunk = file.GetContiguousSpan(at, (int)(offset - at));
                if (chunk.IsEmpty)
                    break;

                int i = chunk.LastIndexOfAnyExcept(Whitespace);
                if (i >= 0)
                {
                    found = chunk[i];
                    any = true;
                }

                at += chunk.Length;
            }

            if (any)
                return found;

            offset = windowStart;
        }

        return 0;
    }
}
