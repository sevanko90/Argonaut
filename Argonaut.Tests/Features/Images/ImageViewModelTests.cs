using System.Buffers.Binary;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Images;
using Argonaut.Features.Images;
using Argonaut.Tests.Support;
using Avalonia.Headless.XUnit;

namespace Argonaut.Tests.Features.Images;

/// <summary>
/// The image view's decode: the header read before it, the size it decodes at, the problems it
/// shows instead of a picture, and a streamed image waited for. The headless platform draws with
/// stubs, so these check what the decode decided, not the pixels.
/// </summary>
public sealed class ImageViewModelTests
{
    private static byte[] Png(int width, int height)
    {
        byte[] bytes = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 0, 0, 0, 0, 0, 8, 6, 0, 0, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), (uint)height);
        return bytes;
    }

    [Fact]
    public void ItShowsImages_AndOnlyImages()
    {
        using var vm = new ImageViewModel();
        Assert.True(vm.CanHandleFileType(FileTypeDetector.FileKind.Image));
        Assert.False(vm.CanHandleFileType(FileTypeDetector.FileKind.Hex));
        Assert.False(vm.FollowsContentFont);
        Assert.Null(vm.CreateSearchNavigator());
    }

    [AvaloniaFact]
    public async Task AnImage_IsDecoded_WithItsSizeInTheStatusAndToolbar()
    {
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new MemoryByteOrigin(Png(640, 480), "logo.png"));
        await vm.IndexingTask;

        Assert.Equal(new ImageHeader(ImageFormat.Png, 640, 480), vm.Header);
        Assert.NotNull(vm.Picture);
        Assert.Null(vm.Problem);
        Assert.StartsWith("Image · PNG · 640 × 480 · ", vm.StatusDetail);
        Assert.Equal("PNG image · 640 × 480 px", Assert.IsType<ImageToolbarViewModel>(vm.Toolbar).Description);
    }

    [AvaloniaFact]
    public async Task AnImageLargerThanTheBound_IsDecodedScaledDown()
    {
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new MemoryByteOrigin(Png(8192, 2048), "wide.png"));
        await vm.IndexingTask;

        Assert.Equal(ImageViewModel.MaxDecodedSide, vm.Picture!.PixelSize.Width);
        Assert.True(vm.IsDownscaled);
        Assert.StartsWith("Image · PNG · 8,192 × 2,048 · ", vm.StatusDetail);
    }

    [AvaloniaFact]
    public async Task BytesThatAreNotAnImage_ShowWhyInsteadOfAPicture()
    {
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new MemoryByteOrigin("""{"a":1}"""u8.ToArray(), "data.json"));
        await vm.IndexingTask;

        Assert.Null(vm.Picture);
        Assert.Null(vm.Header);
        Assert.Contains("hex view", vm.Problem);
    }

    [AvaloniaFact]
    public async Task AStreamedImage_IsDecodedOnceItHasArrived()
    {
        var arriving = new GrowingByteSource(Png(32, 16), initiallyAvailable: 8);
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new GrowingByteOrigin(arriving, "logo.png"));
        Assert.False(vm.IndexingTask.IsCompleted);
        Assert.Equal("Image · decoding…", vm.StatusDetail);

        arriving.Seal();
        await vm.IndexingTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new ImageHeader(ImageFormat.Png, 32, 16), vm.Header);
        Assert.NotNull(vm.Picture);
    }

    [AvaloniaFact]
    public async Task ClosingWhileAStreamedImageArrives_StopsTheWait()
    {
        var arriving = new GrowingByteSource(Png(32, 16), initiallyAvailable: 8);
        var vm = new ImageViewModel();
        await vm.LoadAsync(new GrowingByteOrigin(arriving, "logo.png"));

        vm.Dispose();

        Assert.True(arriving.Released);
        await vm.IndexingTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(vm.Picture);
    }

    [AvaloniaFact]
    public async Task ClosingWhileDecoding_ReturnsOnlyOnceTheSourceIsLetGo()
    {
        // What Windows needs: a file still mapped by the decode can be neither saved over nor deleted.
        var whole = new GrowingByteSource(Png(32, 16));
        whole.Seal();
        whole.HoldReads();
        var vm = new ImageViewModel();
        await vm.LoadAsync(new GrowingByteOrigin(whole, "logo.png"));
        _ = Task.Run(async () =>
        {
            await Task.Delay(100);
            whole.LetReadsThrough();
        });

        vm.Dispose();

        Assert.True(whole.Released);
    }

    [AvaloniaFact]
    public async Task APictureDrawnSmallerThanItself_IsBadgedAsScaled()
    {
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new MemoryByteOrigin(Png(1600, 1000), "landscape.png"));
        await vm.IndexingTask;
        var toolbar = Assert.IsType<ImageToolbarViewModel>(vm.Toolbar);

        vm.RecordShownSize(968.6, 605.4);

        Assert.True(toolbar.IsScaled);
        Assert.Equal("shown at 969 × 605 px", toolbar.ShownText);
        Assert.Equal("Scaled to 61%", toolbar.ScaleText);
    }

    [AvaloniaFact]
    public async Task APictureDrawnAtItsOwnSize_IsNotBadged()
    {
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new MemoryByteOrigin(Png(1600, 1000), "landscape.png"));
        await vm.IndexingTask;
        var toolbar = Assert.IsType<ImageToolbarViewModel>(vm.Toolbar);

        vm.RecordShownSize(1600, 1000);

        Assert.False(toolbar.IsScaled);
        Assert.Null(toolbar.ShownText);
        Assert.Null(toolbar.ScaleText);
    }

    [AvaloniaFact]
    public async Task APictureDecodedSmaller_IsScaledEvenAtActualSize()
    {
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new MemoryByteOrigin(Png(8192, 2048), "wide.png"));
        await vm.IndexingTask;
        vm.ShowsActualSize = true;

        vm.RecordShownSize(vm.Picture!.PixelSize.Width, vm.Picture.PixelSize.Height);

        Assert.Equal("Scaled to 50%", Assert.IsType<ImageToolbarViewModel>(vm.Toolbar).ScaleText);
    }

    [Fact]
    public void BeforeItIsLaidOut_TheScaleIsUnknown()
    {
        using var vm = new ImageViewModel();
        Assert.Null(vm.ShownScale);
    }

    [Fact]
    public void TheActualSizeSwitch_IsTheToolbarsToo()
    {
        using var vm = new ImageViewModel();
        vm.LoadAsync(new MemoryByteOrigin(Png(4, 4), "dot.png"));
        var toolbar = Assert.IsType<ImageToolbarViewModel>(vm.Toolbar);

        toolbar.ShowsActualSize = true;

        Assert.True(vm.ShowsActualSize);
    }
}
