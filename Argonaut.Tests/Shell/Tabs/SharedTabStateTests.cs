using System.Runtime.CompilerServices;
using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Http;
using Argonaut.Engine.Indexing;
using Argonaut.Engine.Progress;
using Argonaut.Engine.Saving;
using Argonaut.Engine.Settings;
using Argonaut.Shell.CommandLine;
using Argonaut.Shell.Dialogs;
using Argonaut.Shell.Tabs;
using Argonaut.Tests.Engine.Http;
using Argonaut.Tests.Support;
using Argonaut.Ui.Documents;
using Argonaut.Ui.Find;
using Argonaut.Ui.Progress;
using Argonaut.Ui.ViewModels;

namespace Argonaut.Tests.Shell.Tabs;

/// <summary>Two tabs over the same shared state: what one does must not pull a file or a response
/// from under the other, and a closed tab must leave nothing behind.</summary>
public sealed class SharedTabStateTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "ArgonautTestFiles", Guid.NewGuid().ToString("N"));
    private readonly SharedTabState shared;
    private readonly List<string> failures = [];

    public SharedTabStateTests()
    {
        Directory.CreateDirectory(tempDir);
        shared = new SharedTabState(SettingsStore.InMemory(), new ResponseStore(ResponsesFolder));
    }

    public void Dispose()
    {
        try { Directory.Delete(tempDir, recursive: true); }
        catch { /* best-effort test cleanup */ }
    }

    private string ResponsesFolder => Path.Combine(tempDir, "Responses");

    private string[] ResponseFiles() => Directory.Exists(ResponsesFolder) ? Directory.GetFiles(ResponsesFolder) : [];

    private string WriteFile(string name = "notes.txt")
    {
        string path = Path.Combine(tempDir, name);
        File.WriteAllText(path, "one\ntwo\nthree\n");
        return path;
    }

    private DocumentTabViewModel Tab(Func<IByteOrigin, Task<IDocumentViewModel>>? load = null, Func<string, Task<UnsavedChangesChoice>>? ask = null,
        string? saveAs = null)
        => TestTabs.Create(shared.Settings, TestSchemas.Catalog(),
            askAboutUnsavedChanges: ask,
            documentLoader: (_, origin, _) => load?.Invoke(origin) ?? Task.FromResult<IDocumentViewModel>(new EditedDocument(origin)),
            pickSaveDestination: _ => Task.FromResult(saveAs),
            reportFailure: message =>
            {
                failures.Add(message);
                return Task.CompletedTask;
            },
            progressBoard: new ProgressBoard(TimeProvider.System),
            lineEndings: new FakeLineEndingDetector(),
            responseDownloader: new ResponseDownloader(new FakeHttpFetcher(Encoding.UTF8.GetBytes("""{"a":1}"""), 4, true), ResponsesFolder),
            shared: shared);

    private static async Task SendAsync(DocumentTabViewModel tab, string url)
    {
        await tab.NewRequestAsync();
        tab.RequestEditor!.UrlText = url;
        await tab.RequestEditor.SendAsync();
    }

    [Fact]
    public async Task SavingOverAFileAnotherTabHasOpen_IsRefused_UntilThatTabCloses()
    {
        string path = WriteFile();
        var saving = Tab();
        var reading = Tab();
        await saving.OpenPathAsync(path);
        await reading.OpenPathAsync(path);
        var document = Assert.IsType<EditedDocument>(saving.CurrentDocument);
        document.HasUnsavedChanges = true;

        Assert.False(await saving.SaveAsync());

        Assert.Empty(document.SavedTo);
        Assert.Contains("open in another tab", Assert.Single(failures));

        reading.Dispose();
        Assert.True(await saving.SaveAsync());
        Assert.Single(document.SavedTo);
    }

    [Fact]
    public async Task SavingOverAFileAnotherTabShowsPartOf_IsRefused_NamingThePart()
    {
        string path = WriteFile();
        var saving = Tab();
        var reading = Tab();
        await saving.OpenPathAsync(path);
        await reading.OpenByteExcerptAsync(path, new ByteSpan(4, 6));
        Assert.True(reading.IsExcerpt);
        ((EditedDocument)saving.CurrentDocument!).HasUnsavedChanges = true;

        Assert.False(await saving.SaveAsync());

        Assert.Contains(reading.ExcerptDescription, Assert.Single(failures));
    }

    [Fact]
    public async Task SavingAsAFileAnotherTabHasOpen_IsRefused()
    {
        string path = WriteFile();
        string other = WriteFile("other.txt");
        var saving = Tab(saveAs: other);
        var reading = Tab();
        await saving.OpenPathAsync(path);
        await reading.OpenPathAsync(other);

        Assert.False(await saving.SaveAsAsync());

        Assert.Empty(((EditedDocument)saving.CurrentDocument!).SavedTo);
    }

    [Fact]
    public async Task SavingOverAFileAnotherTabIsStillOpening_IsRefused()
    {
        string path = WriteFile();
        var loading = new TaskCompletionSource<IDocumentViewModel>();
        var saving = Tab();
        var opening = Tab(load: _ => loading.Task);
        await saving.OpenPathAsync(path);
        ((EditedDocument)saving.CurrentDocument!).HasUnsavedChanges = true;
        var open = opening.OpenPathAsync(path);

        Assert.False(await saving.SaveAsync());

        loading.SetResult(new EditedDocument(new FileByteOrigin(path)));
        await open;
    }

    [Fact]
    public async Task AFileAnotherTabIsSaving_IsNotOpened_UntilTheSaveEnds()
    {
        string path = WriteFile();
        var saving = Tab();
        var opening = Tab();
        await saving.OpenPathAsync(path);
        var document = (EditedDocument)saving.CurrentDocument!;
        document.HasUnsavedChanges = true;
        document.SaveHeld = new TaskCompletionSource();
        var save = saving.SaveAsync();

        await opening.OpenPathAsync(path);
        await opening.OpenByteExcerptAsync(path, new ByteSpan(4, 6));
        Assert.False(opening.IsFileOpen);

        document.SaveHeld.SetResult();
        Assert.True(await save);
        await opening.OpenPathAsync(path);
        Assert.True(opening.IsFileOpen);
    }

    /// <summary>The save starts while the other tab is still asking about unsaved changes, so a check made only when the open was asked for would miss it.</summary>
    [Fact]
    public async Task AFileWhoseSaveStartedDuringAQuestion_IsNotOpened()
    {
        string path = WriteFile();
        string other = WriteFile("other.txt");
        var answer = new TaskCompletionSource<UnsavedChangesChoice>();
        var saving = Tab();
        var opening = Tab(ask: _ => answer.Task);
        await saving.OpenPathAsync(path);
        await opening.OpenPathAsync(other);
        var shown = opening.CurrentDocument;
        ((EditedDocument)shown!).HasUnsavedChanges = true;
        var document = (EditedDocument)saving.CurrentDocument!;
        document.HasUnsavedChanges = true;
        document.SaveHeld = new TaskCompletionSource();

        var open = opening.OpenPathAsync(path);
        var save = saving.SaveAsync();
        answer.SetResult(UnsavedChangesChoice.Discard);
        await open;

        Assert.Same(shown, opening.CurrentDocument);
        document.SaveHeld.SetResult();
        Assert.True(await save);
    }

    [Fact]
    public async Task AKeptResponseOpenInAnotherTab_OutlivesItsEntry_UntilThatTabCloses()
    {
        var showing = Tab();
        var removing = Tab();
        await SendAsync(showing, "https://x.test/a");
        string id = Assert.Single(shared.SavedSources.Recent).Id;

        removing.SavedSources.Remove(id);

        Assert.Single(ResponseFiles());
        showing.Dispose();
        Assert.Empty(ResponseFiles());
    }

    [Fact]
    public async Task ClearingKeptResponses_DeletesTheClosedOnes_AndSparesEveryOpenOne()
    {
        var closed = Tab();
        await SendAsync(closed, "https://x.test/closed");
        closed.Dispose();
        var first = Tab();
        var second = Tab();
        await SendAsync(first, "https://x.test/first");
        await SendAsync(second, "https://x.test/second");
        Assert.Equal(3, ResponseFiles().Length);

        shared.SavedSources.ClearKeptResponses();

        Assert.Equal(new[] { first.OpenResponse!.ResponsePath, second.OpenResponse!.ResponsePath }.Order(), ResponseFiles().Order());
    }

    [Fact]
    public async Task ANewTab_LeavesTheResponsesOfOthersAlone()
    {
        var showing = Tab();
        await SendAsync(showing, "https://x.test/a");
        shared.SavedSources.ClearKeptResponses();

        _ = Tab();

        Assert.True(File.Exists(showing.OpenResponse!.ResponsePath));
    }

    [Fact]
    public async Task ADisposedTab_IsCollected_ThoughWhatItSharedLivesOn()
    {
        var closed = await OpenAndDisposeAsync(WriteFile());

        await HeadlessUi.WaitUntilAsync(() =>
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            return !closed.IsAlive;
        });
        Assert.Empty(shared.Tabs.All);
        GC.KeepAlive(shared.LineNumbers);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<WeakReference> OpenAndDisposeAsync(string path)
    {
        var tab = Tab();
        await tab.OpenPathAsync(path);
        tab.Dispose();
        return new WeakReference(tab);
    }

    /// <summary>A document that can be saved, and can hold its save until the test lets it end.</summary>
    private sealed class EditedDocument(IByteOrigin origin) : ObservableObject, IDocumentViewModel, ISaveableDocument
    {
        private bool hasUnsavedChanges;

        public IByteOrigin? Origin { get; private set; } = origin;

        public string FilePath => Origin!.LocationText();

        public string StatusDetail => "loaded";

        public IndexFailure? IndexFailure => null;

        public Task IndexingTask => Task.CompletedTask;

        public object? Toolbar => null;

        public bool CanSave => true;

        public bool HasUnsavedChanges
        {
            get => hasUnsavedChanges;
            set => SetField(ref hasUnsavedChanges, value);
        }

        public TaskCompletionSource? SaveHeld { get; set; }

        public List<IByteOrigin> SavedTo { get; } = [];

        public ISearchNavigator? CreateSearchNavigator() => null;

        public bool CanHandleFileType(FileTypeDetector.FileKind fileType) => true;

        public async Task<DocumentSaveResult> SaveAsync(IByteOrigin destination, IFileReplacer replacer, IProgressReporter? progress,
            CancellationToken stopping)
        {
            SavedTo.Add(destination);
            if (SaveHeld is { } held)
                await held.Task;

            Origin = destination;
            HasUnsavedChanges = false;
            return DocumentSaveResult.Saved;
        }

        public void Dispose()
        {
        }
    }
}
