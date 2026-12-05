using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Images;
using Argonaut.Engine.Indexing;
using Argonaut.Engine.Text;
using Argonaut.Ui.Documents;
using Argonaut.Ui.Find;
using Argonaut.Ui.ViewModels;
using Avalonia.Media.Imaging;

namespace Argonaut.Features.Images;

/// <summary>
/// A PNG, JPEG, GIF or WebP document shown as its picture. The picture is decoded once, on the
/// background, from a source the decode owns and releases itself, and only as large as it can be
/// shown: an image larger than <see cref="MaxDecodedSide"/> pixels on its longer side is decoded
/// scaled down to it, read from its header first (<see cref="ImageHeader"/>), so a 50-megapixel
/// photo costs 64 MB at most rather than 200. A GIF shows its first frame.
/// </summary>
public sealed class ImageViewModel : ObservableObject, IDocumentViewModel
{
    /// <summary>The longest side a picture is decoded at; the most memory one takes is this
    /// squared at four bytes a pixel.</summary>
    public const int MaxDecodedSide = 4096;

    /// <summary>The largest file decoded: past it the bytes are left to the hex view.</summary>
    public const long MaxDecodedBytes = 512L * 1024 * 1024;

    private readonly IDocumentExportActions? actions;
    private readonly CancellationTokenSource stopping = new();
    private IByteOrigin? origin;
    private ImageToolbarViewModel? toolbar;
    private Task decoding = Task.CompletedTask;

    // The background half of the decode, which holds the source: what Dispose joins. Never the
    // whole of decoding, whose end resumes on the UI thread Dispose is running on.
    private Task decodeWork = Task.CompletedTask;
    private Bitmap? picture;
    private ImageHeader? header;
    private string? problem;
    private long length;
    private bool showsActualSize;
    private bool disposed;
    private (int Width, int Height)? shownSize;

    /// <param name="actions">What the toolbar offers for the bytes - saving a copy, opening in
    /// another app; null offers neither.</param>
    public ImageViewModel(IDocumentExportActions? actions = null)
    {
        this.actions = actions;
    }

    public IByteOrigin? Origin => this.origin;

    public string FilePath => this.origin?.LocationText() ?? string.Empty;

    public bool FollowsContentFont => false;

    public object? Toolbar => this.toolbar;

    public IndexFailure? IndexFailure => null;

    /// <summary>The decode: complete once the picture, or the reason there is none, is known.</summary>
    public Task IndexingTask => this.decoding;

    /// <summary>The decoded picture, or null while decoding or when it could not be.</summary>
    public Bitmap? Picture
    {
        get => this.picture;
        private set
        {
            if (SetField(ref this.picture, value))
                OnPropertyChanged(nameof(IsDownscaled));
        }
    }

    /// <summary>The image's format and full size, from its header; null before the decode has
    /// read it or when it is not an image this view reads.</summary>
    public ImageHeader? Header
    {
        get => this.header;
        private set => SetField(ref this.header, value);
    }

    /// <summary>Why there is no picture, in a sentence; null while decoding and once decoded.</summary>
    public string? Problem
    {
        get => this.problem;
        private set => SetField(ref this.problem, value);
    }

    /// <summary>Whether the picture was decoded smaller than the image, to stay within
    /// <see cref="MaxDecodedSide"/>.</summary>
    public bool IsDownscaled => Picture is { } shown && Header is { } full && shown.PixelSize.Width < full.Width;

    /// <summary>Shown pixel for pixel and scrolled, rather than fitted to the window.</summary>
    public bool ShowsActualSize
    {
        get => this.showsActualSize;
        set => SetField(ref this.showsActualSize, value);
    }

    /// <summary>
    /// The size the picture is drawn at, in the image's own pixels - one to a device-independent
    /// pixel, which is what Actual size shows - as the view last reported it; null before it has
    /// been laid out. Smaller than <see cref="Header"/>'s when fitted to the window, or when the
    /// picture was decoded scaled down.
    /// </summary>
    public (int Width, int Height)? ShownSize => this.shownSize;

    /// <summary>The drawn width over the image's own, or null before both are known.</summary>
    public double? ShownScale => (ShownSize, Header) is ({ } shown, { } full) ? (double)shown.Width / full.Width : null;

    /// <summary>Whether what is drawn is not the image pixel for pixel.</summary>
    public bool IsScaled => ShownScale is { } scale && Math.Abs(scale - 1) >= 0.005;

    /// <summary>The view laid the picture out at <paramref name="width"/> by
    /// <paramref name="height"/>. Only recorded, for the toolbar to say.</summary>
    public void RecordShownSize(double width, double height)
    {
        (int, int)? size = Picture is null || width <= 0 || height <= 0 ? null : ((int)Math.Round(width), (int)Math.Round(height));
        if (size == this.shownSize)
            return;

        this.shownSize = size;
        OnPropertyChanged(nameof(ShownSize));
        OnPropertyChanged(nameof(ShownScale));
        OnPropertyChanged(nameof(IsScaled));
    }

    public string StatusDetail => (Header, Picture, Problem) switch
    {
        (_, _, { }) => "Image",
        ({ } full, { }, _) => $"Image · {full.FormatName} · {full.Width:N0} × {full.Height:N0} · {ByteLengthText.Format(this.length)}",
        _ => "Image · decoding…",
    };

    /// <summary>
    /// Starts decoding <paramref name="document"/> on the background and returns once it has
    /// started. A streamed document is decoded when it has finished arriving.
    /// </summary>
    public Task LoadAsync(IByteOrigin document)
    {
        this.origin = document;
        this.toolbar = new ImageToolbarViewModel(document, this.actions, this);
        OnPropertyChanged(nameof(Toolbar));
        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(StatusDetail));
        this.decoding = ShowAsync(document.Open());
        return Task.CompletedTask;
    }

    private async Task ShowAsync(IByteSource source)
    {
        var stop = this.stopping.Token;
        Decoded result;
        try
        {
            // No token for Task.Run itself: a decode never started would never release the source.
            var work = Task.Run(() => Decode(source, stop));
            this.decodeWork = work;
            result = await work;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (this.disposed)
        {
            result.Picture?.Dispose();
            return;
        }

        this.length = result.Length;
        Header = result.Header;
        Picture = result.Picture;
        Problem = result.Problem;
        OnPropertyChanged(nameof(StatusDetail));
    }

    private readonly record struct Decoded(long Length, ImageHeader? Header, Bitmap? Picture, string? Problem);

    /// <summary>
    /// Runs on the background: waits for a streamed source to finish arriving, reads the header,
    /// and decodes at the size the header allows. Owns <paramref name="source"/> and releases it,
    /// whatever happens. Problems are returned to show, not thrown.
    /// </summary>
    private static Decoded Decode(IByteSource source, CancellationToken stop)
    {
        try
        {
            if (!source.LengthSettled)
                source.WaitForLength(long.MaxValue, stop);

            long length = source.AvailableLength;
            if (length > MaxDecodedBytes)
                return new Decoded(length, null, null, $"This image is too large to show ({ByteLengthText.Format(length)}). The hex view shows its bytes.");

            var bytes = length == 0 ? [] : source.RequireContiguous(0, (int)length);
            if (!ImageHeader.TryRead(bytes[..(int)Math.Min(bytes.Length, ImageHeader.PrefixLength)], out var header))
                return new Decoded(length, null, null, "This isn't a PNG, JPEG, GIF or WebP image this view can read. The hex view shows its bytes.");

            try
            {
                return new Decoded(length, header, DecodeAtMost(bytes, header), null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new Decoded(length, header, null, $"This {header.FormatName} image couldn't be decoded ({ex.Message}). The hex view shows its bytes.");
            }
        }
        finally
        {
            source.Release();
        }
    }

    private static unsafe Bitmap DecodeAtMost(ReadOnlySpan<byte> bytes, ImageHeader header)
    {
        fixed (byte* start = bytes)
        {
            using var stream = new UnmanagedMemoryStream(start, bytes.Length);
            if (header.Width <= MaxDecodedSide && header.Height <= MaxDecodedSide)
                return new Bitmap(stream);

            return header.Width >= header.Height
                ? Bitmap.DecodeToWidth(stream, MaxDecodedSide, BitmapInterpolationMode.HighQuality)
                : Bitmap.DecodeToHeight(stream, MaxDecodedSide, BitmapInterpolationMode.HighQuality);
        }
    }

    public ISearchNavigator? CreateSearchNavigator() => null;

    public bool CanHandleFileType(FileTypeDetector.FileKind fileType) => fileType == FileTypeDetector.FileKind.Image;

    /// <summary>
    /// Stops a decode still waiting for a streamed document, joins one already decoding - so the
    /// file is no longer mapped once this returns, which Windows needs before it will replace or
    /// delete it - and lets the picture go. A decode is bounded by
    /// <see cref="MaxDecodedSide"/>, so the join is short.
    /// </summary>
    public void Dispose()
    {
        if (this.disposed)
            return;

        this.disposed = true;
        this.stopping.Cancel();
        try
        {
            this.decodeWork.Wait();
        }
        catch (AggregateException)
        {
            // Cancelled while waiting for a streamed document; the source is released either way.
        }

        this.stopping.Dispose();
        Picture?.Dispose();
        this.picture = null;
    }
}
