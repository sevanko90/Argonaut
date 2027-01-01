using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Argonaut.Features.Hex.Structs;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Indexing;
using Argonaut.Engine.Indexing.Lines;
using Argonaut.Engine.Locations;
using Argonaut.Engine.Logging;
using Argonaut.Engine.Progress;
using Argonaut.Engine.Saving;
using Argonaut.Engine.Selection;
using Argonaut.Engine.Settings;
using Argonaut.Engine.Text;
using Argonaut.Engine.Transforms;
using Argonaut.Features.Json;
using Argonaut.Features.Json.Schema;
using Argonaut.Features.Json.ArrayTable;
using Argonaut.Features.Json.Diff;
using Argonaut.Shell.CommandLine;
using Argonaut.Shell.Dialogs;
using Argonaut.Shell.Escaped;
using Argonaut.Ui.Documents;
using Argonaut.Ui.Documents.Navigation;
using Argonaut.Ui.Documents.Numbering;
using Argonaut.Ui.Find;
using Argonaut.Ui.Notifications;
using Argonaut.Ui.Progress;
using Argonaut.Ui.ViewModels;
using Avalonia.Threading;
using Argonaut.Ui.Launching;

using Argonaut.Engine.Http;
using Argonaut.Features.Requests;
using Argonaut.Features.Raw;
using Argonaut.Shell.Files;
using Argonaut.Shell.Sources;

namespace Argonaut.Shell;

/// <summary>
/// Shell-level application state and the open/close file lifecycle, factored out of
/// <see cref="MainWindow"/>'s code-behind. Owns the current document view model, the status
/// line, window title, recent-file list, the find controller, and the theme preference. The
/// header's document-specific toolbar (date hints, expand depth) is owned by each document
/// view model instead - see <see cref="IDocumentViewModel.Toolbar"/>.
///
/// All members run on the UI thread; awaits resume there per the app's threading convention
/// (see CLAUDE.md), so the only explicit marshalling is in <see cref="ProgressEntry.Report"/>,
/// which is invoked from a background indexing/search thread.
///
/// Document disposal follows <see cref="IDocumentViewModel"/>'s lifetime contract: this view
/// model disposes any document it builds that never becomes <see cref="CurrentDocument"/> (a
/// stale open superseded by a newer request, or a failed load); a document that is published
/// is disposed by its hosting view's DetachedFromVisualTree handler when the content swap
/// tears it down.
/// </summary>
public sealed class MainWindowViewModel : ObservableObject, IRequestSender, IDocumentNavigation
{
    /// <summary>
    /// Builds the document view model for a detected file kind. Injectable so tests can
    /// supply lightweight fakes in place of the real memory-mapping/indexing view models.
    /// </summary>
    public delegate Task<IDocumentViewModel> DocumentLoader(
        FileTypeDetector.FileKind fileType, IByteOrigin origin, IProgressReporter reporter);

    private const string DefaultTitle = AppInfo.Name;

    /// <summary>What a pasted document is called, since it has no file name.</summary>
    private const string PastedDocumentName = "Pasted text";
    private const string UnescapedSuffix = " (unescaped)";

    private const string NewDocumentName = "Untitled";

    /// <summary>
    /// Largest paste opened rather than declined. Not a clipboard limit - a clipboard will happily
    /// hold far more, and people do copy megabytes out of terminals and query grids. It is a
    /// sanity bound on what is worth holding as one managed array, given that the alternative
    /// (spilling to disk) is not available: see <see cref="PasteAsync"/>.
    /// </summary>
    internal const long MaxPasteBytes = 64L * 1024 * 1024;

    private readonly AppearanceSettings appearance;
    private readonly SavedSourceStore savedSources;
    private readonly IFileAccess fileAccess;
    private readonly ResponseDownloader? responseDownloader;
    private readonly ResponseStore? responseStore;

    // Where a file's unescaped text is written; null decodes only what is pasted.
    private readonly DecodedFileStore? decodedFiles;
    private readonly RawViewSettings rawViewSettings;
    private RequestEditorViewModel? requestEditor;

    // Stops the send in progress; null while nothing is being sent.
    private CancellationTokenSource? sendStopping;
    private readonly JsonViewSettings jsonViewSettings;
    private readonly IConfigLocationSource? configLocations;
    private readonly ISelectionFilterFiles filterFiles;
    private readonly Func<string, Task<bool>> confirmReplace;
    private readonly Func<Task<byte[]?>>? readClipboardBytes;
    private readonly DocumentLoader documentLoader;
    private readonly FindController findController;
    private readonly Func<IByteOrigin, Task<string?>>? pickSaveDestination;

    /// <summary>Shows a saved file in the file manager; none, and nothing is shown.</summary>
    private readonly ISystemLauncher? launcher;

    /// <summary>Asks where to save a copy of a kept response, offering the file name given; null
    /// when the user cancels.</summary>
    private readonly Func<string, Task<string?>>? pickCopyDestination;
    private readonly Func<string, Task<UnsavedChangesChoice>>? askAboutUnsavedChanges;
    private readonly Func<RequestSaveQuestion, Task<RequestSaveChoice>>? askAboutRequest;

    // Loads documents hosted inside other views - a failed request's server message.
    private readonly Func<FileTypeDetector.FileKind, IByteOrigin, Task<IDocumentViewModel>>? hostedDocumentLoader;
    private readonly Func<string, Task>? reportFailure;
    private readonly IFileReplacer fileReplacer;
    private readonly IDiagnosticLog log;

    // True from the moment a save starts until it has finished, failed or been abandoned. Every
    // path that would change the document on screen, or read its file, waits it out: the save
    // is about to unmap that file and swap it.
    private bool isSaving;

    private IDocumentViewModel? currentDocument;

    // The origins behind the document on screen - one, or two when diffing. Owned here rather
    // than by the document because an origin's lifetime is the open INPUT, not the view: a view
    // swap re-opens a source over the same origin, which is what stops switching from JSON to
    // Raw re-downloading a URL or re-materialising a paste. Released by AdoptOrigins when the
    // input actually changes; see IByteOrigin.
    private readonly List<IByteOrigin> ownedOrigins = new();

    // When the input is an escaped string: the original and its unescaped text, both held so the
    // toolbar can swap between them. One of them is in ownedOrigins; the other waits here.
    // incomingEscaped is the pair an open is publishing, taken up by AdoptOrigins.
    private EscapedInput? escapedInput;
    private EscapedInput? incomingEscaped;

    // Stops the decode of an escaped input, while there is one.
    private CancellationTokenSource? unescapeStopping;

    private readonly LineNumberingPreference lineNumbers;

    private string? currentFilePath;
    private FileTypeDetector.FileKind currentKind;
    private string statusText = "No file loaded";

    // Line endings belong to the input, not the view: counted once per adopted origin and kept
    // across view switches, which re-adopt the same origin.
    private readonly ILineEndingDetector lineEndings;
    private IByteOrigin? lineEndingsOrigin;
    private CancellationTokenSource? lineEndingsStop;
    private Task lineEndingsDetecting = Task.CompletedTask;
    private LineEndingTally? lineEndingsTally;
    private string? lineEndingLabel;
    private string? lineEndingToolTip;
    private string title = DefaultTitle;
    private string fileName = string.Empty;
    private IReadOnlyList<SavedSourceRow> recentSources = Array.Empty<SavedSourceRow>();
    private IReadOnlyList<SavedSourceRow> pinnedSources = Array.Empty<SavedSourceRow>();
    private ThemeMode themeMode;
    private ContentFontMode contentFontMode;
    private DocumentViewOption? selectedView;
    private bool isFindAvailable;
    private readonly RequestTicket openRequest = new();

    // Stops the scan finding an excerpt's lines, while there is one: an open that supersedes it
    // stops it reading the rest of a multi-GB file only to have its answer thrown away.
    private CancellationTokenSource? locatingLines;

    // Where every long operation the shell starts is reported - see ProgressBoard.
    private readonly ProgressBoard progressBoard;

    // The current load on the progress board, finished by every path that replaces or abandons
    // it so a load that was superseded never lingers in the bar. Null before the first load.
    private ProgressEntry? loadProgress;

    // The open request whose document is on screen, so stopping a load from the progress bar
    // knows whether it is closing a published document or abandoning one still loading.
    private long publishedRequest = -1;

    /// <summary>Raised when the find bar's status text should change (null clears it).</summary>
    public event Action<FindStatus?>? FindStatusChanged;

    /// <summary>Raised when the find bar should clear its term/status (file open, switch, or close).</summary>
    public event Action? FindBarResetRequested;

    /// <param name="settings">The app's settings; the shell keeps its appearance and saved sources
    /// there, and hands the document views their own blocks.</param>
    /// <param name="schemaCatalog">The schemas a JSON document can be bound to.</param>
    /// <param name="confirmReplace">
    /// Shows the "replace the loaded file?" confirmation and resolves to the user's choice.
    /// Injected so the lifecycle stays view-agnostic and unit-testable.
    /// </param>
    /// <param name="documentLoader">
    /// Overrides how documents are built (defaults to the real memory-mapped view models);
    /// tests inject fakes to exercise the lifecycle without real files or indexing.
    /// </param>
    /// <param name="pickSaveDestination">
    /// Asks where to save the given document, resolving to a path or null when the user cancels.
    /// Without one there is no Save As, and a document with no path cannot be saved.
    /// </param>
    /// <param name="askAboutUnsavedChanges">
    /// Asks Save / Don't Save / Cancel before something would drop unsaved edits. Without one,
    /// edits are dropped without asking - which is only ever right in a test.
    /// </param>
    /// <param name="reportFailure">Shows a message the user has to acknowledge. Falls back to a
    /// toast.</param>
    /// <param name="fileReplacer">How a save swaps its content in; <see cref="SiblingFileReplacer"/>
    /// unless a test substitutes one.</param>
    /// <param name="progressBoard">Where long operations are reported;
    /// <see cref="ProgressBoard.Shared"/> unless a test substitutes one.</param>
    /// <param name="log">Where the open/load path records what it did; nothing is kept without
    /// one.</param>
    /// <param name="configLocations">Where configuration files live on this machine, offered as
    /// places to browse from. Without one there are none to offer.</param>
    /// <param name="recipes">The recipes the raw view offers. Without one it offers only the
    /// built-in encodings.</param>
    /// <param name="structDefinitions">Where the hex view saves struct definitions. Without one
    /// it offers no saving.</param>
    /// <param name="launcher">Opens the links the views' value hints offer. Without one they
    /// open nothing.</param>
    public MainWindowViewModel(ISettingsStore settings, JsonSchemaCatalog schemaCatalog, Func<string, Task<bool>> confirmReplace,
        Func<Task<byte[]?>>? readClipboardBytes = null, DocumentLoader? documentLoader = null,
        Func<IByteOrigin, Task<string?>>? pickSaveDestination = null,
        Func<string, Task<UnsavedChangesChoice>>? askAboutUnsavedChanges = null,
        Func<string, Task>? reportFailure = null,
        IFileReplacer? fileReplacer = null,
        ProgressBoard? progressBoard = null,
        IDiagnosticLog? log = null,
        IConfigLocationSource? configLocations = null,
        ISelectionFilterFiles? filterFiles = null,
        IRecipeStore? recipes = null,
        IStructDefinitionStore? structDefinitions = null,
        ISystemLauncher? launcher = null,
        ILineEndingDetector? lineEndings = null,
        ISettingsSealer? settingsSealer = null,
        IFileAccess? fileAccess = null,
        ResponseDownloader? responseDownloader = null,
        Func<RequestSaveQuestion, Task<RequestSaveChoice>>? askAboutRequest = null,
        Func<FileTypeDetector.FileKind, IByteOrigin, Task<IDocumentViewModel>>? hostedDocumentLoader = null,
        ResponseStore? responseStore = null,
        Func<string, Task<string?>>? pickCopyDestination = null,
        IOriginExporter? exporter = null,
        DecodedFileStore? decodedFiles = null)
    {
        this.decodedFiles = decodedFiles;
        this.responseStore = responseStore;
        this.pickCopyDestination = pickCopyDestination;
        this.launcher = launcher;
        this.askAboutRequest = askAboutRequest;
        this.fileAccess = fileAccess ?? new PlainFileAccess();
        this.responseDownloader = responseDownloader;
        this.rawViewSettings = settings.Get<RawViewSettings>();
        this.lineEndings = lineEndings ?? new LineEndingDetector();
        this.appearance = settings.Get<AppearanceSettings>();
        this.savedSources = new SavedSourceStore(settings.Get<SavedSourcesBlock>(), settingsSealer);

        // Before anything downloads: whatever no saved request keeps is a crash's leftovers.
        decodedFiles?.Sweep();
        responseStore?.Sweep(this.savedSources.KeptResponses.Select(static k => k.FileName).ToHashSet());
        this.jsonViewSettings = settings.Get<JsonViewSettings>();
        this.configLocations = configLocations;
        this.filterFiles = filterFiles ?? new SelectionFilterFiles();
        this.confirmReplace = confirmReplace;
        this.readClipboardBytes = readClipboardBytes;
        this.lineNumbers = new LineNumberingPreference(settings.Get<LineNumberingSettings>());
        this.lineNumbers.PropertyChanged += (_, _) => OnPropertyChanged(nameof(NumberExcerptFromSource));
        // Saving a copy and opening elsewhere need a place to ask about, bytes to move and an app
        // to hand them to; without all three the hex view offers neither.
        var exportActions = exporter is not null && pickCopyDestination is not null && launcher is not null
            ? new DocumentExport(exporter, pickCopyDestination, launcher, log ?? NullDiagnosticLog.Instance)
            : null;
        var exportDestination = pickCopyDestination is not null
            ? new PickedFileExport(pickCopyDestination, log ?? NullDiagnosticLog.Instance)
            : null;
        var views = documentLoader is null
            ? new DocumentViewCatalog(settings, schemaCatalog, this.lineNumbers, recipes, launcher, settingsSealer: settingsSealer, exportActions: exportActions, structDefinitions: structDefinitions,
                exportDestination: exportDestination)
            : null;
        this.documentLoader = documentLoader ?? ((kind, origin, reporter) => views!.LoadAsync(kind, origin, reporter, navigation: this));
        this.hostedDocumentLoader = hostedDocumentLoader ?? (views is null ? null : (kind, origin) => views.LoadHostedAsync(kind, origin, navigation: this));
        this.pickSaveDestination = pickSaveDestination;
        this.askAboutUnsavedChanges = askAboutUnsavedChanges;
        this.reportFailure = reportFailure;
        this.fileReplacer = fileReplacer ?? SiblingFileReplacer.ForCurrentPlatform();
        this.progressBoard = progressBoard ?? ProgressBoard.Shared;
        this.log = log ?? NullDiagnosticLog.Instance;

        themeMode = appearance.Theme;
        contentFontMode = appearance.ContentFont;

        findController = new FindController(
            status => FindStatusChanged?.Invoke(status),
            () => currentFilePath is null ? null : this.progressBoard.Begin($"Searching {FileName}", StopFind));

        ReloadSavedSources();
    }

    /// <summary>What the progress bar shows.</summary>
    public ProgressBoard Progress => this.progressBoard;

    public IDocumentViewModel? CurrentDocument
    {
        get => currentDocument;
        private set
        {
            if (SetField(ref currentDocument, value))
                OnPropertyChanged(nameof(CanChooseContentFont));
        }
    }

    /// <summary>Whether the content font toggle does anything for what is shown: not in a view
    /// that is always monospaced (<see cref="IDocumentViewModel.FollowsContentFont"/>).</summary>
    public bool CanChooseContentFont => currentDocument?.FollowsContentFont ?? true;

    public string StatusText
    {
        get => statusText;
        private set => SetField(ref statusText, value);
    }

    /// <summary>The current input's line endings (<c>LF</c>, <c>CRLF</c>, <c>CR</c>, <c>Mixed</c>),
    /// or null while unknown, for an input with no line breaks, and for a comparison of two.</summary>
    public string? LineEndingLabel
    {
        get => lineEndingLabel;
        private set => SetField(ref lineEndingLabel, value);
    }

    /// <summary>What <see cref="LineEndingLabel"/> was counted from, and the count of each kind.</summary>
    public string? LineEndingToolTip
    {
        get => lineEndingToolTip;
        private set => SetField(ref lineEndingToolTip, value);
    }

    /// <summary>Whether the current document can have its line endings converted - one that writes
    /// line breaks (<see cref="ILineEndingDocument"/>) and can be saved now.</summary>
    public bool CanConvertLineEndings => currentDocument is ILineEndingDocument { CanConvertLineEndings: true };

    /// <summary>The kind of break the next save writes: a pending conversion's, or what the input
    /// uses throughout. What the indicator's menu marks as chosen.</summary>
    public LineEndingStyle? SavedLineEnding => this.lineEndingsTally?.Style switch
    {
        _ when (currentDocument as ILineEndingDocument)?.PendingLineEnding is { } pending => pending,
        LineEndingStyle.Lf or LineEndingStyle.CrLf or LineEndingStyle.Cr => this.lineEndingsTally?.Style,
        LineEndingStyle.None => (currentDocument as ILineEndingDocument)?.LineEnding,
        _ => null,
    };

    /// <summary>Has the current document's next save write every break as <paramref name="target"/>;
    /// choosing what the input already uses cancels a pending conversion.</summary>
    public void ConvertLineEndings(LineEndingStyle target)
    {
        if (currentDocument is ILineEndingDocument { CanConvertLineEndings: true } document)
            document.ConvertLineEndingsOnSave(target);
    }

    /// <summary>The status line for <paramref name="document"/>: where it is, then what its view says.</summary>
    private static string ComposeStatus(IDocumentViewModel document)
        => DocumentStatusLine.Compose(document.FilePath, document.StatusDetail);

    /// <summary>
    /// Counts the line endings of the input now adopted, unless they were already counted for this
    /// very origin. Only a single input has them; a comparison of two shows none, and neither do
    /// the hex and image views, which show no lines - switching to a text view counts them then.
    /// </summary>
    private void DetectLineEndingsOfInput()
    {
        var origin = this.ownedOrigins.Count == 1 && currentKind is not (FileTypeDetector.FileKind.Hex or FileTypeDetector.FileKind.Image) ? this.ownedOrigins[0] : null;
        if (ReferenceEquals(origin, this.lineEndingsOrigin))
            return;

        StopLineEndingDetection();
        this.lineEndingsOrigin = origin;
        this.lineEndingsTally = null;
        RefreshLineEndingLabel();
        if (origin is null)
            return;

        var stop = new CancellationTokenSource();
        this.lineEndingsStop = stop;
        this.lineEndingsDetecting = ShowLineEndingsAsync(origin, stop.Token);
    }

    private async Task ShowLineEndingsAsync(IByteOrigin origin, CancellationToken stopping)
    {
        LineEndingTally tally;
        try
        {
            tally = await this.lineEndings.DetectAsync(origin, stopping);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            this.log.Write($"Line ending detection failed: {ex}");
            return;
        }

        // Resumed on the UI thread; the input may have changed while the count ran.
        if (stopping.IsCancellationRequested || !ReferenceEquals(origin, this.lineEndingsOrigin))
            return;

        this.lineEndingsTally = tally;
        HandLineEndingsTo(currentDocument);
        RefreshLineEndingLabel();
    }

    /// <summary>Gives a document that writes line breaks the count of its own input, so it follows
    /// that convention - only when the count is of the input it reads.</summary>
    private void HandLineEndingsTo(IDocumentViewModel? document)
    {
        if (document is ILineEndingDocument writer && this.lineEndingsTally is { } tally
            && ReferenceEquals(document.Origin, this.lineEndingsOrigin))
            writer.UseInputLineEndings(tally);
    }

    /// <summary>The indicator: the input's line endings, and the conversion the next save makes.</summary>
    private void RefreshLineEndingLabel()
    {
        var writer = currentDocument as ILineEndingDocument;
        var pending = writer?.PendingLineEnding;

        // A document with no breaks yet - a new one - has nothing counted to show, but it does have
        // the break its new lines will use.
        LineEndingStyle? newLines = this.lineEndingsTally is { Style: LineEndingStyle.None } ? writer?.LineEnding : null;
        LineEndingLabel = LineEndingText.Label(this.lineEndingsTally, pending, newLines);
        LineEndingToolTip = LineEndingText.Describe(this.lineEndingsTally, pending, newLines);
        OnPropertyChanged(nameof(SavedLineEnding));
        OnPropertyChanged(nameof(CanConvertLineEndings));
        OnPropertyChanged(nameof(OffersLineEndingMenu));
        OnPropertyChanged(nameof(ShowsLineEndingText));
    }

    /// <summary>The indicator is a menu of conversions: there is something to show, and the
    /// document can convert.</summary>
    public bool OffersLineEndingMenu => LineEndingLabel is not null && CanConvertLineEndings;

    /// <summary>The indicator is plain text: there is something to show, and nothing to convert.</summary>
    public bool ShowsLineEndingText => LineEndingLabel is not null && !CanConvertLineEndings;

    /// <summary>Asks a count in flight to stop; returns at once and joins nothing.</summary>
    private void StopLineEndingDetection()
    {
        this.lineEndingsStop?.Cancel();
        this.lineEndingsStop = null;
    }

    /// <summary>
    /// Stops a count in flight and waits for it to let go of its source - what a save needs,
    /// since the count reads the file the save replaces. The next adoption counts again.
    /// </summary>
    private async Task StopLineEndingDetectionAndWaitAsync()
    {
        StopLineEndingDetection();
        this.lineEndingsOrigin = null;
        await this.lineEndingsDetecting;
    }

    public string Title
    {
        get => title;
        private set
        {
            if (SetField(ref title, value))
            {
                OnPropertyChanged(nameof(HeaderTitle));
                OnPropertyChanged(nameof(InputTitle));
            }
        }
    }

    /// <summary>What the title bar names the open document by: the file name, or the document's
    /// own <see cref="IDocumentViewModel.HeaderTitle"/>. Raised alongside <see cref="Title"/>, which
    /// changes whenever the document or its file does. An excerpt is named by its file; which
    /// lines it is, the excerpt control says.</summary>
    public string HeaderTitle => PartOf is { } whole ? whole.DisplayName : currentDocument?.HeaderTitle ?? FileName;

    /// <summary>
    /// Something is open to close: a document, or the request pane on its own - a request not yet
    /// sent, or one whose send failed, which has no document under it. The header's name and close
    /// button follow this, so there is always a way back to the empty state.
    /// </summary>
    public bool HasInput => IsFileOpen || IsRequestPaneVisible;

    /// <summary>What the header names: the document, or - with only the request pane open - the
    /// request.</summary>
    public string InputTitle => IsFileOpen ? HeaderTitle : RequestPaneTitle;

    private string RequestPaneTitle
        => requestEditor?.CurrentRequest is { } request ? new HttpLocator(request).DefaultName : "New request";

    /// <summary>True when a document is loaded; drives the toolbar's visibility.</summary>
    public bool IsFileOpen => currentFilePath is not null;

    /// <summary>The request pane, while the input is a request or New request was chosen; null
    /// otherwise.</summary>
    public RequestEditorViewModel? RequestEditor
    {
        get => requestEditor;
        private set
        {
            if (!SetField(ref requestEditor, value))
                return;

            OnPropertyChanged(nameof(IsRequestPaneVisible));
            OnPropertyChanged(nameof(HasInput));
            OnPropertyChanged(nameof(InputTitle));
            OnPropertyChanged(nameof(IsEmptyStateVisible));
            OnPropertyChanged(nameof(IsAwaitingResponse));
            OnPropertyChanged(nameof(IsShowingRequestFailure));
        }
    }

    public bool IsRequestPaneVisible => requestEditor is not null;

    /// <summary>The empty state shows when nothing is open and no request is being written.</summary>
    public bool IsEmptyStateVisible => !IsFileOpen && !IsRequestPaneVisible;

    /// <summary>
    /// Whether the window's paste shortcut opens the clipboard as a new document: only while the
    /// empty state is showing. With a document open, or the request pane, the keystroke belongs to
    /// whatever has focus - the raw editor, the URL box, the body.
    /// </summary>
    public bool CanPasteAsNewDocument => IsEmptyStateVisible && CanPaste;

    /// <summary>A request is being written and nothing has loaded under it yet.</summary>
    public bool IsAwaitingResponse => !IsFileOpen && requestEditor is { Failure: null };

    /// <summary>The last send failed, and the response area says so instead of showing a response.</summary>
    public bool IsShowingRequestFailure => !IsFileOpen && requestEditor is { Failure: not null };

    /// <summary>Whether <see cref="PasteAsync"/> can do anything - false when the view model was
    /// built without a clipboard reader.</summary>
    public bool CanPaste => this.readClipboardBytes is not null;

    /// <summary>The current file's name, shown in the toolbar.</summary>
    public string FileName
    {
        get => fileName;
        private set => SetField(ref fileName, value);
    }

    /// <summary>Full path of the current file, shown as the toolbar file-name tooltip.</summary>
    public string? FilePath => currentFilePath;

    /// <summary>All views the user can force onto the current file, for the status-bar switcher.</summary>
    public IReadOnlyList<DocumentViewOption> AvailableViews => DocumentViewCatalog.Options;

    /// <summary>
    /// The switcher's selection: reflects the current document's kind, and forces a view
    /// switch when the user picks a different one. Programmatic updates that merely mirror
    /// the already-current kind (on open, or after a switch completes) are inert - the guard
    /// below only fires <see cref="SwitchViewAsync"/> when the kind actually changed.
    /// </summary>
    public DocumentViewOption? SelectedView
    {
        get => selectedView;
        set
        {
            if (!SetField(ref selectedView, value))
                return;

            if (value is not null && currentFilePath is not null && value.Kind != currentKind)
            {
                // The switch may ask about unsaved changes first, and a dialog opening inside the
                // switcher's own selection commit is the re-entrancy CLAUDE.md warns about; the
                // switch also puts the selection back if the user cancels.
                var kind = value.Kind;
                if (HasUnsavedChanges || isSaving)
                    UiDeferral.AfterCurrentInput(() => _ = SwitchViewAsync(kind));
                else
                    _ = SwitchViewAsync(kind);
            }
        }
    }

    /// <summary>
    /// True while the current document is a partial result (some items indexed before a scan
    /// failure) - shows a permanent (non-dismissible - the user must fix or switch away from
    /// the underlying problem) warning banner. False for <see cref="IncompatibleViewModel"/>,
    /// which is itself the full failure display; never both at once since a zero-progress
    /// failure always swaps to that placeholder instead of publishing (see
    /// <see cref="LoadAndPublishAsync"/> / <see cref="OnDocumentPropertyChanged"/>).
    /// </summary>
    public bool IsFailureBannerVisible => currentDocument is not null and not IncompatibleViewModel && currentDocument.IndexFailure is not null;

    /// <summary>See <see cref="IndexFailureFormatting.DescribeLocation"/> for the current
    /// document's failure, or null when there is none (or nothing to show).</summary>
    public string? FailureLocationText => currentDocument?.IndexFailure is { } f ? IndexFailureFormatting.DescribeLocation(f) : null;

    /// <summary>Whether the failure banner's location can be jumped to in the raw viewer (needs
    /// a byte offset - see <see cref="JumpToFailureLocationAsync"/>).</summary>
    public bool CanJumpToFailureLocation => currentDocument?.IndexFailure?.ByteOffset is not null;

    /// <summary>True when the current document has something searchable - false for the
    /// incompatible-file placeholder, which hides the find bar entirely.</summary>
    public bool IsFindAvailable
    {
        get => isFindAvailable;
        private set => SetField(ref isFindAvailable, value);
    }

    // What the documents this view model loads ask of it. Each starts the work and returns: a
    // document has no use for when it ends, and may itself be gone by then.
    void IDocumentNavigation.ShowInTextView(ByteRange range) => _ = RevealInTextViewAsync(range);

    void IDocumentNavigation.OpenArrayTable(ArrayTableRequest request) => _ = OpenArrayTableAsync(request);

    void IDocumentNavigation.OpenDocument(OpenDocumentRequest request)
        => _ = OpenBytesAsync(request.Bytes, request.DisplayName, request.Description);

    /// <summary>
    /// Switches to the raw viewer (if not already showing it) and jumps to
    /// <paramref name="byteOffset"/> - the shell-mediated action behind every failure
    /// location's "Line N" link (the JSON banner's and the incompatible placeholder's alike).
    /// See <see cref="RevealInTextViewAsync"/>.
    /// </summary>
    public Task JumpToRawOffsetAsync(long byteOffset) => RevealInTextViewAsync(ByteRange.At(byteOffset));

    /// <summary>
    /// Switches to the raw viewer (if not already showing it) and reveals
    /// <paramref name="range"/> there - behind <see cref="IDocumentNavigation.ShowInTextView"/> (JsonView's
    /// "Show in text view" on a node's menu, and its "view in raw" link on a truncated value).
    /// Asks the current document for the CAPABILITY (<see cref="IByteRangeNavigable"/>) rather
    /// than matching its concrete type, so the shell holds no concrete-type match on a document
    /// at all (see docs/architecture.md).
    /// </summary>
    public async Task RevealInTextViewAsync(ByteRange range)
    {
        if (currentKind != FileTypeDetector.FileKind.Unidentified)
        {
            await SwitchViewAsync(FileTypeDetector.FileKind.Unidentified, range);
            return;
        }

        if (CurrentDocument is IByteRangeNavigable navigable)
            await navigable.RevealByteRangeAsync(range);
    }

    /// <summary>Recently opened sources, newest first, without the pinned ones.</summary>
    public IReadOnlyList<SavedSourceRow> RecentSources
    {
        get => recentSources;
        private set => SetField(ref recentSources, value);
    }

    /// <summary>The pinned sources, in the order they were pinned.</summary>
    public IReadOnlyList<SavedSourceRow> PinnedSources
    {
        get => pinnedSources;
        private set => SetField(ref pinnedSources, value);
    }

    /// <summary>The configuration folders that exist right now. Read when the list is shown, not
    /// cached, so it reflects the machine as it is.</summary>
    public IReadOnlyList<ConfigLocation> GetConfigLocations() => configLocations?.GetExisting() ?? [];

    /// <summary>Pins the saved source if it is not pinned, unpins it if it is.</summary>
    public void TogglePin(string id)
    {
        savedSources.TogglePin(id);
        ReloadSavedSources();
    }

    /// <summary>True when "Compare with…" applies: the current document is being viewed as
    /// JSON. The semantic diff is a JSON-tree feature; other kinds have no tree to align.</summary>
    public bool CanCompare => currentKind == FileTypeDetector.FileKind.Json;

    /// <summary>
    /// Diffs the currently open file (left) against <paramref name="rightPath"/> (right) via
    /// <see cref="OpenDiffAsync"/>. Entered explicitly through the "Compare with…" menu, so
    /// unlike <see cref="OpenPathsAsync"/> it trusts the user's pick instead of running
    /// <see cref="FileTypeDetector"/> on it - requires a document already open to serve as
    /// the left side.
    /// </summary>
    public async Task CompareWithAsync(string rightPath)
    {
        if (this.ownedOrigins.Count == 0 || string.IsNullOrWhiteSpace(rightPath))
            return;

        var normalizedRight = Path.GetFullPath(rightPath);
        if (!File.Exists(normalizedRight))
            return;

        // The left side is the origin already open, not a fresh one over the same path: the
        // diff then shares the current document's materialisation instead of duplicating it.
        await OpenDiffAsync(this.ownedOrigins[0], new FileByteOrigin(normalizedRight));
    }

    /// <summary>
    /// Diffs <paramref name="leftPath"/> against <paramref name="rightPath"/>, replacing the
    /// current document (if any) with a <see cref="JsonDiffViewModel"/>. Entered explicitly -
    /// never via <see cref="FileTypeDetector"/> - so the published document carries
    /// <see cref="FileTypeDetector.FileKind.Unknown"/>: the view switcher shows no selection
    /// for it, and picking any view there re-indexes the left file as that kind through the
    /// normal switch path, disposing the diff on the way out. Not added to saved sources in v1
    /// (a diff is not a reopenable path). Shared core behind <see cref="CompareWithAsync"/>
    /// (which requires a document already open) and <see cref="OpenPathsAsync"/> (the
    /// command-line startup path, which has none yet).
    /// </summary>
    public async Task OpenDiffAsync(IByteOrigin leftOrigin, IByteOrigin rightOrigin)
    {
        CloseRequestPane();
        var requestId = BeginOpenRequest();
        string leftPath = leftOrigin.LocationText();
        string rightPath = rightOrigin.LocationText();

        // UI hygiene: clears the highlight term and the find-bar status before the swap. NOT
        // crash safety - that comes from each search scan owning its own chunk mappings, so a
        // scan still running over the outgoing document holds nothing that document needs back.
        // The outgoing load's reporter must go quiet first either way.
        DetachFind();
        FindBarResetRequested?.Invoke();
        loadProgress?.Finish();
        StatusText = $"Comparing {leftPath} with {rightPath}…";

        var document = new JsonDiffViewModel(jsonViewSettings);
        try
        {
            await document.LoadAsync(leftOrigin, rightOrigin);
        }
        catch (Exception ex)
        {
            this.log.Write($"OpenDiff: load threw: {ex}");
            document.Dispose();
            if (rightOrigin != this.ownedOrigins.FirstOrDefault())
                rightOrigin.Dispose();
            if (openRequest.IsCurrent(requestId))
                StatusText = $"{leftPath} — failed to open comparison";
            return;
        }

        if (!openRequest.IsCurrent(requestId))
        {
            document.Dispose();
            rightOrigin.Dispose();
            return;
        }

        PublishDocument(document, leftPath, FileTypeDetector.FileKind.Unknown, addToRecents: false,
            origins: new[] { leftOrigin, rightOrigin });
    }

    /// <summary>
    /// Opens the JSON array occupying <paramref name="request"/>'s byte range as a table,
    /// replacing the current document with a <see cref="JsonArrayTableViewModel"/>. Modelled on
    /// <see cref="OpenDiffAsync"/>, and entered the same way - explicitly, never via
    /// <see cref="FileTypeDetector"/> - so the published document carries
    /// <see cref="FileTypeDetector.FileKind.Unknown"/>: the view switcher shows no selection for
    /// it, and picking any view there re-indexes the origin file as that kind through the normal
    /// switch path, which is a second route back for free. Publishing it as
    /// <see cref="FileTypeDetector.FileKind.Json"/> instead would make
    /// <see cref="SwitchViewAsync"/> no-op on the unchanged kind and strand the user on the
    /// banner link. Not added to saved sources - a byte range is not a reopenable place.
    ///
    /// The table reports its own indexing progress (like a diff), so the shell's part is only to
    /// silence the outgoing load's reporter.
    /// </summary>
    public async Task OpenArrayTableAsync(ArrayTableRequest request)
    {
        var requestId = BeginOpenRequest();

        // UI hygiene before the swap, exactly as OpenDiffAsync does it - see the remark there
        // for why this is not what makes the swap safe.
        DetachFind();
        FindBarResetRequested?.Invoke();
        loadProgress?.Finish();
        string sourceName = request.Origin.LocationText();
        StatusText = $"Opening {request.ArrayPath} as a table…";

        var document = new JsonArrayTableViewModel(jsonViewSettings);
        try
        {
            await document.LoadAsync(request.Origin, request.Offset, request.Length, request.ArrayPath,
                navigateBack: NavigateBackToJsonAsync);
        }
        catch (Exception ex)
        {
            this.log.Write($"OpenArrayTable: load threw: {ex}");
            document.Dispose();
            if (openRequest.IsCurrent(requestId))
                StatusText = $"{sourceName} — failed to open as a table";
            return;
        }

        if (!openRequest.IsCurrent(requestId))
        {
            document.Dispose();
            return;
        }

        // The table is a byte range of the document it came from, so it re-adopts that same
        // origin - nothing new is materialised, and Back re-opens the JSON view over it.
        PublishDocument(document, sourceName, FileTypeDetector.FileKind.Unknown, addToRecents: false,
            origins: new[] { request.Origin });
    }

    /// <summary>
    /// The table's Back: reload the origin file as JSON, then reveal the path the table was
    /// opened from. The reveal is a capability query (<see cref="IPathNavigable"/>), not a type
    /// test - see <see cref="JumpToRawOffsetAsync"/>.
    ///
    /// <see cref="SwitchViewAsync"/> reaches <see cref="SetCurrentDocument"/>, which disposes the
    /// outgoing document - the very table whose toolbar raised this - BEFORE the swap. So
    /// everything after that first await runs with that document already torn down. Nothing here
    /// touches it: <paramref name="originPath"/> is a string the toolbar captured at
    /// construction, and the reveal targets whatever document is current afterwards.
    /// </summary>
    private async Task NavigateBackToJsonAsync(string originPath)
    {
        await SwitchViewAsync(FileTypeDetector.FileKind.Json);

        if (CurrentDocument is IPathNavigable navigable)
            await navigable.NavigateToPathAsync(originPath);
    }

    /// <summary>
    /// Command-line startup entry point (see <see cref="App"/>): opens <paramref name="first"/>
    /// normally, unless <paramref name="second"/> is also given and both paths detect as
    /// <see cref="FileTypeDetector.FileKind.Json"/> - in which case they're diffed directly via
    /// <see cref="OpenDiffAsync"/> instead of either being opened singly. Detection here is what
    /// lets two JSON paths enter diff mode with no explicit user action; contrast
    /// <see cref="CompareWithAsync"/>, which trusts an already-open document plus an explicit
    /// "Compare with…" pick rather than detecting. When the pair doesn't both classify as JSON
    /// (or <paramref name="second"/> doesn't exist), <paramref name="second"/> is dropped and
    /// <paramref name="first"/> opens alone, with a toast explaining why. Only this command-line
    /// path detects a second file automatically - drag-drop, "Compare with…", and macOS's
    /// Open-With activation are untouched and keep their existing single-file/explicit-diff
    /// behaviour.
    /// </summary>
    public async Task OpenPathsAsync(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(second))
        {
            await OpenPathAsync(first);
            return;
        }

        var normalizedFirst = string.IsNullOrWhiteSpace(first) ? null : Path.GetFullPath(first);
        var normalizedSecond = Path.GetFullPath(second);

        bool bothJson = false;
        IByteOrigin? firstOrigin = null;
        IByteOrigin? secondOrigin = null;
        if (normalizedFirst is not null && File.Exists(normalizedFirst) && File.Exists(normalizedSecond))
        {
            try
            {
                firstOrigin = new FileByteOrigin(normalizedFirst);
                secondOrigin = new FileByteOrigin(normalizedSecond);
                bothJson = FileTypeDetector.DetectFileType(firstOrigin) == FileTypeDetector.FileKind.Json
                    && FileTypeDetector.DetectFileType(secondOrigin) == FileTypeDetector.FileKind.Json;
            }
            catch (Exception ex)
            {
                this.log.Write($"OpenPaths: DetectFileType threw: {ex}");
            }
        }

        if (bothJson)
        {
            await OpenDiffAsync(firstOrigin!, secondOrigin!);
            return;
        }

        firstOrigin?.Dispose();
        secondOrigin?.Dispose();

        await OpenPathAsync(first);
        if (currentFilePath is not null)
            ToastService.Show("Second file ignored — both files must be JSON to open as a diff.");
    }

    /// <summary>
    /// What the command line asked to open (see <see cref="App"/>): one file or a pair to compare
    /// (<see cref="OpenPathsAsync"/>), optionally in a forced view, a run of one file's lines
    /// as an excerpt (<see cref="OpenExcerptAsync"/>), or the lines a filter file lists
    /// (<see cref="OpenSelectionAsync"/>).
    /// </summary>
    public async Task OpenStartupAsync(StartupArguments startup)
    {
        string? first = startup.Paths.Count > 0 ? startup.Paths[0] : null;
        string? second = startup.Paths.Count > 1 ? startup.Paths[1] : null;

        if (startup.FilterPath is { } filterPath && startup.FilterUnit is { } unit && first is not null)
            await OpenSelectionAsync(first, filterPath, unit, startup.View);
        else if (startup.Lines is { } lines && first is not null)
            await OpenExcerptAsync(first, lines, startup.View);
        else if (startup.Bytes is { } bytes && first is not null)
            await OpenByteExcerptAsync(first, bytes, startup.View);
        else if (startup.View is { } view && second is null)
            await OpenPathAsync(first, view);
        else
            await OpenPathsAsync(first, second);
    }

    /// <summary>
    /// Opens lines <paramref name="lines"/> of <paramref name="path"/> as a document of their own
    /// (<see cref="ExcerptByteOrigin"/>). Finding where they are reads the file up to the last of
    /// them, which for a range deep into a multi-GB file is seconds of work - so it runs on the
    /// background, on the progress board, and its Stop abandons the open.
    /// </summary>
    public async Task OpenExcerptAsync(string path, LineSpan lines, FileTypeDetector.FileKind? view = null)
    {
        var normalizedPath = Path.GetFullPath(path);
        if (!File.Exists(normalizedPath))
        {
            ToastService.Show($"\"{Path.GetFileName(normalizedPath)}\" doesn't exist.");
            return;
        }

        // Asked before the scan so a document with changes is settled before seconds of waiting.
        // Changes still there after it were agreed to be discarded; the document stays editable
        // while the scan runs, and changes made then were not, so they are asked about after it.
        if (RefusedWhileSaving() || !await ResolveUnsavedChangesAsync($"opening \"{Path.GetFileName(normalizedPath)}\""))
            return;

        bool discardAgreed = HasUnsavedChanges;

        var whole = new FileByteOrigin(normalizedPath);
        var requestId = BeginOpenRequest();
        string wanted = ExcerptByteOrigin.Describe(new LocatedLines(default, lines.First, lines.Last), CompactCount.FormatRange);
        using var stopping = new CancellationTokenSource();
        locatingLines = stopping;
        var progress = this.progressBoard.Begin($"Finding {wanted} of {whole.DisplayName}", stopping.Cancel);

        LocatedLines? located;
        try
        {
            located = await Task.Run(() =>
            {
                var source = whole.Open();
                try
                {
                    return LineRangeLocator.Locate(source, lines.First, lines.Last, progress, stopping.Token);
                }
                finally
                {
                    source.Release();
                }
            });
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                this.log.Write($"OpenExcerpt: locating lines threw: {ex}");
                ToastService.Show(CouldNotRead(whole.DisplayName, ex));
            }

            whole.Dispose();
            return;
        }
        finally
        {
            progress.Finish();
            if (locatingLines == stopping)
                locatingLines = null;
        }

        if (!openRequest.IsCurrent(requestId))
        {
            whole.Dispose();
            return;
        }

        if (located is not { } found)
        {
            ToastService.Show($"\"{whole.DisplayName}\" has fewer than {lines.First:N0} lines.");
            whole.Dispose();
            return;
        }

        if (RefusedWhileSaving()
            || (!discardAgreed && !await ResolveUnsavedChangesAsync($"opening \"{whole.DisplayName}\""))
            || !openRequest.IsCurrent(requestId))
        {
            whole.Dispose();
            return;
        }

        if (found.LastLine == found.FirstLine && found.Range.Length > LongLineHint)
            ToastService.Show($"Line {found.FirstLine:N0} is {found.Range.Length / (1024 * 1024):N0} MB long — --bytes opens part of it.");
        else if (lines.Last is { } last && found.LastLine < last)
            ToastService.Show($"\"{whole.DisplayName}\" ends at line {found.LastLine:N0}.");

        ExcerptByteOrigin excerpt;
        try
        {
            excerpt = new ExcerptByteOrigin(whole, found);
        }
        catch (Exception ex)
        {
            // The file shrank or went away since the scan read it.
            this.log.Write($"OpenExcerpt: excerpt threw: {ex}");
            ToastService.Show(CouldNotRead(whole.DisplayName, ex));
            whole.Dispose();
            return;
        }

        await OpenOriginAsync(excerpt, addToRecents: false, view);
    }

    /// <summary>
    /// Opens the lines (or byte ranges) the filter file at <paramref name="filterPath"/> lists, of
    /// the file at <paramref name="path"/>, as one read-only document
    /// (<see cref="SelectionByteOrigin"/>). Finding a selection of lines reads the file up to the
    /// last of them, so it runs on the background, on the progress board, and its Stop abandons the
    /// open - as for an excerpt.
    ///
    /// The view is the one the whole file detects as, unless <paramref name="view"/> says
    /// otherwise: a few lines of a file say less about what it is than its start does. A JSON
    /// file's lines are not JSON documents, so its selection opens as raw text.
    /// </summary>
    public async Task OpenSelectionAsync(string path, string filterPath, SelectionUnit unit, FileTypeDetector.FileKind? view = null)
    {
        var normalizedPath = Path.GetFullPath(path);
        if (!File.Exists(normalizedPath))
        {
            ToastService.Show($"\"{Path.GetFileName(normalizedPath)}\" doesn't exist.");
            return;
        }

        string filterName = Path.GetFileName(filterPath);
        SelectionFilter filter;
        try
        {
            filter = this.filterFiles.Read(Path.GetFullPath(filterPath), unit);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            ToastService.Show($"The filter file \"{filterName}\" doesn't exist.");
            return;
        }
        catch (SelectionFilterException ex)
        {
            ToastService.Show($"\"{filterName}\" {ex.Message}");
            return;
        }
        catch (Exception ex)
        {
            this.log.Write($"OpenSelection: reading the filter threw: {ex}");
            ToastService.Show(CouldNotRead(filterName, ex));
            return;
        }

        if (filter.Ranges.IsEmpty)
        {
            ToastService.Show($"\"{filterName}\" lists no {(unit == SelectionUnit.Lines ? "lines" : "byte ranges")}.");
            return;
        }

        if (RefusedWhileSaving() || !await ResolveUnsavedChangesAsync($"opening \"{Path.GetFileName(normalizedPath)}\""))
            return;

        bool discardAgreed = HasUnsavedChanges;

        var whole = new FileByteOrigin(normalizedPath);
        var checkpoints = new LineCheckpoints();
        var requestId = BeginOpenRequest();
        using var stopping = new CancellationTokenSource();
        locatingLines = stopping;
        var progress = this.progressBoard.Begin($"Finding the {(unit == SelectionUnit.Lines ? "lines" : "ranges")} {filterName} lists in {whole.DisplayName}", stopping.Cancel);

        LineSelection selection;
        FileTypeDetector.FileKind kind;
        try
        {
            (selection, kind) = await Task.Run(() =>
            {
                var source = whole.Open();
                try
                {
                    var found = LineSelectionLocator.Locate(source, filter, progress, stopping.Token, checkpoints);
                    var detected = view ?? FileTypeDetector.DetectFileType(whole);
                    return (found, detected is FileTypeDetector.FileKind.Json or FileTypeDetector.FileKind.Xml ? FileTypeDetector.FileKind.Unidentified : detected);
                }
                finally
                {
                    source.Release();
                }
            });
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                this.log.Write($"OpenSelection: locating the selection threw: {ex}");
                ToastService.Show(CouldNotRead(whole.DisplayName, ex));
            }

            whole.Dispose();
            return;
        }
        finally
        {
            progress.Finish();
            if (locatingLines == stopping)
                locatingLines = null;
        }

        if (!openRequest.IsCurrent(requestId))
        {
            whole.Dispose();
            return;
        }

        if (selection.IsEmpty)
        {
            ToastService.Show($"Nothing {filterName} lists is in \"{whole.DisplayName}\".");
            whole.Dispose();
            return;
        }

        if (RefusedWhileSaving()
            || (!discardAgreed && !await ResolveUnsavedChangesAsync($"opening \"{whole.DisplayName}\""))
            || !openRequest.IsCurrent(requestId))
        {
            whole.Dispose();
            return;
        }

        if (selection.RangesPastEnd > 0)
        {
            ToastService.Show(selection.RangesPastEnd == 1
                ? $"1 range in {filterName} is past the end of \"{whole.DisplayName}\"."
                : $"{selection.RangesPastEnd:N0} ranges in {filterName} are past the end of \"{whole.DisplayName}\".");
        }

        StopFollowingFilter();
        var origin = new SelectionByteOrigin(whole, selection);
        this.selectionFilterName = filterName;
        this.selectionFilterPath = Path.GetFullPath(filterPath);
        this.selectionUnit = unit;
        this.selectionCheckpoints = checkpoints;
        this.followedSelection = origin;
        await OpenOriginAsync(origin, addToRecents: false, kind);

        if (ReferenceEquals(Selection, origin))
            this.filterWatch = this.filterFiles.Watch(this.selectionFilterPath, () => _ = ReloadSelectionAsync());
    }

    /// <summary>
    /// The filter file changed: reads it again, finds its lines - from the checkpoints the last
    /// pass left, so a chunk or two per range rather than the file - and reopens the selection in
    /// the same view, on the line that was selected (or the next one still in it). A filter that
    /// no longer reads keeps the selection as it was. One reload at a time; a change during one
    /// runs another after it.
    /// </summary>
    private async Task ReloadSelectionAsync()
    {
        if (this.reloadingSelection)
        {
            this.reloadAgain = true;
            return;
        }

        this.reloadingSelection = true;
        try
        {
            do
            {
                this.reloadAgain = false;
                await ReloadSelectionOnceAsync();
            }
            while (this.reloadAgain);
        }
        finally
        {
            this.reloadingSelection = false;
        }
    }

    private async Task ReloadSelectionOnceAsync()
    {
        if (this.followedSelection is not { Whole.Locator: FileLocator { Path: var path } } current || !ReferenceEquals(Selection, current)
            || this.selectionFilterPath is not { } filterPath)
        {
            return;
        }

        string filterName = Path.GetFileName(filterPath);
        SelectionFilter filter;
        try
        {
            filter = this.filterFiles.Read(filterPath, this.selectionUnit);
        }
        catch (SelectionFilterException ex)
        {
            ToastService.Show($"\"{filterName}\" {ex.Message} Still showing what it listed before.");
            return;
        }
        catch (Exception ex)
        {
            this.log.Write($"ReloadSelection: reading the filter threw: {ex}");
            ToastService.Show($"\"{filterName}\" could not be read. Still showing what it listed before.");
            return;
        }

        var whole = new FileByteOrigin(path);
        var checkpoints = this.selectionCheckpoints;
        LineSelection selection;
        try
        {
            selection = await Task.Run(() =>
            {
                var source = whole.Open();
                try
                {
                    return LineSelectionLocator.Locate(source, filter, checkpoints: checkpoints);
                }
                finally
                {
                    source.Release();
                }
            });
        }
        catch (Exception ex)
        {
            this.log.Write($"ReloadSelection: locating the selection threw: {ex}");
            ToastService.Show(CouldNotRead(whole.DisplayName, ex));
            whole.Dispose();
            return;
        }

        // Something else was opened while the lines were being found.
        if (!ReferenceEquals(Selection, current))
        {
            whole.Dispose();
            return;
        }

        ByteRange? position = (CurrentDocument as IByteRangeNavigable)?.SelectedByteRange is { } selected
            ? current.FileRangeOf(selected)
            : null;
        var next = new SelectionByteOrigin(whole, selection);
        this.followedSelection = next;
        var kind = currentKind == FileTypeDetector.FileKind.Unknown ? FileTypeDetector.FileKind.Unidentified : currentKind;
        await OpenOriginAsync(next, addToRecents: false, kind);

        if (position is { } file && ReferenceEquals(Selection, next) && CurrentDocument is IByteRangeNavigable navigable)
            await navigable.RevealByteRangeAsync(next.ViewRangeOf(file));
    }

    /// <summary>Stops following the open selection's filter file - another input replaced it.</summary>
    private void StopFollowingFilter()
    {
        this.filterWatch?.Dispose();
        this.filterWatch = null;
        this.followedSelection = null;
        this.selectionCheckpoints = null;
    }

    /// <summary>The excerpt that is open, or null when the input is a whole document - what the
    /// excerpt chip shows, and what <see cref="OpenWholeFileAsync"/> leaves.</summary>
    public ExcerptByteOrigin? Excerpt => this.ownedOrigins.Count == 1 ? this.ownedOrigins[0] as ExcerptByteOrigin : null;

    /// <summary>The selection that is open, or null - what the same chip shows for a filter file.</summary>
    public SelectionByteOrigin? Selection => this.ownedOrigins.Count == 1 ? this.ownedOrigins[0] as SelectionByteOrigin : null;

    /// <summary>The filter file the open selection came from, by name. Kept with the open, since
    /// the selection itself knows only what it found.</summary>
    private string? selectionFilterName;

    // The open selection's filter file, followed while the selection is open (ReloadSelectionAsync):
    // where it is, what it counts, the watch on it, and the selection it last produced.
    private string? selectionFilterPath;
    private SelectionUnit selectionUnit;
    private LineCheckpoints? selectionCheckpoints;
    private IDisposable? filterWatch;
    private SelectionByteOrigin? followedSelection;
    private bool reloadingSelection;
    private bool reloadAgain;

    /// <summary>The whole file the open excerpt or selection is part of.</summary>
    private IByteOrigin? PartOf => (IByteOrigin?)Excerpt?.Whole ?? Selection?.Whole;

    /// <summary>The switch between an excerpt's source line numbers and counting from its start,
    /// shared with every view that shows them.</summary>
    public LineNumberingPreference LineNumbers => this.lineNumbers;

    /// <summary>True while the open input is part of a file: an excerpt or a selection.</summary>
    public bool IsExcerpt => PartOf is not null;

    /// <summary>Which part of the file is open, rounded to fit the title bar - "Lines 1m–2m",
    /// "1.2k lines selected" - or empty.</summary>
    public string ExcerptLabel => Excerpt is { } excerpt ? Capitalise(excerpt.ShortDescription)
        : Selection is { } selection ? Capitalise(selection.ShortDescription)
        : string.Empty;

    /// <summary>Exactly which part of which file is open - "Lines 1,000,000–2,000,000 of
    /// big.ndjson", "1,204 lines of big.ndjson, as picks.txt lists them" - or empty.</summary>
    public string ExcerptDescription => Excerpt is { } excerpt ? $"{Capitalise(excerpt.Description)} of {excerpt.Whole.DisplayName}"
        : Selection is { } selection ? $"{Capitalise(selection.Description)} from {selection.Whole.DisplayName}, as {this.selectionFilterName} lists them"
        : string.Empty;

    /// <summary>The file the excerpt or selection was taken from, by name - or empty.</summary>
    public string ExcerptSourceName => PartOf?.DisplayName ?? string.Empty;

    /// <summary>What numbering by the file shows: an excerpt's line numbers from where it
    /// starts, a selection's own file line numbers, or for either taken by bytes - whose line
    /// numbers are not known - each line labelled by the file offset it starts at.</summary>
    public string ExcerptSourceNumberingLabel => Excerpt switch
    {
        { Lines: { } lines } => $"As in the file, from line {lines.FirstLine:N0}",
        { } excerpt => $"File offsets, from byte {excerpt.Range.Offset:N0}",
        _ => Selection switch
        {
            { Selection.Unit: SelectionUnit.Lines } => "As in the file",
            { } => "File offsets",
            _ => string.Empty,
        },
    };

    /// <summary>Two-way face of <see cref="LineNumbers"/> for the excerpt controls.</summary>
    public bool NumberExcerptFromSource
    {
        get => this.lineNumbers.NumberExcerptsFromSource;
        set => this.lineNumbers.NumberExcerptsFromSource = value;
    }

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>
    /// Leaves the excerpt or selection for the whole file it came from, in the same view and at
    /// the same place: what is selected in it (or its first line) is revealed in the file, where
    /// it is there. No "replace?" question - it is the same file - but unsaved edits to an
    /// excerpt are asked about, since they would be lost.
    /// </summary>
    public async Task OpenWholeFileAsync()
    {
        var part = (IByteOrigin?)Excerpt ?? Selection;
        if (PartOf is not { Locator: FileLocator { Path: var path } } whole || !File.Exists(path))
            return;

        if (RefusedWhileSaving() || !await ResolveUnsavedChangesAsync($"opening the whole of \"{whole.DisplayName}\""))
            return;

        // The save the user may just have chosen ends the excerpt; nothing left to leave.
        if (!ReferenceEquals((IByteOrigin?)Excerpt ?? Selection, part))
            return;

        var selected = (CurrentDocument as IByteRangeNavigable)?.SelectedByteRange ?? ByteRange.At(0);
        var reveal = part switch
        {
            ExcerptByteOrigin excerpt => new ByteRange(excerpt.Range.Offset + selected.Offset, selected.Length),
            SelectionByteOrigin selection => selection.FileRangeOf(selected),
            _ => ByteRange.At(0),
        };
        FileTypeDetector.FileKind? view = currentKind == FileTypeDetector.FileKind.Unknown ? null : currentKind;

        await OpenOriginAsync(new FileByteOrigin(path), addToRecents: true, view);

        if (CurrentDocument is IByteRangeNavigable navigable && CurrentDocument.Origin?.Locator is FileLocator { } opened && opened.IsSamePlace(new FileLocator(path)))
            await navigable.RevealByteRangeAsync(reveal);
    }

    /// <summary>How long a single line has to be before opening it by line earns a pointer to
    /// <c>--bytes</c> - long enough that it is the file's shape (minified JSON, one giant record)
    /// rather than an unusually long line.</summary>
    private const long LongLineHint = 64L * 1024 * 1024;

    /// <summary>
    /// Opens bytes <paramref name="bytes"/> of <paramref name="path"/> as a document of their own
    /// (<see cref="ExcerptByteOrigin.OfBytes"/>) - for a file whose lines are too long to ask for
    /// by line. Nothing is scanned: the range is the bytes asked for, moved back to the start of
    /// a character if it began inside one, and cut short at the end of the file. The view is
    /// detected from the bytes themselves unless <paramref name="view"/> says otherwise; a slice
    /// of something structured usually detects as raw text, which is the view it is for.
    /// </summary>
    public async Task OpenByteExcerptAsync(string path, ByteSpan bytes, FileTypeDetector.FileKind? view = null)
    {
        var normalizedPath = Path.GetFullPath(path);
        if (!File.Exists(normalizedPath))
        {
            ToastService.Show($"\"{Path.GetFileName(normalizedPath)}\" doesn't exist.");
            return;
        }

        if (RefusedWhileSaving() || !await ResolveUnsavedChangesAsync($"opening \"{Path.GetFileName(normalizedPath)}\""))
            return;

        var whole = new FileByteOrigin(normalizedPath);
        ExcerptByteOrigin excerpt;
        try
        {
            long length = whole.AvailableLength;
            if (bytes.First >= length)
            {
                ToastService.Show($"\"{whole.DisplayName}\" is only {length:N0} bytes long.");
                whole.Dispose();
                return;
            }

            // Only the few bytes a backoff can reach are read, through a source of their own.
            long start;
            long headStart = Math.Max(0, bytes.First - Utf8Boundary.MaxBackoff);
            var head = whole.OpenRange(headStart, bytes.First + 1 - headStart);
            try
            {
                start = headStart + Utf8Boundary.CharacterStartAtOrBefore(head, bytes.First - headStart);
            }
            finally
            {
                head.Release();
            }

            long end = bytes.Last is { } last ? Math.Min(length, last + 1) : length;
            if (bytes.Last is { } asked && asked + 1 > length)
                ToastService.Show($"\"{whole.DisplayName}\" ends at byte {length - 1:N0}.");

            excerpt = ExcerptByteOrigin.OfBytes(whole, new ByteRange(start, end - start));
        }
        catch (Exception ex)
        {
            this.log.Write($"OpenByteExcerpt: reading the file threw: {ex}");
            ToastService.Show(CouldNotRead(whole.DisplayName, ex));
            whole.Dispose();
            return;
        }

        await OpenOriginAsync(excerpt, addToRecents: false, view);
    }

    public ThemeMode ThemeMode
    {
        get => themeMode;
        private set => SetField(ref themeMode, value);
    }

    /// <summary>Cycles System → Light → Dark → System and persists the choice. The view reacts
    /// to <see cref="ThemeMode"/> to apply the Avalonia theme variant and swap the toggle icon.</summary>
    public void ToggleTheme()
    {
        ThemeMode = ThemeMode switch
        {
            ThemeMode.System => ThemeMode.Light,
            ThemeMode.Light => ThemeMode.Dark,
            _ => ThemeMode.System
        };
        appearance.Theme = ThemeMode;
    }

    public ContentFontMode ContentFontMode
    {
        get => contentFontMode;
        private set => SetField(ref contentFontMode, value);
    }

    /// <summary>Toggles Monospace ↔ SansSerif and persists the choice. The view reacts to
    /// <see cref="ContentFontMode"/> to swap the AppContentFontFamily resource and tooltip.</summary>
    public void ToggleContentFont()
    {
        if (!CanChooseContentFont)
            return;

        ContentFontMode = ContentFontMode == ContentFontMode.Monospace
            ? ContentFontMode.SansSerif
            : ContentFontMode.Monospace;
        appearance.ContentFont = ContentFontMode;
    }

    /// <summary>What a toast about a saved source that cannot be reopened offers.</summary>
    public const string RemoveFromListLabel = "Remove from list";

    /// <summary>
    /// Opens a saved source again from where its locator says it is. A file that is no longer
    /// there is not opened and not forgotten: the entry stays, and a toast offers to remove it -
    /// a file on a drive that is not mounted right now is still worth keeping.
    /// </summary>
    public void OpenSavedSource(string id)
    {
        if (savedSources.Find(id) is { Locator: HttpLocator http })
        {
            _ = ReopenRequestAsync(http.Request, id);
            return;
        }

        if (savedSources.Find(id) is not { Locator: FileLocator file } source)
            return;

        // Through the file access, so a bookmark finds a file that was moved - and the entry
        // follows it there - and a sandboxed build gets permission to read it.
        var grant = fileAccess.Open(file);
        if (!grant.Locator.IsSamePlace(file))
        {
            savedSources.Relocate(id, grant.Locator);
            ReloadSavedSources();
        }

        if (!File.Exists(grant.Path))
        {
            grant.Dispose();
            ToastService.Show($"Couldn't find {source.Name}",
                new ToastAction(RemoveFromListLabel, () => RemoveSavedSource(id)));
            return;
        }

        _ = OpenPathAsync(grant.Path, grant: grant);
    }

    /// <summary>
    /// Shows a saved file selected in the platform's file manager. Found the way opening finds it -
    /// through the file access, so a moved file is followed and a sandboxed build may reach it - and
    /// one that is gone is reported as opening reports it, with the offer to remove it.
    /// </summary>
    public void RevealSavedSource(string id)
    {
        if (launcher is null || savedSources.Find(id) is not { Locator: FileLocator file } source)
            return;

        using var grant = fileAccess.Open(file);
        if (!grant.Locator.IsSamePlace(file))
        {
            savedSources.Relocate(id, grant.Locator);
            ReloadSavedSources();
        }

        if (!File.Exists(grant.Path))
        {
            ToastService.Show($"Couldn't find {source.Name}",
                new ToastAction(RemoveFromListLabel, () => RemoveSavedSource(id)));
            return;
        }

        launcher.RevealFile(grant.Path);
    }

    /// <summary>A saved request: the pane filled in, and sent.</summary>
    private async Task ReopenRequestAsync(HttpRequestSpec request, string entryId)
    {
        if (RefusedWhileSaving())
            return;

        if (!await ResolveUnsavedChangesAsync($"opening {new HttpLocator(request).DefaultName}"))
            return;
        if (IsFileOpen)
            CloseCurrentDocument();

        var editor = await OpenRequestPaneAsync(request);
        editor.MarkSaved(entryId, request);

        // The response kept from last time opens at once; with none, the request is sent.
        if (savedSources.Find(entryId) is { ResponseFile: { } file, ResponseFetchedAt: var fetchedAt, ResponseMediaType: var mediaType }
            && responseStore?.PathOf(file) is { } path)
        {
            var locator = new HttpLocator(request);
            savedSources.Touch(locator);
            ReloadSavedSources();
            await OpenOriginAsync(new HttpResponseOrigin(locator, path, mediaType, kept: true), addToRecents: false, fromRequest: true);
            editor.Say($"Response from {(fetchedAt ?? DateTimeOffset.Now).ToLocalTime():d MMM, HH:mm} - Send to refresh");
            return;
        }

        await editor.SendAsync();
    }

    /// <summary>The locator to remember for an opened or saved document: a file described by the
    /// file access, so it is remembered with its bookmark.</summary>
    private SourceLocator Rememberable(SourceLocator locator)
        => locator is FileLocator { Bookmark: null } file ? fileAccess.Describe(file.Path) : locator;

    /// <summary>Renames a saved source; a blank name goes back to its locator's own.</summary>
    public void RenameSavedSource(string id, string name)
    {
        savedSources.Rename(id, name);
        ReloadSavedSources();
    }

    public void RemoveSavedSource(string id)
    {
        DeleteResponses(savedSources.Remove(id));
        ReloadSavedSources();
    }

    /// <summary>
    /// Saves a copy of saved request <paramref name="id"/>'s kept response where the user picks,
    /// offering the request's name with the extension its media type implies. The kept file stays
    /// in the response folder - this is a copy for the user to keep or send, not a reveal of the
    /// app's own file.
    /// </summary>
    public async Task SaveResponseAsAsync(string id)
    {
        if (responseStore is null || pickCopyDestination is null
            || savedSources.Find(id) is not { ResponseFile: { } file } source)
            return;

        string? destination = await pickCopyDestination(ResponseFileNames.Suggest(source.Name, source.ResponseMediaType));
        if (destination is null)
            return;

        try
        {
            await responseStore.CopyAsync(file, destination);
            ToastService.Show($"Saved {Path.GetFileName(destination)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            this.log.Write($"Save response: copying {file} to {destination} failed: {ex}");
            ToastService.Show($"Couldn't save the response: {ex.Message}");
        }
    }

    /// <summary>Whether any saved request keeps a response - what "Clear kept responses" offers to
    /// clear.</summary>
    public bool HasKeptResponses => savedSources.KeptResponses.Count > 0;

    /// <summary>Deletes every kept response, leaving the saved requests themselves.</summary>
    public void ClearKeptResponses()
    {
        foreach (var kept in savedSources.KeptResponses)
        {
            if (savedSources.DropResponse(kept.EntryId) is { } file)
                DeleteResponse(file);
        }

        ReloadSavedSources();
    }

    /// <summary>The response the open input came from, or null - whether it is what is on show or
    /// its unescaped text is.</summary>
    private HttpResponseOrigin? OpenResponse => (this.escapedInput?.Original ?? this.ownedOrigins.FirstOrDefault()) as HttpResponseOrigin;

    private void DeleteResponses(IEnumerable<string> files)
    {
        foreach (string file in files)
            DeleteResponse(file);
    }

    /// <summary>Deletes a kept response - unless it is the response open right now, whose own
    /// origin then deletes it when it closes.</summary>
    private void DeleteResponse(string file)
    {
        if (OpenResponse is { IsKept: true } open && open.ResponseFileName == file)
        {
            open.ReleaseKept();
            return;
        }

        responseStore?.Delete(file);
    }

    public void ClearRecentSources()
    {
        DeleteResponses(savedSources.ClearRecent());
        ReloadSavedSources();
    }

    private void ReloadSavedSources()
    {
        PinnedSources = savedSources.Pinned.Select(Row).ToList();
        RecentSources = savedSources.Recent.Select(Row).ToList();
        OnPropertyChanged(nameof(HasKeptResponses));
    }

    /// <summary>A saved source as the empty state shows it - a pill for anything but a file.</summary>
    private static SavedSourceRow Row(SavedSource source)
        => new(source.Id, source.Name, source.Locator!.DisplayText, source.Locator is FileLocator ? null : source.Kind, source.IsPinned,
            HasKeptResponse: source.ResponseFile is not null, IsFile: source.Locator is FileLocator);

    /// <summary>
    /// Opens <paramref name="path"/>, replacing any current document. <see cref="openRequest"/>
    /// guards against a newer open superseding this one mid-load; the loser is disposed here
    /// (never published), so its mapping is released.
    /// </summary>
    /// <param name="view">The view to open it in, instead of the one detection picks.</param>
    /// <param name="grant">Permission to read the file, from the file access, which the opened
    /// origin then holds - or which is given back here if the file is not opened after all.</param>
    public async Task OpenPathAsync(string? path, FileTypeDetector.FileKind? view = null, FileAccessGrant? grant = null)
    {
        try
        {
            if (await OpenPathCoreAsync(path, view, grant))
                grant = null;
        }
        finally
        {
            grant?.Dispose();
        }
    }

    /// <returns>Whether an origin was opened - and so took over <paramref name="grant"/>.</returns>
    private async Task<bool> OpenPathCoreAsync(string? path, FileTypeDetector.FileKind? view, FileAccessGrant? grant)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            this.log.Write("OpenPath: path is null/whitespace, returning");
            return false;
        }

        var normalizedPath = Path.GetFullPath(path);
        if (!File.Exists(normalizedPath))
        {
            this.log.Write($"OpenPath: File.Exists false for '{normalizedPath}'");
            return false;
        }

        if (RefusedWhileSaving())
            return false;

        if (HasUnsavedChanges || HasUnsavedRequest)
        {
            // Asked instead of the replace confirmation, not as well as it: this question already
            // says the document is going, and offers the one thing worth doing about it.
            if (!await ResolveUnsavedChangesAsync($"opening \"{Path.GetFileName(normalizedPath)}\""))
                return false;
        }
        else if (currentFilePath is not null && !string.Equals(currentFilePath, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            var confirmed = await confirmReplace(
                $"Replace the currently loaded file with \"{Path.GetFileName(normalizedPath)}\"?");
            if (!confirmed)
                return false;
        }

        // From here the origin owns the grant: OpenOriginAsync disposes an origin it does not keep.
        bool underGrant = grant is not null && string.Equals(grant.Path, normalizedPath, StringComparison.Ordinal);
        var origin = underGrant ? new FileByteOrigin(grant!) : new FileByteOrigin(normalizedPath);
        await OpenOriginAsync(origin, addToRecents: true, view);
        return underGrant;
    }

    /// <summary>
    /// Reads the clipboard as text and opens it as a document in its own right - no file
    /// involved, so <see cref="IByteOrigin.Locator"/> is null and every place-keyed feature skips it.
    /// No-op when no clipboard reader was supplied (the view model can be constructed without
    /// one, and tests usually are).
    ///
    /// Deliberately does NOT spill to a temp file at any size, and cannot: Avalonia's clipboard
    /// API has no streaming read - the whole payload arrives as one array (or one string) before
    /// anything here can look at it, and there is no way to ask the size first. So the process is
    /// holding those bytes either way, and the only thing a spill would change is whether they
    /// stay in managed memory - paid for with a temp file's lifetime, its deletion ordering, and
    /// the Windows "cannot delete a mapped file" hazard. Not worth it; the bytes go straight into
    /// a <see cref="MemoryByteOrigin"/>, and a paste past <see cref="MaxPasteBytes"/> is declined
    /// with a message pointing at the thing the app is actually built for: a file.
    /// </summary>
    public async Task PasteAsync()
    {
        if (this.readClipboardBytes is null)
            return;

        byte[]? bytes;
        try
        {
            bytes = await this.readClipboardBytes();
        }
        catch (Exception ex)
        {
            this.log.Write($"Paste: reading the clipboard threw: {ex}");
            ToastService.Show("Couldn't read the clipboard.");
            return;
        }

        if (bytes is null || bytes.Length == 0)
        {
            ToastService.Show("The clipboard has no text to open.");
            return;
        }

        if (bytes.Length > MaxPasteBytes)
        {
            ToastService.Show($"That's {bytes.Length / (1024 * 1024):N0} MB of text — save it to a file and open that instead.");
            return;
        }

        await OpenBytesAsync(bytes, PastedDocumentName, "the clipboard contents", startsEditable: true);
    }

    /// <summary>Opens an empty document in the raw view, ready to type or paste into.</summary>
    public Task NewDocumentAsync() =>
        OpenBytesAsync([], NewDocumentName, "a new document", startsEditable: true, view: FileTypeDetector.FileKind.Unidentified);

    /// <summary>
    /// Opens bytes that are not a file as the document - a paste, or a value a hint decoded - once
    /// whatever is open now has been let go of: unsaved changes resolved, or the replace confirmed.
    /// </summary>
    /// <param name="description">What is being opened, for the questions asked first ("the
    /// clipboard contents").</param>
    /// <param name="startsEditable">The user made these bytes - a paste, a new document - so the
    /// raw view opens them in edit mode (<see cref="IByteOrigin.StartsEditable"/>).</param>
    /// <param name="view">The view to open in; detected from the bytes when null.</param>
    public async Task OpenBytesAsync(byte[] bytes, string displayName, string description, bool startsEditable = false,
        FileTypeDetector.FileKind? view = null)
    {
        if (RefusedWhileSaving())
            return;

        if (HasUnsavedChanges || HasUnsavedRequest)
        {
            if (!await ResolveUnsavedChangesAsync($"opening {description}"))
                return;
        }
        else if (IsFileOpen)
        {
            var confirmed = await confirmReplace($"Replace the currently loaded file with {description}?");
            if (!confirmed)
                return;
        }

        await OpenOriginAsync(new MemoryByteOrigin(bytes, displayName, startsEditable), addToRecents: false, view);
    }

    /// <summary>
    /// Detects and opens <paramref name="origin"/>, replacing any current document. Shared tail of
    /// <see cref="OpenPathAsync"/> and <see cref="PasteAsync"/>: everything from detection onwards
    /// is the same whether the bytes came from a file or not. <see cref="openRequest"/> guards
    /// against a newer open superseding this one mid-load; the loser is disposed here (never
    /// published), so its source is released.
    ///
    /// Takes ownership of <paramref name="origin"/>: it is disposed here if detection fails, and
    /// otherwise passes to the shell's own ownership (see <see cref="AdoptOrigins"/>).
    /// </summary>
    /// <param name="view">The view to open it in; null detects one.</param>
    /// <param name="fromRequest">The origin is the response to the request pane's request, which
    /// stays; any other input closes the pane, since it is no longer what is open.</param>
    private async Task OpenOriginAsync(IByteOrigin origin, bool addToRecents, FileTypeDetector.FileKind? view = null, bool fromRequest = false)
    {
        if (!fromRequest)
            CloseRequestPane();

        var requestId = BeginOpenRequest();

        FileTypeDetector.FileKind fileType;
        EscapedInput? escaped = null;
        try
        {
            if (view is { } given)
            {
                fileType = given;
            }
            else if (CanBeUnescaped(origin))
            {
                // Before the kind is settled: an escaped document reads as the XML or JSON it
                // holds, and would fail to parse as that.
                var content = FileTypeDetector.DetectContent(origin);
                fileType = content.Kind;
                if (content.IsEscaped)
                {
                    // Not unescaped (stopped, or a bad escape further in): the text as it is,
                    // in the raw view - read as the XML or JSON it holds, it would fail to parse.
                    escaped = await UnescapeAsync(origin, content.Kind);
                    if (escaped is null)
                        fileType = FileTypeDetector.FileKind.Unidentified;
                }
            }
            else
            {
                fileType = FileTypeDetector.DetectFileType(origin);
            }
        }
        catch (Exception ex)
        {
            this.log.Write($"OpenOrigin: DetectFileType threw: {ex}");
            ToastService.Show(CouldNotRead(origin.DisplayName, ex));
            if (escaped is not null)
                escaped.Dispose();
            else
                origin.Dispose();
            return;
        }

        // A newer open took over while the text was being unescaped.
        if (!openRequest.IsCurrent(requestId))
        {
            if (escaped is not null)
                escaped.Dispose();
            else
                origin.Dispose();
            return;
        }

        var shown = escaped?.Unescaped ?? origin;
        string name = shown.LocationText();
        this.log.Write($"OpenOrigin: name='{name}', fileType={fileType}, escaped={escaped is not null}");

        // UI hygiene and defence in depth (see the remark in OpenDiffAsync) - the outgoing
        // document's own source scope is what actually stops a live search before the content
        // swap releases it.
        DetachFind();
        FindBarResetRequested?.Invoke();
        StatusText = $"Indexing {name}…";

        this.incomingEscaped = escaped;
        await LoadAndPublishAsync(fileType, shown, requestId, addToRecents && escaped is null);

        if (escaped is not null)
            FinishUnescapedOpen(escaped, addToRecents);
    }

    /// <summary>Whether an open that did not name a view looks for escapes: a file, a paste or a
    /// request's response - not an excerpt, a diff side, or a value the app decoded itself.</summary>
    private static bool CanBeUnescaped(IByteOrigin origin)
        => origin is FileByteOrigin or HttpResponseOrigin or MemoryByteOrigin { StartsEditable: true };

    /// <summary>
    /// Decodes an escaped input on the background, under the progress bar - which is also where
    /// it is stopped. A paste decodes into a new array and a file into a temp file of the app's
    /// own. Null when it did not decode: the user stopped it, the text has an escape that is not
    /// valid (said in a toast), or there is nowhere to put a file's text - and the caller opens
    /// the original as it is.
    /// </summary>
    private async Task<EscapedInput?> UnescapeAsync(IByteOrigin original, FileTypeDetector.FileKind kind)
    {
        if (original is not MemoryByteOrigin && this.decodedFiles is null)
            return null;

        string name = original.DisplayName + UnescapedSuffix;
        using var stopping = new CancellationTokenSource();
        this.unescapeStopping = stopping;
        var progress = this.progressBoard.Begin($"Unescaping {original.DisplayName}", stopping.Cancel);
        StatusText = $"Unescaping {original.DisplayName}…";
        try
        {
            IByteOrigin unescaped;
            if (original is MemoryByteOrigin paste)
            {
                byte[] bytes = await Task.Run(() =>
                {
                    var source = original.Open();
                    try
                    {
                        var output = new MemoryStream(checked((int)source.AvailableLength));
                        EscapedDecoder.Decode(source, output, progress, stopping.Token);
                        return output.ToArray();
                    }
                    finally
                    {
                        source.Release();
                    }
                });
                unescaped = new MemoryByteOrigin(bytes, name, paste.StartsEditable);
            }
            else
            {
                unescaped = await this.decodedFiles!.DecodeAsync(original, name, progress, stopping.Token);
            }

            return new EscapedInput(original, unescaped, kind);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (TransformException ex)
        {
            ToastService.Show($"Couldn't unescape {original.DisplayName}: {ex.Message} Opened as it is.");
            return null;
        }
        catch (IOException ex)
        {
            this.log.Write($"Unescape: writing the text threw: {ex}");
            ToastService.Show($"Couldn't unescape {original.DisplayName}: {ex.Message} Opened as it is.");
            return null;
        }
        finally
        {
            progress.Finish();
            if (ReferenceEquals(this.unescapeStopping, stopping))
                this.unescapeStopping = null;
        }
    }

    /// <summary>What follows an escaped input's publish: if it was not taken up (the load failed
    /// or a newer open won) both origins are let go; if it was, the file is remembered by the
    /// original's place and the user is told what they are looking at.</summary>
    private void FinishUnescapedOpen(EscapedInput escaped, bool addToRecents)
    {
        if (ReferenceEquals(this.incomingEscaped, escaped))
            this.incomingEscaped = null;

        if (!ReferenceEquals(this.escapedInput, escaped))
        {
            escaped.Dispose();
            return;
        }

        // The unescaped text has no place of its own; the file it came from is what is remembered.
        if (addToRecents && escaped.Original.Locator is { } locator)
        {
            savedSources.Touch(Rememberable(locator));
            ReloadSavedSources();
        }

        ToastService.Show("Opened unescaped", new ToastAction("Show original", () => _ = ShowEscapedFormAsync(unescaped: false)));
    }

    /// <summary>True while the open input was an escaped string - the toolbar's Original /
    /// Unescaped switch is there.</summary>
    public bool IsEscapedInput => this.escapedInput is not null;

    /// <summary>True while the unescaped text is the one on screen.</summary>
    public bool IsShowingUnescaped => this.escapedInput is { } pair && this.ownedOrigins.Count > 0
        && ReferenceEquals(this.ownedOrigins[0], pair.Unescaped);

    /// <summary>What the switch says is on screen.</summary>
    public string EscapedToggleLabel => IsShowingUnescaped ? "Unescaped" : "Original";

    public string EscapedToggleToolTip => IsShowingUnescaped
        ? "Showing the text with its backslash escapes removed. Click to show the original."
        : "Showing the original escaped text. Click to show it unescaped.";

    /// <summary>Swaps the open document between the original and its unescaped text.</summary>
    public Task ToggleEscapedAsync() => ShowEscapedFormAsync(unescaped: !IsShowingUnescaped);

    /// <summary>
    /// Shows the unescaped text or the original of an escaped input, over the origin already held
    /// - nothing is decoded again. The unescaped text opens in the kind it was detected as; the
    /// original in the raw view, since what it holds is text with escapes in it, not the
    /// document they stand for.
    /// </summary>
    public async Task ShowEscapedFormAsync(bool unescaped)
    {
        if (this.escapedInput is not { } pair || this.ownedOrigins.Count == 0)
            return;

        var target = unescaped ? pair.Unescaped : pair.Original;
        if (ReferenceEquals(this.ownedOrigins[0], target))
            return;

        if (RefusedWhileSaving() || !await ResolveUnsavedChangesAsync(
                unescaped ? "showing the unescaped text" : "showing the original", includeRequest: false))
            return;

        // A save the user just chose may have ended the pair, or already put it on show.
        if (!ReferenceEquals(this.escapedInput, pair) || this.ownedOrigins.Count == 0 || ReferenceEquals(this.ownedOrigins[0], target))
            return;

        var kind = unescaped ? pair.UnescapedKind : FileTypeDetector.FileKind.Unidentified;
        var requestId = BeginOpenRequest();
        DetachFind();
        FindBarResetRequested?.Invoke();
        StatusText = $"Indexing {target.LocationText()}…";

        this.incomingEscaped = pair;
        await LoadAndPublishAsync(kind, target, requestId, addToRecents: false);
        if (ReferenceEquals(this.incomingEscaped, pair))
            this.incomingEscaped = null;
    }

    /// <summary>
    /// Forces <paramref name="kind"/> onto the currently open file, re-indexing it as that
    /// kind - skipping the "replace file?" confirmation (same file, just a different view) and
    /// the recent-files entry (unlike opening a new path, this isn't a new "recently opened"
    /// event). No-ops if no file is open or <paramref name="kind"/> already matches.
    ///
    /// The position carries across: whatever the outgoing document has selected, as a byte range
    /// of the input (<see cref="IByteRangeNavigable"/>), is revealed in the incoming one - unless
    /// edits the user chose not to save are still showing, since their offsets describe text that
    /// is about to be thrown away.
    /// </summary>
    public Task SwitchViewAsync(FileTypeDetector.FileKind kind) => SwitchViewAsync(kind, reveal: null);

    /// <param name="reveal">What to reveal in the new view instead of carrying the outgoing
    /// document's selection across.</param>
    private async Task SwitchViewAsync(FileTypeDetector.FileKind kind, ByteRange? reveal)
    {
        if (this.ownedOrigins.Count == 0 || kind == currentKind)
            return;

        if (RefusedWhileSaving() || !await ResolveUnsavedChangesAsync($"switching to the {DisplayNameFor(kind)} view", includeRequest: false))
        {
            // Put the switcher back on the view that is still showing.
            SelectedView = DocumentViewCatalog.Options.FirstOrDefault(o => o.Kind == currentKind);
            return;
        }

        // A save the user just chose may have reopened the document; the view switch goes on
        // over whatever input is current now.
        if (this.ownedOrigins.Count == 0 || kind == currentKind)
            return;

        // Deliberately the origin already open, not a new one: re-indexing the same input as a
        // different kind must not re-materialise it.
        var origin = this.ownedOrigins[0];
        string path = origin.LocationText();
        var requestId = BeginOpenRequest();

        // UI hygiene and defence in depth (see the remark in OpenDiffAsync) - the outgoing
        // document's own mapping scope is what actually stops a live search before the swap.
        DetachFind();
        FindBarResetRequested?.Invoke();
        StatusText = $"Indexing {path}…";

        var location = reveal ?? (HasUnsavedChanges ? null : (CurrentDocument as IByteRangeNavigable)?.SelectedByteRange);

        await LoadAndPublishAsync(kind, origin, requestId, addToRecents: false);

        if (location is { } range && openRequest.IsCurrent(requestId) && CurrentDocument is IByteRangeNavigable navigable)
            await navigable.RevealByteRangeAsync(range);
    }

    /// <summary>
    /// Shared tail of <see cref="OpenPathAsync"/> and <see cref="SwitchViewAsync"/>: pre-flight
    /// compatibility check, load, then publish - or reject into the incompatible-file
    /// placeholder. See the class-level failure-classification diagram in the design doc:
    /// a pre-flight rejection or a zero-progress indexing failure both become an
    /// <see cref="IncompatibleViewModel"/>; a failure with some items indexed publishes the
    /// partial document with the warning banner.
    /// </summary>
    private async Task LoadAndPublishAsync(FileTypeDetector.FileKind kind, IByteOrigin origin, long requestId, bool addToRecents)
    {
        string attemptedViewName = DisplayNameFor(kind);
        string path = origin.LocationText();

        bool isPlausible;
        string reason;
        try
        {
            // A selection is lines from all over a file laid end to end, which is never one JSON
            // document - and the JSON checks and view read whole values that would run across its
            // seams, so it is turned down before either looks.
            if (kind == FileTypeDetector.FileKind.Json && origin is SelectionByteOrigin)
            {
                isPlausible = false;
                reason = "A selection of lines is not one JSON document. The NDJSON or Raw view shows it.";
            }
            else if (kind == FileTypeDetector.FileKind.Xml && origin is SelectionByteOrigin)
            {
                isPlausible = false;
                reason = "A selection of lines is not one XML document. The NDJSON or Raw view shows it.";
            }
            else if (origin is SelectionByteOrigin { AvailableLength: 0 })
            {
                // A followed filter that selects nothing for now: an empty view, not a refusal.
                isPlausible = true;
                reason = "";
            }
            else
            {
                isPlausible = FileTypeDetector.IsPlausibleFor(kind, origin, out reason);
            }
        }
        catch (Exception ex)
        {
            this.log.Write($"LoadAndPublish: IsPlausibleFor threw: {ex}");
            if (openRequest.IsCurrent(requestId))
            {
                StatusText = $"{path} — failed to open";
                ToastService.Show(CouldNotRead(origin.DisplayName, ex));
            }

            return;
        }

        if (!isPlausible)
        {
            if (openRequest.IsCurrent(requestId))
                ShowIncompatible(origin, kind, attemptedViewName, new IndexFailure(reason, null, null, null, 0));
            return;
        }

        // The outgoing load is over as far as the bar is concerned, whatever its scan is doing.
        loadProgress?.Finish();
        var progress = this.progressBoard.Begin($"Indexing {origin.DisplayName}", () => StopLoad(requestId));
        loadProgress = progress;

        IDocumentViewModel document;
        try
        {
            document = await documentLoader(kind, origin, progress);
        }
        catch (Exception ex)
        {
            progress.Finish();
            this.log.Write($"LoadAndPublish: load threw: {ex}");
            if (openRequest.IsCurrent(requestId))
            {
                StatusText = $"{path} — failed to open";
                ToastService.Show(CouldNotRead(origin.DisplayName, ex));
            }

            return;
        }

        // A newer open/switch won the race while we were loading: discard this document (it
        // was never published, so nobody else will dispose it) and leave the newer one in place.
        if (!openRequest.IsCurrent(requestId))
        {
            progress.Finish();
            document.Dispose();
            return;
        }

        if (document.IndexFailure is { ItemsIndexed: 0 } failure)
        {
            progress.Finish();
            document.Dispose();
            ShowIncompatible(origin, kind, attemptedViewName, failure);
            return;
        }

        PublishDocument(document, path, kind, addToRecents, origins: new[] { origin });
        publishedRequest = requestId;

        // Finished when indexing stops for any reason - completed, failed, or the document closed.
        progress.FinishWhen(document.IndexingTask);
    }

    /// <summary>
    /// The progress bar's Stop for a load. A document that is still indexing has nothing worth
    /// keeping - a partial index presents itself as the whole file - so stopping closes it; one not
    /// yet on screen is abandoned, leaving whatever was open before. There is nothing unsaved to
    /// lose either way: editing waits for indexing to finish.
    /// </summary>
    private void StopLoad(long requestId)
    {
        if (!openRequest.IsCurrent(requestId))
            return;

        if (publishedRequest == requestId)
        {
            CloseCurrentDocument();
            return;
        }

        BeginOpenRequest();
        StatusText = currentDocument is { } shown ? ComposeStatus(shown) : "No file loaded";
    }

    private static string DisplayNameFor(FileTypeDetector.FileKind kind) =>
        DocumentViewCatalog.Options.FirstOrDefault(o => o.Kind == kind)?.DisplayName ?? kind.ToString();

    /// <summary>
    /// Swaps in the incompatible-file placeholder, keeping <see cref="currentFilePath"/> (and
    /// therefore <see cref="IsFileOpen"/>, the switcher, and the close button) so the user can
    /// switch to a different view or close the file. Does not touch <see cref="findController"/>
    /// - the caller already detached it before attempting the load, and the placeholder has
    /// nothing searchable anyway.
    /// </summary>
    private void ShowIncompatible(IByteOrigin origin, FileTypeDetector.FileKind kind, string attemptedViewName, IndexFailure failure)
    {
        // Nothing is indexing behind the placeholder.
        loadProgress?.Finish();

        string path = origin.LocationText();
        var incompatible = new IncompatibleViewModel(origin, path, attemptedViewName, failure,
            openAsRawText: () => _ = SwitchViewAsync(FileTypeDetector.FileKind.Unidentified),
            jumpToFailureLocation: () => _ = JumpToRawOffsetAsync(failure.ByteOffset ?? 0));
        SetCurrentDocument(incompatible, path, kind);

        // The placeholder still stands for this input - "open as raw text" re-indexes the same
        // origin - so it is re-adopted rather than released.
        AdoptOrigins(origin);
    }

    private void PublishDocument(IDocumentViewModel document, string path, FileTypeDetector.FileKind kind,
        bool addToRecents, IByteOrigin[] origins)
    {
        var navigator = document.CreateSearchNavigator();
        SetCurrentDocument(document, path, kind);

        // After SetCurrentDocument, which disposed the outgoing document and so released its
        // sources - a temp-file-backed origin cannot be deleted while a mapping over it is open.
        AdoptOrigins(origins);

        findController.Attach(navigator);
        IsFindAvailable = navigator is not null;

        // Only a document with somewhere to go back to is saved - a paste or an excerpt adds
        // nothing rather than recording a place that does not exist.
        if (addToRecents && origins.Length > 0 && origins[0].Locator is { } locator)
        {
            savedSources.Touch(Rememberable(locator));
            ReloadSavedSources();
        }
    }

    /// <summary>
    /// Swaps in a new current document (or clears it when <paramref name="document"/> is null)
    /// and refreshes all the derived shell state that tracks it: status mirroring, title, and
    /// toolbar-bar visibility. The document's own header toolbar (see
    /// <see cref="IDocumentViewModel.Toolbar"/>) follows automatically via its binding to
    /// <see cref="CurrentDocument"/>.
    ///
    /// Disposes the outgoing document here, before the swap: setting <see cref="CurrentDocument"/>
    /// makes Avalonia tear down the old view, and that teardown enumerates the old ListBox's
    /// (whole-file, mmap-backed) ItemsSource once. Disposing first means the collection reports
    /// empty for that walk - instant instead of a multi-second, whole-file materialization, and
    /// reading no unmapped memory - independently of Avalonia's detach/enumerate ordering. Search
    /// is already stopped (callers call FindController.Detach first, for UI state - the swap's
    /// safety no longer depends on it), and the view's own
    /// DetachedFromVisualTree dispose stays as an idempotent safety net (e.g. window close).
    /// </summary>
    /// <summary>
    /// Takes ownership of the origins behind the incoming document and disposes any previously
    /// owned origin that is not among them. Instance identity is the test, deliberately: a view
    /// swap and the array table both re-adopt the very origin already held, and disposing it
    /// would pull a temp-file spill out from under the document being built. Call this only
    /// after the outgoing document has been disposed, so its sources are released first - on
    /// Windows a temp file cannot be deleted while a mapping over it is open.
    /// </summary>
    private void AdoptOrigins(params IByteOrigin[] origins)
    {
        // A count reading an origin about to be released is told to stop first.
        if (this.lineEndingsOrigin is { } counted && Array.IndexOf(origins, counted) < 0)
            StopLineEndingDetection();

        // An escaped input holds two origins though one is on show: both stay while either is
        // adopted, and both go when the input changes.
        if (this.incomingEscaped is { } incoming && origins.Any(incoming.Contains))
        {
            this.escapedInput = incoming;
            this.incomingEscaped = null;
        }

        var pair = this.escapedInput;
        bool pairKept = pair is not null && origins.Any(pair.Contains);
        if (pair is not null && !pairKept)
        {
            this.escapedInput = null;

            // The origin on show is released with the others below; the one waiting is not.
            foreach (var waiting in new[] { pair.Original, pair.Unescaped })
            {
                if (!this.ownedOrigins.Contains(waiting))
                {
                    try { waiting.Dispose(); }
                    catch (Exception ex) { this.log.Write($"AdoptOrigins: dispose threw: {ex}"); }
                }
            }
        }

        foreach (var owned in this.ownedOrigins)
        {
            if (Array.IndexOf(origins, owned) >= 0 || (pairKept && pair!.Contains(owned)))
                continue;

            try { owned.Dispose(); }
            catch (Exception ex) { this.log.Write($"AdoptOrigins: dispose threw: {ex}"); }
        }

        this.ownedOrigins.Clear();
        this.ownedOrigins.AddRange(origins);
        DetectLineEndingsOfInput();

        // A reload adopts the selection it made; anything else ends the following.
        if (this.filterWatch is not null && !(origins.Length == 1 && ReferenceEquals(origins[0], this.followedSelection)))
            StopFollowingFilter();
        OnPropertyChanged(nameof(Excerpt));
        OnPropertyChanged(nameof(Selection));
        OnPropertyChanged(nameof(IsExcerpt));
        OnPropertyChanged(nameof(ExcerptLabel));
        OnPropertyChanged(nameof(ExcerptDescription));
        OnPropertyChanged(nameof(ExcerptSourceName));
        OnPropertyChanged(nameof(ExcerptSourceNumberingLabel));
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(InputTitle));
        OnPropertyChanged(nameof(IsEscapedInput));
        OnPropertyChanged(nameof(IsShowingUnescaped));
        OnPropertyChanged(nameof(EscapedToggleLabel));
        OnPropertyChanged(nameof(EscapedToggleToolTip));
    }

    private void SetCurrentDocument(IDocumentViewModel? document, string? path, FileTypeDetector.FileKind kind = FileTypeDetector.FileKind.Unknown)
    {
        if (currentDocument is not null)
        {
            currentDocument.PropertyChanged -= OnDocumentPropertyChanged;
            currentDocument.Dispose();
        }

        currentFilePath = path;
        currentKind = kind;
        CurrentDocument = document;

        // IsFindAvailable is reset here so every path (publish, incompatible, close) starts
        // from a clean slate; PublishDocument raises it back up once it knows the new
        // document's navigator. The failure-derived properties need no reset - they're
        // computed straight from currentDocument, so they just need their change notification
        // raised (below) now that it points at a different document.
        IsFindAvailable = false;

        if (document is not null)
        {
            document.PropertyChanged += OnDocumentPropertyChanged;
            StatusText = ComposeStatus(document);
            HandLineEndingsTo(document);
            FileName = Path.GetFileName(path!);
            Title = document.WindowTitle ?? $"{DefaultTitle} — {FileName}";
            SelectedView = DocumentViewCatalog.Options.FirstOrDefault(o => o.Kind == kind);
        }
        else
        {
            StatusText = "No file loaded";
            FileName = string.Empty;
            Title = DefaultTitle;
            SelectedView = null;
        }

        OnPropertyChanged(nameof(IsFileOpen));
        OnPropertyChanged(nameof(HasInput));
        OnPropertyChanged(nameof(InputTitle));
        OnPropertyChanged(nameof(IsEmptyStateVisible));
        OnPropertyChanged(nameof(IsAwaitingResponse));
        OnPropertyChanged(nameof(IsShowingRequestFailure));
        OnPropertyChanged(nameof(FilePath));
        OnPropertyChanged(nameof(CanCompare));
        NotifyFailurePropertiesChanged();
        NotifySavePropertiesChanged();
        RefreshLineEndingLabel();
    }

    private void NotifyFailurePropertiesChanged()
    {
        OnPropertyChanged(nameof(IsFailureBannerVisible));
        OnPropertyChanged(nameof(FailureLocationText));
        OnPropertyChanged(nameof(CanJumpToFailureLocation));
    }

    /// <summary>
    /// Mirrors the current document's own status line into the shell status bar, and reacts to
    /// its <see cref="IDocumentViewModel.IndexFailure"/> changing after publish: a late failure
    /// with nothing indexed swaps to the incompatible placeholder, one with some items shows
    /// the (permanent, non-dismissible) warning banner.
    /// </summary>
    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender != currentDocument)
            return;

        if (e.PropertyName is null or nameof(IDocumentViewModel.StatusDetail))
            StatusText = ComposeStatus(currentDocument!);

        if (e.PropertyName is null or nameof(ISaveableDocument.HasUnsavedChanges) or nameof(ISaveableDocument.CanSave))
            NotifySavePropertiesChanged();

        if (e.PropertyName is null or nameof(ILineEndingDocument.PendingLineEnding) or nameof(ILineEndingDocument.CanConvertLineEndings)
            or nameof(ILineEndingDocument.LineEnding))
            RefreshLineEndingLabel();

        if (e.PropertyName is (null or nameof(IDocumentViewModel.IndexFailure)) && currentDocument!.IndexFailure is { } failure)
        {
            if (failure.ItemsIndexed == 0)
                ShowIncompatible(this.ownedOrigins[0], currentKind, DisplayNameFor(currentKind), failure);
            else
                NotifyFailurePropertiesChanged();
        }
    }

    public async Task CloseFileAsync()
    {
        if (RefusedWhileSaving() || !await ResolveUnsavedChangesAsync("closing it"))
            return;

        CloseCurrentDocument();
    }

    /// <summary>Closes the document with no questions asked - the tail of
    /// <see cref="CloseFileAsync"/>, and what a save that lost its document falls back to.</summary>
    /// <param name="keepRequestPane">Leave the request pane up - a failed send clearing the last
    /// response from under it.</param>
    private void CloseCurrentDocument(bool keepRequestPane = false)
    {
        BeginOpenRequest();
        loadProgress?.Finish();

        // UI hygiene and defence in depth (see the remark in OpenDiffAsync) - the outgoing
        // document's own mapping scope is what actually stops a live search before the swap,
        // including via the view's own detach handler, which this await does not drive.
        DetachFind();
        FindBarResetRequested?.Invoke();

        SetCurrentDocument(null, null);
        AdoptOrigins();
        ReloadSavedSources();
        if (!keepRequestPane)
            CloseRequestPane();
    }

    // ── Requests ────────────────────────────────────────────────────────────────────────

    /// <summary>What the pane says while it waits for a first response.</summary>
    public const string AwaitingResponseText = "Send to load the response";

    /// <summary>
    /// Opens the request pane with an empty request, closing what is open first (asking about
    /// unsaved changes, as opening a file does). The response to whatever it sends opens below it.
    /// </summary>
    public async Task NewRequestAsync()
    {
        if (RefusedWhileSaving())
            return;

        if (!await ResolveUnsavedChangesAsync("starting a new request"))
            return;
        if (IsFileOpen)
            CloseCurrentDocument();

        await OpenRequestPaneAsync(request: null);
    }

    /// <summary>A fresh pane - filled from <paramref name="request"/> when reopening a saved one.</summary>
    private async Task<RequestEditorViewModel> OpenRequestPaneAsync(HttpRequestSpec? request)
    {
        CloseRequestPane();
        var editor = new RequestEditorViewModel(this, new RequestBodyEditor(rawViewSettings, navigation: this));
        editor.PropertyChanged += (_, e) =>
        {
            // The header names the request while it is all that is open.
            if (e.PropertyName is nameof(RequestEditorViewModel.UrlText) or nameof(RequestEditorViewModel.Method))
                OnPropertyChanged(nameof(InputTitle));
        };
        RequestEditor = editor;
        if (request is not null)
            await editor.LoadAsync(request);
        else
            await editor.Body!.LoadAsync([]);
        return editor;
    }

    private void CloseRequestPane()
    {
        var editor = requestEditor;
        RequestEditor = null;
        editor?.Dispose();
    }

    /// <summary>
    /// Sends the pane's request: saves it, downloads the response under a progress entry with
    /// Stop, then opens it as the document below the pane, replacing the last one. A failure
    /// replaces the response with what went wrong; a stop leaves the document that was there.
    /// </summary>
    async Task IRequestSender.SendAsync(HttpRequestSpec request)
    {
        if (requestEditor is not { } editor)
            return;

        if (responseDownloader is null)
        {
            editor.Say("Sending requests isn't available in this build.", isProblem: true);
            return;
        }

        if (RefusedWhileSaving() || !await ResolveUnsavedChangesAsync("sending the request", includeRequest: false))
            return;

        var locator = new HttpLocator(request);

        using var stopping = new CancellationTokenSource();
        sendStopping = stopping;
        var progress = this.progressBoard.Begin($"Downloading {locator.DefaultName}", stopping.Cancel);
        HttpResponseOrigin origin;
        try
        {
            // Off the UI thread: a large response is many chunks, and none should post here.
            var downloader = responseDownloader;
            origin = await Task.Run(() => downloader.DownloadAsync(request, progress, stopping.Token));
        }
        catch (OperationCanceledException)
        {
            editor.Say("Stopped - nothing new was loaded.");
            return;
        }
        catch (HttpFetchException ex)
        {
            ShowRequestFailure(editor, RequestFailure.From(ex, hostedDocumentLoader));
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            editor.Say($"Couldn't keep the response: {ex.Message}", isProblem: true);
            return;
        }
        finally
        {
            progress.Finish();
            sendStopping = null;
        }

        // The pane may have closed while the response downloaded; then it is not wanted.
        if (!ReferenceEquals(requestEditor, editor))
        {
            origin.Dispose();
            return;
        }

        editor.Failure = null;
        await OpenOriginAsync(origin, addToRecents: false, fromRequest: true);

        // It may also have closed while an escaped response was unescaped.
        if (!ReferenceEquals(requestEditor, editor))
            return;

        editor.Say($"Response from {DateTime.Now:d MMM, HH:mm}");
        RememberSentRequest(editor, request, locator);
        OnPropertyChanged(nameof(IsShowingRequestFailure));
    }

    /// <summary>The pane's Stop: the same as Stop on the progress board, for the download or for
    /// the unescaping that may follow it.</summary>
    void IRequestSender.RequestStop()
    {
        sendStopping?.Cancel();
        unescapeStopping?.Cancel();
    }

    /// <summary>
    /// What a successful send saves. A request never saved is saved now - the list keeps what
    /// worked, so a run of failures never pushes good entries off it. A saved request sent as it
    /// was moves to the top. A saved request sent with edits is left alone: what to do with the
    /// edits is asked when the pane closes, never decided by sending.
    /// </summary>
    private void RememberSentRequest(RequestEditorViewModel editor, HttpRequestSpec request, HttpLocator locator)
    {
        string entryId;
        if (editor.SavedEntryId is { } id && savedSources.Find(id) is not null)
        {
            if (editor.IsDirty)
                return;

            entryId = savedSources.Touch(locator).Id;
        }
        else
        {
            entryId = savedSources.Touch(locator).Id;
            editor.MarkSaved(entryId, request);
        }

        KeepOpenResponse(entryId, editor);
        ReloadSavedSources();
    }

    /// <summary>
    /// Keeps the response open now as saved request <paramref name="entryId"/>'s last response -
    /// when it answers that request as saved - replacing the one it kept, and lets the oldest go if
    /// that takes the kept responses past the budget. A response larger than the whole budget is
    /// not kept, and the pane says so.
    /// </summary>
    private void KeepOpenResponse(string entryId, RequestEditorViewModel? editor)
    {
        if (responseStore is null || OpenResponse is not { } response
            || savedSources.Find(entryId)?.Locator is not { } saved || !saved.IsSamePlace(response.Locator))
            return;

        long size = response.AvailableLength;
        if (size > ResponseStore.Budget)
        {
            editor?.Say($"Response from {DateTime.Now:d MMM, HH:mm} - too large to keep within the {ByteLengthText.Format(ResponseStore.Budget)} kept for responses, so it goes when you close it.");
            return;
        }

        response.MarkKept();
        if (savedSources.SetResponse(entryId, response.ResponseFileName, size, DateTimeOffset.Now, response.MediaType) is { } replaced)
            DeleteResponse(replaced);

        foreach (var evicted in ResponseStore.ChooseEvictions(savedSources.KeptResponses, ResponseStore.Budget, entryId))
        {
            if (savedSources.DropResponse(evicted.EntryId) is { } file)
                DeleteResponse(file);
        }
    }

    /// <summary>
    /// Puts a failed send in place of the response: the last response is closed - leaving it up
    /// would look like the same answer had come back - and the response area shows the failure.
    /// </summary>
    private void ShowRequestFailure(RequestEditorViewModel editor, RequestFailure failure)
    {
        if (IsFileOpen)
            CloseCurrentDocument(keepRequestPane: true);

        editor.Failure = failure;
        _ = failure.Message?.ShowAsync();
        editor.Say(failure.Title, isProblem: true);
        OnPropertyChanged(nameof(IsAwaitingResponse));
        OnPropertyChanged(nameof(IsShowingRequestFailure));
    }

    // ── Save ────────────────────────────────────────────────────────────────────────────
    //
    // The document owns the save itself (ISaveableDocument); the shell owns what surrounds it -
    // where it goes, stopping search before the file is swapped, adopting a new origin after a
    // Save As, and asking before anything would drop unsaved edits. See "Saving" in docs/architecture.md.

    /// <summary>True when the current document is one that can be saved at all; drives whether the
    /// toolbar shows a Save button.</summary>
    public bool IsSaveAvailable => currentDocument is ISaveableDocument;

    /// <summary>True while a save is running. See <see cref="isSaving"/>.</summary>
    public bool IsSaving => isSaving;

    /// <summary>True when the current document reads differently from its file.</summary>
    public bool HasUnsavedChanges => currentDocument is ISaveableDocument { HasUnsavedChanges: true };

    /// <summary>The request pane holds a request with changes nobody saved - see
    /// <see cref="RequestEditorViewModel.IsDirty"/>.</summary>
    public bool HasUnsavedRequest => requestEditor is { IsDirty: true };

    /// <summary>Whether Save does anything now: there are changes, the document is ready to write
    /// them, and no save is already running.</summary>
    public bool CanSave => !isSaving && currentDocument is ISaveableDocument { CanSave: true, HasUnsavedChanges: true };

    /// <summary>Whether Save As can start: as <see cref="CanSave"/> but without needing changes -
    /// writing an unedited document to a new file is a copy, and a reasonable thing to want.</summary>
    public bool CanSaveAs => !isSaving && currentDocument is ISaveableDocument { CanSave: true };

    /// <summary>
    /// Saves the current document over its file, or asks where to put it when it has none (a
    /// paste). True when the document was saved, or had nothing to save; false when the user
    /// cancelled or the save failed - which is what lets an unsaved-changes prompt know whether it
    /// may go on.
    /// </summary>
    public Task<bool> SaveAsync() => SaveCoreAsync(chooseDestination: false);

    /// <summary>Saves the current document to a file the user picks, which it then reads from.</summary>
    public Task<bool> SaveAsAsync() => SaveCoreAsync(chooseDestination: true);

    private async Task<bool> SaveCoreAsync(bool chooseDestination)
    {
        if (isSaving || currentDocument is not ISaveableDocument saveable || this.ownedOrigins.Count == 0)
            return false;

        if (!saveable.CanSave)
        {
            ToastService.Show("The document can be saved once it has finished loading.");
            return false;
        }

        var current = this.ownedOrigins[0];
        IByteOrigin destination;
        if (!chooseDestination && current.Locator is FileLocator)
        {
            if (!saveable.HasUnsavedChanges)
                return true;

            destination = current;
        }
        else
        {
            if (this.pickSaveDestination is null)
                return false;

            string? picked = await this.pickSaveDestination(current);
            if (picked is null || !ReferenceEquals(currentDocument, saveable))
                return false;

            // Saving as the file already open is an ordinary save; the origin is kept, not
            // replaced by a second one naming the same file.
            string full = Path.GetFullPath(picked);
            destination = current.Locator is FileLocator { Path: var open } && PathsEqual(open, full) ? current : new FileByteOrigin(full);
        }

        return await RunSaveAsync(saveable, current, destination);
    }

    private async Task<bool> RunSaveAsync(ISaveableDocument saveable, IByteOrigin current, IByteOrigin destination)
    {
        isSaving = true;
        NotifySavePropertiesChanged();

        DocumentSaveResult result;
        try
        {
            // The swap needs every mapping of the file gone, and a search holds its own chunk
            // mappings that it would otherwise let go of only when it next looks up.
            await findController.StopSearchAndWaitAsync();
            await StopLineEndingDetectionAndWaitAsync();

            string name = destination.DisplayName;
            using var stopping = new CancellationTokenSource();
            var progress = this.progressBoard.Begin($"Saving {name}", stopping.Cancel);
            StatusText = $"Saving {name}…";
            try
            {
                result = await saveable.SaveAsync(destination, this.fileReplacer, progress, stopping.Token);
            }
            finally
            {
                progress.Finish();
            }
        }
        finally
        {
            isSaving = false;
            NotifySavePropertiesChanged();
        }

        // Whatever happened, the document's own line is the true one again - including when a
        // failed save put back text identical to what it had, which raises no change to mirror.
        if (currentDocument is not null)
            StatusText = ComposeStatus(currentDocument);

        // The save may have changed the bytes (an edit can add or remove line breaks), so the input
        // is counted again. A Save As below adopts its new origin, which starts a count of that.
        DetectLineEndingsOfInput();

        switch (result.Outcome)
        {
            case DocumentSaveOutcome.Saved:
                if (!ReferenceEquals(destination, current))
                    AdoptSavedAs(destination);

                if (destination.Locator is { } savedTo)
                {
                    savedSources.Touch(Rememberable(savedTo));
                    ReloadSavedSources();
                }

                ToastService.Show($"Saved {FileName}");
                return true;

            case DocumentSaveOutcome.Stopped:
                // Asked for, so said quietly rather than as a failure to acknowledge.
                if (!ReferenceEquals(destination, current))
                    destination.Dispose();

                ToastService.Show(result.Message!);
                return false;

            case DocumentSaveOutcome.NotSavedAndDocumentLost:
                CloseCurrentDocument();
                await ReportFailureAsync(result.Message!);
                return false;

            default:
                if (!ReferenceEquals(destination, current))
                    destination.Dispose();

                await ReportFailureAsync(result.Message!);
                return false;
        }
    }

    /// <summary>After a Save As the document reads from a different input, so the shell takes
    /// ownership of it and releases the one it replaced (a paste's array, for instance).</summary>
    private void AdoptSavedAs(IByteOrigin destination)
    {
        AdoptOrigins(destination);

        currentFilePath = destination.LocationText();
        FileName = Path.GetFileName(currentFilePath);
        Title = currentDocument?.WindowTitle ?? $"{DefaultTitle} — {FileName}";
        OnPropertyChanged(nameof(FilePath));
    }

    /// <summary>
    /// Asks what to do about unsaved changes before <paramref name="beforeWhat"/> ("closing it",
    /// "opening x.json"), and saves if asked to. True when it is fine to go on: there was nothing
    /// unsaved, the user chose not to keep it, or the save succeeded.
    /// </summary>
    /// <param name="includeRequest">Also settle the request pane's unsaved request - false for
    /// what keeps the pane (sending, switching the response's view).</param>
    public async Task<bool> ResolveUnsavedChangesAsync(string beforeWhat, bool includeRequest = true)
    {
        if (isSaving)
            return false;

        if (HasUnsavedChanges && this.askAboutUnsavedChanges is not null)
        {
            var choice = await this.askAboutUnsavedChanges($"Save your changes to \"{FileName}\" before {beforeWhat}?");
            bool goOn = choice switch
            {
                UnsavedChangesChoice.Discard => true,
                UnsavedChangesChoice.Save => await SaveAsync(),
                _ => false,
            };
            if (!goOn)
                return false;
        }

        return !includeRequest || await ResolveUnsavedRequestAsync();
    }

    /// <summary>
    /// Asks what to do with the pane's request when it has changes nobody saved - a request never
    /// saved (it has not worked yet, or was never sent), or a saved one that was edited - and does
    /// it. True when it is fine for the pane to close.
    /// </summary>
    private async Task<bool> ResolveUnsavedRequestAsync()
    {
        if (requestEditor is not { IsDirty: true } editor || editor.CurrentRequest is not { } request || askAboutRequest is null)
            return true;

        var saved = editor.SavedEntryId is { } id ? savedSources.Find(id) : null;
        var locator = new HttpLocator(request);
        var choice = await askAboutRequest(new RequestSaveQuestion(saved?.Name ?? locator.DefaultName, saved is not null));

        string entryId;
        switch (choice)
        {
            case RequestSaveChoice.Update when saved is not null:
                // The response it kept answered the request as it was; it goes unless the response
                // open now answers the request as updated, which replaces it below.
                if (savedSources.DropResponse(saved.Id) is { } outdated)
                    DeleteResponse(outdated);
                savedSources.Relocate(saved.Id, locator);
                entryId = saved.Id;
                break;
            case RequestSaveChoice.Update:
            case RequestSaveChoice.SaveAsNew:
                entryId = savedSources.Touch(locator).Id;
                break;
            case RequestSaveChoice.Discard:
                return true;
            default:
                return false;
        }

        KeepOpenResponse(entryId, editor: null);
        ReloadSavedSources();
        return true;
    }

    /// <summary>True, with a toast saying why, while a save is running.</summary>
    /// <summary>Starts a new open, close or view switch, which supersedes whatever was being
    /// opened - including stopping an excerpt's line scan that is still running.</summary>
    private long BeginOpenRequest()
    {
        locatingLines?.Cancel();
        locatingLines = null;
        unescapeStopping?.Cancel();
        return openRequest.Begin();
    }

    /// <summary>What to tell the user when <paramref name="name"/> could not be read.</summary>
    private static string CouldNotRead(string name, Exception ex) => ex switch
    {
        UnauthorizedAccessException => $"You don't have permission to read \"{name}\".",
        IOException io when IsSharingViolation(io) => $"\"{name}\" is locked by another program.",
        _ => $"Couldn't read \"{name}\".",
    };

    /// <summary>Windows' ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION: another program has
    /// the file open in a way that keeps readers out.</summary>
    private static bool IsSharingViolation(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33;

    private bool RefusedWhileSaving()
    {
        if (!isSaving)
            return false;

        ToastService.Show("Wait for the save to finish.");
        return true;
    }

    private Task ReportFailureAsync(string message)
    {
        if (this.reportFailure is { } report)
            return report(message);

        ToastService.Show(message);
        return Task.CompletedTask;
    }

    private void NotifySavePropertiesChanged()
    {
        OnPropertyChanged(nameof(IsSaving));
        OnPropertyChanged(nameof(IsSaveAvailable));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanSaveAs));
    }

    /// <summary>Whether two full paths name the same file, by the platform's usual case rule -
    /// Windows and macOS file systems are case-insensitive by default, Linux's are not.</summary>
    private static bool PathsEqual(string first, string second) =>
        string.Equals(first, second, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    // ── Find ────────────────────────────────────────────────────────────────────────────

    public Task FindAsync(string term, int direction) =>
        isSaving ? Task.CompletedTask : findController.FindAsync(term, direction);

    public void StopFind() => findController.StopSearch();

    private void DetachFind() => findController.Detach();
}
