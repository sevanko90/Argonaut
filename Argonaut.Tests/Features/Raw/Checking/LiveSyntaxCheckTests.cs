using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Checking;
using Argonaut.Engine.Saving;
using Argonaut.Features.Json.Checking;
using Argonaut.Features.Raw;
using Argonaut.Features.Raw.Editing;
using Argonaut.Features.Xml.Checking;
using Argonaut.Ui.Documents;
using Avalonia.Controls;
using Avalonia.Interactivity;
using static Argonaut.Tests.Support.HeadlessUi;

namespace Argonaut.Tests.Features.Raw.Checking;

public sealed class LiveSyntaxCheckTests : IDisposable
{
    private static readonly ISyntaxChecker[] Languages = [new JsonSyntaxChecker(), new XmlSyntaxChecker()];

    private readonly string tempDir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "ArgonautTestFiles", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(this.tempDir, recursive: true); }
        catch { /* best-effort test cleanup */ }
    }

    private static async Task<RawViewModel> EditingAsync(IByteOrigin origin, params ISyntaxChecker[] checkers)
    {
        var vm = new RawViewModel(new RawViewSettings(), syntaxCheckers: checkers, syntaxCheckPause: TimeSpan.FromMilliseconds(1));
        await vm.LoadAsync(origin);
        await vm.IndexingTask;
        vm.SetEditing(true);
        return vm;
    }

    private static MemoryByteOrigin Pasted(string text) => new(Encoding.UTF8.GetBytes(text), "Pasted text");

    [Fact]
    public async Task TheAnswerFollowsTheEdits()
    {
        using var vm = await EditingAsync(Pasted("{\n  \"a\": 1\n  \"b\": 2\n}"), Languages);
        await WaitUntilAsync(() => vm.SyntaxCheck is not null);

        Assert.Equal("JSON", vm.SyntaxCheck!.Language);
        Assert.Equal(3, vm.SyntaxCheck.Problem!.Line);
        Assert.DoesNotContain("LineNumber", vm.SyntaxCheck.Problem.Message);

        vm.GoToSyntaxProblem();
        Assert.Equal(13, vm.Caret!.Caret.Offset);

        vm.Caret.PlaceAt(10);
        vm.TypeText(",");
        await WaitUntilAsync(() => vm.SyntaxCheck is { Problem: null });

        vm.Undo();
        await WaitUntilAsync(() => vm.SyntaxCheck is { Problem: not null });

        vm.SetEditing(false);
        Assert.Null(vm.SyntaxCheck);
    }

    [Fact]
    public async Task ALargeDocument_IsCheckedOnlyWhenAsked()
    {
        using var vm = new RawViewModel(new RawViewSettings(), syntaxCheckers: Languages, syntaxCheckPause: TimeSpan.FromMilliseconds(1)) { MaxLiveCheckBytes = 4 };
        await vm.LoadAsync(Pasted("[1, 2}"));
        await vm.IndexingTask;
        Assert.False(vm.OffersSyntaxCheck);

        vm.SetEditing(true);
        Assert.True(vm.OffersSyntaxCheck);
        Assert.Equal("Check JSON", vm.SyntaxText);

        vm.CheckSyntaxNow();
        Assert.Equal("Checking JSON…", vm.SyntaxText);
        await WaitUntilAsync(() => vm.HasSyntaxProblem);
        Assert.False(vm.OffersSyntaxCheck);

        vm.TypeText(" ");
        Assert.Equal("Check JSON", vm.SyntaxText);
    }

    [Fact]
    public async Task TheStatusGutter_SaysValid_OrGoesToTheLineThatIsNot()
    {
        using var vm = await EditingAsync(Pasted("{\n\"a\": 1\n\"b\": 2\n}"), Languages);
        var view = new RawView { DataContext = vm };
        var window = new Window { Width = 1200, Height = 400, Content = view };
        window.Show();
        await WaitUntilAsync(() => vm.HasSyntaxProblem);
        window.UpdateLayout();

        var problem = view.FindControl<Button>("SyntaxProblemButton")!;
        var valid = view.FindControl<StackPanel>("SyntaxValid")!;
        Assert.True(problem.IsVisible && problem.Bounds.Width > 0);
        Assert.False(valid.IsVisible);
        Assert.Equal("JSON, line 3", vm.SyntaxText);

        problem.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("{\n\"a\": 1\n".Length, vm.Caret!.Caret.Offset);

        vm.TypeText(",");
        await WaitUntilAsync(() => vm.IsSyntaxValid);
        Assert.True(valid.IsVisible);
        Assert.False(problem.IsVisible);
        window.Close();
    }

    [Theory]
    [InlineData("<a>\n<b></a>", "XML", 2L)]
    [InlineData("<a><b/></a>", "XML", null)]
    [InlineData("[1, 2,] // fine", "JSON", null)]
    public async Task EachLanguageIsRecognisedByItsText(string text, string language, long? line)
    {
        using var vm = await EditingAsync(Pasted(text), Languages);
        await WaitUntilAsync(() => vm.SyntaxCheck is not null);

        Assert.Equal((language, line), (vm.SyntaxCheck!.Language, vm.SyntaxCheck.Problem?.Line));
    }

    [Theory]
    [InlineData("a.json", "nonsense", "JSON")]
    [InlineData("a.ndjson", "{}", null)]
    [InlineData("a.ini", "[section]\n", null)]
    [InlineData("a.config", "<configuration/>", "XML")]
    [InlineData("a.html", "<p>", null)]
    [InlineData(null, "plain text", null)]
    public void TheNameDecides_AndTheTextWhenItSaysNothing(string? name, string text, string? expected) =>
        Assert.Equal(expected, Languages.FirstOrDefault(checker => checker.Recognises(name, Encoding.UTF8.GetBytes(text)))?.DisplayName);

    [Fact]
    public void AFrozenDocument_IsNotChangedByLaterEdits()
    {
        var random = new Random(7);
        var table = new RawPieceTable(new MemoryByteSource(Encoding.UTF8.GetBytes(new string('o', 200))));
        var taken = new List<(IByteSource Frozen, byte[] Expected)>();
        for (int i = 0; i < 400; i++)
        {
            long at = random.NextInt64(table.AvailableLength + 1);
            if (random.Next(3) == 0)
                table.Delete(at, Math.Min(random.Next(5), table.AvailableLength - at));
            else
                table.Insert(at, Encoding.UTF8.GetBytes(i.ToString()));

            taken.Add((table.Freeze(), Read(table)));
        }

        Assert.All(taken, pair => Assert.Equal(pair.Expected, Read(pair.Frozen)));

        static byte[] Read(IByteSource source)
        {
            var bytes = new byte[source.AvailableLength];
            Assert.Equal(bytes.Length, source.CopyTo(0, bytes));
            return bytes;
        }
    }

    /// <summary>Closing the document releases its bytes, so nothing may still be reading them.</summary>
    [Fact]
    public async Task Closing_WaitsForTheCheckToLetGo()
    {
        var checker = new LingeringChecker();
        var vm = await EditingAsync(Pasted("{}"), checker);
        await WaitUntilAsync(() => checker.IsReading);

        vm.Dispose();

        Assert.False(checker.IsReading);
    }

    /// <summary>Windows cannot replace a file that is still mapped, and an unmapped one cannot be
    /// read. A save that fails leaves the edits open, so they are checked again.</summary>
    [Fact]
    public async Task Saving_WaitsForTheCheckToLetGo_AndAFailedOneChecksAgain()
    {
        string path = Path.Combine(this.tempDir, "doc.json");
        File.WriteAllText(path, "{}");
        var origin = new FileByteOrigin(path);
        var checker = new LingeringChecker();
        using var vm = await EditingAsync(origin, checker);
        await WaitUntilAsync(() => checker.IsReading);

        bool? readingAtCommit = null;
        var result = await vm.SaveAsync(origin, new FailingReplacer(() => readingAtCommit = checker.IsReading), null, CancellationToken.None);

        Assert.Equal(DocumentSaveOutcome.NotSaved, result.Outcome);
        Assert.False(readingAtCommit);
        await WaitUntilAsync(() => checker.IsReading);
    }

    /// <summary>Reads until stopped, and then for a while longer.</summary>
    private sealed class LingeringChecker : ISyntaxChecker
    {
        private int reading;

        public bool IsReading => Volatile.Read(ref this.reading) > 0;

        public string DisplayName => "Lingering";

        public bool Recognises(string? fileName, ReadOnlySpan<byte> start) => true;

        public SyntaxProblem? FindProblem(IByteSource document, CancellationToken stopping)
        {
            Interlocked.Increment(ref this.reading);
            stopping.WaitHandle.WaitOne();
            Thread.Sleep(400);
            Interlocked.Decrement(ref this.reading);
            return null;
        }
    }

    private sealed class FailingReplacer(Action beforeFailing) : IFileReplacer
    {
        public StagedFile Stage(IByteOrigin destination, long contentLength) =>
            new Wrapper(SiblingFileReplacer.ForCurrentPlatform().Stage(destination, contentLength), beforeFailing);

        private sealed class Wrapper(StagedFile inner, Action beforeFailing) : StagedFile
        {
            public override Stream Content => inner.Content;
            public override string Location => inner.Location;
            public override void Seal() => inner.Seal();
            public override void KeepStagedContent() => inner.KeepStagedContent();
            public override void Dispose() => inner.Dispose();

            public override void Commit()
            {
                beforeFailing();
                throw new IOException("The file is in use by another process.");
            }
        }
    }
}
