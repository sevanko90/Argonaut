using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Indexing;
using Argonaut.Engine.Indexing.Lines;
using Argonaut.Engine.Progress;
using Argonaut.Engine.Search;
using Argonaut.Engine.Settings;
using Argonaut.Features.Json;
using Argonaut.Engine.Hints;
using Argonaut.Ui.Hints;
using Argonaut.Features.Json.Schema;
using Argonaut.Ui.Documents;
using Argonaut.Ui.Documents.Numbering;
using Argonaut.Ui.Documents.Navigation;
using Argonaut.Ui.Find;
using Argonaut.Ui.Launching;
using Argonaut.Ui.ViewModels;

namespace Argonaut.Features.NdJson;

public sealed record NdJsonSelectedLine(int LineNumber, string Text);

public sealed class NdJsonViewModel : IndexedDocumentViewModel, IByteRangeNavigable
{
    private const int InitialIndexedLineTarget = 250;

    private IndexedSourceSession<FileOffsetIndex>? session;

    // What the line index was built over, so a finished one is kept for the next view of the
    // same bytes - this one reopened, or CSV's, which shares it (see KeptIndexes).
    private IndexBasis? indexBasis;
    private NdJsonLineCollection? lines;
    private NdJsonSelectedLine? selectedLine;
    private JsonViewModel? selectedLineJsonViewModel;
    private string? highlightTerm;
    private readonly RequestTicket selectionRequest = new();

    protected override IDocumentSession? Session => this.session;

    protected override IDisposable? MappedRows => this.lines;

    internal IByteSource? Bytes => this.session?.Bytes;

    internal FileOffsetIndex? Index => this.session?.Index;

    /// <summary>Fires when this document begins tearing down, for
    /// <see cref="ISearchNavigator.DocumentTearingDown"/> - a find reveal links it so it stops
    /// rather than touching a released mapping.</summary>
    internal CancellationToken TearingDown => this.session?.TearingDown ?? default;

    public int LineCount => this.session?.Index.LineCount ?? 0;

    /// <summary>
    /// As many zeros as the widest line number shown, for the gutter to size itself by - or the
    /// widest offset itself, when lines are labelled by where they start (digits are the same
    /// width in the content font, and the separators come out the same in every label). An
    /// excerpt numbered by its file shows numbers as long as the file's, however few lines it
    /// has. Set when the lines are first shown, when indexing finishes and when the numbering is
    /// flipped, not on every line indexed - a whole document still being indexed past a power of
    /// ten widens when it is done.
    /// </summary>
    public string WidestLineNumber
    {
        get => widestLineNumber;
        private set => SetField(ref widestLineNumber, value);
    }

    private string widestLineNumber = "0";

    private void MeasureWidestLineNumber()
    {
        if (LineNumbering.WidestLineStartLabel is { } widestStart)
        {
            WidestLineNumber = widestStart;
            return;
        }

        long widest = LineNumbering.Line(Math.Max(LineCount, 1));
        WidestLineNumber = new string('0', widest.ToString(CultureInfo.InvariantCulture).Length);
    }

    public NdJsonLineCollection Lines => lines ?? throw new InvalidOperationException("LoadAsync must complete before Lines is accessed.");

    public NdJsonSelectedLine? SelectedLine
    {
        get => selectedLine;
        private set
        {
            if (!SetField(ref selectedLine, value))
                return;

            OnPropertyChanged(nameof(SelectedLineNumber));
            OnPropertyChanged(nameof(SelectedLineText));
            UpdateStatusDetail();
        }
    }

    public int? SelectedLineNumber => SelectedLine?.LineNumber;

    public string? SelectedLineText => SelectedLine?.Text;

    public JsonViewModel? SelectedLineJsonViewModel
    {
        get => selectedLineJsonViewModel;
        private set => SetField(ref selectedLineJsonViewModel, value);
    }

    /// <summary>
    /// Master date-hint settings shared across every line's nested JsonViewModel: the header
    /// dropdown attaches to this. Only the default scheme is shared - per-value overrides live
    /// on each line's own (disposed-per-selection) JsonViewModel.HintSettings and are never
    /// copied here.
    /// </summary>
    public DateHintSettings HintSettings { get; } = new();

    /// <summary>
    /// Master schema settings for the whole NDJSON file - every line of an NDJSON file has the
    /// same shape, so one schema selection covers all of them. The parsed
    /// <see cref="JsonSchemaDocument"/> is pushed into each line's nested JsonViewModel by
    /// reference, so selecting a schema parses it once, not once per line viewed.
    /// </summary>
    public JsonSchemaSettings SchemaSettings { get; } = new();

    /// <summary>Default-expand depth applied to each selected line's nested JsonViewModel.</summary>
    public int DefaultExpandDepth { get; set; } = 2;

    private JsonToolbarViewModel? toolbar;

    /// <summary>This document's header toolbar (see <see cref="IDocumentViewModel.Toolbar"/>).
    /// Null until <see cref="LoadAsync"/> creates it.</summary>
    public override JsonToolbarViewModel? Toolbar => toolbar;

    /// <summary>
    /// The active find term, highlighted in the line list and propagated into every nested
    /// per-line JsonViewModel (current and future) so the right-hand tree highlights too.
    /// </summary>
    public string? HighlightTerm
    {
        get => highlightTerm;
        set
        {
            if (!SetField(ref highlightTerm, value))
                return;

            if (selectedLineJsonViewModel is not null)
                selectedLineJsonViewModel.HighlightTerm = value;
        }
    }

    private readonly JsonViewSettings viewSettings;
    private readonly SchemaBindings schemaBindings;
    private readonly JsonSchemaCatalog schemaCatalog;
    private readonly ISystemLauncher? launcher;
    private readonly IDocumentNavigation? navigation;
    private readonly LineNumberingPreference? lineNumbers;
    private readonly SchemaCatalogMeasurement? catalogMeasurement;

    /// <param name="viewSettings">Where the default expand depth is remembered; also handed to
    /// each line's nested tree.</param>
    /// <param name="schemaBindings">Where the schema chosen for each document is remembered.</param>
    /// <param name="schemaCatalog">The schemas a document can be bound to.</param>
    /// <param name="lineNumbers">How an excerpt numbers its lines; null numbers from the start.</param>
    /// <param name="launcher">Handed to each line's nested tree, to open the links its value
    /// hints offer; null opens none.</param>
    /// <param name="schemaMatcher">Measures the catalog against the first line - ranking the
    /// schema list and choosing a schema to bind unasked; null measures nothing.</param>
    /// <param name="navigation">Handed to each line's nested tree, for its requests to leave the
    /// document; null leaves them unanswered.</param>
    public NdJsonViewModel(JsonViewSettings viewSettings, SchemaBindings schemaBindings, JsonSchemaCatalog schemaCatalog,
        LineNumberingPreference? lineNumbers = null, ISystemLauncher? launcher = null, ISchemaMatcher? schemaMatcher = null,
        IDocumentNavigation? navigation = null)
    {
        this.navigation = navigation;
        this.launcher = launcher;
        this.lineNumbers = lineNumbers;
        this.viewSettings = viewSettings;
        this.schemaBindings = schemaBindings;
        this.schemaCatalog = schemaCatalog;
        if (schemaMatcher is not null)
            catalogMeasurement = new SchemaCatalogMeasurement(schemaMatcher, SchemaSettings, () => viewSettings.OpenMatchedSchemas);

        HintSettings.PropertyChanged += OnMasterHintSettingsPropertyChanged;
        SchemaSettings.SchemaChanged += OnMasterSchemaChanged;
        SchemaSettings.PropertyChanged += OnMasterSchemaSettingsPropertyChanged;
    }

    /// <summary>Shares the newly-parsed schema with the line currently open in the tree.</summary>
    private void OnMasterSchemaChanged(object? sender, EventArgs e)
        => selectedLineJsonViewModel?.SchemaSettings.SetDocument(SchemaSettings.Document);

    /// <summary>Persists the schema choice against the NDJSON file itself, so reopening it
    /// restores the binding for every line. The bindings are keyed by path, so a document
    /// with no path (a paste) simply does not remember its choice - keying it by display name
    /// would let two different pastes overwrite each other's binding.</summary>
    private void OnMasterSchemaSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Origin?.Locator?.Identity is not { } documentKey)
            return;

        // A matched schema is worked out again on every open, never remembered.
        if (SchemaSettings.IsMatched)
            return;

        if (e.PropertyName is null or nameof(JsonSchemaSettings.SelectedEntry) or nameof(JsonSchemaSettings.SelectedRootName))
            schemaBindings.Remember(documentKey, SchemaSettings.SelectedEntry?.FilePath, SchemaSettings.IsRootExplicitlyChosen ? SchemaSettings.SelectedRootName : null);
    }

    /// <summary>Lifts the open line's schema-type match scores into the shared toolbar - see the
    /// remark where this is subscribed.</summary>
    private void OnChildSchemaSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is JsonSchemaSettings child && e.PropertyName is null or nameof(JsonSchemaSettings.RootMatches))
            SchemaSettings.SetRootMatches(child.RootMatches, child.MatchesDescribeArrayElements);
    }

    /// <summary>Pushes a master default-scheme or time-zone-mode change down into the currently
    /// selected line's nested JsonViewModel.</summary>
    private void OnMasterHintSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (selectedLineJsonViewModel is null)
            return;

        if (e.PropertyName is null or nameof(DateHintSettings.FileDefaultScheme))
        {
            if (HintSettings.IsUserSelected)
                selectedLineJsonViewModel.HintSettings.SetUserDefault(HintSettings.FileDefaultScheme);
            else if (HintSettings.FileDefaultScheme != DateDecodingScheme.Off)
                selectedLineJsonViewModel.HintSettings.TrySetInferredDefault(HintSettings.FileDefaultScheme);
        }

        if (e.PropertyName is null or nameof(DateHintSettings.TimeZoneMode))
            selectedLineJsonViewModel.HintSettings.SetTimeZoneMode(HintSettings.TimeZoneMode);
    }

    /// <summary>
    /// Promotes the current line's own inference (or user pick) up to the master default,
    /// so the first classified value on the first opened line sets the whole-file default.
    /// TrySetInferredDefault's no-op rules (plus equal-value no-ops on both sides) prevent
    /// ping-pong with OnMasterHintSettingsPropertyChanged.
    /// </summary>
    private void OnChildHintSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (null or nameof(DateHintSettings.FileDefaultScheme)))
            return;

        if (selectedLineJsonViewModel is null || !ReferenceEquals(sender, selectedLineJsonViewModel.HintSettings))
            return;

        if (!selectedLineJsonViewModel.HintSettings.IsUserSelected)
            HintSettings.TrySetInferredDefault(selectedLineJsonViewModel.HintSettings.FileDefaultScheme);
    }

    /// <summary>
    /// Changes the default-expand depth for future line selections, and applies it
    /// immediately to the currently selected line's tree if one is open.
    /// </summary>
    public void SetDefaultExpandDepth(int depth)
    {
        DefaultExpandDepth = depth;
        selectedLineJsonViewModel?.SetDefaultExpandDepth(depth);
    }

    /// <summary>The toolbar's expand-depth choice: remembered for the next document, then applied
    /// to this one.</summary>
    private void ChooseExpandDepth(int depth)
    {
        viewSettings.ExpandDepth = depth;
        SetDefaultExpandDepth(depth);
    }

    /// <summary>The toolbar's indent-guides choice: remembered, which is where each line's tree
    /// reads it, then applied to the line open now.</summary>
    private void ChooseIndentGuides(bool show)
    {
        viewSettings.ShowIndentGuides = show;
        if (selectedLineJsonViewModel is not null)
            selectedLineJsonViewModel.ShowIndentGuides = show;
    }

    public async Task LoadAsync(IByteOrigin origin, IProgressReporter? progressReporter = null)
    {
        Origin = origin;
        FilePath = origin.LocationText();
        FollowLineNumbering(this.lineNumbers);
        DefaultExpandDepth = viewSettings.ExpandDepth;
        toolbar = new JsonToolbarViewModel(HintSettings, SchemaSettings, DefaultExpandDepth, ChooseExpandDepth,
            refreshSchemaEntries: () => RefreshSchemaEntriesAsync(origin.Locator?.Identity), openSchemaFolder: schemaCatalog.OpenUserDirectory,
            showIndentGuides: viewSettings.ShowIndentGuides, applyIndentGuides: ChooseIndentGuides,
            openMatchedSchemas: viewSettings.OpenMatchedSchemas,
            applyOpenMatchedSchemas: catalogMeasurement is null ? null : ChooseOpenMatchedSchemas);

        // Alongside indexing, not blocking it - see JsonViewModel.ApplyInitialSchemaAsync.
        _ = ApplyInitialSchemaAsync(origin.Locator?.Identity);

        this.indexBasis = IndexBasis.Of(origin);
        var kept = this.indexBasis?.FindKept<FileLineAnchors>(FileLineAnchors.Key);
        var session = IndexedSourceSession<FileOffsetIndex>.Start(origin.Open(),
            (bytes, progress, stopping) => FileOffsetIndex.StartIndexing(bytes, kept, progress, stopping), progressReporter);
        this.session = session;

        // Await a small initial batch so the first paint isn't a totally empty scrollbar;
        // Lines.Count then tracks index.LineCount live as indexing continues in the background.
        await session.Index.WaitForLineCountAsync(InitialIndexedLineTarget);

        if (session.Index.Failure is { } failure)
            IndexFailure = failure;

        SelectedLine = null;
        lines = new NdJsonLineCollection(session.Index, session.Bytes);
        OnPropertyChanged(nameof(Lines));

        UpdateStatusDetail();
        MonitorIndexing();
        _ = MeasureCatalogAsync(mayBind: true);
    }

    /// <summary>Populates the schema catalog and applies any remembered binding for the
    /// NDJSON file - see <see cref="JsonSchemaCatalog.GatherForDocument"/>.</summary>
    private async Task ApplyInitialSchemaAsync(string? documentKey)
    {
        var bindings = schemaBindings.Entries;
        var (entries, preselected, rootName) = await Task.Run(() => schemaCatalog.GatherForDocument(documentKey, bindings));
        if (IsDisposed)
            return;

        SchemaSettings.SetEntries(entries);

        // Selected before the catalog counts as gathered, so a match cannot get in first.
        var restoring = preselected is { } entry ? SchemaSettings.SelectAsync(entry, rootName) : Task.CompletedTask;
        catalogMeasurement?.CatalogGathered(bindings, documentKey);

        await MeasureCatalogAsync(mayBind: true);
        await restoring;
    }

    /// <summary>Re-lists the schema catalog without touching the current selection - see
    /// <see cref="JsonViewModel.RefreshSchemaEntriesAsync"/>.</summary>
    private async Task RefreshSchemaEntriesAsync(string? documentKey)
    {
        var bindings = schemaBindings.Entries;
        var (entries, _, _) = await Task.Run(() => schemaCatalog.GatherForDocument(documentKey, bindings));
        if (IsDisposed)
            return;

        SchemaSettings.SetEntries(entries);

        // Re-ranked, never bound - see JsonViewModel.RefreshSchemaEntriesAsync.
        await MeasureCatalogAsync(mayBind: false);
    }

    /// <summary>Measures the catalog against the first line's property names - the line every
    /// NDJSON file has, and the one most likely to be representative. See
    /// <see cref="SchemaCatalogMeasurement"/>.</summary>
    /// <summary>"Open matched schemas" ticked or unticked - see JsonViewModel's counterpart.</summary>
    private void ChooseOpenMatchedSchemas(bool open)
    {
        viewSettings.OpenMatchedSchemas = open;
        if (open)
            _ = MeasureCatalogAsync(mayBind: true);
    }

    internal Task MeasureCatalogAsync(bool mayBind)
        => catalogMeasurement?.MeasureAsync(SampleFirstLineKeys, mayBind) ?? Task.CompletedTask;

    /// <summary>The first line's outermost property names, read from at most
    /// <see cref="JsonTextKeySampler.WindowBytes"/> of it; empty until a line has been indexed.</summary>
    private IReadOnlyList<byte[]> SampleFirstLineKeys()
    {
        if (this.session is not { } current || IsDisposed || current.Index.LineCount == 0)
            return Array.Empty<byte[]>();

        var line = current.Index.GetLineSpan(0);
        return JsonTextKeySampler.ReadTopLevelKeys(current.Bytes.RequireContiguous(line.Offset, Math.Min(line.Length, JsonTextKeySampler.WindowBytes)));
    }

    public override ISearchNavigator CreateSearchNavigator() => new NdJsonSearchNavigator(this);

    /// <summary>The node selected in the line's JSON tree, or the selected line itself before the
    /// tree has a selection - both already file offsets.</summary>
    public ByteRange? SelectedByteRange
    {
        get
        {
            if (SelectedLineJsonViewModel?.SelectedByteRange is { } node)
                return node;

            if (SelectedLineNumber is not int lineNumber || this.Index is not { } index || this.Bytes is not { } bytes)
                return null;

            var line = LineReader.TrimTrailingNewline(bytes, index.GetLineSpan(lineNumber - 1));
            return new ByteRange(line.Offset, line.Length);
        }
    }

    /// <summary>Selects the line <paramref name="range"/> starts on and the node inside it -
    /// exactly what revealing a search hit there does, so it is done the same way.</summary>
    public async Task RevealByteRangeAsync(ByteRange range)
    {
        if (this.session is null || IsDisposed)
            return;

        try
        {
            await new NdJsonSearchNavigator(this).RevealAsync(new SearchMatch(range.Offset, 0), TearingDown);
        }
        catch (OperationCanceledException)
        {
            // The document closed while the line was resolving or loading.
        }
    }

    /// <summary>
    /// Returns true if the VM can process the specified file type
    /// </summary>
    /// <param name="fileType">Type of file to query</param>
    /// <returns>True if the view model can process the specified file type</returns>
    public override bool CanHandleFileType(FileTypeDetector.FileKind fileType)
    {
        return (fileType == FileTypeDetector.FileKind.Ndjson);
    }

    private void UpdateStatusDetail()
    {
        MeasureWidestLineNumber();
        StatusDetail = SelectedLineNumber is { } line
            ? $"{LineCount:N0} lines · {SelectedLineLabel(line)}"
            : $"{LineCount:N0} lines";
    }

    /// <summary>The selected line as the gutter names it: by number, or by where it starts.</summary>
    private string SelectedLineLabel(int line)
        => LineNumbering.LabelsLineStarts && this.Index is { } index
            ? $"Selected line at byte {LineNumbering.Offset(index.GetLineSpan(line - 1).Offset):N0}"
            : $"Selected line: {LineNumbering.Line(line):N0}";

    /// <summary>The status line names the selected line by its shown number.</summary>
    protected override void OnLineNumberingChanged() => UpdateStatusDetail();

    /// <summary>Indexing finished: keeps the "Selected line" suffix if one is selected by then.</summary>
    protected override void OnIndexingCompleted()
    {
        this.indexBasis?.Keep(FileLineAnchors.Key, this.session?.Index.DetachAnchors());
        UpdateStatusDetail();

        // A one-line file without a trailing newline has no line until indexing settles it.
        _ = MeasureCatalogAsync(mayBind: true);
    }

    /// <summary>Indexing stopped early (failure, or cancellation on <paramref name="failure"/> null).</summary>
    protected override void OnIndexingFailed(IndexFailure? failure)
    {
        IndexFailure = failure;
        StatusDetail = failure is { } f
            ? $"indexing stopped — {f.ItemsIndexed:N0} lines shown"
            : "indexing failed";
    }

    public string GetLineText(int lineIndex)
    {
        return LineReader.ReadLine(this.Bytes!, this.Index!.GetLineSpan(lineIndex));
    }

    public void LoadSelectedLine(int lineIndex)
    {
        var lineSpan = this.Index!.GetLineSpan(lineIndex);
        // Display text only - the JSON tree below is parsed from lineSpan itself, uncapped.
        SelectedLine = new NdJsonSelectedLine(lineIndex + 1, LineReader.ReadDisplayLine(this.Bytes!, lineSpan));

        var requestId = selectionRequest.Begin();
        var previous = SelectedLineJsonViewModel;
        SelectedLineJsonViewModel = null;
        if (previous is not null)
        {
            previous.HintSettings.PropertyChanged -= OnChildHintSettingsPropertyChanged;
            previous.SchemaSettings.PropertyChanged -= OnChildSchemaSettingsPropertyChanged;
        }

        previous?.Dispose();

        _ = LoadSelectedLineJsonAsync(requestId, lineSpan);
    }

    private async Task LoadSelectedLineJsonAsync(long requestId, FileLineSpan lineSpan)
    {
        var trimmed = LineReader.TrimTrailingNewline(this.Bytes!, lineSpan);
        var jsonViewModel = new JsonViewModel(viewSettings, schemaBindings, schemaCatalog, launcher, navigation: navigation) { DefaultExpandDepth = DefaultExpandDepth };
        try
        {
            await jsonViewModel.LoadAsync(Origin!, trimmed.Offset, trimmed.Length);
        }
        catch
        {
            jsonViewModel.Dispose();
            return;
        }

        if (!selectionRequest.IsCurrent(requestId))
        {
            jsonViewModel.Dispose();
            return;
        }

        // Re-copy in case the term changed while this line's JSON was loading.
        jsonViewModel.HighlightTerm = HighlightTerm;

        // Seed this line's date-hint default and time-zone mode from the shared master, then
        // keep it linked so this line's own inference (if the master doesn't have one yet) can
        // promote the whole-file default too.
        if (HintSettings.IsUserSelected)
            jsonViewModel.HintSettings.SetUserDefault(HintSettings.FileDefaultScheme);
        else if (HintSettings.FileDefaultScheme != DateDecodingScheme.Off)
            jsonViewModel.HintSettings.TrySetInferredDefault(HintSettings.FileDefaultScheme);
        jsonViewModel.HintSettings.SetTimeZoneMode(HintSettings.TimeZoneMode);
        jsonViewModel.HintSettings.PropertyChanged += OnChildHintSettingsPropertyChanged;

        // The already-parsed schema by reference - never re-parsed per line.
        jsonViewModel.SchemaSettings.SetDocument(SchemaSettings.Document);

        // Type matching is evidence taken from a document, and an NDJSON file's documents are its
        // lines - the master has no keys of its own to sample. So the scores flow the other way
        // from the schema: up from whichever line is open, into the shared toolbar.
        jsonViewModel.SchemaSettings.PropertyChanged += OnChildSchemaSettingsPropertyChanged;

        SelectedLineJsonViewModel = jsonViewModel;
    }

    /// <summary>The nested per-line JsonViewModel and its settings-handler subscriptions - run
    /// between rows disposal and the session join, same slot VirtualizingItemsSourceBase's
    /// subclasses use for their own teardown.</summary>
    protected override void DisposeCore()
    {
        if (selectedLineJsonViewModel is not null)
        {
            selectedLineJsonViewModel.HintSettings.PropertyChanged -= OnChildHintSettingsPropertyChanged;
            selectedLineJsonViewModel.SchemaSettings.PropertyChanged -= OnChildSchemaSettingsPropertyChanged;
        }
        selectedLineJsonViewModel?.Dispose();
        catalogMeasurement?.Dispose();
    }
}
