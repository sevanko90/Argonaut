using System;
using System.Buffers.Binary;

namespace Argonaut.Engine.Images;

/// <summary>The image formats the image view decodes.</summary>
public enum ImageFormat
{
    Png,
    Jpeg,
    Gif,
    WebP,
}

/// <summary>
/// An image's format and size in pixels, read from the start of its bytes without decoding it -
/// what lets the image view decide how large to decode before it starts, so a 50-megapixel photo
/// is decoded at the size it is shown rather than at 200 MB.
/// </summary>
public readonly record struct ImageHeader(ImageFormat Format, int Width, int Height)
{
    /// <summary>How much of the start of a file <see cref="TryRead"/> may need: a JPEG's size is in
    /// its frame header, which comes after any metadata segments - an EXIF block with a thumbnail
    /// can be tens of KB.</summary>
    public const int PrefixLength = 1024 * 1024;

    /// <summary>"PNG", "JPEG", "GIF" or "WebP".</summary>
    public string FormatName => Format switch
    {
        ImageFormat.Png => "PNG",
        ImageFormat.Jpeg => "JPEG",
        ImageFormat.Gif => "GIF",
        _ => "WebP",
    };

    /// <summary>
    /// The header of the image <paramref name="start"/> begins, when it is one of the
    /// <see cref="ImageFormat"/>s and its size can be read from these bytes; false otherwise,
    /// including for a size of zero.
    /// </summary>
    public static bool TryRead(ReadOnlySpan<byte> start, out ImageHeader header)
    {
        header = default;
        (ImageFormat Format, int Width, int Height)? read = start switch
        {
            _ when IsPng(start) => start.Length >= 24 && start[12..16].SequenceEqual("IHDR"u8)
                ? (ImageFormat.Png, (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(start[16..])), (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32BigEndian(start[20..])))
                : null,
            _ when start.StartsWith("GIF87a"u8) || start.StartsWith("GIF89a"u8) => start.Length >= 10
                ? (ImageFormat.Gif, BinaryPrimitives.ReadUInt16LittleEndian(start[6..]), BinaryPrimitives.ReadUInt16LittleEndian(start[8..]))
                : null,
            _ when start.Length >= 12 && start.StartsWith("RIFF"u8) && start[8..12].SequenceEqual("WEBP"u8) => WebPSize(start),
            _ when start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) => JpegSize(start),
            _ => null,
        };

        if (read is not { Width: > 0, Height: > 0 } found)
            return false;

        header = new ImageHeader(found.Format, found.Width, found.Height);
        return true;
    }

    private static bool IsPng(ReadOnlySpan<byte> start)
        => start.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

    /// <summary>The canvas size from a WebP's first chunk: lossy (<c>VP8 </c>), lossless
    /// (<c>VP8L</c>) or extended (<c>VP8X</c>), each of which stores it its own way.</summary>
    private static (ImageFormat, int, int)? WebPSize(ReadOnlySpan<byte> start)
    {
        if (start.Length < 30)
            return null;

        var chunk = start[12..16];
        if (chunk.SequenceEqual("VP8 "u8) && start[23..26].SequenceEqual((ReadOnlySpan<byte>)[0x9D, 0x01, 0x2A]))
            return (ImageFormat.WebP, BinaryPrimitives.ReadUInt16LittleEndian(start[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(start[28..]) & 0x3FFF);

        if (chunk.SequenceEqual("VP8L"u8) && start[20] == 0x2F)
        {
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(start[21..]);
            return (ImageFormat.WebP, (int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1);
        }

        if (chunk.SequenceEqual("VP8X"u8))
            return (ImageFormat.WebP, ReadUInt24(start[24..]) + 1, ReadUInt24(start[27..]) + 1);

        return null;
    }

    private static int ReadUInt24(ReadOnlySpan<byte> bytes) => bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);

    /// <summary>
    /// The size from a JPEG's frame header (a SOF marker), walking the segments before it by their
    /// lengths. Null when the frame header is not within <paramref name="start"/>.
    /// </summary>
    private static (ImageFormat, int, int)? JpegSize(ReadOnlySpan<byte> start)
    {
        int at = 2;
        while (at + 4 <= start.Length)
        {
            if (start[at] != 0xFF)
                return null;

            byte marker = start[at + 1];
            if (marker == 0xFF)
            {
                at++; // a fill byte before the marker
                continue;
            }

            // Markers that stand alone, with no length after them.
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                at += 2;
                continue;
            }

            if (marker is 0xD9 or 0xDA)
                return null; // end of image, or image data, before any frame header

            int length = BinaryPrimitives.ReadUInt16BigEndian(start[(at + 2)..]);
            if (length < 2)
                return null;

            // SOF0 to SOF15, except DHT (C4), JPG (C8) and DAC (CC), which share the range.
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                if (at + 9 > start.Length)
                    return null;

                return (ImageFormat.Jpeg, BinaryPrimitives.ReadUInt16BigEndian(start[(at + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(start[(at + 5)..]));
            }

            at += 2 + length;
        }

        return null;
    }
}
