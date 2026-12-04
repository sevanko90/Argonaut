using Argonaut.Tests.Support;
using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Indexing.Lines;
using Argonaut.Engine.Progress;

namespace Argonaut.Tests.Engine.Indexing.Lines;

/// <summary>
/// Verifies the NDJSON line indexer against an independent naive byte scan: span
/// offsets/lengths, trailing-newline handling, CRLF, empty lines, lines that straddle or
/// end exactly on the indexer's internal scan-chunk boundaries, and text round-tripping
/// through <see cref="LineReader"/>.
/// </summary>
public class FileOffsetIndexTests
{
    // Must exceed FileOffsetIndex.ScanChunkSize (4MB) so boundary tests actually cross it.
    private const int BeyondScanChunk = 5 * 1024 * 1024;
    private const int ScanChunk = 4 * 1024 * 1024;

    private static void WithIndex(byte[] content, Action<FileOffsetIndex, MMapFile> assert)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, content);
            using var file = new MMapFile(path);
            var index = FileOffsetIndex.StartIndexing(file);
            index.IndexingTask.GetAwaiter().GetResult();
            assert(index, file);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Independent single-pass byte scan producing the expected spans.</summary>
    private static List<FileLineSpan> NaiveScan(byte[] bytes)
    {
        var spans = new List<FileLineSpan>();
        long start = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\n')
            {
                spans.Add(new FileLineSpan(start, (int)(i + 1 - start)));
                start = i + 1;
            }
        }

        if (start < bytes.Length)
            spans.Add(new FileLineSpan(start, (int)(bytes.Length - start)));

        return spans;
    }

    private static void AssertMatchesNaiveScan(byte[] content)
    {
        WithIndex(content, (index, _) =>
        {
            var expected = NaiveScan(content);
            Assert.True(index.AllItemsPublished);
            Assert.Equal(expected.Count, index.LineCount);
            for (int i = 0; i < expected.Count; i++)
                Assert.Equal(expected[i], index.GetLineSpan(i));
        });
    }

    /// <summary>Cancels the scan after the first chunk's progress report fires.</summary>
    private sealed class CancelAfterFirstReport : IProgressReporter
    {
        private readonly CancellationTokenSource cts;
        private bool cancelled;

        public CancelAfterFirstReport(CancellationTokenSource cts) => this.cts = cts;

        public void Report(string message, long? current = null, long? max = null)
        {
            if (cancelled)
                return;
            cancelled = true;
            cts.Cancel();
        }
    }

    [Fact]
    public async Task CancelledMidScan_DoesNotAppendBogusRemainderSpan()
    {
        // A multi-chunk file of short lines. Cancelling after the first 4MB chunk used to make
        // the finally append one span covering the entire un-scanned remainder - which on a
        // multi-GB file overflows the checked (int) length cast (OverflowException on close
        // mid-index). Every real line here is well under 64 bytes, so a remainder span would
        // stand out as enormous.
        var sb = new StringBuilder();
        for (int i = 0; sb.Length < 3 * ScanChunk; i++)
            sb.Append(i).Append('\n');
        byte[] content = Encoding.ASCII.GetBytes(sb.ToString());

        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, content);
            using var file = new MMapFile(path);
            var cts = new CancellationTokenSource();

            var index = FileOffsetIndex.StartIndexing(file, new CancelAfterFirstReport(cts), cts.Token);
            try { await index.IndexingTask; }
            catch (OperationCanceledException) { /* expected clean cancellation */ }

            Assert.Null(index.Failure); // cancellation is never reported as a failure

            // No overflow, and no oversized "remainder" line was recorded.
            for (int i = 0; i < index.LineCount; i++)
                Assert.True(index.GetLineSpan(i).Length < 64,
                    $"line {i} has span length {index.GetLineSpan(i).Length}; a bogus remainder span leaked in");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SimpleLines_MatchExpectedSpans()
    {
        WithIndex("one\ntwo\nthree\n"u8.ToArray(), (index, _) =>
        {
            Assert.Equal(3, index.LineCount);
            Assert.Equal(new FileLineSpan(0, 4), index.GetLineSpan(0));
            Assert.Equal(new FileLineSpan(4, 4), index.GetLineSpan(1));
            Assert.Equal(new FileLineSpan(8, 6), index.GetLineSpan(2));
        });
    }

    [Fact]
    public void NoTrailingNewline_LastLineIsStillIndexed()
    {
        WithIndex("one\ntwo\nthree"u8.ToArray(), (index, _) =>
        {
            Assert.Equal(3, index.LineCount);
            Assert.Equal(new FileLineSpan(8, 5), index.GetLineSpan(2));
        });
    }

    [Fact]
    public void TrailingNewline_ProducesNoPhantomEmptyLine()
    {
        WithIndex("a\nb\n"u8.ToArray(), (index, _) => Assert.Equal(2, index.LineCount));
    }

    [Fact]
    public void EmptyLines_AreIndexedAsNewlineOnlySpans()
    {
        WithIndex("a\n\n\nb\n"u8.ToArray(), (index, _) =>
        {
            Assert.Equal(4, index.LineCount);
            Assert.Equal(new FileLineSpan(2, 1), index.GetLineSpan(1));
            Assert.Equal(new FileLineSpan(3, 1), index.GetLineSpan(2));
        });
    }

    [Fact]
    public void CrLfLineEndings_SpansIncludeBothTerminatorBytes()
    {
        WithIndex("one\r\ntwo\r\n"u8.ToArray(), (index, file) =>
        {
            Assert.Equal(2, index.LineCount);
            Assert.Equal(new FileLineSpan(0, 5), index.GetLineSpan(0));
            Assert.Equal(new FileLineSpan(5, 5), index.GetLineSpan(1));
            Assert.Equal("one", LineReader.ReadLine(file, index.GetLineSpan(0)));
            Assert.Equal("two", LineReader.ReadLine(file, index.GetLineSpan(1)));
        });
    }

    [Fact]
    public void GeneratedFile_SpansAreContiguousAndCoverWholeFile()
    {
        // Deterministic pseudo-random line lengths, some zero (consecutive newlines).
        var rng = new Random(12345);
        var sb = new StringBuilder();
        for (int i = 0; i < 500; i++)
        {
            sb.Append('x', rng.Next(0, 200));
            sb.Append('\n');
        }
        sb.Append("last line without newline");
        byte[] content = Encoding.UTF8.GetBytes(sb.ToString());

        AssertMatchesNaiveScan(content);

        WithIndex(content, (index, _) =>
        {
            long expectedStart = 0;
            for (int i = 0; i < index.LineCount; i++)
            {
                var span = index.GetLineSpan(i);
                Assert.Equal(expectedStart, span.Offset);
                Assert.True(span.Length > 0);
                expectedStart += span.Length;
            }

            Assert.Equal(content.Length, expectedStart);
        });
    }

    [Fact]
    public void LineLongerThanScanChunk_IsIndexedCorrectly()
    {
        byte[] content = new byte[BeyondScanChunk + 6];
        Array.Fill(content, (byte)'x');
        content[BeyondScanChunk] = (byte)'\n';
        content[^1] = (byte)'\n'; // second line: "xxxxx\n"

        AssertMatchesNaiveScan(content);
    }

    [Fact]
    public void NewlinesAtScanChunkBoundary_SplitCorrectly()
    {
        // Newlines at the last byte of the first scan chunk and the first byte of the
        // second, so line accounting must carry state across the chunk seam.
        byte[] content = new byte[ScanChunk + 32];
        Array.Fill(content, (byte)'x');
        content[ScanChunk - 1] = (byte)'\n';
        content[ScanChunk] = (byte)'\n';
        content[^1] = (byte)'\n';

        AssertMatchesNaiveScan(content);
    }

    [Fact]
    public void EmptyFile_CompletesWithZeroLines()
    {
        WithIndex(Array.Empty<byte>(), (index, _) =>
        {
            Assert.True(index.AllItemsPublished);
            Assert.Equal(0, index.LineCount);
        });
    }

    [Fact]
    public void WaitForLineCountAsync_CompletesForReachableAndUnreachableTargets()
    {
        WithIndex("a\nb\nc\n"u8.ToArray(), (index, _) =>
        {
            // Reachable target.
            Assert.True(index.WaitForLineCountAsync(2).Wait(TimeSpan.FromSeconds(5)));
            // Target beyond the file's line count must still complete once indexing finishes.
            Assert.True(index.WaitForLineCountAsync(1000).Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(3, index.LineCount);
        });
    }

    [Fact]
    public void MultibyteUtf8Lines_RoundTripThroughLineReader()
    {
        string[] lines = ["héllo wörld", "日本語のテキスト", "emoji: 🚀🎉", "plain ascii"];
        byte[] content = Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n");

        WithIndex(content, (index, file) =>
        {
            Assert.Equal(lines.Length, index.LineCount);
            for (int i = 0; i < lines.Length; i++)
                Assert.Equal(lines[i], LineReader.ReadLine(file, index.GetLineSpan(i)));
        });
    }

    // ---- the sparse anchors ---------------------------------------------------------------

    /// <summary>Lines of every length from empty to several anchor spacings, in a random mix, so
    /// anchors land by bytes and by line count alike.</summary>
    private static byte[] MixedLines(int seed, int lines)
    {
        var random = new Random(seed);
        var text = new StringBuilder();
        for (int i = 0; i < lines; i++)
        {
            int length = random.Next(10) switch
            {
                0 => 0,
                < 7 => random.Next(1, 120),
                < 9 => random.Next(120, 4000),
                _ => random.Next(FileOffsetIndex.AnchorBytes / 2, FileOffsetIndex.AnchorBytes * 3),
            };
            text.Append('x', length).Append(random.Next(4) == 0 ? "\r\n" : "\n");
        }

        return Encoding.ASCII.GetBytes(text.ToString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void RandomAccess_MatchesTheNaiveScan(int seed)
    {
        byte[] content = MixedLines(seed, 6000);
        WithIndex(content, (index, _) =>
        {
            var expected = NaiveScan(content);
            Assert.Equal(expected.Count, index.LineCount);
            var random = new Random(seed);
            for (int n = 0; n < 3000; n++)
            {
                int line = random.Next(expected.Count);
                Assert.Equal(expected[line], index.GetLineSpan(line));
            }
        });
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void LineAt_MatchesTheNaiveScan(int seed)
    {
        byte[] content = MixedLines(seed, 3000);
        WithIndex(content, (index, _) =>
        {
            var expected = NaiveScan(content);
            var random = new Random(seed);
            for (int n = 0; n < 3000; n++)
            {
                int line = random.Next(expected.Count);
                var span = expected[line];
                Assert.Equal(line, index.LineAt(span.Offset));
                Assert.Equal(line, index.LineAt(span.Offset + span.Length - 1));
            }

            Assert.Null(index.LineAt(content.Length));
            Assert.Null(index.LineAt(-1));
        });
    }

    /// <summary>The point of it: records per anchor, not per line.</summary>
    [Fact]
    public void ShortLines_AreAnchoredEveryFewHundredNotEveryOne()
    {
        var text = new StringBuilder();
        for (int i = 0; i < 200_000; i++)
            text.Append("{\"id\":").Append(i).Append("}\n");
        byte[] content = Encoding.ASCII.GetBytes(text.ToString());

        WithIndex(content, (index, _) =>
        {
            Assert.Equal(200_000, index.LineCount);
            int anchors = (int)(content.Length / FileOffsetIndex.AnchorBytes) + (200_000 / FileOffsetIndex.AnchorLines) + 1;
            Assert.Equal(200_000, index.ItemCount); // ItemCount is the published line count
            Assert.InRange(AnchorCount(index), 1, anchors);
        });
    }

    private static int AnchorCount(FileOffsetIndex index) => index.DetachAnchors()!.Log.Count;

    [Fact]
    public void Reopen_OverTheSameBytes_IsCompleteAndAnswersTheSame()
    {
        byte[] content = MixedLines(6, 2000);
        WithIndex(content, (index, file) =>
        {
            var reopened = FileOffsetIndex.Reopen(file, index.DetachAnchors()!);

            Assert.True(reopened.AllItemsPublished);
            Assert.True(reopened.IndexingTask.IsCompletedSuccessfully);
            Assert.Equal(index.LineCount, reopened.LineCount);
            for (int line = 0; line < index.LineCount; line += 7)
                Assert.Equal(index.GetLineSpan(line), reopened.GetLineSpan(line));
        });
    }

    [Fact]
    public void Reopen_OverBytesOfAnotherLength_Throws()
    {
        byte[] content = MixedLines(7, 100);
        WithIndex(content, (index, _) =>
        {
            var anchors = index.DetachAnchors()!;
            Assert.Throws<ArgumentException>(() => FileOffsetIndex.Reopen(new MemoryByteSource(content[..^1]), anchors));
        });
    }

    [Fact]
    public async Task TheScan_HintsTheBytesAheadOfIt()
    {
        var source = new PrefetchRecordingSource(System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"a\":1}\n", 1000))));
        var index = FileOffsetIndex.StartIndexing(source, cancellationToken: TestContext.Current.CancellationToken);
        await index.IndexingTask;

        Assert.Equal(0, source.Hints[0].Offset);
    }
}
