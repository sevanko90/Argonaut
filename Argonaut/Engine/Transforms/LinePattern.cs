using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;

namespace Argonaut.Engine.Transforms;

/// <summary>
/// What a line looks like, written as the line itself with named markers where the text varies -
/// <c>'{key}' => {value}</c> - and the template that puts those markers back together. It is the
/// part of a regex most line edits need, without the syntax: everything outside a marker is
/// itself.
///
/// <list type="bullet">
/// <item>A marker runs until the text after it next appears; the last one runs to the end of the
/// line. A value that starts with a quote runs to its closing quote when the pattern continues
/// there, so a comma inside <c>"Lee, Ann"</c> does not split it.</item>
/// <item>A space matches any spaces and tabs, or none beside other text. A tab matches one tab, and makes
/// the literal it is in exact, so empty columns stay where they are.</item>
/// <item>A comma or semicolon ending the pattern may be missing from the line: the last item of a
/// list usually has none.</item>
/// <item><c>...</c> at the end repeats the one marker before it for as many fields as the line
/// has.</item>
/// </list>
///
/// It describes a whole line (<see cref="TryMatch"/>) or, with <see cref="RecipeAction.ReplaceInLines"/>,
/// a piece of one that may appear several times (<see cref="TryFindNext"/>). A piece whose pattern
/// ends in a marker has no text to say where that value stops, so it stops where values usually
/// do: at its closing quote, or the next space or punctuation. One that starts with a marker is
/// looked for only at the start of the line, so <c>{key}:</c> is not also the <c>http:</c> in a
/// key's value.
///
/// Matching scans forward over the line's UTF-8 bytes and never goes back to retry an earlier
/// marker: running to the first occurrence is always right when the last literal is anchored to
/// the end of the line. Nothing is allocated for a line; values are ranges of it.
/// </summary>
internal sealed class LinePattern
{
    private const string Repeat = "...";
    private const int WholeLine = -1;

    private readonly Literal[] literals;
    private readonly Literal? tail;
    private readonly Literal? tailWithoutPunctuation;
    private readonly Literal? between;
    private readonly byte[][] templateLiterals;
    private readonly int[] templateValues;
    private readonly byte[] templateBetween;
    private readonly bool hasTab;
    private readonly bool hasMarkers;

    /// <summary>What ends an unquoted value with nothing after it in the pattern.</summary>
    private static readonly SearchValues<byte> ValueEnds = SearchValues.Create(" \t,;&)]}<>\"'"u8);

    private LinePattern(Literal[] literals, string tail, Literal? between, bool hasTab,
        byte[][] templateLiterals, int[] templateValues, string templateBetween, bool ignoreCase, bool hasMarkers)
    {
        this.hasMarkers = hasMarkers;
        this.literals = literals;
        this.between = between;
        this.hasTab = hasTab;
        this.templateLiterals = templateLiterals;
        this.templateValues = templateValues;
        this.templateBetween = Encoding.UTF8.GetBytes(templateBetween);

        this.tail = Literal.Create(tail, ignoreCase);
        this.tailWithoutPunctuation = between is null && (tail.EndsWith(',') || tail.EndsWith(';'))
            ? Literal.Create(tail[..^1].TrimEnd(' '), ignoreCase)
            : this.tail;
    }

    /// <summary>What to trim off a line before matching it. A pattern with tabs keeps the line's:
    /// a leading tab there is an empty first column, not indentation.</summary>
    public ReadOnlySpan<byte> Edges => this.hasTab ? " "u8 : TransformLineReader.SpacesAndTabs;

    /// <exception cref="TransformException">The pattern or template cannot be used; the message is
    /// for the user.</exception>
    public static LinePattern Parse(Recipe recipe)
    {
        string pattern = recipe.Pattern.Trim(' ');
        string template = recipe.Template;
        bool ignoreCase = recipe.IgnoreCase;
        bool replacing = recipe.Action == RecipeAction.ReplaceInLines;
        string patternBox = replacing ? "“Find”" : "“Each line looks like”";
        string templateBox = replacing ? "“Replace with”" : "“Each line becomes”";

        var markers = FindMarkers(pattern);
        if (pattern.Length == 0 && replacing)
            throw new TransformException($"Type the text to change in {patternBox}, with a marker such as {{name}} for any part that varies.");

        if (markers.Count == 0 && !replacing)
            throw new TransformException($"{patternBox} needs at least one marker, such as {{name}}, for the text that changes.");

        if (replacing && markers.Count == 1 && markers[0].Start == 0 && markers[0].End == pattern.Length)
            throw new TransformException($"{patternBox} needs some text before or after {{{markers[0].Name}}} to look for.");

        var names = new List<string>();
        for (int i = 0; i < markers.Count; i++)
        {
            if (names.Contains(markers[i].Name))
                throw new TransformException($"{{{markers[i].Name}}} is in {patternBox} twice. Give each marker its own name.");

            if (i > 0 && markers[i].Start == markers[i - 1].End)
                throw new TransformException($"There is nothing between {{{markers[i - 1].Name}}} and {{{markers[i].Name}}} to show where one stops and the next starts.");

            names.Add(markers[i].Name);
        }

        var literals = new Literal[markers.Count];
        int from = 0;
        for (int i = 0; i < markers.Count; i++)
        {
            literals[i] = Literal.Create(pattern[from..markers[i].Start], ignoreCase) ?? Literal.Empty;
            from = markers[i].End;
        }

        // Plain text to replace, with nothing in it that varies.
        if (markers.Count == 0)
        {
            literals = [Literal.Create(pattern, ignoreCase)!];
            from = pattern.Length;
        }

        string tail = pattern[from..];
        Literal? between = null;
        string templateBetween = "";
        if (tail.EndsWith(Repeat, StringComparison.Ordinal))
        {
            if (replacing)
                throw new TransformException("“...” repeats across a whole line, so it only works when reshaping lines.");

            if (markers.Count > 1)
                throw new TransformException($"“...” repeats a single marker, so {patternBox} can only have one.");

            (tail, string separator) = SplitRepeat(tail);
            if (separator.Length == 0)
                throw new TransformException("Put what separates the fields before “...”, as in {field}, ...");

            between = Literal.Create(tail + separator, ignoreCase);

            var written = FindMarkers(template);
            int lastMarker = written.Count > 0 ? written[^1].End : 0;
            if (!template.AsSpan(lastMarker).TrimEnd(' ').EndsWith(Repeat))
                throw new TransformException($"{patternBox} ends in “...”, so {templateBox} needs to as well.");

            (string kept, templateBetween) = SplitRepeat(template[lastMarker..].TrimEnd(' '));
            template = template[..lastMarker] + kept;
        }

        var templateLiterals = new List<byte[]>();
        var templateValues = new List<int>();
        from = 0;
        foreach (var marker in FindMarkers(template))
        {
            int value = names.IndexOf(marker.Name);
            if (value < 0 && marker.Name != "line")
                throw new TransformException($"{{{marker.Name}}} isn’t one of the markers in {patternBox}.");

            templateLiterals.Add(Encoding.UTF8.GetBytes(template[from..marker.Start]));
            templateValues.Add(value < 0 ? WholeLine : value);
            from = marker.End;
        }

        templateLiterals.Add(Encoding.UTF8.GetBytes(template[from..]));
        return new LinePattern(literals, tail, between, pattern.Contains('\t'),
            [.. templateLiterals], [.. templateValues], templateBetween, ignoreCase, hasMarkers: markers.Count > 0);
    }

    /// <summary>Whether <paramref name="line"/>, already trimmed of <see cref="Edges"/>, looks like
    /// the pattern. <paramref name="values"/> is replaced with where each marker's text is.</summary>
    public bool TryMatch(ReadOnlySpan<byte> line, List<Range> values)
    {
        values.Clear();
        if (!this.literals[0].MatchesAt(line, 0, out int at))
            return false;

        if (this.between is not null)
            return TryMatchRepeated(line, at, values);

        for (int i = 1; i < this.literals.Length; i++)
        {
            if (!TryFindEnd(this.literals[i], this.literals[i - 1], line, at, out int end, out int next))
                return false;

            values.Add(at..end);
            at = next;
        }

        return TryMatchLast(line, at, values);
    }

    /// <summary>
    /// The next piece of <paramref name="line"/> at or after <paramref name="from"/> that looks like
    /// the pattern, from <paramref name="start"/> up to <paramref name="end"/>. A marker with no text
    /// in its place is not a match when nothing follows it: <c>password=</c> has no value to act on.
    /// </summary>
    public bool TryFindNext(ReadOnlySpan<byte> line, int from, List<Range> values, out int start, out int end)
    {
        end = 0;
        bool startsLine = this.hasMarkers && ReferenceEquals(this.literals[0], Literal.Empty);
        start = 0;
        int at = 0;
        while (startsLine ? from == 0 : this.literals[0].TryFind(line, from, out start, out at))
        {
            values.Clear();
            if (!this.hasMarkers)
            {
                end = at;
                return true;
            }

            for (int i = 1; i <= this.literals.Length; i++)
            {
                var following = i < this.literals.Length ? this.literals[i] : this.tail;
                if (following is null)
                    break;

                // Text not found after this start is not after a later one either.
                if (!TryFindEnd(following, this.literals[i - 1], line, at, out int valueEnd, out int next))
                    return false;

                if (startsLine && valueEnd == 0)
                    return false;

                values.Add(at..valueEnd);
                at = next;
            }

            if (this.tail is not null)
            {
                end = at;
                return true;
            }

            end = BareValueEnd(line, at);
            if (end > at)
            {
                values.Add(at..end);
                return true;
            }

            from = start + 1;
        }

        return false;
    }

    /// <summary>Writes the template with a matched line's values in it.</summary>
    public void Write(ReadOnlySpan<byte> line, List<Range> values, TextEscape escape, IBufferWriter<byte> output)
    {
        if (this.between is null)
        {
            WriteOne(line, values, 0, escape, output);
            return;
        }

        for (int field = 0; field < values.Count; field++)
        {
            if (field > 0)
                output.Write(this.templateBetween);

            WriteOne(line, values, field, escape, output);
        }
    }

    private void WriteOne(ReadOnlySpan<byte> line, List<Range> values, int first, TextEscape escape, IBufferWriter<byte> output)
    {
        for (int i = 0; i < this.templateLiterals.Length; i++)
        {
            if (i > 0)
            {
                int value = this.templateValues[i - 1];
                TextEscaping.Escape(escape, value == WholeLine ? line : line[values[first + value]], output);
            }

            output.Write(this.templateLiterals[i]);
        }
    }

    private bool TryMatchRepeated(ReadOnlySpan<byte> line, int at, List<Range> values)
    {
        while (TryFindEnd(this.between!, this.literals[0], line, at, out int end, out int next))
        {
            values.Add(at..end);
            if (!this.literals[0].MatchesAt(line, next, out at))
                return false;
        }

        return TryMatchLast(line, at, values);
    }

    /// <summary>The last marker's value: up to the pattern's closing text, which has to be the end
    /// of the line.</summary>
    private bool TryMatchLast(ReadOnlySpan<byte> line, int at, List<Range> values)
    {
        bool punctuated = !line.IsEmpty && line[^1] is (byte)',' or (byte)';';
        var closing = punctuated ? this.tail : this.tailWithoutPunctuation;
        if (closing is null)
        {
            values.Add(at..line.Length);
            return true;
        }

        for (int from = at; closing.TryFind(line, from, out int start, out int next); from = start + 1)
        {
            if (next < line.Length)
                continue;

            values.Add(at..closing.ValueEnd(line, at, start));
            return true;
        }

        return false;
    }

    /// <summary>Where a value starting at <paramref name="at"/> stops because
    /// <paramref name="following"/> starts: after its closing quote if it has one, else the first
    /// place that text appears.</summary>
    private static bool TryFindEnd(Literal following, Literal before, ReadOnlySpan<byte> line, int at, out int end, out int next)
    {
        // The pattern spells out both quotes: the closing one is not one escaped inside the value.
        if (at > 0 && before.EndsWith(line[at - 1]) && ClosingQuoteEnd(line, at - 1) is var closed and > 0
            && following.StartsWith(line[at - 1]) && following.MatchesAt(line, closed - 1, out next))
        {
            end = closed - 1;
            return true;
        }

        // A quote the pattern spelled out is the opening one, so the next is not another opening.
        if (at < line.Length && !before.EndsWith(line[at]) && ClosingQuoteEnd(line, at) is var quoted and > 0
            && following.MatchesAt(line, quoted, out next))
        {
            end = quoted;
            return true;
        }

        if (following.TryFind(line, at, out int start, out next))
        {
            end = following.ValueEnd(line, at, start);
            return true;
        }

        end = 0;
        return false;
    }

    /// <summary>Where a value with nothing after it in the pattern stops. A quote that is never
    /// closed takes the rest of the line: it was cut off, and is all one value.</summary>
    private static int BareValueEnd(ReadOnlySpan<byte> line, int at)
    {
        if (at == line.Length)
            return at;

        if (line[at] is (byte)'"' or (byte)'\'')
            return ClosingQuoteEnd(line, at) is var quoted and > 0 ? quoted : line.Length;

        int length = line[at..].IndexOfAny(ValueEnds);
        return length < 0 ? line.Length : at + length;
    }

    /// <summary>Just past the quote that closes the one at <paramref name="at"/>, passing over
    /// doubled and backslash-escaped quotes; -1 when there is no quote or it is never closed.</summary>
    private static int ClosingQuoteEnd(ReadOnlySpan<byte> line, int at)
    {
        byte quote = line[at];
        if (quote is not ((byte)'"' or (byte)'\''))
            return -1;

        for (int i = at + 1; i < line.Length; i++)
        {
            if (line[i] == (byte)'\\')
            {
                i++;
            }
            else if (line[i] == quote)
            {
                if (i + 1 >= line.Length || line[i + 1] != quote)
                    return i + 1;

                i++;
            }
        }

        return -1;
    }

    /// <summary>The text after a repeated marker, without its <c>...</c>: what closes each field -
    /// a quote or bracket - and what goes between fields.</summary>
    private static (string Closing, string Separator) SplitRepeat(string afterMarker)
    {
        string text = afterMarker[..^Repeat.Length];
        int closing = 0;
        while (closing < text.Length && "\"'`)]}>".Contains(text[closing]))
            closing++;

        return (text[..closing], text[closing..]);
    }

    /// <summary>Every <c>{name}</c> in the text. Braces round anything but a name -
    /// <c>{ get; set; }</c>, <c>{}</c>, <c>{0}</c> - are ordinary text.</summary>
    private static List<Marker> FindMarkers(string text)
    {
        var markers = new List<Marker>();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '{')
                continue;

            int end = i + 1;
            while (end < text.Length && (char.IsLetter(text[end]) || text[end] == '_' || (end > i + 1 && char.IsDigit(text[end]))))
                end++;

            if (end == i + 1 || end == text.Length || text[end] != '}')
                continue;

            markers.Add(new Marker(text[(i + 1)..end], i, end + 1));
            i = end;
        }

        return markers;
    }

    private readonly record struct Marker(string Name, int Start, int End);

    /// <summary>The text between two markers: words that match exactly, with any spacing where the
    /// pattern has a space.</summary>
    private sealed class Literal
    {
        public static readonly Literal Empty = new([], false, false, false);

        private readonly byte[][] words;
        private readonly bool spaceBefore;
        private readonly bool spaceAfter;
        private readonly bool ignoreCase;

        private Literal(byte[][] words, bool spaceBefore, bool spaceAfter, bool ignoreCase)
        {
            this.ignoreCase = ignoreCase;
            this.words = words;
            this.spaceBefore = spaceBefore;
            this.spaceAfter = spaceAfter;
        }

        /// <summary>Null for no text at all.</summary>
        public static Literal? Create(string text, bool ignoreCase)
        {
            if (text.Length == 0)
                return null;

            if (text.Contains('\t'))
                return new Literal([Encoding.UTF8.GetBytes(text)], false, false, ignoreCase);

            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return new Literal(Array.ConvertAll(words, Encoding.UTF8.GetBytes), text[0] == ' ', text[^1] == ' ', ignoreCase);
        }

        /// <summary>Only spaces, which then have to be there: nothing else marks the place.</summary>
        private bool IsSpacing => this.words.Length == 0 && this.spaceBefore;

        public bool EndsWith(byte last) => !this.spaceAfter && this.words.Length > 0 && this.words[^1][^1] == last;

        public bool StartsWith(byte first) => !this.spaceBefore && this.words.Length > 0 && this.words[0][0] == first;

        public bool MatchesAt(ReadOnlySpan<byte> line, int at, out int next)
        {
            next = this.spaceBefore ? SkipSpacing(line, at) : at;
            if (IsSpacing)
                return next > at;

            for (int i = 0; i < this.words.Length; i++)
            {
                if (i > 0)
                    next = SkipSpacing(line, next);

                if (!StartsWithWord(line[next..], this.words[i]))
                    return false;

                next += this.words[i].Length;
            }

            if (this.spaceAfter)
                next = SkipSpacing(line, next);

            return true;
        }

        /// <summary>The first place at or after <paramref name="from"/> this text appears.
        /// <paramref name="start"/> is its first word, past any spacing before it.</summary>
        public bool TryFind(ReadOnlySpan<byte> line, int from, out int start, out int next)
        {
            next = 0;
            for (start = from; start <= line.Length; start++)
            {
                int found = IsSpacing
                    ? line[start..].IndexOfAny(TransformLineReader.SpacesAndTabs)
                    : IndexOfWord(line[start..], this.words[0]);
                if (found < 0)
                    return false;

                start += found;
                if (MatchesAt(line, start, out next))
                    return true;
            }

            return false;
        }

        /// <summary>Where the value before this text ends, given where the text starts: spacing the
        /// pattern has there belongs to the pattern.</summary>
        public int ValueEnd(ReadOnlySpan<byte> line, int valueStart, int start) => this.spaceBefore
            ? valueStart + line[valueStart..start].TrimEnd(TransformLineReader.SpacesAndTabs).Length
            : start;

        private int IndexOfWord(ReadOnlySpan<byte> text, byte[] word)
        {
            if (!this.ignoreCase)
                return text.IndexOf(word);

            byte lower = ToLower(word[0]);
            byte upper = lower is >= (byte)'a' and <= (byte)'z' ? (byte)(lower - 32) : lower;
            int at = 0;
            while (text[at..].IndexOfAny(lower, upper) is var found and >= 0)
            {
                at += found;
                if (StartsWithWord(text[at..], word))
                    return at;

                at++;
            }

            return -1;
        }

        private bool StartsWithWord(ReadOnlySpan<byte> text, byte[] word)
        {
            if (!this.ignoreCase)
                return text.StartsWith(word);

            if (text.Length < word.Length)
                return false;

            for (int i = 0; i < word.Length; i++)
            {
                if (ToLower(text[i]) != ToLower(word[i]))
                    return false;
            }

            return true;
        }

        /// <summary>ASCII letters only: other letters' cases can differ in length as UTF-8.</summary>
        private static byte ToLower(byte b) => b is >= (byte)'A' and <= (byte)'Z' ? (byte)(b + 32) : b;

        private static int SkipSpacing(ReadOnlySpan<byte> line, int at)
        {
            while (at < line.Length && line[at] is (byte)' ' or (byte)'\t')
                at++;

            return at;
        }
    }
}
