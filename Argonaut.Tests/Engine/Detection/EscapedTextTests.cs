using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;

namespace Argonaut.Tests.Engine.Detection;

public class EscapedTextTests
{
    private static bool Looks(string text, bool whole = true) => EscapedText.LooksEscaped(Encoding.UTF8.GetBytes(text), whole);

    private static FileTypeDetector.DetectedContent Content(string text)
        => FileTypeDetector.DetectContent(new MemoryByteOrigin(Encoding.UTF8.GetBytes(text), "t"));

    [Theory]
    [InlineData("{\\\"a\\\":1}")]
    [InlineData("\"{\\\"a\\\":1}\"")]
    [InlineData("  \"{\\\"a\\\":1}\"\r\n")]
    [InlineData("<a b=\\\"1\\\"/>")]
    public void EscapedQuotesWithNoBareOnes_AreEscaped(string text) => Assert.True(Looks(text));

    [Theory]
    [InlineData("{\"a\":\"x\\\"y\"}")]          // real JSON with an escaped quote inside
    [InlineData("plain text")]
    [InlineData("\"just a string\"")]
    [InlineData("a \\\\\" b \\\" c")]            // \\" is a backslash then a bare quote
    [InlineData("{\\\"a\\\":1} and \"bare\"")]
    public void Otherwise_IsNotEscaped(string text) => Assert.False(Looks(text));

    [Fact]
    public void TheEndOfAPrefix_IsNotTheEndOfTheText()
    {
        // A quote at the end of a prefix may be bare in the rest of the text.
        Assert.True(Looks("\"{\\\"a\\\":1}\"", whole: true));
        Assert.False(Looks("\"{\\\"a\\\":1}\"", whole: false));
    }

    [Fact]
    public void EscapedXml_IsDetectedAsXml_NotAsTheXmlItWouldBeIfTakenLiterally()
    {
        var content = Content("<?xml version=\\\"1.0\\\"?><root a=\\\"1\\\"><b>x</b></root>");
        Assert.True(content.IsEscaped);
        Assert.Equal(FileTypeDetector.FileKind.Xml, content.Kind);
    }

    [Fact]
    public void EscapedJson_WrappedInQuotes_IsDetectedAsJson()
    {
        var content = Content("\"{\\\"a\\\":1,\\\"b\\\":[1,2]}\"");
        Assert.True(content.IsEscaped);
        Assert.Equal(FileTypeDetector.FileKind.Json, content.Kind);
    }

    [Fact]
    public void EscapedNdjson_IsDetectedAsNdjson()
    {
        var content = Content("{\\\"a\\\":1}\n{\\\"a\\\":2}\n");
        Assert.True(content.IsEscaped);
        Assert.Equal(FileTypeDetector.FileKind.Ndjson, content.Kind);
    }

    [Fact]
    public void EscapedJsonSpanningMoreThanThePrefix_IsStillDetected()
    {
        // The prefix ends mid-escape and mid-text; neither may fail the detection.
        string text = "{\\\"items\\\":[" + string.Join(",", Enumerable.Range(0, 20000).Select(i => $"{{\\\"n\\\":{i}}}")) + "]}";
        Assert.True(text.Length > EscapedText.PrefixLength);
        var content = Content(text);
        Assert.True(content.IsEscaped);
        Assert.Equal(FileTypeDetector.FileKind.Json, content.Kind);
    }

    [Fact]
    public void RealJsonWithEscapedStrings_IsNotEscaped()
    {
        var content = Content("{\"a\":\"he said \\\"hi\\\"\",\"b\":2}");
        Assert.False(content.IsEscaped);
        Assert.Equal(FileTypeDetector.FileKind.Json, content.Kind);
    }

    [Fact]
    public void AStrayEscapedQuoteInPlainText_IsUnidentifiedAndNotEscaped()
    {
        var content = Content("it said \\\"hello\\\" to me and nothing else");
        Assert.False(content.IsEscaped);
        Assert.Equal(FileTypeDetector.FileKind.Unidentified, content.Kind);
    }

    [Fact]
    public void AnEscapeJsonDoesNotHave_IsNotEscaped()
    {
        var content = Content("C:\\dir\\file \\\"x\\\"");
        Assert.False(content.IsEscaped);
    }
}
