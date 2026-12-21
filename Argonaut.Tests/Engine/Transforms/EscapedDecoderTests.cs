using System.Text;
using System.Text.Json;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Transforms;

namespace Argonaut.Tests.Engine.Transforms;

public class EscapedDecoderTests
{
    private const int Chunk = 48 * 1024;

    private static string Decode(string escaped, bool prefix = false)
    {
        using var output = new MemoryStream();
        EscapedDecoder.Decode(new MemoryByteSource(Encoding.UTF8.GetBytes(escaped)), output, null, CancellationToken.None, prefix);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    private static string Reference(string escaped) => JsonSerializer.Deserialize<string>("\"" + escaped + "\"")!;

    [Fact]
    public void WrappingQuotes_AreRemovedButInnerEscapedOnesKept()
    {
        Assert.Equal("{\"a\":1}", Decode("\"{\\\"a\\\":1}\""));
        Assert.Equal("{\"a\":1}", Decode("{\\\"a\\\":1}"));
        Assert.Equal("{\"a\":1}", Decode("\"{\\\"a\\\":1}\"\r\n"));
    }

    [Fact]
    public void ADoubleEscape_BecomesASingleOne()
    {
        // The text \" \\ \u0041 inside a JSON string, escaped again.
        Assert.Equal("\\\" \\\\ \\u0041", Decode("\\\\\\\" \\\\\\\\ \\\\u0041"));
    }

    [Theory]
    [MemberData(nameof(EscapesToSplit))]
    public void AnEscapeAcrossAChunkBoundary_DecodesAsIfWhole(string escape)
    {
        // Slide the escape across the boundary so every split of it is met.
        for (int before = Chunk - escape.Length - 1; before <= Chunk + 1; before++)
        {
            string text = new string('a', before) + escape + "tail";
            Assert.Equal(Reference(text), Decode(text));
        }
    }

    public static TheoryData<string> EscapesToSplit() => new()
    {
        "\\n", "\\\"", "\\\\", "\\u00e9", "\\u20AC", "\\ud83d\\ude00",
    };

    [Fact]
    public void AnUnknownEscape_ReportsItsByteOffset()
    {
        string text = new string('a', Chunk + 10) + "\\q";
        var ex = Assert.Throws<TransformException>(() => Decode(text));
        Assert.Contains($"Byte {Chunk + 10:N0}", ex.Message);
        Assert.Contains("\\q", ex.Message);
    }

    [Fact]
    public void ABadUnicodeEscape_ReportsItsByteOffset()
    {
        var ex = Assert.Throws<TransformException>(() => Decode("abc\\u12G4"));
        Assert.Contains("Byte 3", ex.Message);
    }

    [Fact]
    public void AnEscapeCutAtTheEndOfAPrefix_IsDroppedNotRefused()
    {
        Assert.Equal("ab", Decode("ab\\u00", prefix: true));
        Assert.Equal("ab", Decode("ab\\", prefix: true));
        Assert.Throws<TransformException>(() => Decode("ab\\u00"));
    }

    [Fact]
    public void ALongMixedText_MatchesTheWholeTextDecode()
    {
        var text = new StringBuilder();
        var random = new Random(7);
        string[] pieces = ["abc ", "\\\"", "\\\\", "\\n", "\\u00e9", "\\ud83d\\ude00", "<tag a=\\\"b\\\">", "C:\\\\dir\\\\"];
        while (text.Length < Chunk * 5)
            text.Append(pieces[random.Next(pieces.Length)]);

        Assert.Equal(Reference(text.ToString()), Decode(text.ToString()));
    }

    [Fact]
    public void Progress_IsReportedAndStoppingStopsTheDecode()
    {
        byte[] bytes = Encoding.UTF8.GetBytes(new string('a', Chunk * 3));
        var reports = new List<long?>();
        EscapedDecoder.Decode(new MemoryByteSource(bytes), Stream.Null, new Recording(reports), CancellationToken.None);
        Assert.Equal(bytes.Length, reports[^1]);

        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            EscapedDecoder.Decode(new MemoryByteSource(bytes), Stream.Null, null, stopped.Token));
    }

    private sealed class Recording(List<long?> reports) : Argonaut.Engine.Progress.IProgressReporter
    {
        public void Report(string message, long? current = null, long? max = null) => reports.Add(current);
    }
}
