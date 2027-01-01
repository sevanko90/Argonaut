using System;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;

namespace Argonaut.Shell.Escaped;

/// <summary>
/// An input that was one escaped string, with both forms of it: the origin the user opened and
/// the origin its unescaped text lives in. The shell keeps the pair for as long as either is open,
/// which is what lets the toolbar swap between them without decoding again (see
/// <c>DocumentTabViewModel.ToggleEscapedAsync</c>).
/// </summary>
public sealed class EscapedInput(IByteOrigin original, IByteOrigin unescaped, FileTypeDetector.FileKind unescapedKind) : IDisposable
{
    /// <summary>What the user opened, as it is.</summary>
    public IByteOrigin Original { get; } = original;

    /// <summary>The same text with its escapes removed - never carrying the original's locator.</summary>
    public IByteOrigin Unescaped { get; } = unescaped;

    /// <summary>The kind the unescaped text was detected as.</summary>
    public FileTypeDetector.FileKind UnescapedKind { get; } = unescapedKind;

    public bool Contains(IByteOrigin origin) => ReferenceEquals(origin, Original) || ReferenceEquals(origin, Unescaped);

    /// <summary>Releases both origins.</summary>
    public void Dispose()
    {
        Original.Dispose();
        Unescaped.Dispose();
    }
}
