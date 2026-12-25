using Argonaut.Engine.Bytes;
using Argonaut.Engine.Indexing.Trees;
using Argonaut.Features.Json.Indexing;
using Argonaut.Tests.Support;

namespace Argonaut.Tests.Features.Json.Indexing;

/// <summary>
/// JSON through <see cref="TreeCursor"/>: every row, both directions, and seeks, against the rows a
/// <see cref="JsonModel"/> gives for the same expansion.
/// </summary>
public class JsonTreeReaderTests
{
    public static TheoryData<int, bool, int> Cases => new()
    {
        { 1, false, 1 }, { 2, false, 3 }, { 3, true, 2 }, { 4, true, 9 }, { 5, false, 0 }, { 6, true, 1 },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void ForwardBackwardAndSeekMatchTheModel(int seed, bool jsonc, int defaultDepth)
    {
        var random = new Random(seed);
        byte[] json = RandomJson.LargeContainers(random, elements: 60, jsonc);
        AssertCursorMatchesModel(json, random, defaultDepth, seekStride: 5);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16)]
    public void TheUnicodeFixtureWalksAndSeeksLikeTheModel(int defaultDepth)
    {
        byte[] json = File.ReadAllBytes(Fixtures.UnicodeNamesAndValuesJson);
        AssertCursorMatchesModel(json, new Random(defaultDepth), defaultDepth, seekStride: 1);
    }

    /// <summary>Text that is not JSON is still shown, so every child read from it has to move on -
    /// one that ends where it starts is found again for ever, and a seek past it never returns -
    /// and the index has to number children as the reader reads them.</summary>
    [Theory]
    [InlineData("[Report, 25 Dec 2026 at 11:33 UTC Page 11 of 21 {\"a\": 1}, \"last\"]")]
    [InlineData("{\"a\": 1, printed at 11:33 \"b\": 2, \"last\": 3}")]
    [InlineData("{\"a\":: 1, \"last\": 3}")]
    [InlineData("{\"a\": , \"b\": / 2, \"last\": }")]
    [InlineData("[1 / 2, a/b, ,, : :, \"last\"]")]
    [InlineData(": \"last\"")]
    [InlineData("/")]
    [InlineData("{\"a\": 1} {\"b\": 2}]] [\"last\"]")]
    [InlineData("{\"a\": \"b\": {\"c\": 1}, \"last\":")]
    public void TextThatIsNotJsonIsWalkedAndSoughtToTheEnd(string text)
    {
        byte[] json = System.Text.Encoding.UTF8.GetBytes(text);
        AssertSeeksAgreeWithTheWalk(json);

        int last = text.IndexOf("\"last\"", StringComparison.Ordinal);
        if (last >= 0)
        {
            var cursor = CursorOver(json, new MemoryByteSource(json));
            Assert.True(cursor.SeekTo(last));
            Assert.Equal(last, cursor.Current.Start);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnyTextIsNumberedByTheIndexAsTheReaderReadsIt(bool slashes)
    {
        for (int seed = 0; seed < 1500; seed++)
        {
            byte[] text = BrokenJson.Soup(new Random(seed), pieces: 5 + (seed % 90), slashes);
            try
            {
                AssertSeeksAgreeWithTheWalk(text);
            }
            catch (Exception ex)
            {
                Assert.Fail($"Seed {seed}: {System.Text.Encoding.UTF8.GetString(text)}\n{ex.Message}");
            }
        }
    }

    [Theory]
    [InlineData("12", JsonTokenKind.Number)]
    [InlineData("-0.5e+3", JsonTokenKind.Number)]
    [InlineData("true", JsonTokenKind.True)]
    [InlineData("null", JsonTokenKind.Null)]
    [InlineData("012", JsonTokenKind.Invalid)]
    [InlineData("1.", JsonTokenKind.Invalid)]
    [InlineData("1 2", JsonTokenKind.Invalid)]
    [InlineData("truely", JsonTokenKind.Invalid)]
    [InlineData("Page 11 of 21", JsonTokenKind.Invalid)]
    [InlineData("at 11:33 a/b", JsonTokenKind.Invalid)]
    public void ARunOfUnquotedTextIsOneValue(string value, JsonTokenKind kind)
    {
        byte[] json = System.Text.Encoding.UTF8.GetBytes($"[ {value} /* note */ , 2]");
        var cursor = CursorOver(json, new MemoryByteSource(json));

        Assert.True(cursor.MoveToStart());
        Assert.True(cursor.MoveNext());
        Assert.Equal((2, 2 + value.Length), (cursor.Current.Node.ValueStart, cursor.Current.Node.ValueEnd));
        Assert.Equal(kind, (JsonTokenKind)cursor.Current.Node.FormatKind);
    }

    private static TreeCursor CursorOver(byte[] json, IByteSource source)
    {
        var sparse = JsonSparseIndex.StartIndexing(source, promotionBytes: 8, checkpointBytes: 4);
        try
        {
            sparse.IndexingTask.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is JsonDocumentInvalidException or InvalidDataException)
        {
            // Not JSON, which is the point; the index covers it all the same.
        }

        Assert.Equal(json.Length, sparse.Structure.ScannedTo);
        return new TreeCursor(sparse.Structure, new JsonTreeReader(source), new TreeExpandState(99));
    }

    private static void AssertSeeksAgreeWithTheWalk(byte[] json)
    {
        var cursor = CursorOver(json, new MemoryByteSource(json));

        // Walked first, and counted - a byte opens at most a container, of two rows: a reader that does not move on fails here rather than hanging
        // the seeks below.
        var rows = new List<Row>();
        for (bool more = cursor.MoveToStart(); more; more = cursor.MoveNext())
        {
            rows.Add(Describe(cursor.Current));
            Assert.True(rows.Count <= (2 * json.Length) + 1, "The walk is not moving on through the document.");
        }

        var backward = new List<Row>();
        for (bool more = cursor.MoveToEnd(); more; more = cursor.MovePrevious())
            backward.Add(Describe(cursor.Current));
        backward.Reverse();
        Assert.Equal(rows, backward);

        // A seek lands on a row of the walk, and each row's own start leads back to it.
        for (long offset = 0; offset < json.Length && rows.Count > 0; offset++)
        {
            Assert.True(cursor.SeekTo(offset));
            Assert.Contains(Describe(cursor.Current), rows);
        }

        foreach (var row in rows.Where(r => !r.IsClose && r.Start < json.Length))
        {
            Assert.True(cursor.SeekTo(row.Start));
            Assert.Equal(row, Describe(cursor.Current));
        }
    }

    private static void AssertCursorMatchesModel(byte[] json, Random random, int defaultDepth, int seekStride)
    {
        var model = new JsonModel(json);
        var source = new MemoryByteSource(json);
        var sparse = JsonSparseIndex.StartIndexing(source, promotionBytes: 256, checkpointBytes: 64);
        sparse.IndexingTask.GetAwaiter().GetResult();

        var expand = new TreeExpandState(defaultDepth);
        foreach (var node in model.Nodes.Where(n => n.IsContainer))
        {
            if (random.Next(5) == 0)
                expand.Toggle(node.ValueStart);
        }

        var rows = model.Rows(expand).Select(r => Describe(model, r)).ToList();
        var cursor = new TreeCursor(sparse.Structure, new JsonTreeReader(source), expand);

        var forward = new List<Row>();
        for (bool more = cursor.MoveToStart(); more; more = cursor.MoveNext())
            forward.Add(Describe(cursor.Current));
        Assert.Equal(rows, forward);

        var backward = new List<Row>();
        for (bool more = cursor.MoveToEnd(); more; more = cursor.MovePrevious())
            backward.Add(Describe(cursor.Current));
        backward.Reverse();
        Assert.Equal(rows, backward);

        for (long offset = 0; offset < json.Length; offset += seekStride)
        {
            Assert.True(cursor.SeekTo(offset));
            int expected = RowShowing(offset, model, expand, rows);
            Assert.Equal(rows[expected], Describe(cursor.Current));

            if (expected > 0)
            {
                Assert.True(cursor.MovePrevious());
                Assert.Equal(rows[expected - 1], Describe(cursor.Current));
            }
        }
    }

    private readonly record struct Row(long ValueStart, bool IsClose, long Start, int Depth, long Ordinal);

    private static Row Describe(TreeRow row) =>
        new(row.Node.ValueStart, row.Shape == TreeRowShape.Close, row.Start, row.Depth, row.Ordinal);

    private static Row Describe(JsonModel model, JsonModel.Row row)
    {
        var node = model.Nodes[row.Node];
        return new Row(node.ValueStart, row.IsClose, row.IsClose ? node.End - 1 : node.RowStart, node.Depth, node.Ordinal);
    }

    private static int RowShowing(long offset, JsonModel model, TreeExpandState expand, List<Row> rows)
    {
        var nodes = model.Nodes;
        var siblings = model.TopLevel;
        int? enclosing = null;
        while (true)
        {
            int target = siblings.FirstOrDefault(i => offset < nodes[i].End, -1);
            if (target < 0)
            {
                return enclosing is int container
                    ? rows.FindIndex(r => r.ValueStart == nodes[container].ValueStart && r.IsClose)
                    : rows.Count - 1;
            }

            var node = nodes[target];
            if (node.IsContainer && expand.IsExpanded(node.ValueStart, node.Depth) && offset >= node.ValueStart + 1)
            {
                enclosing = target;
                siblings = node.Children;
                continue;
            }

            return rows.FindIndex(r => r.ValueStart == node.ValueStart && !r.IsClose);
        }
    }
}
