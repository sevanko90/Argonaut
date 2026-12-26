using System.Text;
using System.Xml.Linq;
using Argonaut.Features.Xml.Formatting;
using Argonaut.Tests.Support;

namespace Argonaut.Tests.Features.Xml.Formatting;

public sealed class XmlFormatterTests
{
    private static readonly XmlFormatter Formatter = new();

    [Theory]
    [InlineData("<?xml version=\"1.0\"?><r><a>1</a><b/><c x='>'><d></d></c></r>",
        "<?xml version=\"1.0\"?>\n<r>\n  <a>1</a>\n  <b/>\n  <c x='>'>\n    <d></d>\n  </c>\n</r>")]
    [InlineData("<r>\n        <a>1</a>\n\t<b />\n   </r>\n", "<r>\n  <a>1</a>\n  <b />\n</r>\n")]
    [InlineData("<r><a>\n      </a><b>  </b></r>", "<r>\n  <a>\n  </a>\n  <b>  </b>\n</r>")]
    [InlineData("<r><a/> <!-- a --><!-- b\n  c --></r>", "<r>\n  <a/> <!-- a -->\n  <!-- b\n  c -->\n</r>")]
    [InlineData("<r><a><![CDATA[ <x> ]]></a></r>", "<r>\n  <a><![CDATA[ <x> ]]></a>\n</r>")]
    public void LaysOutOneElementToALine(string text, string expected) => Assert.Equal(expected, Formatter.Format(text).Text);

    [Fact]
    public void WrappedAttributes_StayWrapped_OneLevelIn() =>
        Assert.Equal("<r a=\"1\"\n  b=\"2  3\" c=\"4\">\n  <x\n    y=\"1\" />\n</r>",
            Formatter.Format("<r a=\"1\"\n        b=\"2  3\"   c=\"4\"\n   ><x\n y=\"1\"\n/></r>").Text);

    [Theory]
    [InlineData("<a>some  <b>bold</b>\n     text</a>")]
    [InlineData("<a xml:space=\"preserve\">  <b/>   <c/></a>")]
    [InlineData("<a>one<b><c/>  <d/></b></a>")]
    public void AnElementWhoseWhitespaceIsText_IsKeptAsWritten(string element) =>
        Assert.Equal($"<r>\n  {element}\n  <z/>\n</r>", Formatter.Format($"<r>{element}<z/></r>").Text);

    [Theory]
    [InlineData("<r><a><b></a><c/></r>", "<r>\n  <a>\n    <b>\n  </a>\n  <c/>\n</r>")]
    [InlineData("<r><a/></x><c/></r>", "<r>\n  <a/>\n  </x>\n  <c/>\n</r>")]
    [InlineData("<r><a><b>text  </a><c/></r>", "<r>\n  <a>\n    <b>text  </a>\n  <c/>\n</r>")]
    [InlineData("<r><a><b/>", "<r>\n  <a>\n    <b/>")]
    public void MismatchedTags_AreLaidOutAndKept(string text, string expected)
    {
        var (formatted, result) = Formatter.Format(text);

        Assert.Equal(expected, formatted);
        Assert.Null(result.Stop);
    }

    [Theory]
    [InlineData("<r><a/><b x=\"1><c/>  <d y=\"2\"/></r>", "<r>\n  <a/><b x=\"1><c/>  <d y=\"2\"/></r>", 2)]
    [InlineData("<r><a/><!-- x  <b/></r>", "<r>\n  <a/><!-- x  <b/></r>", 2)]
    [InlineData("<r><z/><a>1\n< 2</a>  <b/></r>", "<r>\n  <z/><a>1\n< 2</a>  <b/></r>", 3)]
    [InlineData("<r><a/><b>text  <c/></r", "<r>\n  <a/><b>text  <c/></r", 2)]
    [InlineData("<r/>text  <b/>", "<r/>text  <b/>", 1)]
    public void WhatCannotBeFollowed_IsLeftAsWritten(string text, string expected, long line)
    {
        var (formatted, result) = Formatter.Format(text);

        Assert.Equal(expected, formatted);
        Assert.Equal(line, result.Stop!.Line);
    }

    [Fact]
    public void RandomXml_KeepsItsPromises_AndItsText()
    {
        for (int seed = 0; seed < 150; seed++)
        {
            var document = RandomXml.Document(new Random(seed), 12);
            string formatted = Formatter.AssertKeepsItsPromises(document);

            // XDocument drops whitespace-only text between elements, the formatter's to change,
            // but keeps every text that has anything else in it.
            Assert.True(XNode.DeepEquals(XDocument.Parse(Encoding.UTF8.GetString(document)), XDocument.Parse(formatted)), $"seed {seed}");
        }
    }

    [Fact]
    public void RandomDamagedXml_KeepsItsPromises()
    {
        for (int seed = 0; seed < 600; seed++)
        {
            var random = new Random(seed);
            var document = RandomXml.Document(random, 5).ToList();
            for (int i = random.Next(1, 4); i > 0; i--)
                document.RemoveRange(random.Next(document.Count - 12), random.Next(1, 12));

            // Cutting inside a multi-byte character would only test the decoder.
            Formatter.AssertKeepsItsPromises(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString([.. document])));
        }
    }
}
