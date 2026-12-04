using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Indexing.Lines;
using Argonaut.Features.Json.Indexing;
using Argonaut.Features.Raw.Rows;
using Argonaut.Tests.Support;

namespace Argonaut.Tests.Engine.Indexing;

/// <summary>
/// The three background indexers against a source whose bytes are still arriving. Each one used
/// to read <c>Length</c> once at entry and loop to it, which over a <see cref="GrowingByteSource"/>
/// stops at whatever had arrived when the scan started and then reports a *complete* index over a
/// partial document - the failure this whole pair of members exists to prevent. So every test
/// here asserts two things: the scan does not finish early while bytes are outstanding, and once
/// sealed it produces exactly what it produces over a fully-present source.
/// </summary>
public class GrowingSourceIndexingTests
{
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(250);

    /// <summary>Reveals the payload a slice at a time on a worker, then seals.</summary>
    private static Task DripAsync(GrowingByteSource source, int sliceLength, int slices)
        => Task.Run(async () =>
        {
            for (int i = 0; i < slices; i++)
            {
                await Task.Delay(10);
                source.Reveal(sliceLength);
            }

            await Task.Delay(10);
            source.Seal();
        });

    // ---- NDJSON line index -------------------------------------------------------------

    [Fact]
    public async Task FileOffsetIndex_IndexesEveryLineThatArrivesAfterTheScanStarted()
    {
        byte[] payload = Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Range(0, 40).Select(i => $"{{\"n\":{i}}}")) + "\n");
        var source = new GrowingByteSource(payload, initiallyAvailable: 12);

        var index = FileOffsetIndex.StartIndexing(source, cancellationToken: TestContext.Current.CancellationToken);
        await DripAsync(source, payload.Length / 8, 8);
        await index.IndexingTask;

        Assert.Equal(40, index.LineCount);
        Assert.True(source.Waits > 0, "the scan never actually waited for more bytes");

        // Same spans a fully-present source produces.
        var settled = FileOffsetIndex.StartIndexing(new MemoryByteSource(payload), cancellationToken: TestContext.Current.CancellationToken);
        await settled.IndexingTask;
        Assert.Equal(settled.LineCount, index.LineCount);
        for (int i = 0; i < settled.LineCount; i++)
            Assert.Equal(settled.GetLineSpan(i), index.GetLineSpan(i));
    }

    [Fact]
    public async Task FileOffsetIndex_DoesNotFinishWhileBytesAreStillOutstanding()
    {
        byte[] payload = Encoding.UTF8.GetBytes("one\ntwo\nthree\n");
        var source = new GrowingByteSource(payload, initiallyAvailable: 4);

        var index = FileOffsetIndex.StartIndexing(source, cancellationToken: TestContext.Current.CancellationToken);
        await Task.Delay(Settle, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(index.IndexingTask.IsCompleted);
        Assert.False(index.AllItemsPublished);

        source.Seal();
        await index.IndexingTask;
        Assert.Equal(3, index.LineCount);
    }

    [Fact]
    public async Task FileOffsetIndex_RecordsTheTrailingNewlinelessLineOnlyOnceSettled()
    {
        // "b" has no newline: while more bytes could still arrive it is not a line yet, it is a
        // line whose newline has not turned up.
        byte[] payload = Encoding.UTF8.GetBytes("a\nb");
        var source = new GrowingByteSource(payload, initiallyAvailable: payload.Length);

        var index = FileOffsetIndex.StartIndexing(source, cancellationToken: TestContext.Current.CancellationToken);
        await Task.Delay(Settle, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, index.LineCount);

        source.Seal();
        await index.IndexingTask;

        Assert.Equal(2, index.LineCount);
        Assert.Equal(new FileLineSpan(2, 1), index.GetLineSpan(1));
    }

    // ---- JSON sparse index -------------------------------------------------------------

    [Fact]
    public async Task JsonSparseIndex_IndexesEverythingThatArrivesAfterTheScanStarted()
    {
        byte[] payload = Encoding.UTF8.GetBytes(
            "{\"items\":[" + string.Join(',', Enumerable.Range(0, 60).Select(i => $"{{\"id\":{i},\"name\":\"row {i}\"}}")) + "]}");
        var source = new GrowingByteSource(payload, initiallyAvailable: 5);

        var index = JsonSparseIndex.StartIndexing(source, promotionBytes: 16, checkpointBytes: 8, cancellationToken: TestContext.Current.CancellationToken);
        await DripAsync(source, payload.Length / 10, 10);
        await index.IndexingTask;

        var settled = JsonSparseIndex.StartIndexing(new MemoryByteSource(payload), promotionBytes: 16, checkpointBytes: 8, cancellationToken: TestContext.Current.CancellationToken);
        await settled.IndexingTask;

        Assert.Null(index.Failure);
        Assert.True(source.Waits > 0, "the scan never actually waited for more bytes");
        Assert.True(settled.Structure.ContainerCount > 2);
        Assert.Equal(settled.Structure.ContainerCount, index.Structure.ContainerCount);
        for (int i = 0; i < settled.Structure.ContainerCount; i++)
            Assert.Equal(settled.Structure.GetContainer(i), index.Structure.GetContainer(i));
        Assert.Equal(settled.Structure.CheckpointCount, index.Structure.CheckpointCount);
        for (int i = 0; i < settled.Structure.CheckpointCount; i++)
            Assert.Equal(settled.Structure.GetCheckpoint(i), index.Structure.GetCheckpoint(i));
    }

    [Fact]
    public async Task JsonSparseIndex_WaitsWhenAWindowEndsPartwayThroughAToken()
    {
        // Cut inside the number 123456789 so the reader consumes nothing from the first window
        // and has to wait for the rest rather than treating it as a token too large to parse.
        byte[] payload = Encoding.UTF8.GetBytes("{\"value\":123456789}");
        var source = new GrowingByteSource(payload, initiallyAvailable: 13);

        var index = JsonSparseIndex.StartIndexing(source, cancellationToken: TestContext.Current.CancellationToken);
        await Task.Delay(Settle, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(index.IndexingTask.IsCompleted);

        source.Seal();
        await index.IndexingTask;

        // Not a token too large to parse, nor a truncated document: it waited for the rest.
        Assert.Null(index.Failure);
    }

    [Fact]
    public async Task JsonSparseIndex_ATruncatedDownloadFailsRatherThanReportingAPartialIndex()
    {
        byte[] payload = Encoding.UTF8.GetBytes("{\"a\":1,\"b\":2}");
        var source = new GrowingByteSource(payload, initiallyAvailable: 6);

        // Sealed before the scan starts, so this is deterministically "the download ended at
        // byte 6" rather than a race between the seal and the first window.
        source.SealWhereItIs();

        var index = JsonSparseIndex.StartIndexing(source, cancellationToken: TestContext.Current.CancellationToken);
        try
        {
            await index.IndexingTask;
        }
        catch (Exception)
        {
            // Malformed input faults the task - from whichever pass stops first - and records the
            // failure; see JsonFailureLocationTests.
        }

        Assert.NotNull(index.Failure);
    }

    // ---- Raw row index -----------------------------------------------------------------

    [Fact]
    public async Task RawSegmentIndex_ProducesTheSameRowsAsAFullyPresentSource()
    {
        byte[] payload = Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Range(0, 50).Select(i => new string('x', 10 + (i % 37)))) + "\n");
        var source = new GrowingByteSource(payload, initiallyAvailable: 3);

        var index = RawSegmentIndex.StartIndexing(source, wrapWidth: 16, cancellationToken: TestContext.Current.CancellationToken);
        await DripAsync(source, payload.Length / 12, 12);
        await index.IndexingTask;

        var settled = RawSegmentIndex.StartIndexing(new MemoryByteSource(payload), wrapWidth: 16, cancellationToken: TestContext.Current.CancellationToken);
        await settled.IndexingTask;

        Assert.True(source.Waits > 0, "the scan never actually waited for more bytes");
        Assert.Equal(settled.RowCount, index.RowCount);
        for (int i = 0; i < settled.RowCount; i++)
            Assert.Equal(settled.GetRowInfo(i), index.GetRowInfo(i));
    }

    [Fact]
    public async Task RawSegmentIndex_DoesNotPublishARowThatOnlyLooksFinishedBecauseTheRestIsMissing()
    {
        // Wrap width 16 and a 20-character first line: at 12 bytes available the row looks like
        // a complete 12-byte one, and publishing it would freeze the wrong boundary into an
        // append-only index.
        byte[] payload = Encoding.UTF8.GetBytes(new string('x', 20) + "\n" + new string('y', 5) + "\n");
        var source = new GrowingByteSource(payload, initiallyAvailable: 12);

        var index = RawSegmentIndex.StartIndexing(source, wrapWidth: 16, cancellationToken: TestContext.Current.CancellationToken);
        await Task.Delay(Settle, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0, index.RowCount);

        source.Seal();
        await index.IndexingTask;

        var settled = RawSegmentIndex.StartIndexing(new MemoryByteSource(payload), wrapWidth: 16, cancellationToken: TestContext.Current.CancellationToken);
        await settled.IndexingTask;

        Assert.Equal(settled.RowCount, index.RowCount);
        for (int i = 0; i < settled.RowCount; i++)
            Assert.Equal(settled.GetRowInfo(i), index.GetRowInfo(i));
    }

    // ---- teardown ----------------------------------------------------------------------

    [Fact]
    public async Task AScanWaitingForMoreBytesStillStopsWhenCancelled()
    {
        byte[] payload = Encoding.UTF8.GetBytes("one\ntwo\nthree\n");
        var source = new GrowingByteSource(payload, initiallyAvailable: 4);
        using var stopping = new CancellationTokenSource();

        var index = FileOffsetIndex.StartIndexing(source, cancellationToken: stopping.Token);
        await Task.Delay(Settle, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(index.IndexingTask.IsCompleted);

        stopping.Cancel();

        // The join is what IndexedSourceSession.Dispose does before releasing the source, so a
        // scan parked in WaitForLength must come back promptly or closing a streamed document
        // would hang the UI thread.
        var stopped = await Task.WhenAny(index.IndexingTask, Task.Delay(TimeSpan.FromSeconds(5), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Same(index.IndexingTask, stopped);
    }

    // ---- Settling between a scan's two reads -------------------------------------------
    //
    // A scan must read LengthSettled before AvailableLength. The other way round, a source that
    // receives its last bytes and settles between the two reads hands the scan an old length with
    // a settled flag, and the scan takes the old length for the end of the document. The window is
    // a few instructions wide, so it surfaced only as a Windows CI failure; these make it certain.

    /// <summary>Lets the scan block at the end of what has arrived, then settles the source behind
    /// its next read of the length.</summary>
    private static void SettleWhileTheScanReadsTheLength(GrowingByteSource source)
    {
        Assert.True(SpinWait.SpinUntil(() => source.Waits > 0, TimeSpan.FromSeconds(10)), "the scan never reached the end of what had arrived");
        source.SettleBehindTheNextLengthRead();
    }

    [Fact]
    public async Task FileOffsetIndex_ASourceSettlingBetweenItsReads_IsIndexedToTheEnd()
    {
        byte[] payload = Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Range(0, 40).Select(i => $"line {i}")) + "\n");
        var source = new GrowingByteSource(payload, initiallyAvailable: payload.Length / 2);

        var index = FileOffsetIndex.StartIndexing(source, cancellationToken: TestContext.Current.CancellationToken);
        SettleWhileTheScanReadsTheLength(source);
        await index.IndexingTask;

        Assert.Equal(40, index.LineCount);
    }

    [Fact]
    public async Task RawSegmentIndex_ASourceSettlingBetweenItsReads_IsIndexedToTheEnd()
    {
        byte[] payload = Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Range(0, 400).Select(i => $"line {i}")) + "\n");
        var source = new GrowingByteSource(payload, initiallyAvailable: payload.Length / 2);

        var index = RawSegmentIndex.StartIndexing(source, 80, cancellationToken: TestContext.Current.CancellationToken);
        SettleWhileTheScanReadsTheLength(source);
        await index.IndexingTask;

        var whole = RawSegmentIndex.StartIndexing(new MemoryByteSource(payload), 80, cancellationToken: TestContext.Current.CancellationToken);
        await whole.IndexingTask;
        Assert.Equal(whole.RowCount, index.RowCount);
    }

    [Fact]
    public async Task JsonSparseIndex_ASourceSettlingBetweenItsReads_IsIndexedAndValidatedToTheEnd()
    {
        byte[] payload = Encoding.UTF8.GetBytes("[" + string.Join(",\n", Enumerable.Range(0, 4000).Select(i => $"{{\"id\":{i * 1001}}}")) + "]");
        var source = new GrowingByteSource(payload, initiallyAvailable: payload.Length / 2);

        var index = JsonSparseIndex.StartIndexing(source, promotionBytes: 256, checkpointBytes: 64, cancellationToken: TestContext.Current.CancellationToken);
        SettleWhileTheScanReadsTheLength(source);
        await index.IndexingTask;

        var whole = JsonSparseIndex.StartIndexing(new MemoryByteSource(payload), promotionBytes: 256, checkpointBytes: 64, cancellationToken: TestContext.Current.CancellationToken);
        await whole.IndexingTask;
        Assert.Null(index.Failure);
        Assert.True(index.Structure.IsComplete);
        Assert.Equal(whole.Structure.CheckpointCount, index.Structure.CheckpointCount);
    }

    [Fact]
    public void JsonDocumentValidator_ASourceSettlingBetweenItsReads_DoesNotParseTheOldLengthAsTheEnd()
    {
        // Cut mid-number, so a window ending at the old length parsed as the final block is invalid.
        byte[] payload = Encoding.UTF8.GetBytes("[" + string.Join(",", Enumerable.Range(0, 2000).Select(i => (i * 1001).ToString())) + "]");
        int cut = Array.IndexOf(payload, (byte)',', payload.Length / 2) - 2;
        var source = new GrowingByteSource(payload, initiallyAvailable: cut);

        source.SettleBehindTheNextLengthRead();

        Assert.Null(JsonDocumentValidator.FindFailure(source, CancellationToken.None));
    }
}
