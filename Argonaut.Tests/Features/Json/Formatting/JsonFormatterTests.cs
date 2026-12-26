using System.Text;
using System.Text.Json;
using Argonaut.Engine.Detection;
using Argonaut.Features.Json.Formatting;
using Argonaut.Tests.Support;

namespace Argonaut.Tests.Features.Json.Formatting;

public sealed class JsonFormatterTests
{
    private static readonly JsonFormatter Formatter = new();

    [Theory]
    [InlineData("""{"a":1,"b":[true,null],"c":{},"d":[ ]}""", "{\n  \"a\": 1,\n  \"b\": [\n    true,\n    null\n  ],\n  \"c\": {},\n  \"d\": []\n}")]
    [InlineData("{\n        \"a\" :   1,\n\t\"b\":2\n    }\n", "{\n  \"a\": 1,\n  \"b\": 2\n}\n")]
    [InlineData("""{"a":"x, {y}: [\"z\"]"}""", "{\n  \"a\": \"x, {y}: [\\\"z\\\"]\"\n}")]
    [InlineData("{\"a\":1,\n\n\n\n\"b\":2}\n\n\n", "{\n  \"a\": 1,\n\n  \"b\": 2\n}\n")]
    [InlineData("  \n ", "  \n ")]
    [InlineData("", "")]
    public void LaysOutOneMemberToALine(string text, string expected) => Assert.Equal(expected, Formatter.Format(text).Text);

    [Theory]
    [InlineData("{\"a\":1, // one\n\"b\":2}", "{\n  \"a\": 1, // one\n  \"b\": 2\n}")]
    [InlineData("{ // first\n\"a\":1\n// last\n}", "{ // first\n  \"a\": 1\n  // last\n}")]
    [InlineData("[1/* , ] */,2]", "[\n  1 /* , ] */,\n  2\n]")]
    [InlineData("[/* none */]", "[ /* none */\n]")]
    public void CommentsStayBesideWhatTheyWereWrittenBeside(string text, string expected) => Assert.Equal(expected, Formatter.Format(text).Text);

    [Theory]
    [InlineData("""{"a":1 "b":2}""", "{\n  \"a\": 1\n  \"b\": 2\n}")]
    [InlineData("""{"a":1}}],[2]""", "{\n  \"a\": 1\n}\n}\n],\n[\n  2\n]")]
    [InlineData("""{"a":tru e,,}""", "{\n  \"a\": tru e,,\n}")]
    [InlineData("""{"a":[1,2""", "{\n  \"a\": [\n    1,\n    2")]
    [InlineData("""{"a":"say "hi" now"}""", "{\n  \"a\": \"say \"hi\" now\"\n}")]
    [InlineData("{a:'x,  y'}", "{\n  a: 'x,  y'\n}")]
    public void BrokenJson_IsLaidOutAndKept(string text, string expected)
    {
        var (formatted, result) = Formatter.Format(text);

        Assert.Equal(expected, formatted);
        Assert.Null(result.Stop);
    }

    [Theory]
    [InlineData("{\"a\":\"x\n 1, y:\n{z\",\"b\":2}", "{\n  \"a\": \"x\n 1, y:\n{z\",\n  \"b\": 2\n}")]
    [InlineData("[\"x\ny\"\n]", "[\n  \"x\ny\"\n]")]
    [InlineData("{\"a\":1,\"b:  2,\n   \"c\":3}", "{\n  \"a\": 1,\n  \"b:  2,\n  \"c\": 3\n}")]
    [InlineData("[\"a,\n\"b\"]", "[\n  \"a,\n  \"b\"\n]")]
    [InlineData("[1,\n\n  /* x,  2]", "[\n  1,\n\n  /* x,  2]")]
    public void AStringOverSeveralLines_IsKeptWhole_AndAMissingQuoteEndsWithItsLine(string text, string expected) =>
        Assert.Equal(expected, Formatter.Format(text).Text);

    /// <summary>JSON copied out of a PDF: page headers between members and inside a string, and
    /// strings wrapped to the page.</summary>
    [Fact]
    public void JsonFromAPdf_IsLaidOutToTheEnd_WithThePageHeadersOnTheirOwnLines()
    {
        const string text = """
            {
            "notices": [
            Sample report for example.com, 1 Jan 2000 at 12:00 UTC Page 1 of 3
            {
            "description": [
            "Some long text, wrapped by
            the page: see [1]
            Sample report for example.com, 1 Jan 2000 at 12:00 UTC Page 2 of 3
            and its end."
            ],
            "adr": {
            },
            "links":
            "$.x[0]"
            }
            ],
            Sample report for example.com, 1 Jan 2000 at 12:00 UTC Page 3 of 3
            "code": "X-1"
            }
            """;

        const string expected = """
            {
              "notices": [
                Sample report for example.com, 1 Jan 2000 at 12:00 UTC Page 1 of 3
                {
                  "description": [
                    "Some long text, wrapped by
            the page: see [1]
            Sample report for example.com, 1 Jan 2000 at 12:00 UTC Page 2 of 3
            and its end."
                  ],
                  "adr": {},
                  "links": "$.x[0]"
                }
              ],
              Sample report for example.com, 1 Jan 2000 at 12:00 UTC Page 3 of 3
              "code": "X-1"
            }
            """;

        var (formatted, result) = Formatter.Format(text.ReplaceLineEndings("\n"));
        Assert.Equal(expected.ReplaceLineEndings("\n"), formatted);
        Assert.Null(result.Stop);
    }

    [Fact]
    public void WritesTheLineEndingAsked_AndKeepsAByteOrderMark() =>
        Assert.Equal("\uFEFF[\r\n  1\r\n]", Formatter.Format("\uFEFF [1]", LineEndingStyle.CrLf).Text);

    [Theory]
    [InlineData("{\"a\":|1}", "{\n  \"a\": |1\n}")]
    [InlineData("{\"a\":1|,   \"b\":2}", "{\n  \"a\": 1|,\n  \"b\": 2\n}")]
    [InlineData("{\"a\":1, |  \"b\":2}", "{\n  \"a\": 1,\n  |\"b\": 2\n}")]
    [InlineData("|{}", "|{}")]
    [InlineData("{}|", "{}|")]
    public void TheTrackedOffset_FollowsItsText(string marked, string expected)
    {
        var (text, result) = Formatter.Format(marked.Replace("|", ""), trackedOffset: marked.IndexOf('|'));

        Assert.Equal(expected, text.Insert((int)result.TrackedOffset, "|"));
    }

    [Theory]
    [InlineData("a.json", true)]
    [InlineData("a.NDJSON", false)]
    [InlineData("a.jsonl", false)]
    [InlineData(null, true)]
    public void LineDelimitedFiles_AreNotOffered(string? name, bool expected) => Assert.Equal(expected, Formatter.CanFormat(name));

    [Fact]
    public void RandomJson_KeepsItsPromises()
    {
        for (int seed = 0; seed < 60; seed++)
        {
            var document = RandomJson.Document(new Random(seed), 20, jsonc: seed % 2 == 0);
            string formatted = Formatter.AssertKeepsItsPromises(document);
            Assert.Null(Formatter.Format(formatted).Result.Stop);

            // The same tokens, strings included, which the whitespace check cannot vouch for.
            Assert.Equal(Tokens(document), Tokens(Encoding.UTF8.GetBytes(formatted)));
        }
    }

    [Fact]
    public void RandomBrokenJson_KeepsItsPromises()
    {
        for (int seed = 0; seed < 1500; seed++)
            Formatter.AssertKeepsItsPromises(BrokenJson.Soup(new Random(seed), 3 + seed / 50, slashes: seed % 2 == 0), settles: false);
    }

    private static List<string> Tokens(byte[] json)
    {
        var tokens = new List<string>();
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow, AllowTrailingCommas = true });
        while (reader.Read())
            tokens.Add(reader.TokenType + " " + Encoding.UTF8.GetString(reader.ValueSpan));

        return tokens;
    }
}
