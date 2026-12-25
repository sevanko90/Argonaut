using Argonaut.Shell.Dialogs;
using Argonaut.Tests.Engine.Http;
using Argonaut.Engine.Http;
using System.Text;
using Argonaut.Tests.Support;
using System.Threading;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Indexing;
using Argonaut.Engine.Search;
using Argonaut.Engine.Selection;
using Argonaut.Engine.Settings;
using Argonaut.Shell;
using Argonaut.Shell.CommandLine;
using Argonaut.Ui.Documents;
using Argonaut.Ui.Find;
using Argonaut.Ui.Notifications;
using Argonaut.Ui.ViewModels;

namespace Argonaut.Tests.Shell;

/// <summary>
/// Exercises the shell's open/close lifecycle in isolation: the staleness guard and the
/// document-disposal contract (the crash/leak the code-behind's request-id juggling used to
/// guard by hand), status mirroring, and the close semantics. Documents are lightweight
/// fakes injected through the view model's DocumentLoader seam, so no real memory mapping,
/// indexing, or UI dispatcher is involved. Settings live in an in-memory store per test.
/// </summary>
public sealed class MainWindowViewModelTests : IDisposable
{
    private readonly string tempDir;

    public MainWindowViewModelTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "ArgonautTestFiles", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        TryDelete(tempDir);
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch { /* best-effort test cleanup */ }
    }

    /// <summary>Writes a valid single-line JSON file so FileTypeDetector classifies it (the
    /// fake loader ignores the detected kind, but OpenPathAsync still runs detection).</summary>
    private string WriteJsonFile(string name = "doc.json")
    {
        string path = Path.Combine(tempDir, name);
        File.WriteAllText(path, "{\"a\":1}");
        return path;
    }

    private sealed class FakeNavigator : ISearchNavigator
    {
        public ScanTarget ScanTarget => throw new NotSupportedException();
        public void SetHighlightTerm(string? term) { }
        public Task RevealAsync(SearchMatch match, CancellationToken ct) => Task.CompletedTask;

        /// <summary>No session behind this fake, so nothing ever tears down. Stated explicitly
        /// because ISearchNavigator deliberately gives this member no default - see its remarks.</summary>
        public CancellationToken DocumentTearingDown => default;
    }

    private sealed class FakeDocument : ObservableObject, IDocumentViewModel
    {
        private string status = "loaded";
        private IndexFailure? indexFailure;

        public IByteOrigin? Origin { get; init; }

        public string FilePath { get; init; } = string.Empty;

        public string StatusDetail
        {
            get => status;
            set => SetField(ref status, value);
        }

        public IndexFailure? IndexFailure
        {
            get => indexFailure;
            set => SetField(ref indexFailure, value);
        }

        public bool HasSearchNavigator { get; init; } = true;

        public bool Disposed { get; private set; }

        /// <summary>Lets a test hold indexing "running" and finish it on demand, to drive the
        /// shell's hand-back of the status line (see IDocumentViewModel.IndexingTask). No
        /// RunContinuationsAsynchronously, so SetResult runs the shell's continuation inline and
        /// the test needs no polling to observe the hand-back.</summary>
        public TaskCompletionSource Indexing { get; } = new();

        public Task IndexingTask => Indexing.Task;

        public object? Toolbar { get; init; }

        public ISearchNavigator? CreateSearchNavigator() => HasSearchNavigator ? new FakeNavigator() : null;

        /// <summary>
        /// Returns true if the VM can process the specified file type
        /// </summary>
        /// <param name="fileType">Type of file to query</param>
        /// <returns>True if the view model can process the specified file type</returns>
        public bool CanHandleFileType(FileTypeDetector.FileKind fileType)
        {
            return true; // fake, can handle anything
        }

        public void Dispose() => Disposed = true;
    }

    private static MainWindowViewModel CreateViewModel(MainWindowViewModel.DocumentLoader loader, ISettingsStore? settings = null,
        ILineEndingDetector? lineEndings = null)
        => new(settings ?? SettingsStore.InMemory(), TestSchemas.Catalog(), _ => Task.FromResult(true), documentLoader: loader,
            lineEndings: lineEndings);

    /// <summary>The shell logs through the log it is given - here, that a path that does not
    /// exist was turned away.</summary>
    [Fact]
    public async Task OpenPath_MissingFile_IsLoggedToTheGivenLog()
    {
        var log = new RecordingDiagnosticLog();
        var vm = new MainWindowViewModel(SettingsStore.InMemory(), TestSchemas.Catalog(), _ => Task.FromResult(true),
            documentLoader: (_, _, _) => throw new InvalidOperationException("nothing should load"), log: log);
        string missing = Path.Combine(tempDir, "missing.json");

        await vm.OpenPathAsync(missing);

        Assert.Contains(log.Lines, line => line.Contains("File.Exists false") && line.Contains(missing));
    }

    [Fact]
    public async Task OpenPath_PublishesDocument_AndMirrorsStatus()
    {
        string path = WriteJsonFile();
        var document = new FakeDocument { FilePath = path, StatusDetail = "42 rows" };
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(document));

        await vm.OpenPathAsync(path);

        Assert.Same(document, vm.CurrentDocument);
        Assert.True(vm.IsFileOpen);
        Assert.Equal(path, vm.FilePath);
        Assert.Equal(Path.GetFileName(path), vm.FileName);
        Assert.Equal("Argonaut — " + Path.GetFileName(path), vm.Title);
        Assert.Equal(DocumentStatusLine.Compose(path, "42 rows"), vm.StatusText);
    }

    [Fact]
    public async Task OpenPath_UnidentifiedFile_RoutesToTheLoaderAndPublishes()
    {
        // Plain prose: no JSON start token and no delimiters, so detection yields
        // Unidentified - which must now reach the loader (raw viewer) instead of being
        // silently abandoned.
        string path = Path.Combine(tempDir, "notes.txt");
        File.WriteAllText(path, "hello world\nno structure here\n");

        FileTypeDetector.FileKind? seenKind = null;
        var document = new FakeDocument { FilePath = path };
        var vm = CreateViewModel((kind, _, _) =>
        {
            seenKind = kind;
            return Task.FromResult<IDocumentViewModel>(document);
        });

        await vm.OpenPathAsync(path);

        Assert.Equal(FileTypeDetector.FileKind.Unidentified, seenKind);
        Assert.Same(document, vm.CurrentDocument);
        Assert.True(vm.IsFileOpen);
    }

    [Fact]
    public async Task DocumentStatusChange_UpdatesShellStatus()
    {
        string path = WriteJsonFile();
        var document = new FakeDocument { FilePath = path };
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(document));
        await vm.OpenPathAsync(path);

        document.StatusDetail = "indexing failed";

        Assert.Equal(DocumentStatusLine.Compose(path, "indexing failed"), vm.StatusText);
    }

    [Fact]
    public async Task StatusMirror_StopsAfterDocumentReplaced()
    {
        string pathA = WriteJsonFile("a.json");
        string pathB = WriteJsonFile("b.json");
        var docA = new FakeDocument { FilePath = pathA };
        var docB = new FakeDocument { FilePath = pathB, StatusDetail = "B loaded" };

        var vm = CreateViewModel((_, origin, _) =>            Task.FromResult<IDocumentViewModel>(origin.FilePathOf() == pathA ? docA : docB));

        await vm.OpenPathAsync(pathA);
        await vm.OpenPathAsync(pathB);

        // The outgoing document is no longer mirrored once replaced.
        docA.StatusDetail = "stale update";
        Assert.Equal(DocumentStatusLine.Compose(pathB, "B loaded"), vm.StatusText);
    }

    [Fact]
    public async Task StaleOpen_DisposesLoser_AndKeepsWinner()
    {
        string pathA = WriteJsonFile("a.json");
        string pathB = WriteJsonFile("b.json");
        var docA = new FakeDocument { FilePath = pathA };
        var docB = new FakeDocument { FilePath = pathB };
        var gateA = new TaskCompletionSource<IDocumentViewModel>();
        var gateB = new TaskCompletionSource<IDocumentViewModel>();

        var vm = CreateViewModel((_, origin, _) => origin.FilePathOf() == pathA ? gateA.Task : gateB.Task);

        // Both opens suspend at the loader await; the second bumps the request id, so the
        // first is now stale even though its load finishes last.
        var openA = vm.OpenPathAsync(pathA);
        var openB = vm.OpenPathAsync(pathB);

        gateB.SetResult(docB);
        await openB;
        gateA.SetResult(docA);
        await openA;

        Assert.True(docA.Disposed, "the superseded document must be disposed (else its mapping leaks)");
        Assert.False(docB.Disposed);
        Assert.Same(docB, vm.CurrentDocument);
    }

    [Fact]
    public async Task CloseFile_DisposesDocument_BeforeSwap_AndResetsState()
    {
        string path = WriteJsonFile();
        var document = new FakeDocument { FilePath = path };
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(document));
        await vm.OpenPathAsync(path);

        await vm.CloseFileAsync();

        // The shell disposes the outgoing document before clearing CurrentDocument, so its
        // mmap-backed collections are already empty when Avalonia's swap walks them.
        Assert.True(document.Disposed);
        Assert.Null(vm.CurrentDocument);
        Assert.False(vm.IsFileOpen);
        Assert.Null(vm.FilePath);
        Assert.Equal("No file loaded", vm.StatusText);
    }

    [Fact]
    public async Task OpenSecondFile_DisposesOutgoingDocument()
    {
        string pathA = WriteJsonFile("a.json");
        string pathB = WriteJsonFile("b.json");
        var docA = new FakeDocument { FilePath = pathA };
        var docB = new FakeDocument { FilePath = pathB };
        var vm = CreateViewModel((_, origin, _) =>            Task.FromResult<IDocumentViewModel>(origin.FilePathOf() == pathA ? docA : docB));

        await vm.OpenPathAsync(pathA);
        await vm.OpenPathAsync(pathB);

        Assert.True(docA.Disposed, "the replaced document must be disposed before the swap");
        Assert.False(docB.Disposed);
        Assert.Same(docB, vm.CurrentDocument);
    }

    [Fact]
    public async Task FailedLoad_LeavesNoDocument_AndReportsFailure()
    {
        string path = WriteJsonFile();
        var vm = CreateViewModel((_, _, _) =>
            Task.FromException<IDocumentViewModel>(new InvalidDataException("boom")));

        await vm.OpenPathAsync(path);

        Assert.Null(vm.CurrentDocument);
        Assert.False(vm.IsFileOpen);
        Assert.Contains("failed to open", vm.StatusText);
    }

    [Fact]
    public async Task TogglePin_MovesASourceFromRecentToPinnedAndBack()
    {
        string path = WriteJsonFile();
        var document = new FakeDocument { FilePath = path };
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(document));
        await vm.OpenPathAsync(path);
        string id = Assert.Single(vm.RecentSources).Id;

        vm.TogglePin(id);

        Assert.True(Assert.Single(vm.PinnedSources).IsPinned);
        Assert.Empty(vm.RecentSources);

        vm.TogglePin(id);

        Assert.Empty(vm.PinnedSources);
        Assert.Equal(id, Assert.Single(vm.RecentSources).Id);
    }

    [Fact]
    public async Task PinnedSources_SurviveReopeningTheSettings()
    {
        var settings = SettingsStore.InMemory();
        var sealer = new AesGcmSettingsSealer(new MemorySealingKeyStore());
        string path = WriteJsonFile();
        var first = new MainWindowViewModel(settings, TestSchemas.Catalog(), _ => Task.FromResult(true),
            documentLoader: (_, _, _) => Task.FromResult<IDocumentViewModel>(new FakeDocument { FilePath = path }), settingsSealer: sealer);
        await first.OpenPathAsync(path);
        first.TogglePin(Assert.Single(first.RecentSources).Id);

        var reopened = new MainWindowViewModel(settings, TestSchemas.Catalog(), _ => Task.FromResult(true),
            documentLoader: (_, _, _) => throw new InvalidOperationException(), settingsSealer: sealer);

        var pinned = Assert.Single(reopened.PinnedSources);
        Assert.Equal(Path.GetFileName(path), pinned.Name);
        Assert.Equal(Path.GetFullPath(path), pinned.LocationText);
        Assert.Null(pinned.Pill);
    }

    [Fact]
    public async Task OpenPath_AddsToRecentSources()
    {
        string path = WriteJsonFile();
        var document = new FakeDocument { FilePath = path };
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(document));

        await vm.OpenPathAsync(path);

        Assert.Equal(Path.GetFullPath(path), Assert.Single(vm.RecentSources).LocationText);
    }

    [Fact]
    public async Task OpenSavedSource_OpensItsFileAgain()
    {
        string path = WriteJsonFile();
        var opened = new List<IByteOrigin>();
        var vm = CreateViewModel((_, origin, _) =>
        {
            opened.Add(origin);
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { FilePath = path, Origin = origin });
        });
        await vm.OpenPathAsync(path);
        await vm.CloseFileAsync();

        vm.OpenSavedSource(Assert.Single(vm.RecentSources).Id);
        await WaitUntil(() => opened.Count == 2);

        Assert.Equal(Path.GetFullPath(path), opened[1].FilePathOf());
    }

    [Fact]
    public async Task RenameSavedSource_ChangesTheRowsName()
    {
        string path = WriteJsonFile();
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(new FakeDocument { FilePath = path }));
        await vm.OpenPathAsync(path);

        vm.RenameSavedSource(Assert.Single(vm.RecentSources).Id, "Orders");

        Assert.Equal("Orders", Assert.Single(vm.RecentSources).Name);
    }

    [Fact]
    public async Task ASavedFileThatIsGone_OffersToRemoveIt_AndKeepsItOtherwise()
    {
        string path = WriteJsonFile();
        // A real count may still hold the file when the close returns (it stops, unjoined), and
        // Windows refuses to delete a file that is open.
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(new FakeDocument { FilePath = path }),
            lineEndings: new FakeLineEndingDetector());
        await vm.OpenPathAsync(path);
        await vm.CloseFileAsync();
        File.Delete(path);
        string id = Assert.Single(vm.RecentSources).Id;

        var offered = new List<(string Message, ToastAction Action)>();
        void Capture(string message, ToastAction action) => offered.Add((message, action));
        ToastService.ActionRequested += Capture;
        try
        {
            vm.OpenSavedSource(id);
        }
        finally
        {
            ToastService.ActionRequested -= Capture;
        }

        var (message, action) = Assert.Single(offered);
        Assert.Contains(Path.GetFileName(path), message);
        Assert.Equal(MainWindowViewModel.RemoveFromListLabel, action.Label);
        Assert.Single(vm.RecentSources);

        action.Run();

        Assert.Empty(vm.RecentSources);
    }

    [Fact]
    public async Task TheFontToggle_IsOff_InAViewThatIsAlwaysMonospaced()
    {
        string path = WriteJsonFile();
        var vm = CreateViewModel(async (kind, origin, _) =>
        {
            if (kind != FileTypeDetector.FileKind.Hex)
                return new FakeDocument { FilePath = path, Origin = origin };

            var hex = new Argonaut.Features.Hex.HexViewModel();
            await hex.LoadAsync(origin);
            return hex;
        });

        await vm.OpenPathAsync(path, FileTypeDetector.FileKind.Hex);
        var before = vm.ContentFontMode;
        Assert.False(vm.CanChooseContentFont);
        vm.ToggleContentFont();
        Assert.Equal(before, vm.ContentFontMode);

        await vm.SwitchViewAsync(FileTypeDetector.FileKind.Unidentified);
        Assert.True(vm.CanChooseContentFont);
    }

    private MainWindowViewModel RevealShell(RecordingSystemLauncher launcher, string path)
        => new(SettingsStore.InMemory(), TestSchemas.Catalog(), _ => Task.FromResult(true),
            documentLoader: (_, _, _) => Task.FromResult<IDocumentViewModel>(new FakeDocument { FilePath = path }),
            lineEndings: new FakeLineEndingDetector(),
            launcher: launcher);

    [Fact]
    public async Task ASavedFile_IsShownInTheFileManager()
    {
        string path = WriteJsonFile();
        var launcher = new RecordingSystemLauncher();
        var vm = RevealShell(launcher, path);
        await vm.OpenPathAsync(path);
        await vm.CloseFileAsync();
        var row = Assert.Single(vm.RecentSources);
        Assert.True(row.IsFile);

        vm.RevealSavedSource(row.Id);

        Assert.Equal(path, Assert.Single(launcher.FilesRevealed));
    }

    [Fact]
    public async Task ASavedFileThatIsGone_IsNotShown_AndRemovingItIsOffered()
    {
        string path = WriteJsonFile();
        var launcher = new RecordingSystemLauncher();
        var vm = RevealShell(launcher, path);
        await vm.OpenPathAsync(path);
        await vm.CloseFileAsync();
        File.Delete(path);

        var offered = new List<ToastAction>();
        void Capture(string message, ToastAction action) => offered.Add(action);
        ToastService.ActionRequested += Capture;
        try
        {
            vm.RevealSavedSource(Assert.Single(vm.RecentSources).Id);
        }
        finally
        {
            ToastService.ActionRequested -= Capture;
        }

        Assert.Empty(launcher.FilesRevealed);
        Assert.Equal(MainWindowViewModel.RemoveFromListLabel, Assert.Single(offered).Label);
    }

    [Fact]
    public async Task ASavedRequest_IsNotAFileToShow()
    {
        var vm = RequestShell(new CountingFetcher(), [], _ => RequestSaveChoice.Cancel, []);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/a";
        await vm.RequestEditor.SendAsync();
        await vm.CloseFileAsync();

        Assert.False(Assert.Single(vm.RecentSources).IsFile);
    }

    [Fact]
    public async Task ASavedFileFoundElsewhere_IsOpenedThere_AndTheEntryFollowsIt()
    {
        string before = WriteJsonFile();
        string after = Path.Combine(tempDir, "moved.json");
        var access = new MovingFileAccess(after);
        var opened = new List<IByteOrigin>();
        var vm = new MainWindowViewModel(SettingsStore.InMemory(), TestSchemas.Catalog(), _ => Task.FromResult(true),
            documentLoader: (_, origin, _) =>
            {
                opened.Add(origin);
                return Task.FromResult<IDocumentViewModel>(new FakeDocument { FilePath = origin.LocationText(), Origin = origin });
            },
            fileAccess: access,
            // The real count reads the file in the background, and Windows will not move a file
            // something has open - this test is about the move, not the count.
            lineEndings: new FakeLineEndingDetector());
        await vm.OpenPathAsync(before);
        await vm.CloseFileAsync();
        File.Move(before, after);

        vm.OpenSavedSource(Assert.Single(vm.RecentSources).Id);
        await WaitUntil(() => opened.Count == 2);

        Assert.Equal(Path.GetFullPath(after), opened[1].FilePathOf());
        Assert.Equal(Path.GetFullPath(after), Assert.Single(vm.RecentSources).LocationText);
        Assert.Equal(0, access.Released);
        await vm.CloseFileAsync();
        Assert.Equal(1, access.Released);
    }

    /// <summary>A file access whose bookmarks always find the file at one new place, counting the
    /// grants given back.</summary>
    private sealed class MovingFileAccess(string movedTo) : Argonaut.Shell.Files.IFileAccess
    {
        public int Released { get; private set; }

        public FileLocator Describe(string path) => new(path, bookmark: [1]);

        public FileAccessGrant Open(FileLocator locator) => new(new FileLocator(movedTo, bookmark: [2]), () => Released++);
    }

    private MainWindowViewModel RequestShell(IHttpFetcher fetcher, List<IByteOrigin> loaded)
        => new(SettingsStore.InMemory(), TestSchemas.Catalog(), _ => Task.FromResult(true),
            documentLoader: (_, origin, _) =>
            {
                loaded.Add(origin);
                return Task.FromResult<IDocumentViewModel>(new FakeDocument { FilePath = origin.LocationText(), Origin = origin });
            },
            lineEndings: new FakeLineEndingDetector(),
            responseDownloader: new ResponseDownloader(fetcher, ResponsesFolder),
            responseStore: new ResponseStore(ResponsesFolder));

    private string ResponsesFolder => Path.Combine(tempDir, "Responses");

    private string[] ResponseFiles() => Directory.Exists(ResponsesFolder) ? Directory.GetFiles(ResponsesFolder) : [];

    /// <summary>Regression: the paste shortcut tunnels ahead of the focused control, and it pasted a
    /// URL meant for the request pane's URL box as a new document.</summary>
    [Fact]
    public async Task ThePasteShortcut_BelongsToTheEmptyStateOnly()
    {
        var vm = new MainWindowViewModel(SettingsStore.InMemory(), TestSchemas.Catalog(), _ => Task.FromResult(true),
            readClipboardBytes: () => Task.FromResult<byte[]?>([1]),
            documentLoader: (_, origin, _) => Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin, FilePath = origin.LocationText() }),
            lineEndings: new FakeLineEndingDetector(),
            responseDownloader: new ResponseDownloader(new FakeHttpFetcher([], 1, false), Path.Combine(tempDir, "Responses")));
        Assert.True(vm.CanPasteAsNewDocument);

        await vm.NewRequestAsync();
        Assert.False(vm.CanPasteAsNewDocument);

        await vm.OpenPathAsync(WriteJsonFile());
        Assert.False(vm.CanPasteAsNewDocument);
    }

    [Fact]
    public async Task NewRequest_ShowsThePane_InPlaceOfTheEmptyState()
    {
        var vm = RequestShell(new FakeHttpFetcher([], 1, false), []);

        await vm.NewRequestAsync();

        Assert.NotNull(vm.RequestEditor);
        Assert.False(vm.IsEmptyStateVisible);
        Assert.True(vm.IsAwaitingResponse);
    }

    [Fact]
    public async Task Sending_OpensTheResponseBelowThePane_AndSavesTheRequest()
    {
        var loaded = new List<IByteOrigin>();
        var vm = RequestShell(new FakeHttpFetcher(Encoding.UTF8.GetBytes("""{"a":1}"""), 4, true), loaded);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://api.example.com/items?page=2";

        await vm.RequestEditor.SendAsync();

        var origin = Assert.IsType<HttpResponseOrigin>(Assert.Single(loaded));
        Assert.Equal(7, origin.AvailableLength);
        Assert.NotNull(vm.RequestEditor);
        Assert.False(vm.IsAwaitingResponse);
        Assert.StartsWith("Response from", vm.RequestEditor.StatusText);
        var saved = Assert.Single(vm.RecentSources);
        Assert.Equal("items · api.example.com", saved.Name);
        Assert.Equal("http", saved.Pill);
    }

    [Fact]
    public async Task SendingAgain_ReplacesTheResponse_AndKeepsThePane()
    {
        var loaded = new List<IByteOrigin>();
        var vm = RequestShell(new FakeHttpFetcher(Encoding.UTF8.GetBytes("[]"), 2, true), loaded);
        await vm.NewRequestAsync();
        var editor = vm.RequestEditor!;
        editor.UrlText = "https://x.test/a";

        await editor.SendAsync();
        await editor.SendAsync();

        Assert.Equal(2, loaded.Count);
        Assert.Same(editor, vm.RequestEditor);
        Assert.Single(vm.RecentSources);
    }

    [Fact]
    public async Task AFailedRequest_IsSaidInThePane_AndLoadsNothing()
    {
        var loaded = new List<IByteOrigin>();
        var vm = RequestShell(new FakeHttpFetcher([], 1, false) { Status = System.Net.HttpStatusCode.NotFound }, loaded);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/missing";

        await vm.RequestEditor.SendAsync();

        Assert.Empty(loaded);
        Assert.Equal("404 Not Found", vm.RequestEditor.Failure!.Title);
        Assert.True(vm.RequestEditor.IsStatusAProblem);
        Assert.True(vm.IsShowingRequestFailure);
        Assert.False(vm.IsAwaitingResponse);
    }

    private MainWindowViewModel RequestShell(IHttpFetcher fetcher, List<IByteOrigin> loaded, Func<RequestSaveQuestion, RequestSaveChoice> answer, List<RequestSaveQuestion> asked,
        Func<string, Task<string?>>? pickCopyDestination = null)
        => new(SettingsStore.InMemory(), TestSchemas.Catalog(), _ => Task.FromResult(true),
            documentLoader: (_, origin, _) =>
            {
                loaded.Add(origin);
                return Task.FromResult<IDocumentViewModel>(new FakeDocument { FilePath = origin.LocationText(), Origin = origin });
            },
            lineEndings: new FakeLineEndingDetector(),
            responseDownloader: new ResponseDownloader(fetcher, ResponsesFolder),
            responseStore: new ResponseStore(ResponsesFolder),
            pickCopyDestination: pickCopyDestination,
            askAboutRequest: question =>
            {
                asked.Add(question);
                return Task.FromResult(answer(question));
            });

    [Fact]
    public async Task ANewRequestThatSucceeds_IsSavedOnItsOwn_AndClosesWithoutAsking()
    {
        var asked = new List<RequestSaveQuestion>();
        var vm = RequestShell(new SwitchableFetcher(), [], _ => RequestSaveChoice.Cancel, asked);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/good";

        await vm.RequestEditor.SendAsync();

        Assert.Equal("good · x.test", Assert.Single(vm.RecentSources).Name);
        Assert.False(vm.RequestEditor.IsDirty);
        await vm.CloseFileAsync();
        Assert.Empty(asked);
        Assert.Null(vm.RequestEditor);
    }

    [Fact]
    public async Task ANewRequestThatFails_IsNotSavedOnItsOwn_ButClosingOffersToSaveIt()
    {
        var asked = new List<RequestSaveQuestion>();
        var vm = RequestShell(new SwitchableFetcher { Fail = true }, [], _ => RequestSaveChoice.SaveAsNew, asked);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/broken?key=abc";

        await vm.RequestEditor.SendAsync();
        Assert.Empty(vm.RecentSources);
        Assert.Empty(asked);

        await vm.CloseFileAsync();

        var question = Assert.Single(asked);
        Assert.False(question.IsSaved);
        Assert.Equal("broken · x.test", Assert.Single(vm.RecentSources).Name);
    }

    [Fact]
    public async Task AFailedRequestOnItsOwn_CanBeClosed_BackToTheEmptyState()
    {
        var vm = RequestShell(new SwitchableFetcher { Fail = true }, [], _ => RequestSaveChoice.Discard, []);
        await vm.NewRequestAsync();
        Assert.True(vm.HasInput);
        Assert.Equal("New request", vm.InputTitle);
        vm.RequestEditor!.UrlText = "https://x.test/broken";
        await vm.RequestEditor.SendAsync();

        Assert.False(vm.IsFileOpen);
        Assert.True(vm.HasInput);
        Assert.Equal("broken · x.test", vm.InputTitle);

        await vm.CloseFileAsync();

        Assert.False(vm.HasInput);
        Assert.True(vm.IsEmptyStateVisible);
    }

    [Fact]
    public async Task CancellingTheQuestion_KeepsThePaneOpen()
    {
        var vm = RequestShell(new SwitchableFetcher { Fail = true }, [], _ => RequestSaveChoice.Cancel, []);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/broken";

        await vm.CloseFileAsync();

        Assert.NotNull(vm.RequestEditor);
        Assert.Empty(vm.RecentSources);
    }

    [Theory]
    [InlineData(RequestSaveChoice.Update, 1, "https://x.test/v2")]
    [InlineData(RequestSaveChoice.SaveAsNew, 2, "https://x.test/v1")]
    [InlineData(RequestSaveChoice.Discard, 1, "https://x.test/v1")]
    public async Task AnEditedSavedRequest_IsLeftAlone_UntilClosingAsksWhatToDo(RequestSaveChoice choice, int entries, string original)
    {
        var asked = new List<RequestSaveQuestion>();
        var vm = RequestShell(new SwitchableFetcher(), [], _ => choice, asked);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/v1";
        await vm.RequestEditor.SendAsync();
        string id = Assert.Single(vm.RecentSources).Id;
        vm.RenameSavedSource(id, "Feed");

        vm.RequestEditor.UrlText = "https://x.test/v2";
        Assert.True(vm.RequestEditor.IsDirty);
        await vm.RequestEditor.SendAsync();
        Assert.Equal("https://x.test/v1", Assert.Single(vm.RecentSources).LocationText.Split(' ')[1]);

        await vm.CloseFileAsync();

        var question = Assert.Single(asked);
        Assert.True(question.IsSaved);
        Assert.Equal("Feed", question.RequestName);
        Assert.Equal(entries, vm.RecentSources.Count + vm.PinnedSources.Count);
        var kept = vm.RecentSources.Single(r => r.Id == id);
        Assert.Equal("Feed", kept.Name);
        Assert.EndsWith(original, kept.LocationText);
    }

    [Fact]
    public async Task SendingNeverAsksAboutTheRequest()
    {
        var asked = new List<RequestSaveQuestion>();
        var vm = RequestShell(new SwitchableFetcher(), [], _ => RequestSaveChoice.Cancel, asked);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/v1";
        await vm.RequestEditor.SendAsync();
        vm.RequestEditor.UrlText = "https://x.test/v2";

        await vm.RequestEditor.SendAsync();

        Assert.Empty(asked);
    }

    [Fact]
    public async Task AnUneditedSavedRequest_ReopenedAndSent_ClosesWithoutAsking()
    {
        var asked = new List<RequestSaveQuestion>();
        var loaded = new List<IByteOrigin>();
        var vm = RequestShell(new SwitchableFetcher(), loaded, _ => RequestSaveChoice.Cancel, asked);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/a";
        await vm.RequestEditor.SendAsync();
        await vm.CloseFileAsync();

        vm.OpenSavedSource(Assert.Single(vm.RecentSources).Id);
        await WaitUntil(() => loaded.Count == 2);
        await vm.CloseFileAsync();

        Assert.Empty(asked);
        Assert.Single(vm.RecentSources);
    }

    [Fact]
    public async Task AFailureAfterAResponse_TakesTheResponseAway()
    {
        var loaded = new List<IByteOrigin>();
        var fetcher = new SwitchableFetcher();
        var vm = RequestShell(fetcher, loaded);
        await vm.NewRequestAsync();
        var editor = vm.RequestEditor!;
        editor.UrlText = "https://x.test/a";
        await editor.SendAsync();
        Assert.True(vm.IsFileOpen);

        fetcher.Fail = true;
        await editor.SendAsync();

        Assert.False(vm.IsFileOpen);
        Assert.Same(editor, vm.RequestEditor);
        Assert.True(vm.IsShowingRequestFailure);
        Assert.Equal("The server said no", editor.Failure!.ServerMessage);

        fetcher.Fail = false;
        await editor.SendAsync();

        Assert.True(vm.IsFileOpen);
        Assert.Null(editor.Failure);
        Assert.False(vm.IsShowingRequestFailure);
    }

    [Fact]
    public async Task AJsonServerMessage_IsShownInAHostedJsonView()
    {
        var hosted = new List<FileTypeDetector.FileKind>();
        var vm = new MainWindowViewModel(SettingsStore.InMemory(), TestSchemas.Catalog(), _ => Task.FromResult(true),
            documentLoader: (_, origin, _) => Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin, FilePath = origin.LocationText() }),
            lineEndings: new FakeLineEndingDetector(),
            responseDownloader: new ResponseDownloader(new SwitchableFetcher { Fail = true, Said = """{"error":"invalid key"}""" }, Path.Combine(tempDir, "Responses")),
            hostedDocumentLoader: (kind, origin) =>
            {
                hosted.Add(kind);
                return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin, FilePath = origin.LocationText() });
            });
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/a";

        await vm.RequestEditor.SendAsync();
        var failure = vm.RequestEditor.Failure!;
        await failure.Message!.Shown.Loading;

        Assert.Equal(FileTypeDetector.FileKind.Json, failure.Message.DetectedKind);
        Assert.Equal([FileTypeDetector.FileKind.Json], hosted);
        Assert.NotNull(failure.Message.Shown.Document);
        Assert.False(failure.ShowsPlainMessage);
    }

    [Fact]
    public async Task StopInThePane_StopsALongDownload_AndLoadsNothing()
    {
        var loaded = new List<IByteOrigin>();
        var vm = RequestShell(new StallingFetcher(), loaded);
        await vm.NewRequestAsync();
        var editor = vm.RequestEditor!;
        editor.UrlText = "https://x.test/huge";

        var sending = editor.SendAsync();
        await WaitUntil(() => editor.IsSending);
        editor.Stop();
        await sending;

        Assert.Empty(loaded);
        Assert.False(editor.IsSending);
        Assert.StartsWith("Stopped", editor.StatusText);
        Assert.Empty(Directory.GetFiles(Path.Combine(tempDir, "Responses")));
    }

    /// <summary>A server that sends a little and then nothing, until the request is stopped.</summary>
    private sealed class StallingFetcher : IHttpFetcher
    {
        public async Task<string?> FetchAsync(HttpRequestSpec request, Stream destination, Action<long, long?> received, CancellationToken stopping)
        {
            await destination.WriteAsync(new byte[1024], stopping);
            received(1024, 1_000_000_000);
            await Task.Delay(Timeout.Infinite, stopping);
            return null;
        }
    }

    [Fact]
    public async Task ASavedRequestsResponse_IsKept_AndReopensWithoutSending()
    {
        var fetcher = new CountingFetcher();
        var loaded = new List<IByteOrigin>();
        var vm = RequestShell(fetcher, loaded, _ => RequestSaveChoice.Cancel, []);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/a";
        await vm.RequestEditor.SendAsync();
        await vm.CloseFileAsync();

        Assert.Single(ResponseFiles());

        vm.OpenSavedSource(Assert.Single(vm.RecentSources).Id);

        // For the status, which the shell sets last: the loader is called before that.
        await WaitUntil(() => vm.RequestEditor?.StatusText?.StartsWith("Response from") == true);

        Assert.Equal(2, loaded.Count);
        Assert.Equal(1, fetcher.Sent);
        var reopened = Assert.IsType<HttpResponseOrigin>(loaded[1]);
        Assert.Equal("{\"n\":1}", File.ReadAllText(Assert.Single(ResponseFiles())));
        Assert.Equal(7, reopened.AvailableLength);
        Assert.Equal("application/json", reopened.MediaType);
        Assert.StartsWith("Response from", vm.RequestEditor!.StatusText);
        Assert.Contains("Send to refresh", vm.RequestEditor.StatusText);
    }

    [Fact]
    public async Task SendingAgain_KeepsTheNewResponse_AndDeletesTheOld()
    {
        var vm = RequestShell(new CountingFetcher(), [], _ => RequestSaveChoice.Cancel, []);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/a";
        await vm.RequestEditor.SendAsync();
        await vm.RequestEditor.SendAsync();
        await vm.CloseFileAsync();

        Assert.Equal("{\"n\":2}", File.ReadAllText(Assert.Single(ResponseFiles())));
    }

    [Fact]
    public async Task AnEditedRequestsResponse_IsKeptOnlyIfTheRequestIsSaved()
    {
        var vm = RequestShell(new CountingFetcher(), [], _ => RequestSaveChoice.Update, []);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/v1";
        await vm.RequestEditor.SendAsync();
        vm.RequestEditor.UrlText = "https://x.test/v2";
        await vm.RequestEditor.SendAsync();

        await vm.CloseFileAsync();

        Assert.Equal("{\"n\":2}", File.ReadAllText(Assert.Single(ResponseFiles())));
    }

    [Fact]
    public async Task AnEditedRequestDiscarded_KeepsTheSavedResponse()
    {
        var vm = RequestShell(new CountingFetcher(), [], _ => RequestSaveChoice.Discard, []);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/v1";
        await vm.RequestEditor.SendAsync();
        vm.RequestEditor.UrlText = "https://x.test/v2";
        await vm.RequestEditor.SendAsync();

        await vm.CloseFileAsync();

        Assert.Equal("{\"n\":1}", File.ReadAllText(Assert.Single(ResponseFiles())));
    }

    [Fact]
    public async Task RemovingASavedRequest_DeletesItsResponse()
    {
        var vm = RequestShell(new CountingFetcher(), [], _ => RequestSaveChoice.Cancel, []);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/a";
        await vm.RequestEditor.SendAsync();
        await vm.CloseFileAsync();

        vm.RemoveSavedSource(Assert.Single(vm.RecentSources).Id);

        Assert.Empty(ResponseFiles());
    }

    [Fact]
    public async Task ClearKeptResponses_DeletesThem_AndKeepsTheRequests()
    {
        var vm = RequestShell(new CountingFetcher(), [], _ => RequestSaveChoice.Cancel, []);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/a";
        await vm.RequestEditor.SendAsync();
        await vm.CloseFileAsync();
        Assert.True(vm.HasKeptResponses);

        vm.ClearKeptResponses();

        Assert.Empty(ResponseFiles());
        Assert.False(Assert.Single(vm.RecentSources).HasKeptResponse);
        Assert.False(vm.HasKeptResponses);
    }

    [Fact]
    public async Task AKeptResponse_IsSavedAsACopy_UnderItsRequestsName_WithItsMediaTypesExtension()
    {
        string? offered = null;
        string destination = Path.Combine(tempDir, "copy.json");
        var vm = RequestShell(new CountingFetcher(), [], _ => RequestSaveChoice.Cancel, [],
            pickCopyDestination: name =>
            {
                offered = name;
                return Task.FromResult<string?>(destination);
            });
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/a";
        await vm.RequestEditor.SendAsync();
        await vm.CloseFileAsync();
        var row = Assert.Single(vm.RecentSources);
        Assert.True(row.HasKeptResponse);

        await vm.SaveResponseAsAsync(row.Id);

        Assert.Equal("a · x.test.json", offered);
        Assert.Equal("{\"n\":1}", File.ReadAllText(destination));
        Assert.Single(ResponseFiles());
    }

    [Fact]
    public async Task SavingAResponseCopy_ThatIsCancelled_WritesNothing()
    {
        var vm = RequestShell(new CountingFetcher(), [], _ => RequestSaveChoice.Cancel, [],
            pickCopyDestination: _ => Task.FromResult<string?>(null));
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/a";
        await vm.RequestEditor.SendAsync();
        await vm.CloseFileAsync();

        await vm.SaveResponseAsAsync(Assert.Single(vm.RecentSources).Id);

        Assert.Single(ResponseFiles());
        Assert.Empty(Directory.GetFiles(tempDir));
    }

    [Fact]
    public void Startup_SweepsResponsesNoRequestKeeps()
    {
        Directory.CreateDirectory(ResponsesFolder);
        File.WriteAllText(Path.Combine(ResponsesFolder, "abandoned.response"), "x");

        _ = RequestShell(new CountingFetcher(), [], _ => RequestSaveChoice.Cancel, []);

        Assert.Empty(ResponseFiles());
    }

    /// <summary>Answers each request with {"n":k}, k counting the requests sent.</summary>
    private sealed class CountingFetcher : IHttpFetcher
    {
        public int Sent { get; private set; }

        public async Task<string?> FetchAsync(HttpRequestSpec request, Stream destination, Action<long, long?> received, CancellationToken stopping)
        {
            Sent++;
            byte[] body = Encoding.UTF8.GetBytes($"{{\"n\":{Sent}}}");
            await destination.WriteAsync(body, stopping);
            received(body.Length, body.Length);
            return "application/json";
        }
    }

    private sealed class SwitchableFetcher : IHttpFetcher
    {
        public bool Fail { get; set; }

        public string Said { get; init; } = "The server said no";

        public async Task<string?> FetchAsync(HttpRequestSpec request, Stream destination, Action<long, long?> received, CancellationToken stopping)
        {
            if (Fail)
                throw new HttpFetchException(403, "Forbidden", Encoding.UTF8.GetBytes(Said));

            await destination.WriteAsync("{}"u8.ToArray(), stopping);
            received(2, 2);
            return null;
        }
    }

    [Fact]
    public async Task OpeningAFile_ClosesThePane()
    {
        var vm = RequestShell(new FakeHttpFetcher([], 1, false), []);
        await vm.NewRequestAsync();

        await vm.OpenPathAsync(WriteJsonFile());

        Assert.Null(vm.RequestEditor);
    }

    [Fact]
    public async Task ReopeningASavedRequestWithNoKeptResponse_FillsThePaneAndSendsIt()
    {
        var loaded = new List<IByteOrigin>();
        var fetcher = new FakeHttpFetcher(Encoding.UTF8.GetBytes("{}"), 2, true);
        var vm = RequestShell(fetcher, loaded);
        await vm.NewRequestAsync();
        vm.RequestEditor!.UrlText = "https://x.test/a?b=1";
        await vm.RequestEditor.SendAsync();
        await vm.CloseFileAsync();
        vm.ClearKeptResponses();
        Assert.Null(vm.RequestEditor);

        vm.OpenSavedSource(Assert.Single(vm.RecentSources).Id);
        await WaitUntil(() => loaded.Count == 2);

        Assert.Equal("https://x.test/a?b=1", vm.RequestEditor!.UrlText);
        Assert.Equal(2, fetcher.Sent.Count);
    }

    [Fact]
    public async Task OpenPath_NonexistentFile_IsIgnored()
    {
        var vm = CreateViewModel((_, _, _) => throw new Exception("loader must not be called"));

        await vm.OpenPathAsync(Path.Combine(tempDir, "does-not-exist.json"));

        Assert.Null(vm.CurrentDocument);
        Assert.False(vm.IsFileOpen);
    }

    [Fact]
    public async Task OpenPath_PublishesDocumentToolbar()
    {
        string path = WriteJsonFile();
        var toolbar = new object();
        var document = new FakeDocument { FilePath = path, Toolbar = toolbar };
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(document));

        await vm.OpenPathAsync(path);

        Assert.Same(toolbar, vm.CurrentDocument?.Toolbar);
    }

    [Fact]
    public void ToggleTheme_CyclesSystemLightDark()
    {
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(new FakeDocument()));

        Assert.Equal(ThemeMode.System, vm.ThemeMode);
        vm.ToggleTheme();
        Assert.Equal(ThemeMode.Light, vm.ThemeMode);
        vm.ToggleTheme();
        Assert.Equal(ThemeMode.Dark, vm.ThemeMode);
        vm.ToggleTheme();
        Assert.Equal(ThemeMode.System, vm.ThemeMode);
    }

    [Fact]
    public void ToggleContentFont_TogglesAndPersists()
    {
        var settings = SettingsStore.InMemory();
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(new FakeDocument()), settings);

        Assert.Equal(ContentFontMode.Monospace, vm.ContentFontMode);
        vm.ToggleContentFont();
        Assert.Equal(ContentFontMode.SansSerif, vm.ContentFontMode);
        vm.ToggleContentFont();
        Assert.Equal(ContentFontMode.Monospace, vm.ContentFontMode);

        vm.ToggleContentFont();
        var reloaded = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(new FakeDocument()), settings);
        Assert.Equal(ContentFontMode.SansSerif, reloaded.ContentFontMode);
    }

    [Fact]
    public async Task OpenPath_SelectedView_TracksDetectedKind()
    {
        string path = WriteJsonFile();
        var document = new FakeDocument { FilePath = path };
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(document));

        await vm.OpenPathAsync(path);

        Assert.Equal(FileTypeDetector.FileKind.Json, vm.SelectedView?.Kind);
    }

    [Fact]
    public async Task OpenPath_DocumentWithNavigator_MakesFindAvailable()
    {
        string path = WriteJsonFile();
        var document = new FakeDocument { FilePath = path };
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(document));

        await vm.OpenPathAsync(path);

        Assert.True(vm.IsFindAvailable);
    }

    [Fact]
    public async Task OpenPath_DocumentWithNoNavigator_LeavesFindUnavailable()
    {
        string path = WriteJsonFile();
        var document = new FakeDocument { FilePath = path, HasSearchNavigator = false };
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(document));

        await vm.OpenPathAsync(path);

        Assert.False(vm.IsFindAvailable);
    }

    [Fact]
    public async Task SwitchView_NeverCallsConfirmReplace()
    {
        string path = WriteJsonFile();
        var initial = new FakeDocument { FilePath = path };
        var switched = new FakeDocument { FilePath = path, StatusDetail = "switched" };
        var vm = new MainWindowViewModel(SettingsStore.InMemory(), TestSchemas.Catalog(),
            _ => throw new InvalidOperationException("confirmReplace must not be called for a view switch"),
            documentLoader: (kind, _, _) => Task.FromResult<IDocumentViewModel>(kind == FileTypeDetector.FileKind.Json ? initial : switched));

        await vm.OpenPathAsync(path);
        await vm.SwitchViewAsync(FileTypeDetector.FileKind.Ndjson);

        Assert.Same(switched, vm.CurrentDocument);
    }

    [Fact]
    public async Task SwitchView_DisposesOutgoingDocument_AndDoesNotDuplicateRecentEntry()
    {
        string path = WriteJsonFile();
        var initial = new FakeDocument { FilePath = path };
        var switched = new FakeDocument { FilePath = path, StatusDetail = "switched" };
        var vm = CreateViewModel((kind, _, _) =>
            Task.FromResult<IDocumentViewModel>(kind == FileTypeDetector.FileKind.Json ? initial : switched));

        await vm.OpenPathAsync(path);
        int recentCountAfterOpen = vm.RecentSources.Count;

        await vm.SwitchViewAsync(FileTypeDetector.FileKind.Ndjson);

        Assert.True(initial.Disposed, "the outgoing document must be disposed before the swap");
        Assert.False(switched.Disposed);
        Assert.Same(switched, vm.CurrentDocument);
        Assert.Equal(recentCountAfterOpen, vm.RecentSources.Count);
    }

    [Fact]
    public async Task SwitchView_PreflightRejection_NeverInvokesLoader()
    {
        // Plain prose fails the Json pre-flight check (no leading '{'/'['), so switching to
        // Json must reject before ever reaching the loader.
        string path = Path.Combine(tempDir, "notes.txt");
        File.WriteAllText(path, "hello world\nno structure here\n");

        var document = new FakeDocument { FilePath = path };
        bool loaderCalledForJson = false;
        var vm = CreateViewModel((kind, _, _) =>
        {
            if (kind == FileTypeDetector.FileKind.Json)
                loaderCalledForJson = true;
            return Task.FromResult<IDocumentViewModel>(document);
        });

        await vm.OpenPathAsync(path); // detected Unidentified

        await vm.SwitchViewAsync(FileTypeDetector.FileKind.Json);

        Assert.False(loaderCalledForJson);
        Assert.IsType<IncompatibleViewModel>(vm.CurrentDocument);
        Assert.True(vm.IsFileOpen);
    }

    [Fact]
    public async Task SwitchView_ZeroProgressFailure_ShowsIncompatible_AndDisposesFailedDocument()
    {
        string path = WriteJsonFile();
        var initial = new FakeDocument { FilePath = path };
        var failed = new FakeDocument { FilePath = path, IndexFailure = new IndexFailure("boom", null, 1, 1, 0) };
        var vm = CreateViewModel((kind, _, _) =>
            Task.FromResult<IDocumentViewModel>(kind == FileTypeDetector.FileKind.Json ? initial : failed));

        await vm.OpenPathAsync(path);
        await vm.SwitchViewAsync(FileTypeDetector.FileKind.Ndjson);

        Assert.True(failed.Disposed, "a zero-progress failure must not be left as the published document");
        Assert.IsType<IncompatibleViewModel>(vm.CurrentDocument);
        Assert.True(vm.IsFileOpen);
        Assert.False(vm.IsFailureBannerVisible);
    }

    [Fact]
    public async Task SwitchView_FailureWithItems_PublishesDocument_AndShowsBanner()
    {
        string path = WriteJsonFile();
        var initial = new FakeDocument { FilePath = path };
        var partial = new FakeDocument { FilePath = path, IndexFailure = new IndexFailure("boom", 100, 5, 3, 42) };
        var vm = CreateViewModel((kind, _, _) =>
            Task.FromResult<IDocumentViewModel>(kind == FileTypeDetector.FileKind.Json ? initial : partial));

        await vm.OpenPathAsync(path);
        await vm.SwitchViewAsync(FileTypeDetector.FileKind.Ndjson);

        Assert.Same(partial, vm.CurrentDocument);
        Assert.False(partial.Disposed);
        Assert.True(vm.IsFailureBannerVisible);
        Assert.True(vm.CanJumpToFailureLocation);
        Assert.Equal("Line 5, column 3 (byte 100)", vm.FailureLocationText);

        // The banner has no dismiss affordance - it stays up for as long as the document does.
        partial.StatusDetail = "still showing partial results";
        Assert.True(vm.IsFailureBannerVisible);
    }

    [Fact]
    public async Task JumpToFailureLocation_SwitchesToRawView()
    {
        string path = WriteJsonFile();
        var initial = new FakeDocument { FilePath = path };
        var raw = new FakeDocument { FilePath = path };
        var vm = CreateViewModel((kind, _, _) =>
            Task.FromResult<IDocumentViewModel>(kind == FileTypeDetector.FileKind.Json ? initial : raw));

        await vm.OpenPathAsync(path);
        await vm.JumpToRawOffsetAsync(12345);

        Assert.Same(raw, vm.CurrentDocument);
        Assert.Equal(FileTypeDetector.FileKind.Unidentified, vm.SelectedView?.Kind);
    }

    [Fact]
    public async Task OpenPaths_BothJson_EntersDiffMode()
    {
        string left = WriteJsonFile("left.json");
        string right = WriteJsonFile("right.json");
        var vm = CreateViewModel((_, _, _) => throw new Exception("documentLoader must not be called for a diff"));

        await vm.OpenPathsAsync(left, right);

        Assert.IsType<Argonaut.Features.Json.Diff.JsonDiffViewModel>(vm.CurrentDocument);
        Assert.Equal(left, vm.FilePath);
        Assert.Null(vm.SelectedView); // Unknown kind - the view switcher shows no selection
    }

    [Fact]
    public async Task OpenPaths_SecondNotJson_OpensFirstAlone()
    {
        string left = WriteJsonFile("left.json");
        string right = Path.Combine(tempDir, "right.txt");
        File.WriteAllText(right, "not json at all\nplain text\n");

        var document = new FakeDocument { FilePath = left };
        var vm = CreateViewModel((_, path, _) => Task.FromResult<IDocumentViewModel>(document));

        await vm.OpenPathsAsync(left, right);

        Assert.Same(document, vm.CurrentDocument);
        Assert.Equal(left, vm.FilePath);
    }

    [Fact]
    public async Task OpenPaths_SecondMissing_OpensFirstAlone()
    {
        string left = WriteJsonFile("left.json");
        string right = Path.Combine(tempDir, "does-not-exist.json");

        var document = new FakeDocument { FilePath = left };
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(document));

        await vm.OpenPathsAsync(left, right);

        Assert.Same(document, vm.CurrentDocument);
        Assert.Equal(left, vm.FilePath);
    }

    [Fact]
    public async Task OpenPaths_NoSecond_BehavesLikeOpenPath()
    {
        string left = WriteJsonFile("left.json");
        var document = new FakeDocument { FilePath = left };
        var vm = CreateViewModel((_, _, _) => Task.FromResult<IDocumentViewModel>(document));

        await vm.OpenPathsAsync(left, null);

        Assert.Same(document, vm.CurrentDocument);
        Assert.True(vm.IsFileOpen);
    }

    [Fact]
    public async Task SwitchView_SameKind_IsNoOp()
    {
        string path = WriteJsonFile();
        var document = new FakeDocument { FilePath = path };
        bool loaderCalledTwice = false;
        int loadCount = 0;
        var vm = CreateViewModel((_, _, _) =>
        {
            loadCount++;
            if (loadCount > 1)
                loaderCalledTwice = true;
            return Task.FromResult<IDocumentViewModel>(document);
        });

        await vm.OpenPathAsync(path);
        await vm.SwitchViewAsync(FileTypeDetector.FileKind.Json);

        Assert.False(loaderCalledTwice);
        Assert.Same(document, vm.CurrentDocument);
        Assert.False(document.Disposed);
    }

    // ---- origin lifetime -----------------------------------------------------------------

    /// <summary>
    /// The load-bearing property of an origin's lifetime being the open INPUT rather than the
    /// view: re-indexing the same document as a different kind must hand the loader the very
    /// same origin. If it built a new one, a URL would be re-downloaded and a paste
    /// re-materialised every time the user switched views.
    /// </summary>
    [Fact]
    public async Task SwitchView_ReusesTheSameOriginRatherThanBuildingANewOne()
    {
        string path = WriteJsonFile();
        var seen = new List<IByteOrigin>();
        var vm = CreateViewModel((_, origin, _) =>
        {
            seen.Add(origin);
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin, FilePath = path });
        });

        await vm.OpenPathAsync(path);
        await vm.SwitchViewAsync(FileTypeDetector.FileKind.Unidentified);

        Assert.Equal(2, seen.Count);
        Assert.Same(seen[0], seen[1]);
    }

    [Fact]
    public async Task OpeningADifferentPath_BuildsANewOrigin()
    {
        string pathA = WriteJsonFile("a.json");
        string pathB = WriteJsonFile("b.json");
        var seen = new List<IByteOrigin>();
        var vm = CreateViewModel((_, origin, _) =>
        {
            seen.Add(origin);
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin, FilePath = origin.FilePathOf()! });
        });

        await vm.OpenPathAsync(pathA);
        await vm.OpenPathAsync(pathB);

        Assert.Equal(2, seen.Count);
        Assert.NotSame(seen[0], seen[1]);
        Assert.Equal(Path.GetFullPath(pathA), seen[0].FilePathOf());
        Assert.Equal(Path.GetFullPath(pathB), seen[1].FilePathOf());
    }

    /// <summary>
    /// The origin reaches the document, so anything that needs to know whether these bytes are a
    /// file on disk (recent files, the remembered schema binding, save, reveal in folder) can ask rather
    /// than inferring it from a display string.
    /// </summary>
    [Fact]
    public async Task ThePublishedDocumentCarriesItsOrigin()
    {
        string path = WriteJsonFile();
        var vm = CreateViewModel((_, origin, _) =>
            Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin, FilePath = path }));

        await vm.OpenPathAsync(path);

        Assert.NotNull(vm.CurrentDocument!.Origin);
        Assert.Equal(Path.GetFullPath(path), vm.CurrentDocument.Origin!.FilePathOf());
    }

    // ---- command line ------------------------------------------------------------------

    private string WriteLinesFile(int count, string name = "lines.ndjson")
    {
        string path = Path.Combine(tempDir, name);
        File.WriteAllText(path, string.Concat(Enumerable.Range(1, count).Select(i => $"{{\"n\":{i}}}\n")));
        return path;
    }

    private static string ReadAll(IByteOrigin origin)
    {
        var source = origin.Open();
        try
        {
            return source.GetUtf8String(0, (int)source.AvailableLength);
        }
        finally
        {
            source.Release();
        }
    }

    [Fact]
    public async Task OpenExcerpt_LoadsOnlyTheLinesAskedFor()
    {
        string path = WriteLinesFile(10);
        IByteOrigin? loaded = null;
        string? loadedText = null;
        var vm = CreateViewModel((_, origin, _) =>
        {
            loaded = origin;
            loadedText = ReadAll(origin);
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin });
        });

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "3-4"]));

        var excerpt = Assert.IsType<ExcerptByteOrigin>(loaded);
        Assert.Equal("{\"n\":3}\n{\"n\":4}\n", loadedText);
        Assert.Null(excerpt.Locator);
        Assert.Equal(3, excerpt.Lines!.Value.FirstLine);
        Assert.Equal(4, excerpt.Lines!.Value.LastLine);
    }

    [Fact]
    public async Task OpenExcerpt_PastTheEnd_OpensNothing()
    {
        string path = WriteLinesFile(10);
        var vm = CreateViewModel((_, _, _) => throw new InvalidOperationException("nothing should load"));

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "11-20"]));

        Assert.False(vm.IsFileOpen);
    }

    [Fact]
    public async Task OpenStartup_View_ForcesTheKindInsteadOfDetecting()
    {
        string path = WriteJsonFile();
        FileTypeDetector.FileKind? loadedAs = null;
        var vm = CreateViewModel((kind, _, _) =>
        {
            loadedAs = kind;
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { FilePath = path });
        });

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--view", "raw"]));

        Assert.Equal(FileTypeDetector.FileKind.Unidentified, loadedAs);
    }

    [Fact]
    public async Task OpenStartup_LinesAndView_ForcesTheKindOfTheExcerpt()
    {
        string path = WriteLinesFile(10);
        FileTypeDetector.FileKind? loadedAs = null;
        var vm = CreateViewModel((kind, origin, _) =>
        {
            loadedAs = kind;
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin });
        });

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "2-", "--view", "raw"]));

        Assert.Equal(FileTypeDetector.FileKind.Unidentified, loadedAs);
    }

    [Fact]
    public async Task OpenWholeFile_LeavesTheExcerptForItsFileInTheSameView()
    {
        string path = WriteLinesFile(10);
        var loads = new List<(FileTypeDetector.FileKind Kind, IByteOrigin Origin)>();
        var vm = CreateViewModel((kind, origin, _) =>
        {
            loads.Add((kind, origin));
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin });
        });

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "3-4", "--view", "raw"]));
        Assert.NotNull(vm.Excerpt);

        await vm.OpenWholeFileAsync();

        Assert.Null(vm.Excerpt);
        Assert.Equal(2, loads.Count);
        Assert.Equal(FileTypeDetector.FileKind.Unidentified, loads[1].Kind);
        Assert.Equal(Path.GetFullPath(path), loads[1].Origin.FilePathOf());
    }

    private string WriteFilter(string text, string name = "picks.txt")
    {
        string path = Path.Combine(tempDir, name);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>All of <paramref name="origin"/>, gathered - a selection's runs are not
    /// contiguous, so <see cref="ReadAll"/> cannot read one whole.</summary>
    private static string Gather(IByteOrigin origin)
    {
        var source = origin.Open();
        try
        {
            var bytes = new byte[source.AvailableLength];
            source.CopyTo(0, bytes);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            source.Release();
        }
    }

    private static async Task<List<string>> Toasts(Func<Task> open)
    {
        var toasts = new List<string>();
        void Capture(string message) => toasts.Add(message);
        ToastService.Requested += Capture;
        try
        {
            await open();
        }
        finally
        {
            ToastService.Requested -= Capture;
        }

        return toasts;
    }

    [Fact]
    public async Task OpenSelection_LoadsTheListedLinesInFileOrder_ReadOnly()
    {
        string path = WriteLinesFile(10);
        string filter = WriteFilter("7 # last\n2-3\n");
        IByteOrigin? loaded = null;
        string? loadedText = null;
        FileTypeDetector.FileKind? loadedAs = null;
        var vm = CreateViewModel((kind, origin, _) =>
        {
            loaded = origin;
            loadedAs = kind;
            loadedText = Gather(origin);
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin });
        });

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "--filter", filter]));

        var selection = Assert.IsType<SelectionByteOrigin>(loaded);
        Assert.Equal("{\"n\":2}\n{\"n\":3}\n{\"n\":7}\n", loadedText);
        Assert.True(selection.IsReadOnly);
        Assert.Null(selection.Locator);
        Assert.Equal(FileTypeDetector.FileKind.Ndjson, loadedAs);
        Assert.True(vm.IsExcerpt);
        Assert.Same(selection, vm.Selection);
        Assert.Equal("3 lines selected", vm.ExcerptLabel);
        Assert.Equal("3 lines selected from lines.ndjson, as picks.txt lists them", vm.ExcerptDescription);
        Assert.Equal("lines.ndjson", vm.HeaderTitle);
    }

    [Fact]
    public async Task OpenSelection_OfAJsonFile_OpensAsRawText()
    {
        string path = Path.Combine(tempDir, "pretty.json");
        File.WriteAllText(path, "{\n  \"a\": 1,\n  \"b\": 2\n}\n");
        FileTypeDetector.FileKind? loadedAs = null;
        var vm = CreateViewModel((kind, origin, _) =>
        {
            loadedAs = kind;
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin });
        });

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "--filter", WriteFilter("2-3")]));

        Assert.Equal(FileTypeDetector.FileKind.Unidentified, loadedAs);
    }

    [Fact]
    public async Task OpenSelection_ByBytes_TakesTheRangesAsGiven()
    {
        string path = WriteLinesFile(3);
        string? loadedText = null;
        var vm = CreateViewModel((_, origin, _) =>
        {
            loadedText = Gather(origin);
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin });
        });

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--bytes", "--filter", WriteFilter("0-7, 16-22")]));

        Assert.Equal("{\"n\":1}\n{\"n\":3}\n", loadedText);
        Assert.Equal("2 ranges selected", vm.ExcerptLabel);
    }

    [Theory]
    [InlineData("1-2\nnope\n", "\"picks.txt\" Line 2: \"nope\" is not a line range.")]
    [InlineData("# nothing yet\n", "\"picks.txt\" lists no lines.")]
    [InlineData("11-20", "Nothing picks.txt lists is in \"lines.ndjson\".")]
    public async Task OpenSelection_ThatSelectsNothing_OpensNothing_AndSaysWhy(string filter, string toast)
    {
        string path = WriteLinesFile(10);
        string filterPath = WriteFilter(filter);
        var vm = CreateViewModel((_, _, _) => throw new InvalidOperationException("nothing should load"));

        var toasts = await Toasts(() => vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "--filter", filterPath])));

        Assert.False(vm.IsFileOpen);
        Assert.Equal([toast], toasts);
    }

    [Fact]
    public async Task OpenSelection_MissingFilterFile_SaysSo()
    {
        string path = WriteLinesFile(10);
        var vm = CreateViewModel((_, _, _) => throw new InvalidOperationException("nothing should load"));

        var toasts = await Toasts(() => vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "--filter", Path.Combine(tempDir, "gone.txt")])));

        Assert.Equal(["The filter file \"gone.txt\" doesn't exist."], toasts);
    }

    [Fact]
    public async Task OpenSelection_RangesPastTheEnd_AreDropped_AndCounted()
    {
        string path = WriteLinesFile(10);
        var vm = CreateViewModel((_, origin, _) => Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin }));

        var toasts = await Toasts(() => vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "--filter", WriteFilter("1, 20, 30-")])));

        Assert.NotNull(vm.Selection);
        Assert.Equal(["2 ranges in picks.txt are past the end of \"lines.ndjson\"."], toasts);
    }

    /// <summary>Filter files held in memory, whose change the test announces.</summary>
    private sealed class FakeFilterFiles : ISelectionFilterFiles
    {
        public Dictionary<string, string> Text { get; } = new(StringComparer.Ordinal);

        public Action? Changed { get; private set; }

        public int Watching { get; private set; }

        public SelectionFilter Read(string path, SelectionUnit unit)
            => Text.TryGetValue(path, out var text)
                ? SelectionFilter.Parse(new StringReader(text), unit)
                : throw new FileNotFoundException(path);

        public IDisposable Watch(string path, Action changed)
        {
            Changed = changed;
            Watching++;
            return new Unwatch(this);
        }

        private sealed class Unwatch(FakeFilterFiles owner) : IDisposable
        {
            public void Dispose() => owner.Watching--;
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10);

        Assert.True(condition());
    }

    /// <summary>
    /// Waits for the reload a filter change started to replace <paramref name="shown"/> with the
    /// selection it found - not for the reload's load: the shell calls the loader before it adopts
    /// what was loaded, and the reload runs on past the test's <c>Changed</c> call, so a test that
    /// waited for the load could read the excerpt label while it still described the old selection.
    /// </summary>
    private static Task WaitForReload(MainWindowViewModel vm, SelectionByteOrigin shown)
        => WaitUntil(() => vm.Selection is { } selection && !ReferenceEquals(selection, shown));

    private MainWindowViewModel CreateFollowingViewModel(FakeFilterFiles filters, List<string> loaded)
        => new(SettingsStore.InMemory(), TestSchemas.Catalog(), _ => Task.FromResult(true),
            documentLoader: (_, origin, _) =>
            {
                loaded.Add(Gather(origin));
                return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin });
            },
            filterFiles: filters);

    [Fact]
    public async Task OpenSelection_FollowsItsFilterFile_AsItChanges()
    {
        string path = WriteLinesFile(10);
        string filterPath = Path.Combine(tempDir, "picks.txt");
        var filters = new FakeFilterFiles();
        filters.Text[filterPath] = "2";
        var loaded = new List<string>();
        var vm = CreateFollowingViewModel(filters, loaded);

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "--filter", filterPath]));
        Assert.Equal(["{\"n\":2}\n"], loaded);
        Assert.Equal(1, filters.Watching);

        var shown = vm.Selection!;
        filters.Text[filterPath] = "2\n9";
        filters.Changed!();
        await WaitForReload(vm, shown);

        Assert.Equal("{\"n\":2}\n{\"n\":9}\n", loaded[1]);
        Assert.Equal("2 lines selected", vm.ExcerptLabel);
        Assert.Equal(1, filters.Watching);
    }

    [Fact]
    public async Task OpenSelection_KeepsWhatItShows_WhenTheFilterStopsReading()
    {
        string path = WriteLinesFile(10);
        string filterPath = Path.Combine(tempDir, "picks.txt");
        var filters = new FakeFilterFiles();
        filters.Text[filterPath] = "2-3";
        var loaded = new List<string>();
        var vm = CreateFollowingViewModel(filters, loaded);
        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "--filter", filterPath]));
        var shown = vm.Selection;

        filters.Text[filterPath] = "2-3\noops";
        var toasts = await Toasts(async () =>
        {
            filters.Changed!();
            await Task.Delay(50);
        });

        Assert.Single(loaded);
        Assert.Same(shown, vm.Selection);
        Assert.Equal(["\"picks.txt\" Line 2: \"oops\" is not a line range. Still showing what it listed before."], toasts);
    }

    [Fact]
    public async Task OpenSelection_ThatAChangeEmpties_StaysOpen_Empty()
    {
        string path = WriteLinesFile(10);
        string filterPath = Path.Combine(tempDir, "picks.txt");
        var filters = new FakeFilterFiles();
        filters.Text[filterPath] = "4";
        var loaded = new List<string>();
        var vm = CreateFollowingViewModel(filters, loaded);
        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "--filter", filterPath]));

        var shown = vm.Selection!;
        filters.Text[filterPath] = "# none for now";
        filters.Changed!();
        await WaitForReload(vm, shown);

        Assert.Equal("", loaded[1]);
        Assert.Equal("0 lines selected", vm.ExcerptLabel);
        Assert.Equal(1, filters.Watching);
    }

    [Fact]
    public async Task OpenSelection_StopsFollowing_WhenSomethingElseIsOpened()
    {
        string path = WriteLinesFile(10);
        string filterPath = Path.Combine(tempDir, "picks.txt");
        var filters = new FakeFilterFiles();
        filters.Text[filterPath] = "4";
        var loaded = new List<string>();
        var vm = CreateFollowingViewModel(filters, loaded);
        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "--filter", filterPath]));

        await vm.OpenWholeFileAsync();

        Assert.Equal(0, filters.Watching);
    }

    [Fact]
    public async Task OpenWholeFile_LeavesTheSelectionForItsFile()
    {
        string path = WriteLinesFile(10);
        var loads = new List<IByteOrigin>();
        var vm = CreateViewModel((_, origin, _) =>
        {
            loads.Add(origin);
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin });
        });

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--lines", "--filter", WriteFilter("3, 8")]));
        await vm.OpenWholeFileAsync();

        Assert.Null(vm.Selection);
        Assert.False(vm.IsExcerpt);
        Assert.Equal(Path.GetFullPath(path), loads[^1].FilePathOf());
    }

    [Fact]
    public async Task OpenByteExcerpt_LoadsExactlyTheBytesAskedFor()
    {
        string path = WriteLinesFile(10);
        string? loadedText = null;
        IByteOrigin? loaded = null;
        var vm = CreateViewModel((_, origin, _) =>
        {
            loaded = origin;
            loadedText = ReadAll(origin);
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin });
        });

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--bytes", "2-6"]));

        var excerpt = Assert.IsType<ExcerptByteOrigin>(loaded);
        Assert.Equal("n\":1}", loadedText);
        Assert.Null(excerpt.Lines);
        Assert.Equal(new ByteRange(2, 5), excerpt.Range);
    }

    [Fact]
    public async Task OpenByteExcerpt_StartingInsideACharacter_StartsAtTheCharacter()
    {
        string path = Path.Combine(tempDir, "accents.txt");
        File.WriteAllText(path, "ab€cd"); // € is three bytes, at 2..4
        string? loadedText = null;
        var vm = CreateViewModel((_, origin, _) =>
        {
            loadedText = ReadAll(origin);
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin });
        });

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--bytes", "4-"]));

        Assert.Equal("€cd", loadedText);
    }

    [Fact]
    public async Task OpenByteExcerpt_PastTheEnd_OpensNothing_AndAnEndPastIt_IsCutShort()
    {
        string path = WriteLinesFile(2); // 16 bytes
        var loaded = new List<string>();
        var vm = CreateViewModel((_, origin, _) =>
        {
            loaded.Add(ReadAll(origin));
            return Task.FromResult<IDocumentViewModel>(new FakeDocument { Origin = origin });
        });

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--bytes", "16-20"]));
        Assert.Empty(loaded);

        await vm.OpenStartupAsync(StartupArguments.Parse([path, "--bytes", "8+100"]));
        Assert.Equal(["{\"n\":2}\n"], loaded);
    }

    /// <summary>Opens <paramref name="path"/> while another program holds it locked against
    /// readers, and returns the toasts the attempt raised.</summary>
    private static async Task<List<string>> ToastsOpeningLocked(string path, Func<Task> open)
    {
        var toasts = new List<string>();
        void Capture(string message) => toasts.Add(message);
        ToastService.Requested += Capture;
        try
        {
            using var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            await open();
        }
        finally
        {
            ToastService.Requested -= Capture;
        }

        return toasts;
    }

    [Fact]
    public async Task OpenPath_FileLockedByAnotherProgram_SaysSo()
    {
        string path = WriteJsonFile();
        var vm = CreateViewModel((_, _, _) => throw new InvalidOperationException("nothing should load"));

        var toasts = await ToastsOpeningLocked(path, () => vm.OpenPathAsync(path));

        Assert.Contains(toasts, toast => toast.Contains("doc.json"));
        Assert.False(vm.IsFileOpen);
    }

    [Theory]
    [InlineData("--lines", "2-3")]
    [InlineData("--bytes", "0-9")]
    public async Task OpenExcerpt_FileLockedByAnotherProgram_SaysSo(string option, string range)
    {
        string path = WriteLinesFile(10);
        var vm = CreateViewModel((_, _, _) => throw new InvalidOperationException("nothing should load"));

        var toasts = await ToastsOpeningLocked(path, () => vm.OpenStartupAsync(StartupArguments.Parse([path, option, range])));

        Assert.Contains(toasts, toast => toast.Contains("lines.ndjson"));
        Assert.False(vm.IsFileOpen);
    }
}
