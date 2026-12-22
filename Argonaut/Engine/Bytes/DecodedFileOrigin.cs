using System;
using System.IO;

namespace Argonaut.Engine.Bytes;

/// <summary>
/// The unescaped text of a file or a response, which may be too big to hold in memory: a complete file in the app's own
/// folder (<see cref="DecodedFileStore"/>), read the way a file is - mapped, settled from birth.
///
/// It has no locator, never the original's: the text in it is not what the original file holds,
/// so nothing may save over, reveal or remember the original through it, and Save becomes Save As
/// (see <see cref="IByteOrigin.Locator"/>). It owns its file and deletes it when disposed; a
/// mapping still open then (a search scanning a chunk) keeps the bytes readable on macOS and
/// Linux, and on Windows the delete fails and the file is left for the next start's sweep.
/// </summary>
public sealed class DecodedFileOrigin : IByteOrigin
{
    private readonly string path;

    public DecodedFileOrigin(string path, string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        this.path = path;
        DisplayName = displayName;
    }

    public string DisplayName { get; }

    public SourceLocator? Locator => null;

    public long AvailableLength => new FileInfo(this.path).Length;

    public bool LengthSettled => true;

    public IByteSource Open() => new MMapFile(this.path);

    public IByteSource OpenRange(long offset, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return new MMapFile(this.path, offset, length);
    }

    public KeptIndexes KeptIndexes { get; } = new();

    public void Dispose()
    {
        KeptIndexes.Clear();
        try
        {
            File.Delete(this.path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next start's sweep - see the class remarks.
        }
    }
}
