using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Collections;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Transforms.Formatting;

namespace Argonaut.Tests.Support;

/// <summary>Runs a formatter over text and checks what every formatter promises.</summary>
internal static class FormatterHarness
{
    public static (string Text, FormatResult Result) Format(this IDocumentFormatter formatter, IByteSource document,
        LineEndingStyle lineEnding = LineEndingStyle.Lf, long trackedOffset = 0)
    {
        var output = new ChunkedByteWriter();
        var result = formatter.Format(document, lineEnding, trackedOffset, output, CancellationToken.None);
        var bytes = output.Chunks.SelectMany(chunk => chunk.Span.ToArray()).ToArray();
        return (Encoding.UTF8.GetString(bytes), result);
    }

    public static (string Text, FormatResult Result) Format(this IDocumentFormatter formatter, string text,
        LineEndingStyle lineEnding = LineEndingStyle.Lf, long trackedOffset = 0) =>
        formatter.Format(new MemoryByteSource(Encoding.UTF8.GetBytes(text)), lineEnding, trackedOffset);

    /// <summary>Formatting changes only whitespace, changes nothing the second time, and does not
    /// depend on how the source serves its bytes.</summary>
    /// <param name="settles">False for text broken enough that where a string ends is a guess made
    /// from the layout, which formatting changes.</param>
    public static string AssertKeepsItsPromises(this IDocumentFormatter formatter, byte[] document, bool settles = true)
    {
        string text = Encoding.UTF8.GetString(document);
        var (formatted, result) = formatter.Format(new MemoryByteSource(document));

        Assert.Equal(WithoutWhitespace(text), WithoutWhitespace(formatted));

        var (again, resultAgain) = settles ? formatter.Format(formatted) : (formatted, result);
        Assert.True(formatted == again, $"Formatting twice differs.\nInput:\n{text}\nOnce:\n{formatted}\nTwice:\n{again}");
        Assert.Equal(result.Stop, resultAgain.Stop);

        foreach (int pieceSize in new[] { 1, 7 })
            Assert.Equal(formatted, formatter.Format(new SplitByteSource(document, pieceSize)).Text);

        return formatted;
    }

    private static string WithoutWhitespace(string text) => string.Concat(text.Where(c => c is not (' ' or '\t' or '\r' or '\n')));
}
