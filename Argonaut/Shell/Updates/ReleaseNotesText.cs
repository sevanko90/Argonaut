using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Argonaut.Shell.Updates;

public enum NoteTextStyle
{
    Plain,
    Bold,
    Code,
}

/// <summary>A stretch of a note's text in one style.</summary>
public sealed record NoteText(string Text, NoteTextStyle Style);

public enum NoteLineKind
{
    Heading,
    Bullet,
    Paragraph,
}

public sealed record NoteLine(NoteLineKind Kind, IReadOnlyList<NoteText> Texts);

/// <summary>
/// Release notes as lines to draw. Reads the Markdown the project's releases are written in -
/// headings, bullets, bold, code and links - and leaves out what only matters on GitHub: who
/// wrote a change and where, the changelog link, and the heading every release opens with.
/// Anything else shows as it was written.
/// </summary>
public static partial class ReleaseNotesText
{
    public static IReadOnlyList<NoteLine> Lines(string markdown)
    {
        var lines = new List<NoteLine>();
        foreach (string raw in markdown.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("**Full Changelog**", StringComparison.Ordinal) || WhatsChanged().IsMatch(line))
                continue;

            if (Heading().Match(line) is { Success: true } heading)
                lines.Add(new NoteLine(NoteLineKind.Heading, Texts(heading.Groups[1].Value)));
            else if (line.StartsWith("* ", StringComparison.Ordinal) || line.StartsWith("- ", StringComparison.Ordinal))
                lines.Add(new NoteLine(NoteLineKind.Bullet, Texts(Attribution().Replace(line[2..], ""))));
            else
                lines.Add(new NoteLine(NoteLineKind.Paragraph, Texts(line)));
        }

        return lines;
    }

    private static List<NoteText> Texts(string line)
    {
        var texts = new List<NoteText>();
        int plainFrom = 0;
        foreach (Match match in Styled().Matches(line))
        {
            if (match.Index > plainFrom)
                texts.Add(new NoteText(line[plainFrom..match.Index], NoteTextStyle.Plain));

            texts.Add(match.Groups["bold"].Success ? new NoteText(match.Groups["bold"].Value, NoteTextStyle.Bold)
                : match.Groups["code"].Success ? new NoteText(match.Groups["code"].Value, NoteTextStyle.Code)
                : new NoteText(match.Groups["link"].Value, NoteTextStyle.Plain));
            plainFrom = match.Index + match.Length;
        }

        if (plainFrom < line.Length)
            texts.Add(new NoteText(line[plainFrom..], NoteTextStyle.Plain));
        return texts;
    }

    [GeneratedRegex(@"^#+\s*What's Changed\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex WhatsChanged();

    [GeneratedRegex(@"^#+\s+(.+)$")]
    private static partial Regex Heading();

    /// <summary>"By @someone in #12", with the link written out or not, at the end of a change.</summary>
    [GeneratedRegex(@",?\s*\bby @[\w-]+(\[bot\])? in (\[#\d+\]\([^)]*\)|#\d+|https://\S+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex Attribution();

    [GeneratedRegex(@"\*\*(?<bold>[^*]+)\*\*|`(?<code>[^`]+)`|\[(?<link>[^\]]+)\]\([^)]*\)")]
    private static partial Regex Styled();
}
