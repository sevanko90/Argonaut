using System.Runtime.CompilerServices;

namespace Argonaut.Features.Json.Indexing;

/// <summary>
/// Finds where one child of a container follows another with no comma between them, a block at a
/// time. Valid JSON has no such place. In text that is not JSON there may be many, and the index
/// has to number children there exactly as <see cref="JsonTreeReader"/> reads them, or a jump into
/// a container by ordinal lands on the wrong child.
///
/// The rule both follow: outside strings and comments, text is strings, brackets, commas, name
/// colons - a colon that is the next thing after a string - and <i>bare runs</i>, everything else
/// up to the next of those, blanks and other colons included. A string, an opening bracket or a
/// bare run starts a new child when what comes before it is a string, a closing bracket or a bare
/// run.
/// </summary>
internal struct JsonMissingSeparators
{
    // Whether the last thing before this block, over any blanks, was one of these.
    private ulong afterString;
    private ulong afterClose;
    private ulong afterBare;

    /// <summary>The bytes of this block that start a child with no comma before it, and whether
    /// the byte before the block does - a lone slash, which only this block could tell from a
    /// comment.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong Next(in JsonBlockMasks masks, out bool atByteBefore)
    {
        atByteBefore = false;
        ulong blank = ~(masks.Content | masks.InString);
        ulong closingQuote = masks.Quote & ~masks.InString;
        ulong openingQuote = masks.Quote & masks.InString;
        if (masks.FollowsLoneSlash)
        {
            atByteBefore = (afterString | afterClose) != 0;
            (afterString, afterClose, afterBare) = (0, 0, 1);
        }

        ulong followsString = NextContent(closingQuote, blank, ref afterString);
        ulong bare = masks.Content & ~(masks.InString | closingQuote | masks.Open | masks.Close | masks.Comma)
            & ~(masks.Colon & followsString);
        ulong followsClose = NextContent(masks.Close, blank, ref afterClose);
        ulong followsBare = NextContent(bare, blank, ref afterBare);

        return ((openingQuote | masks.Open) & (followsString | followsClose | followsBare))
            | (bare & (followsString | followsClose));
    }

    /// <summary>For each byte in <paramref name="ends"/>, the first byte after it that is not
    /// blank. Adding to a run of blanks carries out of its far end, which steps over the whole
    /// run at once; <paramref name="pending"/> takes a carry on into the next block.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong NextContent(ulong ends, ulong blank, ref ulong pending)
    {
        ulong after = (ends << 1) | pending;
        ulong stepped = blank + (after & blank);
        pending = (ends >> 63) | (stepped < blank ? 1UL : 0UL);
        return (after | stepped) & ~blank;
    }
}
