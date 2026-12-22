using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Indexing.Trees;
using Argonaut.Features.Xml.Indexing;
using Argonaut.Features.Xml.Tree;
using Argonaut.Ui.Tree;

namespace Argonaut.Tests.Features.Xml.Tree;

/// <summary>
/// Attributes on rows of their own: which rows there are and what they say, that walking back
/// gives the walk forward reversed, and that every offset in the document lands on the row
/// showing it.
/// </summary>
public sealed class XmlRowCursorTests
{
    private const string Sample = """
        <?xml version="1.0"?>
        <root xmlns="urn:d" a="1"
              g:b='two' xmlns:g="urn:g">
          <plain>x</plain>
          <price currency="GBP">4</price>
          <name lang="en" id="n">Foo &amp; Bar</name>
          <empty x="1" y="2" xmlns="urn:e" z="3"/>
          <pair x="1" y="2"></pair>
          <group k="v" l="w"><leaf id="7"/></group>
          <last y="8" z="9"/>
        </root>
        """;

    [Fact]
    public void EachAttributeOfAnOpenElementHasARowButTheDefaultNamespace()
    {
        Assert.Equal(
        [
            "0 <?xml version=\"1.0\"?>",
            "0 <root xmlns=\"urn:d\"",
            "1 a=\"1\"",
            "1 g:b='two'",
            "1 xmlns:g=\"urn:g\">",
            "1 <plain>x</plain>",
            "1 <price",
            "2 currency=\"GBP\">4</price>",
            "1 <name",
            "2 lang=\"en\"",
            "2 id=\"n\">Foo &amp; Bar</name>",
            "1 <empty xmlns=\"urn:e\"",
            "2 x=\"1\"",
            "2 y=\"2\"",
            "2 z=\"3\"/>",
            "1 <pair",
            "2 x=\"1\"",
            "2 y=\"2\"></pair>",
            "1 <group k=\"v\" l=\"w\"> … </group>",
            "1 <last",
            "2 y=\"8\"",
            "2 z=\"9\"/>",
            "0 </root>",
        ], new Harness(Sample, depth: 1).Forward().Select(r => r.Text));
    }

    [Theory]
    [InlineData("<a xmlns=\"u\"/>", "<a xmlns=\"u\"/>")]
    [InlineData("<a xmlns=\"u\">t</a>", "<a xmlns=\"u\">t</a>")]
    [InlineData("<a b=\"1\" xmlns=\"u\">t</a>", "<a xmlns=\"u\"", "b=\"1\">t</a>")]
    [InlineData("<a xmlns:p=\"u\"/>", "<a", "xmlns:p=\"u\"/>")]
    public void TheDefaultNamespaceStaysWithItsElementWhereverItIsWritten(string xml, params string[] lines)
        => Assert.Equal(lines, new Harness(xml, depth: 1).Forward().Select(r => r.Text[2..]));

    [Fact]
    public void WithTheOptionOffTheRowsAreTheTrees()
    {
        var harness = new Harness(Sample, depth: 5, ownLines: false);

        Assert.Equal(harness.Forward(harness.Tree.NewCursor()).Select(r => r.Text), harness.Forward().Select(r => r.Text));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public void WalkingBackIsTheWalkForwardReversed(int depth)
    {
        var harness = new Harness(Sample, depth);
        var forward = harness.Forward().Select(r => (r.Row.Key, r.Row.Ordinal)).ToList();

        var cursor = harness.Rows.NewCursor();
        Assert.True(cursor.MoveToEnd());
        var back = new List<((long, bool), long)> { (cursor.Current.Key, cursor.Current.Ordinal) };
        while (cursor.MovePrevious())
            back.Add((cursor.Current.Key, cursor.Current.Ordinal));

        back.Reverse();
        Assert.Equal(forward, back);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public void EveryRowsStartSeeksToItAndRowsAreInDocumentOrder(int depth)
    {
        var harness = new Harness(Sample, depth);
        var rows = harness.Forward();
        var cursor = harness.Rows.NewCursor();
        long previous = -1;
        foreach (var (row, _) in rows)
        {
            Assert.True(row.Start > previous);
            previous = row.Start;
            Assert.True(cursor.SeekTo(row.Start));
            Assert.Equal(row, cursor.Current);
        }
    }

    [Theory]
    [InlineData("two", "g:b='two'")]
    [InlineData("oo &amp;", "id=\"n\">Foo &amp; Bar</name>")]
    [InlineData("ame lang", "<name")]
    [InlineData("en\" id", "lang=\"en\"")]
    [InlineData("urn:e", "<empty xmlns=\"urn:e\"")]
    [InlineData("l=\"w\"", "<group k=\"v\" l=\"w\"> … </group>")]
    public void AnOffsetLandsOnTheRowShowingIt(string at, string shown)
    {
        var harness = new Harness(Sample, depth: 1);
        var cursor = harness.Rows.NewCursor();

        Assert.True(cursor.SeekTo(Sample.IndexOf(at, StringComparison.Ordinal)));

        Assert.Equal(shown, harness.TextOf(cursor.Current));
    }

    [Fact]
    public void AnAttributesInnermostAncestorIsItsElement()
    {
        var harness = new Harness(Sample, depth: 1);
        var cursor = harness.Rows.NewCursor();
        cursor.SeekTo(Sample.IndexOf("id=\"n", StringComparison.Ordinal));

        Assert.Equal(
            [Sample.IndexOf("<root", StringComparison.Ordinal), Sample.IndexOf("<name", StringComparison.Ordinal)],
            cursor.Ancestors.Select(a => (int)a.Start));
    }

    [Fact]
    public void ACloneMovesOnItsOwn()
    {
        var harness = new Harness(Sample, depth: 1);
        var cursor = harness.Rows.NewCursor();
        cursor.SeekTo(Sample.IndexOf("g:b", StringComparison.Ordinal));
        var clone = cursor.Clone();
        clone.MoveNext();

        Assert.Equal("g:b='two'", harness.TextOf(cursor.Current));
        Assert.Equal("xmlns:g=\"urn:g\">", harness.TextOf(clone.Current));
    }

    [Fact]
    public void ALongValueIsCappedWithAWayToTheRawView()
    {
        string xml = $"<a x=\"{new string('v', 5000)}\" y=\"1\"/>";
        var harness = new Harness(xml, depth: 1);
        var runs = harness.RunsOf(harness.Forward()[1].Row);

        var action = Assert.Single(runs, r => r.Style == TreeRunStyle.Action);
        Assert.Equal(xml.IndexOf("vvv", StringComparison.Ordinal), Assert.IsType<ViewInRawLink>(action.Link).Offset);
    }

    private sealed class Harness
    {
        public Harness(string xml, int depth, bool ownLines = true)
        {
            var source = new MemoryByteSource(Encoding.UTF8.GetBytes(xml));
            var index = XmlSparseIndex.StartIndexing(source);
            index.IndexingTask.GetAwaiter().GetResult();
            var reader = new XmlTreeReader(source);
            var painter = new XmlTreePainter(new XmlTreeText(source, index.Structure, reader));
            Tree = new TreeDocument(index.Structure, reader, painter, new TreeExpandState(depth), () => source.AvailableLength);
            Rows = new XmlRowSource(Tree, source) { AttributesOnOwnLines = ownLines };
        }

        public TreeDocument Tree { get; }

        public XmlRowSource Rows { get; }

        public List<(TreeRow Row, string Text)> Forward(ITreeRowCursor? over = null)
        {
            var cursor = over ?? Rows.NewCursor();
            var rows = new List<(TreeRow, string)>();
            for (bool more = cursor.MoveToStart(); more; more = cursor.MoveNext())
                rows.Add((cursor.Current, $"{cursor.Current.Depth} {TextOf(cursor.Current)}"));
            return rows;
        }

        public List<TreeRun> RunsOf(TreeRow row)
        {
            var runs = new List<TreeRun>();
            Rows.Painter.AppendRuns(row, runs);
            return runs;
        }

        public string TextOf(TreeRow row) => string.Concat(RunsOf(row)
            .Where(r => r.Style is not (TreeRunStyle.Note or TreeRunStyle.Chip or TreeRunStyle.Action)).Select(r => r.Text));
    }
}
