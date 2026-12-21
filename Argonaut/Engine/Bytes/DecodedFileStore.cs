using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Argonaut.Engine.Progress;
using Argonaut.Engine.Transforms;

namespace Argonaut.Engine.Bytes;

/// <summary>
/// The folder where a file's unescaped text is written while the file is open - the app's own
/// data folder, which the App Store sandbox always allows. The folder comes from the composition
/// root. Nothing here outlives a run: each file belongs to the <see cref="DecodedFileOrigin"/>
/// that deletes it, and <see cref="Sweep"/> clears what a crash left.
/// </summary>
public sealed class DecodedFileStore(string folder)
{
    private const string Extension = ".unescaped";

    /// <summary>
    /// Writes the unescaped text of <paramref name="original"/> to a new file and returns the
    /// origin that owns it. Runs on the background; a multi-gigabyte file takes a while, and
    /// <paramref name="progress"/> says how far it has got. A decode that fails or is stopped
    /// leaves no file.
    /// </summary>
    /// <exception cref="TransformException">The text has an escape that is not valid.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="stopping"/> fired.</exception>
    /// <exception cref="IOException">The file could not be written - the disk is full.</exception>
    public Task<DecodedFileOrigin> DecodeAsync(IByteOrigin original, string displayName, IProgressReporter? progress,
        CancellationToken stopping)
    {
        return Task.Run(() =>
        {
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + Extension);
            try
            {
                var source = original.Open();
                try
                {
                    using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024);
                    EscapedDecoder.Decode(source, output, progress, stopping);
                }
                finally
                {
                    source.Release();
                }

                return new DecodedFileOrigin(path, displayName);
            }
            catch
            {
                DeleteQuietly(path);
                throw;
            }
        }, CancellationToken.None);
    }

    /// <summary>Deletes every file in the folder - what a crash left behind. Run at startup,
    /// before anything is decoded.</summary>
    public void Sweep()
    {
        if (!Directory.Exists(folder))
            return;

        foreach (string path in Directory.EnumerateFiles(folder, "*" + Extension))
            DeleteQuietly(path);
    }

    /// <summary>How many decoded files the folder holds.</summary>
    public int FileCount => Directory.Exists(folder) ? Directory.GetFiles(folder, "*" + Extension).Length : 0;

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Swept at the next start.
        }
    }
}
