using System.Buffers.Binary;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Images;
using Argonaut.Features.Images;
using Argonaut.Tests.Support;
using Avalonia.Headless;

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

    /// <summary>Runs <paramref name="test"/> on the headless UI thread to its end. Through the
    /// overload taking a <c>Task&lt;T&gt;</c>, the one that waits for the whole body: given a plain
    /// <c>Task</c>, <c>Dispatch</c> binds to its <c>Func&lt;TResult&gt;</c> overload and completes
    /// at the body's first await, so an assertion after it never fails the test.</summary>
    private static Task Headless(Func<Task> test)
        => HeadlessUnitTestSession.GetOrStartForAssembly(typeof(ImageViewModelTests).Assembly).Dispatch(async () =>
        {
            await test();
            return true;
        }, CancellationToken.None);

    [Fact]
    public void ItShowsImages_AndOnlyImages()
    {
        using var vm = new ImageViewModel();
        Assert.True(vm.CanHandleFileType(FileTypeDetector.FileKind.Image));
        Assert.False(vm.CanHandleFileType(FileTypeDetector.FileKind.Hex));
        Assert.False(vm.FollowsContentFont);
        Assert.Null(vm.CreateSearchNavigator());
    }

    [Fact]
    public Task AnImage_IsDecoded_WithItsSizeInTheStatusAndToolbar() => Headless(async () =>
    {
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new MemoryByteOrigin(Png(640, 480), "logo.png"));
        await vm.IndexingTask;

        Assert.Equal(new ImageHeader(ImageFormat.Png, 640, 480), vm.Header);
        Assert.NotNull(vm.Picture);
        Assert.Null(vm.Problem);
        Assert.StartsWith("Image · PNG · 640 × 480 · ", vm.StatusDetail);
        Assert.Equal("PNG image · 640 × 480 px", Assert.IsType<ImageToolbarViewModel>(vm.Toolbar).Description);
    });

    [Fact]
    public Task AnImageLargerThanTheBound_IsDecodedScaledDown() => Headless(async () =>
    {
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new MemoryByteOrigin(Png(8192, 2048), "wide.png"));
        await vm.IndexingTask;

        Assert.Equal(ImageViewModel.MaxDecodedSide, vm.Picture!.PixelSize.Width);
        Assert.True(vm.IsDownscaled);
        Assert.StartsWith("Image · PNG · 8,192 × 2,048 · ", vm.StatusDetail);
    });

    [Fact]
    public Task BytesThatAreNotAnImage_ShowWhyInsteadOfAPicture() => Headless(async () =>
    {
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new MemoryByteOrigin("""{"a":1}"""u8.ToArray(), "data.json"));
        await vm.IndexingTask;

        Assert.Null(vm.Picture);
        Assert.Null(vm.Header);
        Assert.Contains("hex view", vm.Problem);
    });

    [Fact]
    public Task AStreamedImage_IsDecodedOnceItHasArrived() => Headless(async () =>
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
    });

    [Fact]
    public Task ClosingWhileAStreamedImageArrives_StopsTheWait() => Headless(async () =>
    {
        var arriving = new GrowingByteSource(Png(32, 16), initiallyAvailable: 8);
        var vm = new ImageViewModel();
        await vm.LoadAsync(new GrowingByteOrigin(arriving, "logo.png"));

        vm.Dispose();

        Assert.True(arriving.Released);
        await vm.IndexingTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(vm.Picture);
    });

    [Fact]
    public Task ClosingWhileDecoding_ReturnsOnlyOnceTheSourceIsLetGo() => Headless(async () =>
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
    });

    [Fact]
    public Task APictureDrawnSmallerThanItself_IsBadgedAsScaled() => Headless(async () =>
    {
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new MemoryByteOrigin(Png(1600, 1000), "landscape.png"));
        await vm.IndexingTask;
        var toolbar = Assert.IsType<ImageToolbarViewModel>(vm.Toolbar);

        vm.RecordShownSize(968.6, 605.4);

        Assert.True(toolbar.IsScaled);
        Assert.Equal("shown at 969 × 605 px", toolbar.ShownText);
        Assert.Equal("Scaled to 61%", toolbar.ScaleText);
    });

    [Fact]
    public Task APictureDrawnAtItsOwnSize_IsNotBadged() => Headless(async () =>
    {
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new MemoryByteOrigin(Png(1600, 1000), "landscape.png"));
        await vm.IndexingTask;
        var toolbar = Assert.IsType<ImageToolbarViewModel>(vm.Toolbar);

        vm.RecordShownSize(1600, 1000);

        Assert.False(toolbar.IsScaled);
        Assert.Null(toolbar.ShownText);
        Assert.Null(toolbar.ScaleText);
    });

    [Fact]
    public Task APictureDecodedSmaller_IsScaledEvenAtActualSize() => Headless(async () =>
    {
        using var vm = new ImageViewModel();
        await vm.LoadAsync(new MemoryByteOrigin(Png(8192, 2048), "wide.png"));
        await vm.IndexingTask;
        vm.ShowsActualSize = true;

        vm.RecordShownSize(vm.Picture!.PixelSize.Width, vm.Picture.PixelSize.Height);

        Assert.Equal("Scaled to 50%", Assert.IsType<ImageToolbarViewModel>(vm.Toolbar).ScaleText);
    });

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
