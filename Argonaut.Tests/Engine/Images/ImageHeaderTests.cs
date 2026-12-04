using Argonaut.Engine.Images;

namespace Argonaut.Tests.Engine.Images;

/// <summary>Each format's size read from its own place in its header, and the starts that are not
/// an image this reads - or that do not reach the size - refused rather than guessed.</summary>
public class ImageHeaderTests
{
    private static byte[] Png(uint width, uint height)
    {
        byte[] bytes = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 0, 0, 0, 0, 0, 8, 6, 0, 0, 0];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), height);
        return bytes;
    }

    [Fact]
    public void APng_IsSizedFromItsHeaderChunk()
    {
        Assert.True(ImageHeader.TryRead(Png(1920, 1080), out var header));
        Assert.Equal(new ImageHeader(ImageFormat.Png, 1920, 1080), header);
    }

    [Fact]
    public void AGif_IsSizedFromItsScreenDescriptor()
    {
        byte[] gif = [.. "GIF89a"u8, 0x40, 0x01, 0xF0, 0x00, 0, 0, 0];
        Assert.True(ImageHeader.TryRead(gif, out var header));
        Assert.Equal(new ImageHeader(ImageFormat.Gif, 320, 240), header);
    }

    [Fact]
    public void AJpeg_IsSizedFromItsFrameHeader_PastTheSegmentsBeforeIt()
    {
        byte[] app0 = [0xFF, 0xE0, 0x00, 0x10, .. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0];
        byte[] sof2 = [0xFF, 0xC2, 0x00, 0x11, 0x08, 0x02, 0x58, 0x03, 0x20, 0x03, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1];
        byte[] jpeg = [0xFF, 0xD8, .. app0, 0xFF, .. sof2];

        Assert.True(ImageHeader.TryRead(jpeg, out var header));
        Assert.Equal(new ImageHeader(ImageFormat.Jpeg, 800, 600), header);
    }

    [Fact]
    public void AJpegWhoseFrameHeaderIsPastTheBytesGiven_IsNotRead()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE1, 0x40, 0x00, 0, 0, 0];
        Assert.False(ImageHeader.TryRead(jpeg, out _));
    }

    [Fact]
    public void AJpegReachingItsImageDataWithoutAFrameHeader_IsNotRead()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x08, 0, 0, 0, 0, 0, 0];
        Assert.False(ImageHeader.TryRead(jpeg, out _));
    }

    [Fact]
    public void ALossyWebP_IsSizedFromItsFrameHeader()
    {
        byte[] webp = [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, .. "VP8 "u8, 0, 0, 0, 0, 0, 0, 0, 0x9D, 0x01, 0x2A, 0x90, 0x01, 0x2C, 0x01];
        Assert.True(ImageHeader.TryRead(webp, out var header));
        Assert.Equal(new ImageHeader(ImageFormat.WebP, 400, 300), header);
    }

    [Fact]
    public void ALosslessWebP_IsSizedFromItsPackedBits()
    {
        uint bits = (400 - 1) | ((300 - 1) << 14);
        byte[] webp = [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, .. "VP8L"u8, 0, 0, 0, 0, 0x2F, (byte)bits, (byte)(bits >> 8), (byte)(bits >> 16), (byte)(bits >> 24), 0, 0, 0, 0, 0];
        Assert.True(ImageHeader.TryRead(webp, out var header));
        Assert.Equal(new ImageHeader(ImageFormat.WebP, 400, 300), header);
    }

    [Fact]
    public void AnExtendedWebP_IsSizedFromItsCanvas()
    {
        byte[] webp = [.. "RIFF"u8, 0, 0, 0, 0, .. "WEBP"u8, .. "VP8X"u8, 10, 0, 0, 0, 0, 0, 0, 0, 0x8F, 0x01, 0x00, 0x2B, 0x01, 0x00];
        Assert.True(ImageHeader.TryRead(webp, out var header));
        Assert.Equal(new ImageHeader(ImageFormat.WebP, 400, 300), header);
    }

    [Fact]
    public void AZeroSize_IsNotAnImage()
        => Assert.False(ImageHeader.TryRead(Png(0, 10), out _));

    [Fact]
    public void ATruncatedPng_IsNotRead()
        => Assert.False(ImageHeader.TryRead(Png(10, 10)[..20], out _));

    [Theory]
    [InlineData("{\"a\":1}")]
    [InlineData("")]
    [InlineData("RIFF\0\0\0\0WAVEfmt ")]
    public void OtherBytes_AreNotAnImage(string text)
        => Assert.False(ImageHeader.TryRead(System.Text.Encoding.ASCII.GetBytes(text), out _));
}
