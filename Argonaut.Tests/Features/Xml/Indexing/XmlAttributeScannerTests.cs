using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Features.Xml.Indexing;
using Argonaut.Tests.Support;

namespace Argonaut.Tests.Features.Xml.Indexing;

/// <summary>
/// Stepping through a start tag's attributes: names and values as written, from a mapping or from
/// a source that serves a byte at a time, and never past the tag's own end however damaged it is.
/// </summary>
public sealed class XmlAttributeScannerTests
{
    [Theory]
    [InlineData("<a/>", "")]
    [InlineData("<a>", "")]
    [InlineData("<a  >x='1'", "")]
    [InlineData("<a x=\"1\" y='2'/>", "x=1|y=2")]
    [InlineData("<a\n  x = \"1\"\n\ty='2'\n>", "x=1|y=2")]
    [InlineData("<a x=\"1 > 0\" y='say \"hi\"' z=\"it's\"/>", "x=1 > 0|y=say \"hi\"|z=it's")]
    [InlineData("<a g:x=\"\" xmlns:g=\"urn:g\">", "g:x=|xmlns:g=urn:g")]
    [InlineData("<a url=\"http://x/y/\"/>", "url=http://x/y/")]
    [InlineData("<a ñ=\"日本\"/>", "ñ=日本")]
    // Damaged tags: whatever is there, and always an end.
    [InlineData("<a x>", "x=")]
    [InlineData("<a x=1 y=http://x/z/>", "x=1|y=http://x/z")]
    [InlineData("<a =\"1\" \"2\">", "=1|=2")]
    [InlineData("<a x=\"1", "x=1")]
    [InlineData("<a x=>", "x=")]
    [InlineData("<a / x='1'>", "x=1")]
    public void AttributesAreReadAsWritten(string tag, string expected)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(tag);

        Assert.Equal(expected, Read(new MemoryByteSource(bytes), bytes));
        Assert.Equal(expected, Read(new SplitByteSource(bytes, 1), bytes));
    }

    [Fact]
    public void AnAttributeSpansItsNameToItsClosingQuote()
    {
        byte[] bytes = "<a  x = '12' y='3'>"u8.ToArray();
        var source = new MemoryByteSource(bytes);
        long position = XmlAttributeScanner.ElementNameEnd(source, 0);

        Assert.True(XmlAttributeScanner.TryReadNext(source, ref position, out var x));
        Assert.Equal(new XmlAttribute(4, 5, 9, 11, 12), x);
        Assert.Equal(12, position);
    }

    private static string Read(IByteSource source, byte[] bytes)
    {
        var read = new List<string>();
        long position = XmlAttributeScanner.ElementNameEnd(source, 0);
        while (XmlAttributeScanner.TryReadNext(source, ref position, out var a))
        {
            Assert.True(read.Count < 10, "the scan does not advance");
            read.Add($"{Encoding.UTF8.GetString(bytes[(int)a.Start..(int)a.NameEnd])}={Encoding.UTF8.GetString(bytes[(int)a.ValueStart..(int)a.ValueEnd])}");
        }

        return string.Join('|', read);
    }
}
