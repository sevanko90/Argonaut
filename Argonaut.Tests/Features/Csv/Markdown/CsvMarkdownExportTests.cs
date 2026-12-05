using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Features.Csv;
using Argonaut.Features.Csv.Markdown;

namespace Argonaut.Tests.Features.Csv.Markdown;

/// <summary>What the CSV view's Copy and Save as Markdown produce: the grid's header choice
/// carried into the table, the wait for the whole document, and the bound on a copy.</summary>
public class CsvMarkdownExportTests
{
    private static async Task<CsvViewModel> LoadedAsync(string csv, IExportDestination? destination = null)
    {
        var vm = new CsvViewModel(exportDestination: destination);
        await vm.LoadAsync(new MemoryByteOrigin(Encoding.UTF8.GetBytes(csv), "people.csv"), (byte)',');
        await vm.IndexingTask;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!vm.IsIndexed && waited.ElapsedMilliseconds < 2000)
            await Task.Delay(5);

        return vm;
    }

    [Fact]
    public async Task Copy_TakesTheFirstLineAsTheHeader()
    {
        using var vm = await LoadedAsync("name,age\nAnn,31\n");

        Assert.Equal("| name | age |\n| --- | --- |\n| Ann | 31 |\n", await vm.MarkdownTableForClipboardAsync());
    }

    [Fact]
    public async Task Copy_WithTheFirstLineAsData_NumbersTheColumns()
    {
        using var vm = await LoadedAsync("name,age\nAnn,31\n");
        vm.IsHeaderRow = false;

        Assert.Equal("| Column 1 | Column 2 |\n| --- | --- |\n| name | age |\n| Ann | 31 |\n", await vm.MarkdownTableForClipboardAsync());
    }

    [Fact]
    public async Task Copy_OfADocumentLargerThanTheBound_IsRefused()
    {
        var csv = new StringBuilder("k\n");
        while (csv.Length <= CsvViewModel.MaxCopyBytes)
            csv.Append(new string('x', 1023)).Append('\n');
        using var vm = await LoadedAsync(csv.ToString());

        Assert.Null(await vm.MarkdownTableForClipboardAsync());
    }

    [Fact]
    public async Task Save_OffersTheDocumentsNameAsMarkdown_AndWritesTheTable()
    {
        var destination = new RecordingDestination();
        using var vm = await LoadedAsync("name,age\nAnn,31\n", destination);

        await vm.SaveMarkdownTableAsync();

        Assert.Equal("people.md", destination.SuggestedFileName);
        Assert.Equal("| name | age |\n| --- | --- |\n| Ann | 31 |\n", destination.Written);
    }

    [Fact]
    public async Task Save_IsOfferedOnlyWithSomewhereToSave()
    {
        using var without = await LoadedAsync("a\n1\n");
        using var with = await LoadedAsync("a\n1\n", new RecordingDestination());

        Assert.False(without.CanSaveMarkdown);
        Assert.True(with.CanSaveMarkdown);
    }

    [Fact]
    public async Task TheToolbar_FollowsIndexing()
    {
        using var vm = await LoadedAsync("a\n1\n");

        var toolbar = Assert.IsType<CsvToolbarViewModel>(vm.Toolbar);
        Assert.True(toolbar.IsIndexed);
        Assert.Same(toolbar, vm.Toolbar);
    }

    private sealed class RecordingDestination : IExportDestination
    {
        public string? SuggestedFileName { get; private set; }

        public string? Written { get; private set; }

        public Task SaveAsync(string suggestedFileName, Action<Stream> write)
        {
            SuggestedFileName = suggestedFileName;
            using var output = new MemoryStream();
            write(output);
            Written = Encoding.UTF8.GetString(output.ToArray());
            return Task.CompletedTask;
        }
    }
}
