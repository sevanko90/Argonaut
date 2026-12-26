using System;
using System.Threading;
using Argonaut.Engine.Bytes;

namespace Argonaut.Engine.Checking;

/// <summary>Says whether a document is valid in one language, and where it first is not.</summary>
public interface ISyntaxChecker
{
    /// <summary>The language's name, as the user sees it.</summary>
    string DisplayName { get; }

    /// <summary>Whether a document looks meant to be this language: by its file's name, or by how
    /// its text starts when the name says nothing.</summary>
    /// <param name="fileName">Null for a document with no file.</param>
    /// <param name="start">The first bytes of the document, after any whitespace.</param>
    bool Recognises(string? fileName, ReadOnlySpan<byte> start);

    /// <summary>The first thing wrong with a settled document, or null when it is valid. A full
    /// read, so a background caller's.</summary>
    SyntaxProblem? FindProblem(IByteSource document, CancellationToken stopping);
}

/// <param name="Message">What is wrong, in one sentence.</param>
/// <param name="Offset">Where in the document it is.</param>
/// <param name="Line">The 1-based line <paramref name="Offset"/> is on.</param>
public sealed record SyntaxProblem(string Message, long Offset, long Line)
{
    /// <summary>A problem at <paramref name="offset"/>, whose line is counted here so that the two
    /// always agree.</summary>
    public static SyntaxProblem At(IByteSource document, long offset, string message, CancellationToken stopping)
    {
        long line = 1;
        long at = 0;
        while (at < offset)
        {
            stopping.ThrowIfCancellationRequested();
            var span = document.GetContiguousSpan(at, (int)Math.Min(1024 * 1024, offset - at));
            if (span.IsEmpty)
                break;

            line += span.Count((byte)'\n');
            at += span.Length;
        }

        return new SyntaxProblem(message, at, line);
    }
}
