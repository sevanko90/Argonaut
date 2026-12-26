using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Features.Json.Formatting;
using Argonaut.Features.Raw;
using Argonaut.Features.Raw.Recipes;
using Argonaut.Features.Xml.Formatting;
using Argonaut.Tests.Support;
using Argonaut.Ui.Notifications;

namespace Argonaut.Tests.Features.Raw;

public sealed class RawFormatTests
{
    private static async Task<RawViewModel> LoadedAsync(string content)
    {
        var vm = new RawViewModel(new RawViewSettings(), formatters: [new JsonFormatter(), new XmlFormatter()]);
        await vm.LoadAsync(new MemoryByteOrigin(Encoding.UTF8.GetBytes(content), "Pasted text"));
        await vm.IndexingTask;
        return vm;
    }

    private static RawTransformMenuViewModel Menu(RawViewModel vm) => ((RawToolbarViewModel)vm.Toolbar!).Transforms!;

    private static string DocumentText(RawViewModel vm)
    {
        var bytes = new byte[vm.Document!.AvailableLength];
        vm.Document.CopyTo(0, bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    [Fact]
    public async Task Formatting_IsOneUndoableEdit_AndTheCaretStaysWithItsText()
    {
        const string content = "{\"a\":1,\"b\":2}";
        using var vm = await LoadedAsync(content);
        vm.SetEditing(true);
        vm.Caret!.PlaceAt(content.IndexOf("\"b\"", StringComparison.Ordinal));
        vm.UseInputLineEndings(new LineEndingTally(Lf: 3, CrLf: 0, LoneCr: 0, content.Length, WholeInput: true));

        Assert.True(await Menu(vm).FormatAsync(Menu(vm).ListFormatters()[0]));

        string formatted = DocumentText(vm);
        Assert.Equal("{\n  \"a\": 1,\n  \"b\": 2\n}", formatted);
        Assert.Equal(formatted.IndexOf("\"b\"", StringComparison.Ordinal), vm.Caret!.Caret.Offset);

        vm.Undo();
        Assert.Equal(content, DocumentText(vm));
        Assert.False(vm.IsTransforming);
    }

    [Fact]
    public async Task TheMenu_ListsTheFormatters()
    {
        using var vm = await LoadedAsync("<a/>");

        Assert.Equal(["JSON", "XML"], Menu(vm).ListFormatters().Select(formatter => formatter.DisplayName));
    }

    [Fact]
    public async Task WhereFormattingStops_TheToastGoesThere()
    {
        ToastAction? offered = null;
        void Remember(string message, ToastAction action) => offered = action;
        ToastService.ActionRequested += Remember;
        try
        {
            using var vm = await LoadedAsync("<r><a/><b/><c x=\"1></r>");
            await Menu(vm).FormatAsync(Menu(vm).ListFormatters()[1]);
            Assert.Equal(0, vm.Caret!.Caret.Offset);

            offered!.Run();

            Assert.Equal(DocumentText(vm).IndexOf("<c", StringComparison.Ordinal), vm.Caret!.Caret.Offset);
        }
        finally
        {
            ToastService.ActionRequested -= Remember;
        }
    }

    [Fact]
    public async Task AfterFormatting_EveryLineIsNumbered()
    {
        using var vm = await LoadedAsync("<r>" + string.Concat(Enumerable.Repeat("<a/>", 30)) + "<b x=\"1></r>");

        await Menu(vm).FormatAsync(Menu(vm).ListFormatters()[1]);

        int lines = DocumentText(vm).ReplaceLineEndings("\n").Split('\n').Length;
        Assert.Equal(Enumerable.Range(1, lines), Enumerable.Range(0, vm.RowCount).Select(row => ((RawVisibleRow)vm.Rows[row]!).LineNumber!.Value));
    }

    /// <summary>Text copied out of a PDF can end its lines with a lone carriage return, which the
    /// text view does not break a line at. Formatting has to give lines that can be seen.</summary>
    [Fact]
    public async Task ADocumentOfLoneCarriageReturns_IsFormattedIntoLinesTheViewShows()
    {
        const string content = "{\r\"a\": 1,\rPage 1 of 2, printed 12:00\r\"b\": \"x\ry\"\r}";
        using var vm = await LoadedAsync(content);
        vm.UseInputLineEndings(new LineEndingTally(Lf: 0, CrLf: 0, LoneCr: 5, content.Length, WholeInput: true));
        Assert.Equal(1, vm.RowCount);

        await Menu(vm).FormatAsync(Menu(vm).ListFormatters()[0]);

        Assert.Equal(["{", "  \"a\": 1,", "  Page 1 of 2, printed 12:00", "  \"b\": \"x", "y\"", "}"],
            DocumentText(vm).Replace("\r\n", "\n").Split('\n'));
        Assert.Equal(6, vm.RowCount);
        Assert.NotEqual(LineEndingStyle.Cr, vm.LineEnding);
    }
}
