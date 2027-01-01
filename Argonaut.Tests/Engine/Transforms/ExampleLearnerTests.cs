using System.Buffers;
using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Transforms;

namespace Argonaut.Tests.Engine.Transforms;

/// <summary>Each case edits one line of a small document and checks what the recipe that comes
/// back makes of every line. Lines and results are parted by ¦; a result of ∅ is a line that should
/// be left alone.</summary>
public class ExampleLearnerTests
{
    private static readonly Recipe Reshape = new() { Action = RecipeAction.ReshapeLines };
    private static readonly Recipe Replace = new() { Action = RecipeAction.ReplaceInLines };

    private static string Run(Recipe recipe, string line)
    {
        var output = new ArrayBufferWriter<byte>();
        RecipeRunner.Run(recipe, TransformDirection.Forward, new MemoryByteSource(Encoding.UTF8.GetBytes(line)), output, CancellationToken.None);
        return Encoding.UTF8.GetString(output.WrittenSpan);
    }

    private static void AssertLearns(Recipe settings, string lines, string results, int exampleCount = 1)
    {
        string[] before = lines.Split('¦');
        string[] after = results.Split('¦');
        var examples = new List<RecipeExample>();
        for (int i = 0; i < before.Length; i++)
        {
            if (after[i] != "∅")
                examples.Add(new RecipeExample(before[i], after[i]));
        }

        var given = exampleCount == 1 ? examples[..1] : [examples[0], examples[^1]];
        var learned = ExampleLearner.TryLearn(settings, given, before);
        Assert.True(learned is not null, "Nothing fits.");

        var expected = before.Select((line, i) => after[i] == "∅" ? line.Trim() : after[i]);
        var actual = before.Select(line => Run(learned, line).Trim());
        Assert.True(expected.SequenceEqual(actual),
            $"{learned.Pattern}  ->  {learned.Template}\ngave {string.Join('¦', actual)}");
    }

    [Theory]
    [InlineData("[¦    'name' => 'Full name',¦    'it\\'s' => 'Odd, one',¦    'a.b'=>12,¦    'last' => foo('x')¦];", "∅¦name¦it\\'s¦a.b¦last¦∅")]
    [InlineData("'name' => 'Full name',¦'age' => 'How, old',¦'last' => 'End'", "name: Full name¦age: How, old¦last: End")]
    [InlineData("{¦  \"id\": 1,¦  \"home url\": \"http://x\",¦  \"z\": null¦}", "∅¦id¦home url¦z¦∅")]
    [InlineData("DB_HOST=localhost¦DB_URL=pg://u:p@h/db?a=b¦EMPTY=", "export DB_HOST=\"localhost\"¦export DB_URL=\"pg://u:p@h/db?a=b\"¦export EMPTY=\"\"")]
    [InlineData("DB_HOST=localhost¦DB_PORT=5432", "DB_HOST: localhost¦DB_PORT: 5432")]
    [InlineData("Ann,Lee,ann@example.org¦Bo,Van Dam,bo@example.org", "Lee, Ann <ann@example.org>¦Van Dam, Bo <bo@example.org>")]
    [InlineData("10.0.0.1 - - [30/Dec/2026:10:00:00 +0000] \"GET /a/b HTTP/1.1\" 200 512¦10.0.0.2 - bob [30/Dec/2026:10:00:01 +0000] \"POST /c?d=e HTTP/1.1\" 404 9", "/a/b 200¦/c?d=e 404")]
    [InlineData("2026-12-30 10:00:01 INFO  Started up¦2026-12-30 10:00:02 ERROR Disk: 9% left", "INFO: Started up¦ERROR: Disk: 9% left")]
    [InlineData("    public const string Foo = \"foo\";¦    public const string BarBaz = \"bar-baz\";", "foo¦bar-baz")]
    [InlineData("public string Name { get; set; }¦public int Age { get; set; }", "Name: string;¦Age: int;")]
    [InlineData("Red = 1,¦Green = 2,¦Blue = 3", "Red¦Green¦Blue")]
    [InlineData("id INT NOT NULL,¦email VARCHAR(255) NULL,¦created DATETIME", "id¦email¦created")]
    [InlineData("a.X = b.Y;¦a.Foo = b.Bar;", "b.Y = a.X;¦b.Bar = a.Foo;")]
    [InlineData("- [One](https://a.b/c)¦- [Two, too](https://d.e)", "https://a.b/c¦https://d.e")]
    [InlineData("<PackageReference Include=\"Avalonia\" Version=\"12.0.1\" />¦<PackageReference Include=\"xunit.v3\" Version=\"3.1\" />", "Avalonia 12.0.1¦xunit.v3 3.1")]
    [InlineData("name¦home_town", "name = @name,¦home_town = @home_town,")]
    [InlineData("src/A.cs:12: foo: bar¦src/B.cs:7: x", "src/A.cs¦src/B.cs")]
    [InlineData("1\tAnn Lee\tUK¦2\tBo\tUS", "Ann Lee¦Bo")]
    [InlineData("a = 1 // one¦b = 2 // two", "a = 1¦b = 2")]
    [InlineData("  --main-bg: #fff;¦  --text: rgb(0, 0, 0);", "main-bg¦text")]
    [InlineData("host: localhost¦port: 5432¦url: http://a:80/x", "host=localhost¦port=5432¦url=http://a:80/x")]
    [InlineData("INSERT INTO t (id, name) VALUES (1, 'Ann');¦INSERT INTO t (id, name) VALUES (22, 'Bo Li');", "1,Ann¦22,Bo Li")]
    [InlineData("<option value=\"gb\">United Kingdom</option>¦<option value=\"fr\">France</option>", "gb,United Kingdom¦fr,France")]
    [InlineData("a1b2c3d Fix the thing¦9f8e7d6 Add x: y", "- Fix the thing¦- Add x: y")]
    [InlineData("<data name=\"Save_Button\" xml:space=\"preserve\">¦<value>Save</value>¦<data name=\"Open\" xml:space=\"preserve\">", "Save_Button¦∅¦Open")]
    [InlineData("-rw-r--r--  1 ann staff   120 Dec 30 10:00 my file.txt¦drwxr-xr-x  4 ann staff  4096 Jan  2 09:12 src", "my file.txt¦src")]
    [InlineData("[\"one\"] = 1,¦[\"two\"] = 22", "\"one\": 1,¦\"two\": 22,")]
    [InlineData("Ann Lee¦Bo Li", "Ann.Lee@example.org¦Bo.Li@example.org")]
    [InlineData("Foo==1.2.3¦Bar-Baz==4.5", "Foo¦Bar-Baz")]
    public void OneEditedLine_ReshapesTheRest(string lines, string results) => AssertLearns(Reshape, lines, results);

    [Theory]
    [InlineData("- [One](https://a.b/c)¦- [Two, too](https://d.e)", "<a href=\"https://a.b/c\">One</a>¦<a href=\"https://d.e\">Two, too</a>")]
    public void ASecondEditedLine_SettlesWhatOneCannot(string lines, string results) =>
        AssertLearns(Reshape, lines, results, exampleCount: 2);

    [Theory]
    [InlineData("a,b,c¦d,\"e, f\",g,h¦x,y", "a;b;c¦d;\"e, f\";g;h¦x;y", "{field},...")]
    [InlineData("'a', 'b, c', 'd'¦'x', 'y'", "\"a\", \"b, c\", \"d\"¦\"x\", \"y\"", "'{field}', ...")]
    [InlineData("a\tb c\td¦x\ty", "a,b c,d¦x,y", "{field}\t...")]
    public void ALineOfAlikeFields_RepeatsForAnyNumber(string lines, string results, string pattern)
    {
        AssertLearns(Reshape, lines, results);
        string first = lines.Split('¦')[0];
        Assert.Equal(pattern, ExampleLearner.TryLearn(Reshape, [new(first, results.Split('¦')[0])], lines.Split('¦'))!.Pattern);
    }

    [Theory]
    [InlineData("id=7,password=abc,user=bob¦password=\"x y\"", "id=7,password=redacted,user=bob¦password=redacted", "password={value}")]
    [InlineData("Cookie: session=a b; theme=dark¦session=c;", "Cookie: session=gone; theme=dark¦session=gone;", "session={value};")]
    [InlineData("{\"token\": \"abc\", \"n\": 1}¦{\"token\": \"a-b\"}", "{\"token\": \"gone\", \"n\": 1}¦{\"token\": \"gone\"}", "token\": \"{value}\"")]
    [InlineData("<soap:Body>¦<soap:Header/>", "<Body>¦<Header/>", null)]
    [InlineData("a<br>b¦c<br>", "ab¦c", null)]
    [InlineData("f('a', x, 'b c')¦'d'", "f(\"a\", x, \"b c\")¦\"d\"", null)]
    [InlineData("a <b>x, y</b> c¦<b>z</b>", "a x, y c¦z", "<b>{text}</b>")]
    [InlineData("name: Ann¦home_town: York", "\"name\": Ann¦\"home_town\": York", "{text}:")]
    [InlineData("the colour is red¦colour", "the color is red¦color", "colour")]
    public void OneEditedLine_ReplacesTheSamePieceInTheRest(string lines, string results, string? pattern)
    {
        AssertLearns(Replace, lines, results);
        if (pattern is not null)
            Assert.Equal(pattern, ExampleLearner.TryLearn(Replace, [new(lines.Split('¦')[0], results.Split('¦')[0])], lines.Split('¦'))!.Pattern);
    }

    [Fact]
    public void WhenNothingFits_ThereIsNoRecipe()
    {
        Assert.Null(ExampleLearner.TryLearn(Reshape, [new("one", "two")], ["one"]));
        Assert.Null(ExampleLearner.TryLearn(Replace, [new("same", "same")], ["same"]));
        Assert.Null(ExampleLearner.TryLearn(Reshape, [new("a=1", "a"), new("b=2", "2")], ["a=1", "b=2"]));
        Assert.Null(ExampleLearner.TryLearn(Reshape, [], ["a"]));
    }

    [Fact]
    public void TheOtherSettings_AreKept()
    {
        var settings = Reshape with { Description = "Mine", IgnoreCase = true, DropUnmatchedLines = true, TrimLines = false };

        var learned = ExampleLearner.TryLearn(settings, [new("a=1", "a")], ["a=1", "b=2"]);

        Assert.Equal(settings with { Pattern = "{part}={rest}", Template = "{part}" }, learned);
    }

    [Fact]
    public void ALongLineWithManyWords_IsStillQuick()
    {
        string line = string.Join(' ', Enumerable.Range(0, 60).Select(i => $"w{i % 9}=v{i % 7}"));
        string result = string.Join(',', Enumerable.Range(0, 30).Select(i => $"v{i % 7}"));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        ExampleLearner.TryLearn(Reshape, [new(line, result)], Enumerable.Repeat(line, 200).ToList());

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"took {clock.Elapsed}");
    }
}
