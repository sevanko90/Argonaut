using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Indexing.Trees;
using Argonaut.Features.Json.Indexing;
using Argonaut.Features.Json.Tree;
using Argonaut.Tests.Support;
using Argonaut.Ui.Tree;

namespace Argonaut.Tests.Features.Json.Tree;

/// <summary>What the tree says for text that is not JSON, among text that is.</summary>
public class JsonTreeInvalidTextTests
{
    [Fact]
    public void APageHeaderInAnObjectIsItsOwnRowsAndTheMembersKeepTheirs()
    {
        // As pasted from a PDF: a page header lands between two members.
        var rows = Paint("{\"a\": 1,\nReport for x.co.uk, 25 Dec 2026 at 11:33 UTC Page 13 of 21\n\"handle\": \"123-REG\", \"b\": {}}");

        Assert.Equal(
        [
            "{", "a: |1", "Report for x.co.uk|not JSON", "25 Dec 2026 at 11:33 UTC Page 13 of 21|not JSON",
            "handle: |\"123-REG\"", "b: |{", "}", "}",
        ], rows);
    }

    [Fact]
    public void AMemberWithNothingAfterItsColonSaysSo()
        => Assert.Equal(["{", "a: ||no value", "b: |2", "c: ||no value", "}"], Paint("{\"a\": , \"b\": 2, \"c\":"));

    [Fact]
    public void ANamedValueInAnArrayKeepsItsName()
        => Assert.Equal(["[", "a: |1", "]"], Paint("[\"a\": 1]"));

    [Fact]
    public void AnyTextPaintsAndHasAPathToEveryRow()
    {
        for (int seed = 0; seed < 300; seed++)
            Paint(Encoding.UTF8.GetString(BrokenJson.Soup(new Random(seed), pieces: 60, slashes: seed % 2 == 0)));
    }

    /// <summary>Each row's runs, joined with a bar.</summary>
    private static List<string> Paint(string json)
    {
        var bytes = new MemoryByteSource(Encoding.UTF8.GetBytes(json));
        var index = JsonSparseIndex.StartIndexing(bytes, promotionBytes: 8, checkpointBytes: 4);
        try
        {
            index.IndexingTask.GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is JsonDocumentInvalidException or InvalidDataException)
        {
            // Not JSON, which is the point.
        }

        var reader = new JsonTreeReader(bytes);
        var text = new JsonTreeText(bytes, index.Structure, reader);
        var painter = new JsonTreePainter(text, hintProviders: null, offerArrayTable: false);
        var cursor = new TreeCursor(index.Structure, reader, new TreeExpandState(99));
        var rows = new List<string>();
        for (bool more = cursor.MoveToStart(); more; more = cursor.MoveNext())
        {
            var runs = new List<TreeRun>();
            painter.AppendRuns(cursor.Current, runs);
            rows.Add(string.Join("|", runs.Select(r => r.Text)));
            Assert.NotEmpty(JsonTreePaths.Segments(cursor, text));
        }

        return rows;
    }
}
