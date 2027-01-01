using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Http;
using Argonaut.Engine.Indexing;
using Argonaut.Engine.Progress;
using Argonaut.Engine.Saving;
using Argonaut.Engine.Settings;
using Argonaut.Engine.Detection;
using Argonaut.Shell;
using Argonaut.Shell.Dialogs;
using Argonaut.Shell.Tabs;
using Argonaut.Tests.Engine.Http;
using Argonaut.Tests.Support;
using Argonaut.Ui.Documents;
using Argonaut.Ui.Documents.Navigation;
using Argonaut.Ui.Find;
using Argonaut.Ui.Progress;
using Argonaut.Ui.ViewModels;

namespace Argonaut.Tests.Shell;

/// <summary>Which tab an open goes to, and what closing tabs and the window asks.</summary>
public sealed class WindowTabsTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "ArgonautTestFiles", Guid.NewGuid().ToString("N"));
    private readonly SharedTabState shared;
    private readonly MainWindowViewModel window;
    private readonly List<string> asked = [];
    private Func<Task<UnsavedChangesChoice>> answer = () => Task.FromResult(UnsavedChangesChoice.Cancel);
    private RequestSaveChoice requestAnswer = RequestSaveChoice.Cancel;
    private Func<IByteOrigin, Task<IDocumentViewModel>> load = origin => Task.FromResult<IDocumentViewModel>(new EditableDocument(origin));
    private byte[]? clipboard;

    public WindowTabsTests()
    {
        Directory.CreateDirectory(tempDir);
        shared = new SharedTabState(SettingsStore.InMemory(), new ResponseStore(Responses));
        window = new MainWindowViewModel(shared.Settings, shared.Tabs, shared.SavedSources, CreateTab);
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); }
        catch { /* best-effort test cleanup */ }
    }

    private string Responses => Path.Combine(tempDir, "Responses");

    private DocumentTabViewModel CreateTab() => TestTabs.Create(shared.Settings, TestSchemas.Catalog(),
        readClipboardBytes: () => Task.FromResult(clipboard),
        documentLoader: (_, origin, _) => load(origin),
        askAboutUnsavedChanges: message =>
        {
            asked.Add(message);
            return answer();
        },
        askAboutRequest: _ => Task.FromResult(requestAnswer),
        progressBoard: new ProgressBoard(TimeProvider.System),
        lineEndings: new FakeLineEndingDetector(),
        responseDownloader: new ResponseDownloader(new FakeHttpFetcher(Encoding.UTF8.GetBytes("""{"a":1}"""), 4, true), Responses),
        openInNewTab: request => _ = window.OpenDocumentAsync(request),
        shared: shared);

    private string WriteFile(string name, string text = "one\ntwo\n")
    {
        string path = Path.Combine(tempDir, name);
        File.WriteAllText(path, text);
        return path;
    }

    private async Task<DocumentTabViewModel> OpenAsync(string name)
    {
        await window.OpenPathAsync(WriteFile(name));
        return window.ActiveTab;
    }

    private static void Edit(DocumentTabViewModel tab) => ((EditableDocument)tab.CurrentDocument!).HasUnsavedChanges = true;

    private string[] Labels => window.Tabs.Select(static tab => tab.Label).ToArray();

    [Fact]
    public async Task TheFirstFileTakesTheEmptyTab_AndTheNextGetsItsOwn()
    {
        Assert.False(window.ShowsTabStrip);

        var first = await OpenAsync("a.txt");
        Assert.Single(window.Tabs);
        Assert.False(window.ShowsTabStrip);

        var second = await OpenAsync("b.txt");

        Assert.Equal(["a.txt", "b.txt"], Labels);
        Assert.True(window.ShowsTabStrip);
        Assert.Same(second, window.ActiveTab);
        Assert.True(second.IsActive);
        Assert.False(first.IsActive);
        Assert.False(((EditableDocument)first.CurrentDocument!).Disposed);
    }

    [Fact]
    public async Task OpeningWhatIsAlreadyOpen_ShowsItsTab_WithoutReadingItAgain()
    {
        var first = await OpenAsync("a.txt");
        var document = first.CurrentDocument;
        await OpenAsync("b.txt");

        await window.OpenPathAsync(first.FilePath!);

        Assert.Equal(2, window.Tabs.Count);
        Assert.Same(first, window.ActiveTab);
        Assert.Same(document, first.CurrentDocument);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpeningAFileThatChangedOnDisk_ReadsItAgain_UnlessThatWouldLoseEdits(bool edited)
    {
        var tab = await OpenAsync("a.txt");
        var document = tab.CurrentDocument;
        if (edited)
            Edit(tab);
        WriteFile("a.txt", "longer than it was before");

        await window.OpenPathAsync(tab.FilePath!);

        Assert.Equal(edited, ReferenceEquals(document, tab.CurrentDocument));
        Assert.Single(window.Tabs);
        Assert.Empty(asked);
    }

    [Fact]
    public async Task AFileStillLoading_IsNotOpenedTwice()
    {
        var loading = new TaskCompletionSource<IDocumentViewModel>();
        load = _ => loading.Task;
        string path = WriteFile("a.txt");

        var first = window.OpenPathAsync(path);
        Assert.Equal(["a.txt"], Labels);
        var second = window.OpenPathAsync(path);

        Assert.Single(window.Tabs);
        loading.SetResult(new EditableDocument(new FileByteOrigin(path)));
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task SeveralFiles_OpenInATabEach()
    {
        await window.OpenPathsAsync([WriteFile("a.json", "{}"), WriteFile("b.json", "{}"), WriteFile("c.txt")]);

        Assert.Equal(["a.json", "b.json", "c.txt"], Labels);
        Assert.Equal("c.txt", window.ActiveTab.Label);
    }

    [Fact]
    public async Task TwoJsonFilesOnTheCommandLine_AreCompared_AndAnyOtherPairIsNot()
    {
        string a = WriteFile("a.json", "{}"), b = WriteFile("b.json", "{}"), c = WriteFile("c.txt");

        await window.OpenPathsAsync([a, c], comparesPair: true);
        Assert.Equal(["a.json", "c.txt"], Labels);

        await window.OpenPathsAsync([a, b], comparesPair: true);
        Assert.Equal(3, window.Tabs.Count);
        Assert.IsType<Argonaut.Features.Json.Diff.JsonDiffViewModel>(window.ActiveTab.CurrentDocument);
    }

    [Fact]
    public async Task AFileThatCannotBeOpened_LeavesNoTabBehind()
    {
        var first = await OpenAsync("a.txt");
        load = _ => throw new IOException("unreadable");

        await OpenAsync("b.txt");
        await window.OpenPathAsync(Path.Combine(tempDir, "missing.txt"));

        Assert.Same(first, Assert.Single(window.Tabs));
        Assert.Same(first, window.ActiveTab);
    }

    [Fact]
    public async Task ADocumentThatCameOutOfAnother_OpensBesideIt()
    {
        var first = await OpenAsync("a.txt");

        ((IDocumentNavigation)first).OpenDocument(new OpenDocumentRequest("inner"u8.ToArray(), "Decoded value", "the value"));
        await HeadlessUi.WaitUntilAsync(() => window.ActiveTab.Label == "Decoded value");

        Assert.Equal(["a.txt", "Decoded value"], Labels);
    }

    [Fact]
    public async Task ASavedRequestAlreadyOpen_ShowsItsTab()
    {
        await window.NewRequestAsync();
        var requesting = window.ActiveTab;
        requesting.RequestEditor!.UrlText = "https://x.test/a";
        await requesting.RequestEditor.SendAsync();
        await OpenAsync("a.txt");

        await window.OpenSavedSourceAsync(shared.SavedSources.Recent.Single(static row => !row.IsFile).Id);

        Assert.Same(requesting, window.ActiveTab);
        Assert.Equal(2, window.Tabs.Count);
    }

    [Fact]
    public async Task ClosingTheTabOnShow_ShowsItsNeighbour_AndTheLastTabStaysEmpty()
    {
        var a = await OpenAsync("a.txt");
        var b = await OpenAsync("b.txt");
        var c = await OpenAsync("c.txt");
        window.ActiveTab = b;
        var document = (EditableDocument)b.CurrentDocument!;

        await window.CloseTabAsync(b);
        Assert.Same(c, window.ActiveTab);
        Assert.True(document.Disposed);

        await window.CloseTabAsync(c);
        Assert.Same(a, window.ActiveTab);

        await window.CloseTabAsync(a);
        Assert.Same(a, Assert.Single(window.Tabs));
        Assert.True(a.IsUnused);
    }

    [Fact]
    public async Task ClosingABackgroundTab_LeavesTheOneOnShow()
    {
        var a = await OpenAsync("a.txt");
        var b = await OpenAsync("b.txt");

        await window.CloseTabAsync(a);

        Assert.Same(b, window.ActiveTab);
        Assert.Single(window.Tabs);
    }

    [Fact]
    public async Task ClosingAnEditedTab_ShowsItAndAsksOnce_HoweverOftenItIsPressed()
    {
        var edited = await OpenAsync("a.txt");
        await OpenAsync("b.txt");
        Edit(edited);
        var choice = new TaskCompletionSource<UnsavedChangesChoice>();
        answer = () => choice.Task;

        var first = window.CloseTabAsync(edited);
        var second = window.CloseTabAsync(edited);

        Assert.Same(edited, window.ActiveTab);
        Assert.Single(asked);
        choice.SetResult(UnsavedChangesChoice.Cancel);
        await Task.WhenAll(first, second);
        Assert.Equal(2, window.Tabs.Count);
    }

    [Fact]
    public async Task Quitting_AsksAboutEveryUnsavedTab_AndCancelStopsIt()
    {
        var a = await OpenAsync("a.txt");
        await OpenAsync("b.txt");
        var c = await OpenAsync("c.txt");
        Edit(a);
        Edit(c);
        var shown = new List<DocumentTabViewModel>();
        answer = () =>
        {
            shown.Add(window.ActiveTab);
            return Task.FromResult(UnsavedChangesChoice.Discard);
        };

        Assert.True(await window.MayLetGoOfAllAsync("quitting"));
        Assert.Equal([a, c], shown);

        answer = () => Task.FromResult(UnsavedChangesChoice.Cancel);
        asked.Clear();
        Assert.False(await window.MayLetGoOfAllAsync("quitting"));
        Assert.Single(asked);
    }

    [Fact]
    public async Task ARunningSave_HoldsItsTabAndTheWindow()
    {
        var saving = await OpenAsync("a.txt");
        await OpenAsync("b.txt");
        Edit(saving);
        var document = (EditableDocument)saving.CurrentDocument!;
        document.SaveFinishing = new TaskCompletionSource();
        var save = saving.SaveAsync();

        Assert.True(window.IsSaving);
        await window.CloseTabAsync(saving);
        Assert.Equal(2, window.Tabs.Count);
        Assert.False(await window.MayLetGoOfAllAsync("quitting"));

        // Nor may the window go while a document with nothing unsaved is being written elsewhere.
        document.HasUnsavedChanges = false;
        Assert.False(await window.MayLetGoOfAllAsync("quitting"));
        Assert.Empty(asked);

        document.SaveFinishing.SetResult();
        await save;
        Assert.False(window.IsSaving);
    }

    [Fact]
    public async Task ATabClosedWhileItsFileLoads_StaysClosed()
    {
        var first = await OpenAsync("a.txt");
        var loading = new TaskCompletionSource<IDocumentViewModel>();
        load = _ => loading.Task;
        string path = WriteFile("b.txt");
        var open = window.OpenPathAsync(path);

        await window.CloseTabAsync(window.ActiveTab);
        Assert.Same(first, Assert.Single(window.Tabs));

        var late = new EditableDocument(new FileByteOrigin(path));
        loading.SetResult(late);
        await open;
        Assert.True(late.Disposed);
        Assert.Same(first, Assert.Single(window.Tabs));
    }

    [Fact]
    public async Task Quitting_AsksAboutAnEditedRequest()
    {
        await window.NewRequestAsync();
        window.ActiveTab.RequestEditor!.UrlText = "https://x.test/a";

        Assert.True(window.HasUnsavedWork);
        Assert.False(await window.MayLetGoOfAllAsync("quitting"));

        requestAnswer = RequestSaveChoice.Discard;
        Assert.True(await window.MayLetGoOfAllAsync("quitting"));
    }

    [Fact]
    public async Task ATabKeepsItsOwnFindTerm()
    {
        var a = await OpenAsync("a.txt");
        a.FindTerm = "one";

        var b = await OpenAsync("b.txt");

        Assert.Equal("", b.FindTerm);
        Assert.Equal("one", a.FindTerm);
    }

    [Fact]
    public async Task CyclingGoesRoundAtBothEnds()
    {
        var a = await OpenAsync("a.txt");
        var b = await OpenAsync("b.txt");

        window.CycleTab(1);
        Assert.Same(a, window.ActiveTab);
        window.CycleTab(-1);
        Assert.Same(b, window.ActiveTab);
        window.ShowTabAt(0);
        Assert.Same(a, window.ActiveTab);
        window.ShowTabAt(7);
        Assert.Same(a, window.ActiveTab);
    }

    [Fact]
    public async Task AnEmptyClipboard_AddsNoTab()
    {
        await OpenAsync("a.txt");
        clipboard = null;

        await window.PasteAsync();

        Assert.Single(window.Tabs);
    }

    private sealed class EditableDocument(IByteOrigin origin) : ObservableObject, IDocumentViewModel, ISaveableDocument
    {
        private bool hasUnsavedChanges;

        public IByteOrigin? Origin { get; } = origin;
        public string FilePath => Origin!.LocationText();
        public string StatusDetail => "loaded";
        public IndexFailure? IndexFailure => null;
        public Task IndexingTask => Task.CompletedTask;
        public object? Toolbar => null;
        public bool CanSave => true;
        public bool Disposed { get; private set; }

        public bool HasUnsavedChanges
        {
            get => hasUnsavedChanges;
            set => SetField(ref hasUnsavedChanges, value);
        }

        public ISearchNavigator? CreateSearchNavigator() => null;
        public bool CanHandleFileType(FileTypeDetector.FileKind fileType) => true;
        /// <summary>Holds a save part way through until completed.</summary>
        public TaskCompletionSource? SaveFinishing { get; set; }

        public async Task<DocumentSaveResult> SaveAsync(IByteOrigin destination, IFileReplacer replacer, IProgressReporter? progress,
            CancellationToken stopping)
        {
            if (SaveFinishing is { } finishing)
                await finishing.Task;
            HasUnsavedChanges = false;
            return DocumentSaveResult.Saved;
        }

        public void Dispose() => Disposed = true;
    }
}
