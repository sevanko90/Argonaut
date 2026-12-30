using System.Buffers;
using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Transforms;
using Argonaut.Tests.Support;

namespace Argonaut.Tests.Engine.Transforms;

/// <summary>Recipes that say what each line looks like, run through <see cref="RecipeRunner"/> as
/// the app runs them.</summary>
public class LinePatternTests
{
    private static Recipe Reshaping(string pattern, string template) =>
        new() { Pattern = pattern, Template = template, Separator = "\n" };

    private static (string Text, long Unmatched) Run(Recipe recipe, IByteSource input)
    {
        var output = new ArrayBufferWriter<byte>();
        long unmatched = RecipeRunner.Run(recipe, TransformDirection.Forward, input, output, CancellationToken.None);
        return (Encoding.UTF8.GetString(output.WrittenSpan), unmatched);
    }

    private static (string Text, long Unmatched) Run(Recipe recipe, string input) =>
        Run(recipe, new MemoryByteSource(Encoding.UTF8.GetBytes(input)));

    private static string Problem(string pattern, string template) =>
        Assert.Throws<TransformException>(() => Run(Reshaping(pattern, template), "x")).Message;

    [Theory]
    // Keys, pairs and assignments.
    [InlineData("'{key}' => {rest}", "{key}", "'name' => 'Full name',¦'it\\'s' => 'Odd, one',¦'a.b'=>12,", "name¦it\\'s¦a.b")]
    [InlineData("'{key}' => '{value}',", "{key}: {value}", "'name' => 'Full name',¦'last' => 'End'", "name: Full name¦last: End")]
    [InlineData("'{key}' => '{value}',", "{key}={value}", "'' => 'x',¦'k' => '',", "=x¦k=")]
    [InlineData("{k}={v}", "export {k}=\"{v}\"", "DB=pg://u:p@h/db?a=b¦EMPTY=", "export DB=\"pg://u:p@h/db?a=b\"¦export EMPTY=\"\"")]
    [InlineData("{left} = {right};", "{right} = {left};", "a.X  =  b.Y;", "b.Y = a.X;")]
    [InlineData("{name} = {n},", "{name}", "Red = 1,¦Blue = 3", "Red¦Blue")]
    [InlineData("public {type} {name} { get; set; }", "{name}: {type};", "public int Age { get; set; }", "Age: int;")]
    [InlineData("- [{text}]({url})", "<a href=\"{url}\">{text}</a>", "- [Two, too](https://d.e)", "<a href=\"https://d.e\">Two, too</a>")]
    [InlineData("{who} [{when}] \"{verb} {path} {proto}\" {status} {size}", "{path} {status}",
        "10.0.0.2 - bob [30/Dec/2026:10:00:01 +0000] \"POST /c?d=e HTTP/1.1\" 404 9", "/c?d=e 404")]
    // Joining, reordering and repeating.
    [InlineData("{first},{last},{rest}", "{first} {last},{rest}", "Ann,Lee,UK¦Bo,Li,US,x", "Ann Lee,UK¦Bo Li,US,x")]
    [InlineData("{col}", "{col} = @{col},", "home_town", "home_town = @home_town,")]
    [InlineData("{key}: {value}", "{value} <- {line}", "a: 1", "1 <- a: 1")]
    [InlineData("'{v}'", "\"{v}\"", "'one'", "\"one\"")]
    // Quoted values, and quotes that are not.
    [InlineData("{id},{name},{country}", "{name}", "1,\"Lee, Ann\",UK¦2,Bo,US¦3,\"say \"\"a, b\"\"\",FR", "\"Lee, Ann\"¦Bo¦\"say \"\"a, b\"\"\"")]
    [InlineData("{a},{b}", "{b}", "'tis,x¦\"a\"b,c", "x¦c")]
    // Tabs are columns.
    [InlineData("{a}\t{b}\t{c}", "{b}", "1\tAnn Lee\tUK¦\tBo\t", "Ann Lee¦Bo")]
    // Any number of fields.
    [InlineData("{f},...", "{f};...", "a,b¦a,\"b, c\",d¦x¦a,,c¦a,", "a;b¦a;\"b, c\";d¦x¦a;;c¦a;")]
    [InlineData("'{f}', ...", "\"{f}\", ...", "'a', 'b, c'¦'x','y','z'¦'it''s', 'b'¦''", "\"a\", \"b, c\"¦\"x\", \"y\", \"z\"¦\"it''s\", \"b\"¦\"\"")]
    [InlineData("{f}\t...", "{f},...", "a\tb c\t\td", "a,b c,,d")]
    [InlineData("{f} | ...", "{f}\t...", "a | b |c", "a\tb\tc")]
    [InlineData("{f} ...", "[{f}] ...", "a  b c", "[a] [b] [c]")]
    // Not only ASCII, in names and in text.
    [InlineData("«{clé}» → {rest}", "{clé}", "«été» → x", "été")]
    public void EveryLine_IsReshaped(string pattern, string template, string lines, string expected)
    {
        var (text, unmatched) = Run(Reshaping(pattern, template), lines.Replace('¦', '\n'));

        Assert.Equal(expected.Replace('¦', '\n'), text);
        Assert.Equal(0, unmatched);
    }

    [Theory]
    [InlineData("'{key}' => {rest}", "\"a\" => 1")]
    [InlineData("[{a}]", "[x] y")]
    [InlineData("{a} {b}", "one")]
    [InlineData("'{f}', ...", "'a', b")]
    [InlineData("'{f}', ...", "plain")]
    public void ALineThatDoesNotLookLikeThePattern_IsLeftAlone(string pattern, string line)
    {
        string template = pattern.EndsWith("...") ? "{f},..." : "changed";

        Assert.Equal((line, 1), Run(Reshaping(pattern, template), line));
    }

    [Fact]
    public void UnmatchedLines_AreKeptAsTheyAre_OrDropped()
    {
        var keys = Reshaping("'{key}' => {rest}", "{key}");
        const string array = "  [\n    'a' => 1,\n\n    'b' => 2\n  ];\n";

        Assert.Equal(("  [\na\nb\n  ];\n", 2), Run(keys, array));
        Assert.Equal(("  [\na\n\nb\n  ];\n", 2), Run(keys with { SkipBlankLines = false }, array));
        Assert.Equal(("a\nb\n", 2), Run(keys with { DropUnmatchedLines = true }, array));
    }

    [Fact]
    public void LineBreaks_StayTheDocuments()
    {
        var keys = Reshaping("{k}={v}", "{k}");

        Assert.Equal("a\r\nb\r\n", Run(keys, "a=1\r\nb=2\r\n").Text);
        Assert.Equal("a\nb", Run(keys, "a=1\nb=2").Text);
        Assert.Equal("", Run(keys, "").Text);
    }

    [Fact]
    public void WithoutTrimming_TheIndentationIsKept()
    {
        var keys = Reshaping("{k}: {v}", "{k}") with { TrimLines = false };

        Assert.Equal("a\n  b\n\tc", Run(keys, "a: 1\n  b: 2\n\tc: 3").Text);
    }

    [Fact]
    public void TheListSettings_StillApply()
    {
        var recipe = new Recipe
        {
            Pattern = "\"{key}\": {value}", Template = "'{key}'", Escape = TextEscape.Sql,
            Separator = ", ", Open = "(", Close = ")", DropUnmatchedLines = true,
        };

        Assert.Equal("('it''s', 'b')", Run(recipe, "{\n  \"it's\": 1,\n  \"b\": 2\n}").Text);
    }

    [Fact]
    public void ADocumentHeldInPieces_ReadsTheSame()
    {
        const string text = "'é' => 'x',\n'longer key' => 'y',\n];\n";
        var recipe = Reshaping("'{key}' => '{value}',", "{value}={key}");
        var whole = Run(recipe, text);

        for (int piece = 1; piece < 20; piece++)
            Assert.Equal(whole, Run(recipe, new SplitByteSource(Encoding.UTF8.GetBytes(text), piece)));
    }

    [Fact]
    public void APatternThatCannotBeUsed_SaysWhy()
    {
        Assert.Contains("at least one marker", Problem("plain { get; }", "x"));
        Assert.Contains("twice", Problem("{a} {a}", "{a}"));
        Assert.Contains("nothing between {a} and {b}", Problem("{a}{b}", "{a}"));
        Assert.Contains("{kye} isn’t one of the markers", Problem("{key}={value}", "{kye}"));
        Assert.Contains("only have one", Problem("{a}={b}, ...", "{a}"));
        Assert.Contains("separates the fields", Problem("'{a}'...", "{a}, ..."));
        Assert.Contains("needs to as well", Problem("{a}, ...", "{a}"));
    }

    [Fact]
    public void APatternRecipe_CannotBeReversed()
    {
        Assert.Throws<TransformException>(() => RecipeRunner.Run(Reshaping("{a}={b}", "{a}"), TransformDirection.Reverse,
            new MemoryByteSource("a"u8.ToArray()), new ArrayBufferWriter<byte>(), CancellationToken.None));
    }

    [Fact]
    public void WithoutAPattern_OtherBracesInTheTemplate_AreStillText()
    {
        Assert.Equal("{name}: a", Run(new Recipe { Template = "{name}: {line}" }, "a").Text);
    }
}
