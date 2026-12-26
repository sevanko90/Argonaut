using System.Buffers;
using System.Threading;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;

namespace Argonaut.Engine.Transforms.Formatting;

/// <summary>
/// Lays a document out again, one indented line for each part of its structure. Which language
/// it reads and where that language breaks its lines are the implementation's business.
///
/// It changes layout and nothing else, on broken input too: only whitespace that means nothing in
/// the language is replaced, and where the input can no longer be followed the rest is copied as
/// it is (<see cref="FormatResult.Stop"/>) rather than guessed at.
/// </summary>
public interface IDocumentFormatter
{
    /// <summary>The language's name, as a menu shows it.</summary>
    string DisplayName { get; }

    /// <summary>Whether laying out a file of this name suits it. False where line breaks are part
    /// of the format. Null, a document with no file, suits every formatter.</summary>
    bool CanFormat(string? fileName);

    /// <summary>Writes <paramref name="document"/>, which is settled, laid out to
    /// <paramref name="output"/>. A full read, so a background caller's.</summary>
    /// <param name="lineEnding">What to write as a line break.</param>
    /// <param name="trackedOffset">An offset into <paramref name="document"/> to follow into the
    /// output, such as the caret's; see <see cref="FormatResult.TrackedOffset"/>.</param>
    FormatResult Format(IByteSource document, LineEndingStyle lineEnding, long trackedOffset,
        IBufferWriter<byte> output, CancellationToken stopping);
}

/// <param name="TrackedOffset">Where the text at the tracked offset is in the output.</param>
/// <param name="Stop">Why the end of the document was copied as it is; null when all of it was
/// laid out.</param>
public readonly record struct FormatResult(long TrackedOffset, FormatStop? Stop);

/// <param name="Reason">What is wrong, for the user, with no full stop.</param>
/// <param name="Line">The 1-based line of the output it is on.</param>
/// <param name="Offset">Where in the output it is.</param>
public sealed record FormatStop(string Reason, long Line, long Offset);
