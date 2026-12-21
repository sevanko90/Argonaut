using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Transforms;

namespace Argonaut.Tests.Engine.Bytes;

public sealed class DecodedFileOriginTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "ArgonautTestFiles", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }

    private static MemoryByteOrigin Escaped(string text) => new(Encoding.UTF8.GetBytes(text), "log.txt");

    [Fact]
    public async Task TheDecodedFile_HoldsTheUnescapedText_HasNoLocator_AndIsDeletedOnDispose()
    {
        var store = new DecodedFileStore(folder);

        var origin = await store.DecodeAsync(Escaped("{\\\"a\\\":1}"), "log.txt (unescaped)", null, CancellationToken.None);

        Assert.Null(origin.Locator);
        Assert.Equal("log.txt (unescaped)", origin.DisplayName);
        var source = origin.Open();
        Assert.Equal("{\"a\":1}", source.GetUtf8String(0, (int)source.AvailableLength));
        source.Release();
        Assert.Equal(1, store.FileCount);

        origin.Dispose();

        Assert.Equal(0, store.FileCount);
    }

    [Fact]
    public async Task AStoppedDecode_LeavesNoFile()
    {
        var store = new DecodedFileStore(folder);
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => store.DecodeAsync(Escaped("abc\\\"def"), "x", null, stopped.Token));

        Assert.Equal(0, store.FileCount);
    }

    [Fact]
    public async Task ADecodeThatFails_LeavesNoFile()
    {
        var store = new DecodedFileStore(folder);

        await Assert.ThrowsAsync<TransformException>(
            () => store.DecodeAsync(Escaped("abc\\q"), "x", null, CancellationToken.None));

        Assert.Equal(0, store.FileCount);
    }

    [Fact]
    public async Task Sweep_ClearsWhatACrashLeft()
    {
        var store = new DecodedFileStore(folder);
        await store.DecodeAsync(Escaped("a\\\"b"), "x", null, CancellationToken.None);
        Assert.Equal(1, store.FileCount);

        store.Sweep();

        Assert.Equal(0, store.FileCount);
    }
}
