using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Argonaut.Engine.Bytes;

namespace Argonaut.Engine.Transforms;

/// <summary>One line as it is, and as the user wants it.</summary>
public readonly record struct RecipeExample(string Before, string After);

/// <summary>
/// Works out a recipe's pattern and template from a line the user has edited into the result they
/// want. Text the result shares with the line becomes markers; what is left is either fixed or
/// varies, which one line cannot tell, so the document's other lines settle it: of the patterns
/// that produce the example exactly, the one that fits most of them wins.
///
/// Every candidate is tried with <see cref="LinePattern"/> itself, so what comes back does what
/// the recipe will do. It is a search over a few dozen lines, bounded by
/// <see cref="MaxCandidates"/>, and is never run over a whole document.
/// </summary>
public static partial class ExampleLearner
{
    private const int MaxCandidates = 5_000;
    private const int MaxPlaces = 3;
    private const int MaxLineChars = 2_000;
    private const int MaxTokens = 300;

    /// <summary>Stands for a part to skip while a pattern is being put together.</summary>
    private const char Skip = '\0';

    /// <param name="settings">Supplies everything but the pattern and template, and says whether to
    /// reshape lines or replace in them.</param>
    /// <param name="examples">The edited lines. The first shapes the pattern and the rest have to
    /// come out right too.</param>
    /// <param name="lines">Lines of the document, to tell what varies.</param>
    /// <returns>The settings with a pattern and template, or null when nothing fits.</returns>
    public static Recipe? TryLearn(Recipe settings, IReadOnlyList<RecipeExample> examples, IReadOnlyList<string> lines)
    {
        if (examples.Count == 0 || settings.Action == RecipeAction.MakeList)
            return null;

        var trimmed = new RecipeExample[examples.Count];
        for (int i = 0; i < trimmed.Length; i++)
        {
            trimmed[i] = new RecipeExample(TrimEdges(examples[i].Before), TrimEdges(examples[i].After));
            if (trimmed[i].Before.Length > MaxLineChars || trimmed[i].After.Length > MaxLineChars)
                return null;
        }

        if (trimmed[0].Before.Length == 0)
            return null;

        return settings.Action == RecipeAction.ReplaceInLines
            ? LearnReplacement(settings, trimmed)
            : LearnShape(settings, trimmed, lines);
    }

    /// <summary>A line with tabs inside keeps those at its ends: they are empty columns.</summary>
    private static string TrimEdges(string line)
    {
        string trimmed = line.Trim(' ', '\t', '\r');
        return trimmed.Contains('\t') ? line.Trim(' ', '\r') : trimmed;
    }

    private static Recipe? LearnShape(Recipe settings, RecipeExample[] examples, IReadOnlyList<string> lines)
    {
        var search = new ShapeSearch(settings, examples, lines);
        AddRepeats(search, examples[0]);
        AddShapes(search, examples[0]);
        return search.Best;
    }

    /// <summary>Tries candidates and keeps the best: fits most lines, then copies most from the line
    /// rather than typing it out, then skips least, then is the most specific.</summary>
    private sealed class ShapeSearch
    {
        private readonly Recipe settings;
        private readonly RecipeExample[] examples;
        private readonly byte[][] befores;
        private readonly List<byte[]> lines = [];
        private readonly List<Range> values = [];
        private readonly ArrayBufferWriter<byte> output = new();
        private readonly HashSet<(string, string)> tried = [];
        private (int Fits, int Fixed, int Skips, int Literal) bestScore;

        public ShapeSearch(Recipe settings, RecipeExample[] examples, IReadOnlyList<string> lines)
        {
            this.settings = settings;
            this.examples = examples;
            this.befores = Array.ConvertAll(examples, e => Encoding.UTF8.GetBytes(e.Before));
            foreach (string line in lines)
            {
                if (!string.IsNullOrWhiteSpace(line) && line.Length <= MaxLineChars)
                    this.lines.Add(Encoding.UTF8.GetBytes(TrimEdges(line)));
            }
        }

        public Recipe? Best { get; private set; }

        public bool IsSpent => this.tried.Count >= MaxCandidates;

        public void Try(string pattern, string template, int typedOut, int skips, int literal)
        {
            if (IsSpent || !this.tried.Add((pattern, template)))
                return;

            var recipe = this.settings with { Pattern = pattern, Template = template };
            LinePattern parsed;
            try
            {
                parsed = LinePattern.Parse(recipe);
            }
            catch (TransformException)
            {
                return;
            }

            for (int i = 0; i < this.examples.Length; i++)
            {
                if (!parsed.TryMatch(this.befores[i], this.values))
                    return;

                this.output.ResetWrittenCount();
                parsed.Write(this.befores[i], this.values, this.settings.Escape, this.output);
                if (Encoding.UTF8.GetString(this.output.WrittenSpan) != this.examples[i].After)
                    return;
            }

            int fits = 0;
            foreach (byte[] line in this.lines)
            {
                if (parsed.TryMatch(line, this.values))
                    fits++;
            }

            var score = (fits, -typedOut, -skips, literal);
            if (Best is not null && score.CompareTo(this.bestScore) <= 0)
                return;

            this.bestScore = score;
            Best = recipe;
        }
    }

    private static readonly string[] Separators = [", ", ",", "; ", ";", " | ", "|", "\t"];

    /// <summary>A line that is one kind of field over and over, however many there are.</summary>
    private static void AddRepeats(ShapeSearch search, RecipeExample example)
    {
        var fields = new List<Range>();
        byte[] line = Encoding.UTF8.GetBytes(example.Before);
        foreach (string quote in new[] { "", "'", "\"" })
        {
            foreach (string separator in Separators)
            {
                // A space in a pattern may match none, so it is written only where the line has it.
                if (!example.Before.Contains(separator, StringComparison.Ordinal))
                    continue;

                string pattern = $"{quote}{{field}}{quote}{separator}...";
                var parsed = LinePattern.Parse(new Recipe
                {
                    Action = RecipeAction.ReshapeLines, Pattern = pattern, Template = "{field} ...",
                });
                if (!parsed.TryMatch(line, fields) || fields.Count < 3)
                    continue;

                string first = Encoding.UTF8.GetString(line.AsSpan(fields[0]));
                string second = Encoding.UTF8.GetString(line.AsSpan(fields[1]));
                string last = Encoding.UTF8.GetString(line.AsSpan(fields[^1]));
                string after = example.After;
                int start = after.IndexOf(first, StringComparison.Ordinal);
                int end = after.LastIndexOf(last, StringComparison.Ordinal);
                if (start < 0 || end < start + first.Length || first.Length == 0 || second.Length == 0 || last.Length == 0)
                    continue;

                // What surrounds the whole line is round its first and last fields, so what is left
                // between the first two is the separator.
                string open = after[..start];
                string close = after[(end + last.Length)..];
                int next = after.IndexOf(second, start + first.Length, StringComparison.Ordinal);
                if (next < 0)
                    continue;

                string between = after[(start + first.Length)..next];
                if (between.Length <= open.Length + close.Length
                    || !between.StartsWith(close, StringComparison.Ordinal) || !between.EndsWith(open, StringComparison.Ordinal))
                    continue;

                string written = between[close.Length..^open.Length];
                search.Try(pattern, $"{open}{{field}}{close}{written}...", 0, 0, pattern.Length - "{field}".Length);
            }
        }
    }

    /// <summary>A run of the result: copied from one of <paramref name="Places"/> in the line, or
    /// typed when there are none.</summary>
    private readonly record struct Piece(string Text, int[] Places);

    private static void AddShapes(ShapeSearch search, RecipeExample example)
    {
        var pieces = Pieces(example);
        var copied = new List<Piece>();
        foreach (var piece in pieces)
        {
            if (piece.Places.Length > 0)
                copied.Add(piece);
        }

        if (copied.Count == 0)
            return;

        // Each copied piece can come from any of its places, or have been typed after all (the last
        // choice): the `a` of an added <a href> is not the `a` of a.example.
        var choice = new int[copied.Count];
        do
        {
            AddShapesFor(search, example.Before, pieces, choice, includeDelimiter: false);
            AddShapesFor(search, example.Before, pieces, choice, includeDelimiter: true);
        }
        while (!search.IsSpent && Advance(choice, i => copied[i].Places.Length + 1));
    }

    /// <summary>Steps through every combination, the last position fastest.</summary>
    private static bool Advance(int[] choice, Func<int, int> countAt)
    {
        for (int i = choice.Length - 1; i >= 0; i--)
        {
            if (++choice[i] < countAt(i))
                return true;

            choice[i] = 0;
        }

        return false;
    }

    /// <param name="includeDelimiter">Take a mark the line and the result both have before a piece as
    /// part of it, as the <c>/</c> of a path is.</param>
    private static void AddShapesFor(ShapeSearch search, string line, List<Piece> pieces, int[] choice, bool includeDelimiter)
    {
        var template = new List<(string Text, (int Start, int End) From)>();
        var kept = new SortedSet<(int Start, int End)>();
        int typedOut = 0, copy = 0;
        string typed = "";
        foreach (var piece in pieces)
        {
            if (piece.Places.Length == 0)
            {
                typed += piece.Text;
                continue;
            }

            int chosen = choice[copy++];
            if (chosen == piece.Places.Length)
            {
                typed += piece.Text;
                typedOut++;
                continue;
            }

            int start = piece.Places[chosen];
            int end = start + piece.Text.Length;
            if (includeDelimiter && typed.Length > 0 && start > 0 && typed[^1] == line[start - 1]
                && !char.IsLetterOrDigit(typed[^1]) && !char.IsWhiteSpace(typed[^1]))
            {
                typed = typed[..^1];
                start--;
            }

            template.Add((typed, (start, end)));
            kept.Add((start, end));
            typed = "";
        }

        if (kept.Count == 0)
            return;

        var gaps = new List<List<string>>();
        var names = new Dictionary<(int, int), string>();
        int at = 0;
        foreach (var part in kept)
        {
            if (part.Start < at)
                return;

            gaps.Add(GapReadings(line[at..part.Start], isFirst: at == 0, isLast: false));
            names[part] = kept.Count == 1 ? "part" : $"part{names.Count + 1}";
            at = part.End;
        }

        gaps.Add(GapReadings(line[at..], isFirst: false, isLast: true));

        var written = new StringBuilder();
        foreach (var (text, from) in template)
            written.Append(text).Append('{').Append(names[from]).Append('}');

        string result = written.Append(typed).ToString();
        var parts = new List<string>(names.Values);
        var reading = new int[gaps.Count];
        do
        {
            AddReading(search, gaps, reading, parts, result, typedOut);
        }
        while (!search.IsSpent && Advance(reading, i => gaps[i].Count));
    }

    private static void AddReading(ShapeSearch search, List<List<string>> gaps, int[] reading, List<string> parts, string template, int typedOut)
    {
        int skips = 0, literal = 0;
        for (int i = 0; i < gaps.Count; i++)
        {
            foreach (char c in gaps[i][reading[i]])
            {
                if (c == Skip)
                    skips++;
                else
                    literal++;
            }
        }

        // A skip ending the line is the rest of it.
        bool endsInSkip = gaps[^1][reading[^1]].EndsWith(Skip);
        int numbered = endsInSkip ? skips - 1 : skips;

        var pattern = new StringBuilder();
        int skipped = 0;
        for (int i = 0; i < gaps.Count; i++)
        {
            foreach (char c in gaps[i][reading[i]])
            {
                if (c != Skip)
                {
                    pattern.Append(c);
                    continue;
                }

                skipped++;
                pattern.Append(endsInSkip && skipped == skips ? "{rest}" : numbered == 1 ? "{skip}" : $"{{skip{skipped}}}");
            }

            if (i < parts.Count)
                pattern.Append('{').Append(parts[i]).Append('}');
        }

        search.Try(pattern.ToString(), template, typedOut, skips, literal);
    }

    /// <summary>
    /// The ways to read text the result leaves out: exactly as it is, with some of its words
    /// varying, or as one thing between the marks at its ends.
    /// </summary>
    private static List<string> GapReadings(string gap, bool isFirst, bool isLast)
    {
        var readings = new List<string> { gap };
        var words = Words().Matches(gap);
        if (words.Count == 0)
            return readings;

        int varying = Math.Min(words.Count, 4);
        for (int mask = 1; mask < 1 << varying; mask++)
        {
            string reading = gap;
            for (int w = varying - 1; w >= 0; w--)
            {
                if ((mask >> w & 1) != 0)
                    reading = reading[..words[w].Index] + Skip + reading[(words[w].Index + words[w].Length)..];
            }

            Add(reading);
        }

        string lead = isFirst ? "" : LeadingMarks().Match(gap).Value;
        string trail = TrailingMarks().Match(gap).Value;
        string inner = InnerMarks().Match(gap).Value;
        foreach (string before in new[] { lead, lead.TrimEnd('\'', '"', '(', '[', '{', '#', '$', '@') })
        {
            if (before.Length == 0 && !isFirst)
                continue;

            foreach (string after in new[] { isLast ? "" : trail, isLast ? trail : trail.TrimStart('\'', '"', ')', ']', '}') })
            {
                if (after.Length == 0 && !isLast)
                    continue;

                Add(before + Skip + after);
                if (isFirst && inner.Length > 0)
                    Add(before + Skip + inner + Skip + after);
            }
        }

        return readings;

        void Add(string reading)
        {
            if (!readings.Contains(reading))
                readings.Add(reading);
        }
    }

    /// <summary>The result as the longest runs of whole words that are also in the line, with what
    /// was typed between them.</summary>
    private static List<Piece> Pieces(RecipeExample example)
    {
        var (before, after) = example;
        var lineEdges = Edges(before);
        var resultEdges = Edges(after);
        var pieces = new List<Piece>();
        int typedFrom = 0;
        for (int at = 0; at < after.Length;)
        {
            int[] places = [];
            int end = after.Length;
            if (resultEdges[at] && IsWord(after[at]))
            {
                for (; end > at; end--)
                {
                    if (!resultEdges[end] || !IsWord(after[end - 1]))
                        continue;

                    places = Places(before, after.AsSpan(at, end - at), lineEdges);
                    if (places.Length > 0)
                        break;
                }
            }

            if (places.Length == 0)
            {
                at++;
                continue;
            }

            if (at > typedFrom)
                pieces.Add(new Piece(after[typedFrom..at], []));

            pieces.Add(new Piece(after[at..end], places));
            at = typedFrom = end;
        }

        if (typedFrom < after.Length)
            pieces.Add(new Piece(after[typedFrom..], []));

        return pieces;
    }

    private static int[] Places(string line, ReadOnlySpan<char> text, bool[] edges)
    {
        var places = new List<int>();
        for (int from = 0; places.Count < MaxPlaces; from++)
        {
            int found = line.AsSpan(from).IndexOf(text);
            if (found < 0)
                break;

            from += found;
            if (edges[from] && edges[from + text.Length])
                places.Add(from);
        }

        return [.. places];
    }

    /// <summary>Whether each position is between two words or marks, rather than inside a word.</summary>
    private static bool[] Edges(string text)
    {
        var edges = new bool[text.Length + 1];
        for (int i = 0; i <= text.Length; i++)
            edges[i] = i == 0 || i == text.Length || !IsWord(text[i - 1]) || !IsWord(text[i]);

        return edges;
    }

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>
    /// The change as something to find and what to put there. Tried in order, the first to turn every
    /// example into its result wins: a value after its name is taken to vary, anything else to be
    /// that text and no other, until a second example says otherwise.
    /// </summary>
    private static Recipe? LearnReplacement(Recipe settings, RecipeExample[] examples)
    {
        var (before, after) = examples[0];
        var was = Tokens(before);
        var now = Tokens(after);
        if (was.Count > MaxTokens || now.Count > MaxTokens || before == after)
            return null;

        var changes = Changes(before, was, after, now);
        var first = changes[0];
        string removed = Text(before, was, first.WasStart, first.WasEnd);
        string added = Text(after, now, first.NowStart, first.NowEnd);

        // The word before the change and the marks between, as in password=
        int nameStart = first.WasStart;
        while (nameStart > 0 && !IsWord(before[was[nameStart - 1].Start]))
            nameStart--;

        bool hasName = nameStart > 0;
        if (hasName)
            nameStart--;

        string name = Text(before, was, nameStart, first.WasStart);
        string next = Text(before, was, first.WasEnd, Math.Min(first.WasEnd + 1, was.Count));
        string mark = first.WasStart > 0 ? Text(before, was, first.WasStart - 1, first.WasStart) : "";

        var fixedText = new List<(string Find, string Replace)>();
        if (changes.Count == 1 && MarksRemovedInsideAWord(removed, added) is { } marks)
            fixedText.Add((marks, ""));

        if (removed.Length > 0)
            fixedText.Add((removed, added));

        // Something added, which needs the text beside it to say where, or removed text that is also
        // somewhere it should stay.
        fixedText.Add((mark + removed, mark + added));
        fixedText.Add((removed + next, added + next));
        fixedText.Add((name + removed, name + added));

        var varying = new List<(string Find, string Replace)>();
        if (removed.Length > 0 && name.Length > 0)
        {
            varying.Add((name + "{value}", name + added));
            if (next.Length > 0)
                varying.Add((name + "{value}" + next, name + added + next));

            // Inside quotes the value is all of what they hold, spaces too.
            if (next is "'" or "\"" && next == mark)
                varying.Reverse();

            if (mark.Length > 0 && mark != name)
                varying.Add((mark + "{value}" + next, mark + added + next));
        }

        // Changed on both sides of text that stays, as quotes or tags are.
        if (changes.Count > 1)
        {
            var second = changes[1];
            string removedAfter = Text(before, was, second.WasStart, second.WasEnd);
            string addedAfter = Text(after, now, second.NowStart, second.NowEnd);
            string beyond = Text(before, was, second.WasEnd, Math.Min(second.WasEnd + 1, was.Count));
            varying.Add((removed + "{text}" + removedAfter, added + "{text}" + addedAfter));

            // Quotes put round name in name: 1 have only the colon to go by.
            varying.Add((removed + "{text}" + removedAfter + beyond, added + "{text}" + addedAfter + beyond));
        }

        bool isValue = name.AsSpan().TrimEnd(' ').IndexOfAny('=', ':') >= 0 && removed.Length > 0 && IsWord(removed[0]);
        foreach (var candidate in isValue ? [.. varying, .. fixedText] : (List<(string Find, string Replace)>)[.. fixedText, .. varying])
        {
            var recipe = settings with { Pattern = candidate.Find, Template = candidate.Replace };
            if (candidate.Find.Trim(' ') == candidate.Find && candidate.Find.Length > 0 && Reproduces(recipe, examples))
                return recipe;
        }

        return null;
    }

    /// <summary>The <c>&lt;br&gt;</c> of <c>a&lt;br&gt;b</c> becoming <c>ab</c>, where the words on either
    /// side run together and so look changed as well; null for any other change.</summary>
    private static string? MarksRemovedInsideAWord(string removed, string added)
    {
        int same = removed.AsSpan().CommonPrefixLength(added);
        int kept = added.Length - same;
        if (kept < 0 || removed.Length <= added.Length || !removed.EndsWith(added[same..], StringComparison.Ordinal))
            return null;

        string gone = removed[same..^kept];
        return IsWord(gone[0]) || IsWord(gone[^1]) ? null : gone;
    }

    private static bool Reproduces(Recipe recipe, RecipeExample[] examples)
    {
        var output = new ArrayBufferWriter<byte>();
        foreach (var example in examples)
        {
            output.ResetWrittenCount();
            try
            {
                RecipeRunner.Run(recipe with { DropUnmatchedLines = false }, TransformDirection.Forward,
                    new MemoryByteSource(Encoding.UTF8.GetBytes(example.Before)), output, CancellationToken.None);
            }
            catch (TransformException)
            {
                return false;
            }

            if (Encoding.UTF8.GetString(output.WrittenSpan) != example.After)
                return false;
        }

        return true;
    }

    private static List<(int Start, int End)> Tokens(string text)
    {
        var tokens = new List<(int, int)>();
        for (int at = 0; at < text.Length;)
        {
            int start = at++;
            while (IsWord(text[start]) && at < text.Length && IsWord(text[at]))
                at++;

            tokens.Add((start, at));
        }

        return tokens;
    }

    private static string Text(string text, List<(int Start, int End)> tokens, int from, int to) =>
        from >= to ? "" : text[tokens[from].Start..tokens[to - 1].End];

    private readonly record struct Change(int WasStart, int WasEnd, int NowStart, int NowEnd);

    /// <summary>The runs of tokens that differ, from the longest common subsequence.</summary>
    private static List<Change> Changes(string before, List<(int Start, int End)> was, string after, List<(int Start, int End)> now)
    {
        bool Same(int w, int n) =>
            before.AsSpan(was[w].Start, was[w].End - was[w].Start).SequenceEqual(after.AsSpan(now[n].Start, now[n].End - now[n].Start));

        var common = new int[was.Count + 1, now.Count + 1];
        for (int w = was.Count - 1; w >= 0; w--)
        {
            for (int n = now.Count - 1; n >= 0; n--)
                common[w, n] = Same(w, n) ? common[w + 1, n + 1] + 1 : Math.Max(common[w + 1, n], common[w, n + 1]);
        }

        var changes = new List<Change>();
        int wasAt = 0, nowAt = 0;
        while (wasAt < was.Count || nowAt < now.Count)
        {
            int wasStart = wasAt, nowStart = nowAt;
            while ((wasAt < was.Count || nowAt < now.Count) && !(wasAt < was.Count && nowAt < now.Count && Same(wasAt, nowAt)))
            {
                if (nowAt == now.Count || (wasAt < was.Count && common[wasAt + 1, nowAt] >= common[wasAt, nowAt + 1]))
                    wasAt++;
                else
                    nowAt++;
            }

            if (wasAt > wasStart || nowAt > nowStart)
                changes.Add(new Change(wasStart, wasAt, nowStart, nowAt));

            if (wasAt < was.Count && nowAt < now.Count)
            {
                wasAt++;
                nowAt++;
            }
        }

        return changes;
    }

    [GeneratedRegex(@"\w+(?:[ \-.:]\w+)*")]
    private static partial Regex Words();

    [GeneratedRegex(@"^\W*")]
    private static partial Regex LeadingMarks();

    [GeneratedRegex(@"\W*$")]
    private static partial Regex TrailingMarks();

    /// <summary>What separates the last word from the one before it.</summary>
    [GeneratedRegex(@"(?<=\w)\W+(?=\w+\W*$)")]
    private static partial Regex InnerMarks();
}
