using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Features.Csv.Markdown;

namespace Argonaut.Tests.Features.Csv.Markdown;

public class CsvMarkdownTableTests
{
    private static string Table(string csv, string[]? names = null, byte delimiter = (byte)',')
    {
        var source = new MemoryByteOrigin(Encoding.UTF8.GetBytes(csv), "test.csv").Open();
        using var output = new MemoryStream();
        CsvMarkdownTable.Write(source, delimiter, names, output, CancellationToken.None);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    [Fact]
    public void TheFirstLine_IsTheHeader_WithTheRuleUnderIt()
        => Assert.Equal("""
            | name | age |
            | --- | --- |
            | Ann | 31 |
            | Bob | 42 |

            """.ReplaceLineEndings("\n"), Table("name,age\nAnn,31\nBob,42\n"));

    [Fact]
    public void ALastLineWithoutANewline_IsARow()
        => Assert.EndsWith("| Bob | 42 |\n", Table("name,age\nAnn,31\nBob,42"));

    [Fact]
    public void CrLfLines_LoseTheirCarriageReturn()
        => Assert.Equal("| a | b |\n| --- | --- |\n| 1 | 2 |\n", Table("a,b\r\n1,2\r\n"));

    [Fact]
    public void AQuotedField_KeepsItsDelimiter_AndLosesItsQuotes()
        => Assert.EndsWith("| Smith, J | 1 |\n", Table("who,n\n\"Smith, J\",1\n"));

    [Fact]
    public void DoubledQuotesInAQuotedField_BecomeOne()
        => Assert.EndsWith("| say \"hi\" now |\n", Table("q\n\"say \"\"hi\"\" now\"\n"));

    [Fact]
    public void APipe_IsEscaped_SoItDoesNotEndTheCell()
        => Assert.EndsWith("| a\\|b | c |\n", Table("x,y\na|b,c\n"));

    [Fact]
    public void AShortRow_IsPaddedWithEmptyCells()
        => Assert.EndsWith("| 1 |  |  |\n", Table("a,b,c\n1\n"));

    [Fact]
    public void ARowWiderThanTheHeader_KeepsEveryField_AndTheHeaderWidensToIt()
        => Assert.Equal("| a | b |  |\n| --- | --- | --- |\n| 1 | 2 | 3 |\n", Table("a,b\n1,2,3\n"));

    [Fact]
    public void NamedColumns_MakeEveryLineARow_AndNumberAnyPastTheNames()
        => Assert.Equal("| id | Column 2 |\n| --- | --- |\n| 1 | x |\n", Table("1,x\n", names: ["id"]));

    [Fact]
    public void NoNames_NumbersEveryColumn()
        => Assert.Equal("| Column 1 | Column 2 |\n| --- | --- |\n| a | b |\n", Table("a,b\n", names: []));

    [Fact]
    public void APipeInAName_IsEscaped()
        => Assert.StartsWith("| a\\|b |\n", Table("1\n", names: ["a|b"]));

    [Fact]
    public void TabSeparatedLines_SplitOnTabs()
        => Assert.Equal("| a | b,c |\n| --- | --- |\n| 1 | 2 |\n", Table("a\tb,c\n1\t2\n", delimiter: (byte)'\t'));

    [Fact]
    public void NonAsciiText_IsCopiedAsItIs()
        => Assert.EndsWith("| café | 日本 |\n", Table("a,b\ncafé,日本\n"));

    [Fact]
    public void AnEmptyDocument_IsAnEmptyOneColumnTable()
        => Assert.Equal("|  |\n| --- |\n", Table(""));

    [Fact]
    public void ALongNameIsEncodedWhole()
    {
        string name = new('n', 1000);
        Assert.StartsWith($"| {name} |\n", Table("1\n", names: [name]));
    }

    [Fact]
    public void ATableLargerThanTheOutputBuffer_IsWrittenWhole()
    {
        var csv = new StringBuilder("k,v\n");
        for (int i = 0; i < 20_000; i++)
            csv.Append(i).Append(",value ").Append(i).Append('\n');

        string table = Table(csv.ToString());

        Assert.EndsWith("| 19999 | value 19999 |\n", table);
        Assert.Equal(20_002, table.Count(c => c == '\n'));
    }

    [Fact]
    public void AStop_EndsTheWrite()
    {
        var source = new MemoryByteOrigin(Encoding.UTF8.GetBytes("a\n1\n"), "test.csv").Open();
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();

        Assert.Throws<OperationCanceledException>(() => CsvMarkdownTable.Write(source, (byte)',', null, new MemoryStream(), stopped.Token));
    }

    [Fact]
    public void ADocumentStillArriving_IsRefused()
    {
        var source = new Argonaut.Tests.Support.GrowingByteSource(Encoding.UTF8.GetBytes("a\n1\n"));

        Assert.Throws<InvalidOperationException>(() => CsvMarkdownTable.Write(source, (byte)',', null, new MemoryStream(), CancellationToken.None));
    }
}
