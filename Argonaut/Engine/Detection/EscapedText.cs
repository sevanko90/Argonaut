using System;
using System.Buffers;

namespace Argonaut.Engine.Detection;

/// <summary>
/// Whether text is a backslash-escaped string - a log server's copy of an XML or JSON payload,
/// every quote written <c>\"</c> - rather than a document in its own right. Real JSON that has
/// escaped strings in it always has bare quotes around them, so it cannot match: an escaped
/// string has none, except one wrapping quote at each end when it is kept as a quoted string.
/// </summary>
public static class EscapedText
{
    /// <summary>How much of the start of a document the escape check reads.</summary>
    public const int PrefixLength = 64 * 1024;

    private static readonly SearchValues<byte> Whitespace = SearchValues.Create(" \t\r\n"u8);

    /// <summary>
    /// True when <paramref name="prefix"/> holds at least one escaped quote (<c>\"</c>) and no bare
    /// quote, bar one wrapping the text at its start and - when the prefix is the whole text - one
    /// at its end. A quote after an odd run of backslashes is escaped; after an even run
    /// (<c>\\"</c>) it is a backslash followed by a bare quote.
    /// </summary>
    /// <param name="prefixIsWhole">The prefix is the entire text, so its last quote may be the
    /// wrapping one; otherwise the end of the prefix says nothing about the end of the text.</param>
    public static bool LooksEscaped(ReadOnlySpan<byte> prefix, bool prefixIsWhole)
    {
        int first = prefix.IndexOfAnyExcept(Whitespace);
        if (first < 0)
            return false;

        int last = prefix.LastIndexOfAnyExcept(Whitespace);
        bool foundEscapedQuote = false;
        int from = 0;
        int at;
        while ((at = prefix[from..].IndexOf((byte)'"')) >= 0)
        {
            at += from;
            int backslashes = 0;
            while (backslashes < at && prefix[at - 1 - backslashes] == (byte)'\\')
                backslashes++;

            if (backslashes % 2 == 1)
            {
                foundEscapedQuote = true;
            }
            else
            {
                bool wrapsStart = at == first;
                bool wrapsEnd = prefixIsWhole && at == last && at != first;
                if (!wrapsStart && !wrapsEnd)
                    return false;
            }

            from = at + 1;
        }

        return foundEscapedQuote;
    }
}
