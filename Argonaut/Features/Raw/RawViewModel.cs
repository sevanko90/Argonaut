using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Checking;
using Argonaut.Engine.Collections;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Hints;
using Argonaut.Engine.Indexing;
using Argonaut.Engine.Progress;
using Argonaut.Engine.Transforms;
using Argonaut.Engine.Transforms.Formatting;
using Argonaut.Engine.Saving;
using Argonaut.Engine.Search;
using Argonaut.Engine.Settings;
using Argonaut.Features.Json.Preview;
using Argonaut.Features.Raw.Checking;
using Argonaut.Features.Raw.Editing;
using Argonaut.Features.Raw.Highlighting;
using Argonaut.Features.Raw.Hints;
using Argonaut.Features.Raw.Recipes;
using Argonaut.Features.Raw.Rows;
using Argonaut.Ui.Documents;
using Argonaut.Ui.Documents.Numbering;
using Argonaut.Ui.Documents.Navigation;
using Argonaut.Ui.Find;
using Argonaut.Ui.Hints;
using Argonaut.Ui.Launching;
using Argonaut.Ui.Notifications;
using Argonaut.Ui.Progress;

namespace Argonaut.Features.Raw;

/// <summary>
/// Document view model for the raw viewer - the fallback for files no other viewer claims
/// (<see cref="FileTypeDetector.FileKind.Unidentified"/>). Interprets nothing: the file is
/// indexed into cap-bounded display rows by <see cref="RawSegmentIndex"/> and shown as-is.
///
/// The wrap-width change (<see cref="SetWrapWidth"/>) re-indexes over the SAME mapping via
/// <see cref="RawIndexSession.RestartIndex"/> - see RawIndexSession for why the mapping must
/// survive (a live search scan may hold spans over it). The rows collection is swapped as a
/// whole new instance rather than reset in place, so the ListBox rebinds cleanly and the
/// disposed old collection reports empty for Avalonia's trailing ItemsSource walk.
///
/// An edited document re-wraps differently: its edits are layered on the current index, so that
/// index stays in use while the new width is scanned beside it
/// (<see cref="RawIndexSession.StartPendingIndex"/>) and the edits move onto the finished scan in
/// one step (<see cref="RawEditController.Rewrap"/>). Until then the view keeps its old width.
/// </summary>
public sealed class RawViewModel : IndexedDocumentViewModel, IByteRangeNavigable, ISaveableDocument, ILineEndingDocument
{
    private const int InitialIndexedRowTarget = 250;

    private RawIndexSession? session;

    /// <summary>The session's bytes, held as what they are so a save can unmap and remap them -
    /// see <see cref="RemappableByteSource"/>.</summary>
    private RemappableByteSource? fileBytes;
    private RawRowCollection? rows;
    private RawToolbarViewModel? toolbar;
    private string? highlightTerm;
    private SearchMatch? currentMatch;
    private int? selectedRowIndex;
    private RawCaretController? caret;
    private RawCaretReadout? caretReadout;
    private RawEditController? editor;
    private bool isEditing;
    private bool isSaving;
    private RawColourChoice colourChoice;
    private IRawLexer? autoLexer;

    private readonly ILineEndingConverter lineEndingConverter;

    /// <summary>The platform's convention, followed where the input gives nothing to follow.</summary>
    private readonly LineEndingStyle defaultLineEnding;

    /// <summary>The break new lines and pasted text use - the input's prevailing one once the shell
    /// has counted it (<see cref="UseInputLineEndings"/>).</summary>
    private LineEndingStyle lineEnding;

    /// <summary>The kind of break the input uses throughout, if it uses only one - what a
    /// conversion to that kind would leave as it is.</summary>
    private LineEndingStyle? inputLineEnding;

    private LineEndingStyle? pendingLineEnding;

    /// <summary>The width an edited document's background re-wrap is scanning for, or null when
    /// none is running. See <see cref="SetWrapWidth"/>.</summary>
    private int? pendingWrapWidth;

    /// <summary>Counts re-wrap requests, so a scan that finishes after a newer request (or after
    /// the request was withdrawn) can tell it is no longer wanted.</summary>
    private int rewrapRequest;

    /// <summary>The background half of a save - the copy into the stage - which disposal must
    /// stop and join before the session releases the mapping it reads.</summary>
    private Task saveCopy = Task.CompletedTask;

    private CancellationTokenSource? saveCts;

    /// <summary>A transform reading the document on the background, which disposal must
    /// stop and join for the same reason as <see cref="saveCopy"/>.</summary>
    private Task transformRun = Task.CompletedTask;

    private CancellationTokenSource? transformCts;
    private bool isTransforming;

    /// <summary>Where re-indexes this document starts itself are reported - a wrap-width change,
    /// or the reopen after a save. The shell reports the first load.</summary>
    private readonly ProgressBoard progressBoard;

    private readonly RawViewSettings settings;

    private readonly LineNumberingPreference? lineNumbers;

    private readonly IRecipeStore? recipes;
    private readonly IReadOnlyList<IDocumentFormatter> formatters;
    private readonly LiveSyntaxCheck syntaxCheck;
    private readonly ISystemLauncher? launcher;
    private readonly IDocumentNavigation? navigation;

    /// <param name="settings">Where the wrap width is remembered.</param>
    /// <param name="progressBoard"><see cref="ProgressBoard.Shared"/> unless a test substitutes one.</param>
    /// <param name="lineNumbers">How an excerpt numbers its lines; null numbers from the start.</param>
    /// <param name="recipes">The recipes the Transform menu offers; null offers only the built-in
    /// encodings.</param>
    /// <param name="launcher">Opens the links value hints offer; null opens none.</param>
    /// <param name="formatters">The languages the Transform menu can lay a document out in; null
    /// offers none.</param>
    /// <param name="syntaxCheckers">The languages a document is checked against while it is
    /// edited; null checks none.</param>
    /// <param name="syntaxCheckPause">How long edits pause before the document is checked again.</param>
    /// <param name="navigation">Where requests to leave this document go; null leaves them unanswered.</param>
    public RawViewModel(RawViewSettings settings, ProgressBoard? progressBoard = null, LineNumberingPreference? lineNumbers = null,
        IRecipeStore? recipes = null, ISystemLauncher? launcher = null,
        ILineEndingConverter? lineEndingConverter = null, LineEndingStyle? defaultLineEnding = null,
        IReadOnlyList<IDocumentFormatter>? formatters = null,
        IReadOnlyList<ISyntaxChecker>? syntaxCheckers = null, TimeSpan? syntaxCheckPause = null,
        IDocumentNavigation? navigation = null)
    {
        this.navigation = navigation;
        this.lineEndingConverter = lineEndingConverter ?? new LineEndingConverter();
        this.defaultLineEnding = defaultLineEnding ?? LineEndingBytes.OperatingSystemDefault;
        this.lineEnding = this.defaultLineEnding;
        this.settings = settings;
        this.recipes = recipes;
        this.formatters = formatters ?? [];
        this.syntaxCheck = new LiveSyntaxCheck(syntaxCheckers ?? [], syntaxCheckPause ?? TimeSpan.FromMilliseconds(300));
        this.syntaxCheck.Changed += (_, _) => AnnounceSyntaxCheck();
        this.launcher = launcher;
        this.lineNumbers = lineNumbers;
        this.progressBoard = progressBoard ?? ProgressBoard.Shared;
    }

    private int wrapWidth = RawViewSettings.DefaultWrapWidth;

    // The origin the session's scan reads, and the version of it the mapping was opened at: what
    // a finished scan's anchors are kept against, and what kept anchors must still match to be
    // reused (see KeptIndexes).
    private IByteOrigin? scannedOrigin;
    private ByteOriginVersion? scannedVersion;

    protected override IDocumentSession? Session => this.session;

    protected override IDisposable? MappedRows => this.rows;

    /// <summary>
    /// The background scan over the file <i>as it is on disk</i>. Stays the scan even while the
    /// document is edited, because that is what the byte offsets a search produces are in - see
    /// <see cref="RowIndex"/> for what the view reads.
    /// </summary>
    internal RawSegmentIndex? Index => this.session?.Index;

    /// <summary>The file's bytes, unedited. <see cref="Document"/> is what is on screen.</summary>
    internal IByteSource? Bytes => this.session?.Bytes;

    /// <summary>
    /// The bytes the view shows: the file, or the piece table over it once editing has begun.
    /// Every reader that renders, decodes, measures or copies goes through this rather than
    /// <see cref="Bytes"/>.
    /// </summary>
    internal IByteSource? Document => this.editor?.Document ?? this.session?.Bytes;

    /// <summary>How this document's dates read: the scheme the first date-shaped number on screen
    /// suggests, unless one is picked from a date chip.</summary>
    public DateHintSettings HintSettings { get; } = new();

    /// <summary>What the values the lexer finds read as - the tree's hints, over raw rows.</summary>
    internal RawValueHints ValueHints => this.valueHints ??= new RawValueHints(
    [
        new DateHintProvider(HintSettings), new IsoDateHintProvider(HintSettings, TimeProvider.System), new ColourHintProvider(),
        new JwtHintProvider(TimeProvider.System), new UrlHintProvider(), new CronHintProvider(HintSettings, TimeProvider.System),
        new EmbeddedJsonHintProvider(), new Base64HintProvider(),
    ], HintSettings);

    private RawValueHints? valueHints;

    /// <summary>Opens a value hint's address with the system's handler for it. Only the schemes
    /// <see cref="UrlHintProvider.IsSafe"/> allows go out: the address comes from the document,
    /// and a document must never be able to launch a file or a custom URL scheme.</summary>
    public void OpenAddress(Uri address)
    {
        if (UrlHintProvider.IsSafe(address))
            launcher?.OpenAddress(address);
    }

    /// <summary>Opens a value a hint decoded as a document of its own.</summary>
    public void OpenDecodedValue(ExpandedValue decoded)
        => navigation?.OpenDocument(new OpenDocumentRequest(decoded.Bytes, decoded.Title, "the decoded value"));

    /// <summary>
    /// What a hinted value encodes, ready for a card: its content copied out of the document on
    /// the UI thread, decoded on a background one. Null when it does not decode after all, or the
    /// document closed meanwhile.
    /// </summary>
    internal async Task<HintPreview?> PreviewHintAsync(RawValue value)
    {
        if (Document is not { } bytes || value.Hint is not { } hint)
            return null;

        long length = value.ContentEnd - value.ContentStart;
        if (HintPreviews.TooLarge(length) is { } tooLarge)
            return tooLarge;

        byte[] raw = new byte[length];
        if (bytes.CopyTo(value.ContentStart, raw) != raw.Length)
            return null;

        var shown = await HintPreviews.DecodeAsync(hint.Kind, raw, ValueHints.Providers, HintSettings.TimeZoneMode);
        if (IsDisposed)
        {
            shown?.Preview.Dispose();
            return null;
        }

        return shown;
    }

    /// <summary>The rows of <see cref="Document"/>, with the empty line after a final '\n' (see
    /// <see cref="RawTrailingLineRows"/>).</summary>
    internal IRawRowIndex? RowIndex
    {
        get
        {
            if (ContentRows is not { } rows || Document is not { } document)
                return null;

            // Kept rather than made per read: the view asks for this many times a frame.
            if (!ReferenceEquals(this.trailingLineRows?.Rows, rows))
                this.trailingLineRows = new RawTrailingLineRows(rows, document);

            return this.trailingLineRows;
        }
    }

    private RawTrailingLineRows? trailingLineRows;

    /// <summary>The rows of <see cref="Document"/> that hold bytes - what the status line counts.</summary>
    private IRawRowIndex? ContentRows => (IRawRowIndex?)this.editor?.RowIndex ?? this.session?.Index;

    /// <summary>Fires when this document begins tearing down, for
    /// <see cref="ISearchNavigator.DocumentTearingDown"/>. Deliberately the mapping-lifetime
    /// source, not the (recycled, per-restart) index one - see
    /// <see cref="RawIndexSession.TearingDown"/>.</summary>
    internal CancellationToken TearingDown => this.session?.TearingDown ?? default;

    public int RowCount => RowIndex?.RowCount ?? 0;

    private int ContentRowCount => ContentRows?.RowCount ?? 0;

    /// <summary>Byte cap per display row. Observable so the view can recompute its pan range.</summary>
    public int WrapWidth
    {
        get => this.wrapWidth;
        private set => SetField(ref this.wrapWidth, value);
    }

    /// <summary>
    /// Bumped each time the index is replaced - by <see cref="SetWrapWidth"/>, or by a save
    /// reopening the document - so an in-flight search reveal can detect that it resolved against
    /// a retired index and re-resolve. Observable, so the view resets its scroll.
    /// </summary>
    public int IndexGeneration { get; private set; }

    public RawRowCollection Rows => this.rows ?? throw new InvalidOperationException("LoadAsync must complete before Rows is accessed.");

    /// <summary>
    /// The caret and selection. Null until <see cref="LoadAsync"/> has an index to move over.
    /// Replaced by a wrap-width change (the row index it moves over is), but the caret's own
    /// position survives it untouched: a caret is a byte offset, and re-wrapping moves rows
    /// around without moving a single byte.
    /// </summary>
    public RawCaretController? Caret
    {
        get => this.caret;
        private set
        {
            if (this.caret is not null)
                this.caret.Moved -= OnCaretMoved;

            SetField(ref this.caret, value);

            if (this.caret is not null)
                this.caret.Moved += OnCaretMoved;

            RefreshCaretReadout();
        }
    }

    /// <summary>
    /// What the status gutter shows: the character under the caret, where it is, and how much is
    /// selected. Null before there is a document, and while the caret sits on a byte the scan has
    /// not reached yet.
    /// </summary>
    public RawCaretReadout? CaretReadout
    {
        get => this.caretReadout;
        private set => SetField(ref this.caretReadout, value);
    }

    /// <summary>The character under the caret, e.g. "U+2028 LINE SEPARATOR".</summary>
    public string CaretCharacterText => CaretReadout?.Character ?? string.Empty;

    /// <summary>Byte offset and line/column, the latter omitted when it could not be answered
    /// cheaply - see <see cref="RawCaretReadout.ColumnScanBytes"/>.</summary>
    public string CaretPositionText
    {
        get
        {
            if (CaretReadout is not { } readout)
                return string.Empty;

            var numbering = LineNumbering;
            string position = $"Byte {numbering.Offset(readout.ByteOffset):N0}";
            if (readout.LineNumber is int documentLine)
            {
                long line = numbering.Line(documentLine);
                position += readout.Column is int column
                    ? $"    Ln {line:N0}, Col {column:N0}"
                    : $"    Ln {line:N0}, Col —";
            }

            return position;
        }
    }

    /// <summary>The caret readout's numbers follow the excerpt numbering.</summary>
    protected override void OnLineNumberingChanged() => OnPropertyChanged(nameof(CaretPositionText));

    /// <summary>Selection size, empty when nothing is selected. Bytes always; characters when the
    /// selection is small enough to decode (<see cref="RawCaretReadout.SelectionScanBytes"/>).</summary>
    public string CaretSelectionText
    {
        get
        {
            if (CaretReadout is not { SelectionBytes: > 0 } readout)
                return string.Empty;

            string bytes = $"{readout.SelectionBytes:N0} {(readout.SelectionBytes == 1 ? "byte" : "bytes")}";
            return readout.SelectionCharacters is long characters
                ? $"Selected {bytes} ({characters:N0} {(characters == 1 ? "char" : "chars")})"
                : $"Selected {bytes}";
        }
    }


    // ---- editing ------------------------------------------------------------------------
    //
    // The raw view is where editing lives, because its row index is a pure function of the
    // bytes and can be re-derived where the JSON index cannot. Nothing here writes to the file;
    // only SaveAsync, below, does.

    /// <summary>
    /// True while keystrokes change the document rather than only moving the caret. A mode
    /// rather than an always-on editor because this is the viewer of last resort: it is what a
    /// user opens a 4GB file in to look at it, and a stray keypress that silently altered such a
    /// document would be the worst possible default.
    /// </summary>
    public bool IsEditing
    {
        get => this.isEditing;
        private set
        {
            if (SetField(ref this.isEditing, value))
                OnPropertyChanged(nameof(CanConvertLineEndings));
        }
    }

    /// <summary>
    /// Whether edit mode can be entered: never for a read-only document, and otherwise once the
    /// scan has finished. The append log is read lock-free because nothing already written ever
    /// changes, and layering a mutating coordinate system over a log still being appended to
    /// would end that (<see cref="RawEditedRowIndex"/> refuses outright).
    /// </summary>
    public bool CanEdit => !IsDisposed && Origin is not { IsReadOnly: true }
        && this.session is { } open && RawEditController.CanEdit(open.Index);

    /// <summary>True once the document reads differently from the file on disk.</summary>
    public bool IsDirty => this.editor?.IsDirty == true;

    /// <summary>See <see cref="ISaveableDocument.HasUnsavedChanges"/>: edits, or a line-ending
    /// conversion the next save will make - either way the file on disk is not what saving writes.</summary>
    public bool HasUnsavedChanges => IsDirty || this.pendingLineEnding is not null;

    /// <summary>The break a new line inserts - the input's convention, or the platform's when the
    /// input has none to follow.</summary>
    public LineEndingStyle LineEnding => this.lineEnding;

    /// <inheritdoc />
    public void UseInputLineEndings(LineEndingTally input)
    {
        this.inputLineEnding = input.Style is LineEndingStyle.Lf or LineEndingStyle.CrLf or LineEndingStyle.Cr ? input.Style : null;
        this.lineEnding = input.Prevailing ?? this.defaultLineEnding;
        if (this.editor is { } editor)
            editor.NewLine = this.lineEnding;

        OnPropertyChanged(nameof(LineEnding));
        OnPropertyChanged(nameof(InputLineEnding));
    }

    /// <summary>The kind of break the input uses throughout, or null when it uses none or several.</summary>
    public LineEndingStyle? InputLineEnding => this.inputLineEnding;

    /// <summary>See <see cref="ILineEndingDocument.CanConvertLineEndings"/>: only in edit mode, as
    /// for any other change - a document not being edited is read-only to the user - and otherwise
    /// whenever it could be saved.</summary>
    public bool CanConvertLineEndings => IsEditing && CanSave;

    /// <inheritdoc />
    public LineEndingStyle? PendingLineEnding => this.pendingLineEnding;

    /// <inheritdoc />
    public void ConvertLineEndingsOnSave(LineEndingStyle? target)
    {
        if (target is not (null or LineEndingStyle.Lf or LineEndingStyle.CrLf))
            throw new ArgumentOutOfRangeException(nameof(target), target, "Line endings can be converted to LF or CRLF.");

        if (target is not null && !CanConvertLineEndings)
            return;

        // Converting to what the input already uses throughout changes nothing: it cancels.
        var wanted = target == this.inputLineEnding ? null : target;
        if (wanted == this.pendingLineEnding)
            return;

        this.pendingLineEnding = wanted;

        // Once converted, the document follows the kind of break it is being converted to.
        this.lineEnding = wanted ?? (this.inputLineEnding ?? this.defaultLineEnding);
        if (this.editor is { } editor)
            editor.NewLine = this.lineEnding;

        OnPropertyChanged(nameof(PendingLineEnding));
        OnPropertyChanged(nameof(LineEnding));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(EditStatusText));
        StatusDetail = RowsDetail();
    }

    /// <summary>The status detail for the rows on screen: how many, and what saving would change.</summary>
    private string RowsDetail()
    {
        string rows = $"{ContentRowCount:N0} rows";
        if (IsDirty)
            rows += " · edited, not saved";
        if (this.pendingLineEnding is { } target)
            rows += $" · line endings → {(target == LineEndingStyle.CrLf ? "CRLF" : "LF")} on save";
        return rows;
    }

    /// <summary>True while a save is writing the document out. Edits, re-wrapping and the edit
    /// toggle are all refused meanwhile: the copy is reading the piece table on the background,
    /// and the piece table is not safe to change under a reader.</summary>
    public bool IsSaving
    {
        get => this.isSaving;
        private set
        {
            if (!SetField(ref this.isSaving, value))
                return;

            if (this.toolbar is { } toolbar)
                toolbar.CanChangeWrapWidth = !value;

            OnPropertyChanged(nameof(CanSave));
            OnPropertyChanged(nameof(CanConvertLineEndings));

            // The save stopped the check; one that left the edits open wants it back. One that did
            // not has let go of the file they are read from: after a save that landed the check
            // comes back with edit mode, over the file as saved (ReopenOver).
            if (!value && !IsDisposed && this.fileBytes is { IsMapped: true })
                RecheckSyntax();
        }
    }

    /// <summary>True while an edited document is scanning its original bytes at a new wrap width
    /// (<see cref="SetWrapWidth"/>) and the view has not yet moved to it.</summary>
    public bool IsRewrapping => this.pendingWrapWidth is not null;

    /// <summary>See <see cref="ISaveableDocument.CanSave"/>. Waits for the scan for the same
    /// reason editing does, and because the save reopens the document over a fresh one. A pending
    /// re-wrap does not block it: <see cref="SaveAsync"/> stops it and carries its width across.</summary>
    public bool CanSave => !IsSaving && !IsTransforming && CanEdit;

    /// <summary>
    /// Bumped by every edit, so the view drops the row text, layouts and decode maps it is
    /// holding. Separate from <see cref="IndexGeneration"/> because the two want different
    /// responses: a wrap change replaces the row collection wholesale, an edit keeps it.
    /// </summary>
    public int EditGeneration { get; private set; }

    /// <summary>What the status gutter says about editing: nothing, or that there are unsaved
    /// changes.</summary>
    public string EditStatusText => IsDirty ? "Edited — not saved"
        : this.pendingLineEnding is not null ? "Line endings change on save"
        : string.Empty;

    /// <summary>
    /// Turns edit mode on or off. Turning it on for the first time builds the piece table and
    /// swaps the view onto it; turning it off leaves any edits in place - they are the
    /// document now, and discarding them silently is not an option the toggle gets to take.
    /// An edit-mode visit that changed nothing is undone completely, so the view is back on the
    /// file itself with no piece table behind it.
    /// </summary>
    public void SetEditing(bool editing)
    {
        if (IsDisposed || this.session is null || editing == IsEditing)
            return;

        if (IsSaving || IsTransforming)
        {
            ToastService.Show(IsSaving ? "Wait for the save to finish." : "Wait for the transform to finish.");
            SyncToolbarEditing();
            return;
        }

        if (editing)
        {
            if (!CanEdit)
            {
                ToastService.Show("Wait for indexing to finish before editing.");
                SyncToolbarEditing();
                return;
            }

            if (this.editor is null)
                BeginEditing();
        }
        else if (this.editor is { IsDirty: false })
        {
            EndEditingUntouched();
        }

        IsEditing = editing;
        SyncToolbarEditing();
        RecheckSyntax();
    }

    /// <summary>The most a document can hold and be checked without being asked: reading it all
    /// again after every pause in typing is only unnoticeable up to a point.</summary>
    internal long MaxLiveCheckBytes { get; init; } = 64 * 1024 * 1024;

    /// <summary>The language a document too large to check by itself could be checked against.</summary>
    private string? languageToOffer;

    /// <summary>What checking the document as edited last found; null when it is not being edited,
    /// is in no language that can be checked, or has yet to be.</summary>
    public SyntaxCheckResult? SyntaxCheck => this.syntaxCheck.Result;

    public bool IsSyntaxValid => SyntaxCheck is { Problem: null };

    public bool HasSyntaxProblem => SyntaxCheck is { Problem: not null };

    /// <summary>Whether to offer a check, on a document too large to be checked by itself.</summary>
    public bool OffersSyntaxCheck => SyntaxCheck is null && this.languageToOffer is not null;

    /// <summary>What the status gutter says about the document's syntax.</summary>
    public string? SyntaxText => SyntaxCheck switch
    {
        { Problem: { } problem } found => $"{found.Language}, line {problem.Line:N0}",
        { } valid => valid.Language,
        null when this.languageToOffer is null => null,
        null => this.syntaxCheck.IsChecking ? $"Checking {this.languageToOffer}…" : $"Check {this.languageToOffer}",
    };

    public string? SyntaxToolTip => SyntaxCheck switch
    {
        { Problem: { } problem } => $"Line {problem.Line:N0}: {problem.Message}\nClick to go there.",
        { } valid => $"Valid {valid.Language}",
        null when this.languageToOffer is null => null,
        null => "This document is too large to check as you type. Click to check it now.",
    };

    /// <summary>Checks the document whatever its size.</summary>
    public void CheckSyntaxNow()
    {
        if (IsDisposed || IsSaving || !IsEditing || this.editor is not { } editor)
            return;

        string? fileName = SyntaxFileName;
        this.syntaxCheck.Request(() => (editor.Document.Freeze(), fileName));
    }

    /// <summary>Has the document as it is now checked, or forgets the last answer when it is not
    /// to be checked by itself.</summary>
    private void RecheckSyntax()
    {
        var document = IsEditing ? this.editor?.Document : null;
        bool tooLarge = document?.AvailableLength > MaxLiveCheckBytes;
        this.languageToOffer = tooLarge ? this.syntaxCheck.LanguageOf(document!, SyntaxFileName) : null;
        if (document is not null && !tooLarge)
            CheckSyntaxNow();
        else
            this.syntaxCheck.RequestStop();

        AnnounceSyntaxCheck();
    }

    private string? SyntaxFileName => (Origin?.Locator as FileLocator)?.Path;

    private void AnnounceSyntaxCheck()
    {
        OnPropertyChanged(nameof(SyntaxCheck));
        OnPropertyChanged(nameof(IsSyntaxValid));
        OnPropertyChanged(nameof(HasSyntaxProblem));
        OnPropertyChanged(nameof(OffersSyntaxCheck));
        OnPropertyChanged(nameof(SyntaxText));
        OnPropertyChanged(nameof(SyntaxToolTip));
    }

    /// <summary>Shows what the last check found wrong, with the caret on it.</summary>
    public void GoToSyntaxProblem()
    {
        if (IsDisposed || SyntaxCheck?.Problem is not { } problem || Document is not { } document || RowIndex is not { } rows)
            return;

        // The document may have been edited since, and be shorter.
        long offset = Math.Min(problem.Offset, document.AvailableLength);
        RevealOffset(offset, rows.RowForOffset(offset) ?? Math.Max(rows.RowCount - 1, 0));
    }

    /// <summary>
    /// The editor, once edit mode has built one. For the Debug-only internals inspector, which
    /// is the only thing outside this class that has any business seeing it - everything else
    /// goes through <see cref="Document"/>, <see cref="RowIndex"/> and the methods below.
    /// </summary>
    internal RawEditController? Editor => this.editor;

    /// <summary>Types text at the caret. Returns false when nothing happened, so the view can
    /// leave the key for whoever else wants it.</summary>
    public bool TypeText(string text) => EditsPaused() || Report(this.editor?.Type(text));

    /// <summary>Inserts a line break at the caret.</summary>
    public bool InsertNewLine() => EditsPaused() || Report(this.editor?.InsertNewLine());

    /// <summary>
    /// Inserts raw bytes at the caret - what a paste is. Bytes rather than a string, so a
    /// clipboard that offers UTF-8 directly reaches the document without a decode-and-re-encode
    /// round trip that would silently repair anything invalid in it.
    /// </summary>
    public bool Paste(ReadOnlySpan<byte> bytes)
    {
        if (EditsPaused())
            return true;

        if (this.editor is not { } editor)
            return false;

        // Pasted text takes the document's line breaks, as in any editor.
        var converted = new ArrayBufferWriter<byte>(Math.Max(1, bytes.Length));
        this.lineEndingConverter.ConvertPaste(bytes, this.lineEnding, converted);
        return Report(editor.Insert(converted.WrittenSpan));
    }

    /// <summary>Backspace.</summary>
    public bool DeleteBackward() => EditsPaused() || Report(this.editor?.DeleteBackward());

    /// <summary>Forward delete.</summary>
    public bool DeleteForward() => EditsPaused() || Report(this.editor?.DeleteForward());

    public bool Undo() => EditsPaused() || Report(this.editor?.Undo());

    public bool Redo() => EditsPaused() || Report(this.editor?.Redo());

    /// <summary>True - so the key counts as handled and goes nowhere else - when a save or a
    /// transform is reading the document and the edit must not happen. See <see cref="IsSaving"/>.</summary>
    private bool EditsPaused()
    {
        if (!(IsSaving || IsTransforming) || this.editor is null)
            return false;

        ToastService.Show(IsSaving ? "Saving — editing resumes when it finishes." : "Transforming — editing resumes when it finishes.");
        return true;
    }

    // ---- transforms -------------------------------------------------------------

    /// <summary>True while a recipe, codec or formatter is reading the document on the background. Pauses edits,
    /// saving and the edit toggle exactly as <see cref="IsSaving"/> does, for the same reason:
    /// the piece table is not safe to change under a reader.</summary>
    public bool IsTransforming
    {
        get => this.isTransforming;
        private set
        {
            if (SetField(ref this.isTransforming, value))
            {
                OnPropertyChanged(nameof(CanSave));
                OnPropertyChanged(nameof(CanConvertLineEndings));
            }
        }
    }

    /// <summary>Applies <paramref name="recipe"/> to the whole document; see
    /// <see cref="TransformAsync"/>.</summary>
    public Task<bool> ApplyRecipeAsync(Recipe recipe, TransformDirection direction)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        return TransformAsync((document, output, stopping) =>
        {
            RecipeRunner.Run(recipe, direction, document, output, stopping);
            return default;
        });
    }

    /// <summary>Encodes (forward) or decodes (reverse) the whole document; see
    /// <see cref="TransformAsync"/>.</summary>
    public Task<bool> ApplyCodecAsync(TextCodec codec, TransformDirection direction, CodecScope scope) =>
        TransformAsync((document, output, stopping) =>
        {
            CodecRunner.Run(codec, direction, scope, document, output, stopping);
            return default;
        });

    /// <summary>Lays the whole document out with <paramref name="formatter"/>, the caret staying
    /// with its text; see <see cref="TransformAsync"/>.
    ///
    /// A document whose lines end in a lone carriage return, as text copied from a PDF can, has
    /// every one of them made the platform's break: the view shows a lone carriage return as a
    /// character, so lines ended with it would not look like lines.</summary>
    public async Task<bool> FormatAsync(IDocumentFormatter formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        long caretOffset = Caret?.Caret.Offset ?? 0;
        bool replacesReturns = this.lineEnding == LineEndingStyle.Cr;
        var newLine = replacesReturns ? this.defaultLineEnding : this.lineEnding;
        bool formatted = await TransformAsync((document, output, stopping) =>
        {
            if (replacesReturns)
                document = WithLineEndings(document, newLine, ref caretOffset, stopping);

            var result = formatter.Format(document, newLine, caretOffset, output, stopping);
            return new TransformOutcome(result.TrackedOffset, result.Stop);
        });

        if (formatted && replacesReturns)
        {
            this.lineEnding = newLine;
            if (this.editor is { } editor)
                editor.NewLine = newLine;

            OnPropertyChanged(nameof(LineEnding));
        }

        return formatted;
    }

    /// <summary>A copy of the document in memory with every line break as <paramref name="target"/>,
    /// and <paramref name="offset"/> moved to the same place in it.</summary>
    private MemoryByteSource WithLineEndings(IByteSource document, LineEndingStyle target, ref long offset, CancellationToken stopping)
    {
        long length = this.lineEndingConverter.MeasureOutput(document, target, stopping);
        if (length > Array.MaxLength)
            throw new TransformException("This document is too large to format while its lines end in carriage returns. Convert its line endings and save it first.");

        var converted = new byte[length];
        using var stream = new MemoryStream(converted);
        offset = this.lineEndingConverter.WriteConverted(document, target, stream, progress: null, stopping, offset);
        return new MemoryByteSource(converted);
    }

    private void ShowFormatStop(FormatStop stop)
    {
        var formattedIn = this.editor;
        ToastService.Show($"Line {stop.Line:N0}: {stop.Reason}. The rest was left as it was.", new ToastAction("Go to line", () =>
        {
            if (!IsDisposed && ReferenceEquals(formattedIn, this.editor) && Document is { } document)
                Caret?.PlaceAt(Math.Min(stop.Offset, document.AvailableLength));
        }));
    }

    /// <param name="CaretOffset">Where the caret goes in the output.</param>
    /// <param name="Stop">Where a formatter stopped short of the end, to tell the user about.</param>
    private readonly record struct TransformOutcome(long CaretOffset, FormatStop? Stop);

    private delegate TransformOutcome DocumentTransform(IByteSource document, ChunkedByteWriter output, CancellationToken stopping);

    /// <summary>
    /// Runs <paramref name="transform"/> over the whole document on the background and replaces
    /// the document with the result as one undoable edit, entering edit mode first if it is not
    /// on. The output is built in full before anything changes, so a transform that fails
    /// part-way - input it cannot read, or the document closing - leaves the document as it was.
    /// Returns whether the document was replaced; a failure has already been shown to the user.
    /// </summary>
    private async Task<bool> TransformAsync(DocumentTransform transform)
    {
        if (IsDisposed || IsTransforming || IsSaving)
            return false;

        SetEditing(true);
        if (this.editor is not { } editor || !IsEditing)
            return false;

        var document = editor.Document;
        var output = new ChunkedByteWriter();
        var cts = new CancellationTokenSource();
        this.transformCts = cts;
        IsTransforming = true;
        TransformOutcome outcome;
        bool unchanged;
        try
        {
            var run = Task.Run(() =>
            {
                var transformed = transform(document, output, cts.Token);
                return (Outcome: transformed, Unchanged: Matches(document, output.Chunks));
            });
            this.transformRun = run;
            (outcome, unchanged) = await run;
        }
        catch (TransformException ex)
        {
            ToastService.Show(ex.Message);
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            IsTransforming = false;
            this.transformCts = null;
            cts.Dispose();
        }

        if (IsDisposed || !ReferenceEquals(editor, this.editor))
            return false;

        // Said rather than applied: an edit that changes nothing would only look like the menu
        // had not worked, and leave an undo step that undoes nothing.
        if (unchanged)
        {
            if (outcome.Stop is { } stoppedAt)
                ShowFormatStop(stoppedAt);
            else
                ToastService.Show("Nothing to change — the result is the same as the document.");

            return false;
        }

        bool replaced = Report(editor.ReplaceAll(output.Chunks, outcome.CaretOffset));
        if (replaced && outcome.Stop is { } stop)
            ShowFormatStop(stop);

        return replaced;
    }

    /// <summary>Whether <paramref name="chunks"/> hold exactly the bytes of
    /// <paramref name="document"/>. On the transform's background thread, while nothing can edit.</summary>
    private static bool Matches(IByteSource document, IReadOnlyList<FilledChunk> chunks)
    {
        long length = 0;
        foreach (var chunk in chunks)
            length += chunk.Length;

        if (length != document.AvailableLength)
            return false;

        long offset = 0;
        foreach (var chunk in chunks)
        {
            var expected = chunk.Span;
            while (!expected.IsEmpty)
            {
                var run = document.GetContiguousSpan(offset, expected.Length);
                if (run.IsEmpty || !run.SequenceEqual(expected[..run.Length]))
                    return false;

                offset += run.Length;
                expected = expected[run.Length..];
            }
        }

        return true;
    }

    private bool Report(RawEditOutcome? outcome)
    {
        switch (outcome)
        {
            case RawEditOutcome.Applied:
                return true;

            case RawEditOutcome.NoRoomForAnotherEditSite:
                // Each place edited costs the row index a span of re-derived rows. Until a
                // re-index over the piece table exists, opening more past its budget is refused
                // rather than the app quietly allocating its way onwards. Editing where changes
                // have already been made still works.
                ToastService.Show("Too many separate places edited to keep track of. Save or undo some first.");
                return true;

            default:
                return false;
        }
    }

    private void BeginEditing()
    {
        var session = this.session!;
        var editor = new RawEditController(session.Index, session.Bytes) { NewLine = this.lineEnding };
        editor.Changed += OnDocumentEdited;
        this.editor = editor;

        // The caret the editor built is over the piece table; the one being replaced was over
        // the file. A byte offset means the same thing in both while nothing has been edited, so
        // the position carries across.
        long caretOffset = Caret?.Caret.Offset ?? 0;
        var selection = Caret?.Selection ?? default;

        SwapRows(new RawRowCollection(editor.RowIndex, editor.Document));
        Caret = editor.Caret;
        RestoreCaret(caretOffset, selection);

        OnPropertyChanged(nameof(RowCount));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(EditStatusText));
    }

    /// <summary>Leaving edit mode having changed nothing puts the view back on the file itself,
    /// so nothing downstream has to reason about an idle piece table.</summary>
    private void EndEditingUntouched()
    {
        // A re-wrap still scanning has no edits to move onto once the piece table is gone, so it
        // is withdrawn and re-requested the ordinary way below, once the view is back on the file.
        int? withdrawnWrapWidth = WithdrawPendingRewrap();

        var session = this.session!;
        this.editor!.Changed -= OnDocumentEdited;
        this.editor = null;

        long caretOffset = Caret?.Caret.Offset ?? 0;
        var selection = Caret?.Selection ?? default;

        SwapRows(new RawRowCollection(session.Index, session.Bytes));
        Caret = new RawCaretController(session.Index, session.Bytes);
        RestoreCaret(caretOffset, selection);

        OnPropertyChanged(nameof(RowCount));

        if (withdrawnWrapWidth is int width)
            SetWrapWidth(width);
    }

    private void OnDocumentEdited(object? sender, EventArgs e)
    {
        this.rows?.Invalidate();
        EditGeneration++;

        OnPropertyChanged(nameof(EditGeneration));
        OnPropertyChanged(nameof(RowCount));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(EditStatusText));

        // The caret often sits at the same offset after an edit (forward delete does not move
        // it), so its own notification cannot be relied on to refresh what is under it.
        RefreshCaretReadout();

        StatusDetail = RowsDetail();
        RecheckSyntax();
    }

    private void SyncToolbarEditing()
    {
        if (this.toolbar is { } toolbar)
            toolbar.IsEditing = IsEditing;
    }

    /// <summary>Puts the caret and selection back after the row index under them was replaced.
    /// Anchor first, then extend, so a selection made right-to-left keeps its direction.</summary>
    private void RestoreCaret(long caretOffset, RawSelection selection)
    {
        if (Caret is not { } caret)
            return;

        if (selection.IsEmpty)
        {
            caret.PlaceAt(caretOffset);
        }
        else
        {
            caret.PlaceAt(selection.Anchor);
            caret.ExtendTo(selection.Active);
        }
    }

    private void SwapRows(RawRowCollection replacement)
    {
        var old = this.rows;
        this.rows = replacement;
        old?.Dispose();
        OnPropertyChanged(nameof(Rows));
    }

    private void OnCaretMoved(object? sender, EventArgs e) => RefreshCaretReadout();

    /// <summary>
    /// Re-reads the document around the caret. Called on every caret move, which is why
    /// <see cref="RawCaretReadout.Describe"/> is bounded rather than exact.
    /// </summary>
    private void RefreshCaretReadout()
    {
        CaretReadout = this.caret is null || RowIndex is not { } rowIndex || Document is not { } document
            ? null
            : RawCaretReadout.Describe(rowIndex, document, this.caret.Caret, this.caret.Selection);

        OnPropertyChanged(nameof(CaretCharacterText));
        OnPropertyChanged(nameof(CaretPositionText));
        OnPropertyChanged(nameof(CaretSelectionText));
    }

    /// <summary>
    /// Whether <see cref="Rows"/> is safe to read yet. A view is attached before
    /// <see cref="LoadAsync"/> finishes, and it needs to subscribe to the row set's growth
    /// notifications the moment there is one - so it needs to be able to ask rather than to
    /// catch the exception the property throws.
    /// </summary>
    public bool HasRows => this.rows is not null;

    public override object? Toolbar => this.toolbar;

    /// <summary>The active find term, highlighted in every visible row via RawView's
    /// SearchHighlight bindings.</summary>
    public string? HighlightTerm
    {
        get => this.highlightTerm;
        set
        {
            if (SetField(ref this.highlightTerm, value))
                CurrentMatch = null;
        }
    }

    /// <summary>The find match last revealed, which the view draws stronger than the others,
    /// until a reveal of anything else or a new term.</summary>
    public SearchMatch? CurrentMatch
    {
        get => this.currentMatch;
        private set => SetField(ref this.currentMatch, value);
    }

    /// <summary>Reveals a find match, which then becomes <see cref="CurrentMatch"/>.</summary>
    public void RevealMatch(SearchMatch match, int rowIndex)
    {
        RevealOffset(match.Offset, rowIndex);
        CurrentMatch = match;
    }

    /// <summary>Row index a search reveal wants scrolled/selected into view; the view mirrors
    /// it into the ListBox selection.</summary>
    public int? SelectedRowIndex
    {
        get => this.selectedRowIndex;
        private set => SetField(ref this.selectedRowIndex, value);
    }

    /// <summary>Used by RawSearchNavigator to reveal a search match.</summary>
    public void SelectRow(int rowIndex) => SelectedRowIndex = rowIndex;

    /// <summary>
    /// Reveals a byte offset: centres its row in the viewport and puts the caret on it. Both
    /// halves matter - scrolling somewhere without moving the caret leaves the next keystroke
    /// acting on wherever the caret was last, which after a jump across a multi-GB file is
    /// nowhere near what the user is now looking at.
    /// </summary>
    public void RevealOffset(long byteOffset, int rowIndex)
    {
        // Reveal BEFORE placing the caret, and not the other way round. Moving the caret scrolls
        // it into view by the shortest distance, which parks the row against the bottom edge -
        // and the centred reveal that follows then finds it already on screen and leaves it
        // there. Ordering is load-bearing here, which is why the jump is tested end to end
        // rather than by calling the surface's reveal directly.
        CurrentMatch = null;
        SelectRow(rowIndex);
        Caret?.PlaceAt(byteOffset);
    }

    /// <summary>Reveals <paramref name="byteOffset"/> with the caret on it - see
    /// <see cref="RevealByteRangeAsync"/>.</summary>
    public Task JumpToByteOffsetAsync(long byteOffset) => RevealByteRangeAsync(ByteRange.At(byteOffset));

    /// <summary>
    /// The rows the view is showing, reported by the surface on every layout - null when no view
    /// is laid out over this document. Plain state rather than an observable property: nothing
    /// reacts to it, it is only read when the user's position is asked for.
    /// </summary>
    internal (int First, int Last)? ViewportRows { get; set; }

    /// <summary>
    /// The place a re-wrap should carry the view to, set just before the wrap width is raised and
    /// taken by the view as it resets its scroll for the new rows. It has to be worked out here:
    /// by the time the view hears about an edited document's re-wrap the row index has already
    /// been replaced, and the rows the old position was measured against are gone.
    /// </summary>
    internal ViewPlace? PlaceAcrossRewrap { get; private set; }

    /// <summary>Hands the view the place to restore, once.</summary>
    internal ViewPlace? TakePlaceAcrossRewrap()
    {
        var place = PlaceAcrossRewrap;
        PlaceAcrossRewrap = null;
        return place;
    }

    /// <summary>
    /// Where the user is, as a place that survives new rows: the caret and the screen row it is
    /// on while the caret is on screen, otherwise the first byte of the top row and screen row 0
    /// - the same on-screen-or-scrolled-away decision <see cref="SelectedByteRange"/> makes.
    /// Null when no view has laid out over the rows, so there is nothing to keep.
    /// </summary>
    private ViewPlace? CurrentPlace()
    {
        if (ViewportRows is not { } viewport || RowIndex is not { } rows || viewport.First >= rows.RowCount)
            return null;

        if (Caret is { } caret
            && rows.RowForOffset(caret.Caret.Offset) is int caretRow
            && caretRow >= viewport.First && caretRow <= viewport.Last)
        {
            return new ViewPlace(caret.Caret.Offset, caretRow - viewport.First);
        }

        return new ViewPlace(rows.GetRowInfo(viewport.First).Start, 0);
    }

    /// <summary>
    /// Where the user is: the selection, or the caret as a zero-length range - while the caret is
    /// on screen. Scrolling moves the view and not the caret, so after scrolling away the caret
    /// is where the user was, and the start of the top row on screen is where they are.
    /// </summary>
    public ByteRange? SelectedByteRange
    {
        get
        {
            if (Caret is not { } caret)
                return null;

            var selection = caret.Selection;
            var atCaret = selection.IsEmpty ? ByteRange.At(caret.Caret.Offset) : new ByteRange(selection.Start, selection.Length);

            if (ViewportRows is not { } viewport || RowIndex is not { } rows || viewport.First >= rows.RowCount)
                return atCaret;

            int caretRow = rows.RowForOffset(caret.Caret.Offset) ?? rows.RowCount - 1;
            return caretRow >= viewport.First && caretRow <= viewport.Last
                ? atCaret
                : ByteRange.At(rows.GetRowInfo(viewport.First).Start);
        }
    }

    /// <summary>
    /// Resolves <paramref name="range"/>'s start to a display row - waiting for indexing to reach
    /// it (or finish) if necessary - reveals it, and selects the range with the caret at its
    /// start. Used by every jump in from elsewhere: a failure location's link, and a view switch
    /// carrying the JSON view's selected node across. Mirrors <see cref="RawSearchNavigator.RevealAsync"/>'s
    /// generation re-check for a wrap-width change racing the resolve, and its own disposal:
    /// if the document is closed/switched away while resolving, resuming touches an
    /// already-unmapped file, which surfaces as a catchable <see cref="ObjectDisposedException"/>
    /// (see CLAUDE.md/MMapFile) rather than corrupting anything - simply ignored here since
    /// there is nothing left to reveal.
    ///
    /// The range's end is waited for too, before anything moves: a caret snaps against indexed
    /// rows, so extending to an end the scan has not reached would clip the selection. The
    /// selection is anchored at the end and extended back to the start so the caret - which the
    /// view scrolls to - sits where the reveal is, not at the far end of a large node.
    /// </summary>
    public Task RevealByteRangeAsync(ByteRange range) => RevealRangeAsync(range, announceArrival: true);

    /// <summary>
    /// A jump in from elsewhere landed at this offset: the view flashes it, since in a wall of
    /// packed text the caret alone is easy to lose. Not raised for a reveal from inside the raw
    /// view - a find step, the edit overview - or for putting the caret back after a save.
    /// </summary>
    public event Action<long>? Arrived;

    private async Task RevealRangeAsync(ByteRange range, bool announceArrival)
    {
        if (this.session is null)
            return;

        try
        {
            int generation = IndexGeneration;
            var row = await ResolveRangeAsync(range);
            if (this.IsDisposed)
                return;

            if (generation != IndexGeneration)
            {
                row = await ResolveRangeAsync(range);
                if (this.IsDisposed)
                    return;
            }

            if (row is not int rowIndex)
                return;

            RevealOffset(range.Offset, rowIndex);
            if (range.Length > 0 && Caret is { } caret)
            {
                caret.PlaceAt(range.End);
                caret.ExtendTo(range.Offset);
            }

            if (announceArrival)
                Arrived?.Invoke(range.Offset);
        }
        catch (ObjectDisposedException)
        {
            // Document closed/switched away mid-resolve; the mapping may already be gone.
        }
    }

    /// <summary>The row <paramref name="range"/> starts on, once the scan covers all of it.</summary>
    private async Task<int?> ResolveRangeAsync(ByteRange range)
    {
        if (range.Length > 0)
            await RawOffsetRowResolver.ResolveWhenCoveredAsync(this.session!.Index, range.End, CancellationToken.None);

        return await RawOffsetRowResolver.ResolveWhenCoveredAsync(this.session!.Index, range.Offset, CancellationToken.None);
    }

    public async Task LoadAsync(IByteOrigin origin, IProgressReporter? progressReporter = null)
    {
        this.Origin = origin;
        this.FilePath = origin.LocationText();
        FollowLineNumbering(this.lineNumbers);
        this.wrapWidth = this.settings.WrapWidth;
        this.toolbar = new RawToolbarViewModel(this.wrapWidth, ChooseWrapWidth, SetEditing, ChooseColours,
            new RawTransformMenuViewModel(this, this.recipes, this.formatters));

        var session = StartSession(origin, progressReporter);

        // Await a small initial batch so the first paint isn't an empty list; RowCount then
        // tracks the published row count live as indexing continues in the background.
        await session.Index.WaitForRowCountAsync(InitialIndexedRowTarget);

        if (session.Index.Failure is { } failure)
            IndexFailure = failure;

        this.rows = new RawRowCollection(session.Index, session.Bytes);
        Caret = new RawCaretController(session.Index, session.Bytes);

        this.autoLexer = ChooseAutoLexer(origin);
        this.toolbar.SetAutoColours(this.autoLexer?.DisplayName);

        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(RowCount));
        OnPropertyChanged(nameof(Lexer));

        StatusDetail = $"{ContentRowCount:N0} rows indexed so far";
        MonitorIndexing();

        if (origin.StartsEditable)
            _ = EnterEditingWhenIndexedAsync();
    }

    /// <summary>
    /// What colours the rows, or null for none: the picker's choice, with Auto resolved from the
    /// file's name or, for a document that is not a file, the text of its first lines.
    /// </summary>
    public IRawLexer? Lexer => RawLexerChoice.For(this.colourChoice, this.autoLexer);

    /// <summary>The toolbar's colour choice, applied to this document only.</summary>
    private void SetColours(RawColourChoice choice)
    {
        if (this.IsDisposed || choice == this.colourChoice)
            return;

        this.colourChoice = choice;
        OnPropertyChanged(nameof(Lexer));
    }

    /// <summary>The toolbar's colour choice: applied, then focus handed back to the text.</summary>
    private void ChooseColours(RawColourChoice choice)
    {
        SetColours(choice);
        ToolbarChoiceMade?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Auto's choice. The name decides when it can, and only a document it says nothing about is
    /// sniffed - from the rows already indexed, bounded so a file of minified lines cannot make
    /// this read far. The path is the only thing consulted, never the display name: a pasted
    /// document has no path and is judged by its text.
    /// </summary>
    private IRawLexer? ChooseAutoLexer(IByteOrigin origin)
    {
        if (RawLexerChoice.ForPath((origin.Locator as FileLocator)?.Path) is { } named)
            return named;

        var lineStarts = new List<string>(RawLexerChoice.MaxSniffedLines);
        int rowCount = Math.Min(RowCount, MaxSniffedRows);
        for (int i = 0; i < rowCount && lineStarts.Count < RawLexerChoice.MaxSniffedLines; i++)
        {
            if (Rows[i] is RawVisibleRow { LineNumber: not null } row)
                lineStarts.Add(row.Text);
        }

        return RawLexerChoice.Sniff(lineStarts);
    }

    /// <summary>The most rows Auto reads to guess a format.</summary>
    private const int MaxSniffedRows = 200;

    /// <summary>
    /// Raised when the user picks a wrap width or colours from the toolbar. Picking from a combo
    /// leaves focus in the toolbar, where the surface hides its caret and keys go nowhere, so the
    /// view gives focus back to the text - the same hand-back the edit toggle gets. Raised at the
    /// choice, not when an edited document's re-wrap lands seconds later, so focus never moves
    /// out from under whatever the user has gone on to do.
    /// </summary>
    public event EventHandler? ToolbarChoiceMade;

    /// <summary>The toolbar's wrap-width choice: remembered for the next document, then applied
    /// to this one.</summary>
    private void ChooseWrapWidth(int bytes)
    {
        this.settings.WrapWidth = bytes;
        SetWrapWidth(bytes);
        ToolbarChoiceMade?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Applies a new wrap width by re-indexing the same mapping. Entirely internal: a running
    /// search is unaffected (matches are byte offsets over the unchanged file), and the growth
    /// timer of the fresh collection fills rows in within ~120ms.
    ///
    /// An unedited document switches at once. An edited one cannot: its edits sit on the current
    /// index, so the original bytes are scanned at the new width beside it and the view moves
    /// over when that finishes (<see cref="RewrapEditedAsync"/>), staying at the old width and
    /// fully editable meanwhile. Choosing the width the view is already at withdraws a re-wrap
    /// still running, and a newer choice supersedes an older one.
    /// </summary>
    public void SetWrapWidth(int bytes)
    {
        if (this.IsDisposed || this.session is null)
            return;

        if (bytes == this.wrapWidth)
        {
            WithdrawPendingRewrap();
            return;
        }

        if (IsSaving)
        {
            ToastService.Show("Wrap width cannot change while the document is being saved.");
            return;
        }

        if (this.editor is not null)
        {
            _ = RewrapEditedAsync(bytes);
            return;
        }

        PlaceAcrossRewrap = CurrentPlace();

        // Raised BEFORE the Rows swap below - the view reacts by resetting its scroll and
        // re-laying-out against the old collection, so the virtualizer's remembered viewport
        // is back at the top when the new ItemsSource arrives (see RawView's
        // ResetScrollBeforeSourceSwap). Reordering this method breaks that contract.
        WrapWidth = bytes;
        IndexGeneration++;
        OnPropertyChanged(nameof(IndexGeneration));

        // Clear selection before the swap - stale indexes must never be applied to the new list.
        SelectedRowIndex = null;

        // Stale relative to the new scan about to start; MonitorIndexing repopulates it if the
        // new scan fails.
        IndexFailure = null;

        var progress = this.progressBoard.Begin($"Re-indexing {Path.GetFileName(FilePath)}");
        this.session.RestartIndex(bytes, progress, FindKeptAnchors(bytes));
        progress.FinishWhen(this.session.IndexingTask);

        var old = this.rows;
        this.rows = new RawRowCollection(this.session.Index, this.session.Bytes);
        old?.Dispose();

        // A byte offset means the same thing at any wrap width, so the caret carries across the
        // re-index; only the row index it consults is replaced.
        long caretOffset = Caret?.Caret.Offset ?? 0;
        var selection = Caret?.Selection ?? default;
        Caret = new RawCaretController(this.session.Index, this.session.Bytes);
        if (selection.IsEmpty)
        {
            Caret.PlaceAt(caretOffset);
        }
        else
        {
            // Anchor first, then extend, so a selection made right-to-left keeps its direction.
            Caret.PlaceAt(selection.Anchor);
            Caret.ExtendTo(selection.Active);
        }

        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(RowCount));

        StatusDetail = $"{ContentRowCount:N0} rows indexed so far";
        MonitorIndexing();
    }

    /// <summary>
    /// Stops a re-wrap that is still scanning and forgets it, returning the width it was for (null
    /// when none was running). The scan is joined by the session, so nothing is left reading the
    /// mapping; <see cref="RewrapEditedAsync"/>, which will wake when its scan ends, sees the
    /// request number has moved on and does nothing.
    /// </summary>
    private int? WithdrawPendingRewrap()
    {
        if (this.pendingWrapWidth is not { } width)
            return null;

        this.rewrapRequest++;
        this.pendingWrapWidth = null;
        this.session?.DiscardPendingIndex();
        OnPropertyChanged(nameof(IsRewrapping));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanConvertLineEndings));
        return width;
    }

    /// <summary>
    /// The edited document's wrap change. Scans the original bytes at <paramref name="bytes"/> on
    /// the background (the edits only touch the piece table, so those bytes never change under
    /// the scan), then moves the edits onto the result in a single synchronous step on the UI
    /// thread - the same swap an unedited change makes, with
    /// <see cref="RawEditController.Rewrap"/> doing the part only an edited document has.
    ///
    /// Only the newest request lands. Starting one supersedes the last (its scan is stopped and
    /// joined by the session), and a request is withdrawn by anything that bumps
    /// <see cref="rewrapRequest"/> - choosing the current width, leaving an untouched edit session.
    /// A scan that fails leaves the document at the width it had.
    /// </summary>
    private async Task RewrapEditedAsync(int bytes)
    {
        var session = this.session!;
        int request = ++this.rewrapRequest;
        this.pendingWrapWidth = bytes;
        OnPropertyChanged(nameof(IsRewrapping));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanConvertLineEndings));

        var progress = this.progressBoard.Begin($"Re-indexing {Path.GetFileName(FilePath)}");
        var scan = session.StartPendingIndex(bytes, progress, FindKeptAnchors(bytes));
        progress.FinishWhen(scan.IndexingTask);

        try
        {
            await scan.IndexingTask;
        }
        catch
        {
            // Cancellation or failure: told apart below by whether the request is still wanted.
        }

        if (this.IsDisposed || request != this.rewrapRequest)
            return;

        this.pendingWrapWidth = null;
        OnPropertyChanged(nameof(IsRewrapping));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanConvertLineEndings));

        if (!scan.AllItemsPublished || scan.Failure is not null)
        {
            session.DiscardPendingIndex();
            ToastService.Show("Couldn't change the wrap width. The document is unchanged.");
            return;
        }

        session.AdoptPendingIndex();
        KeepAnchors();

        var editor = this.editor!;
        PlaceAcrossRewrap = CurrentPlace(); // while the old rows still answer for it
        editor.Rewrap(scan);

        // Raised BEFORE the Rows swap, for the reason SetWrapWidth's unedited path does: the view
        // resets its scroll against the old collection (see RawView's ResetScrollBeforeSourceSwap).
        WrapWidth = bytes;
        IndexGeneration++;
        OnPropertyChanged(nameof(IndexGeneration));

        SelectedRowIndex = null;

        SwapRows(new RawRowCollection(editor.RowIndex, editor.Document));
        Caret = editor.Caret;

        OnPropertyChanged(nameof(RowCount));
        StatusDetail = RowsDetail();
    }

    /// <summary>Opens <paramref name="origin"/> and starts scanning it, reading through a
    /// <see cref="RemappableByteSource"/> so a later save can unmap it.</summary>
    /// <remarks>Anchors kept on the origin by an earlier raw view over the same bytes replace the
    /// scan: reopening the text view over an input it has already scanned is then instant.</remarks>
    private RawIndexSession StartSession(IByteOrigin origin, IProgressReporter? progressReporter)
    {
        this.scannedOrigin = origin;
        this.scannedVersion = ByteOriginVersion.Of(origin);

        var bytes = new RemappableByteSource(origin.Open());
        var session = RawIndexSession.Start(bytes, this.wrapWidth, progressReporter, FindKeptAnchors(this.wrapWidth));
        this.fileBytes = bytes;
        this.session = session;
        return session;
    }

    /// <summary>Anchors kept for <paramref name="width"/> that still describe the bytes the session
    /// has mapped, or null - including when the file has changed on disk since it was mapped, since
    /// anchors for what is on disk now would not describe what the mapping shows.</summary>
    private RawRowAnchors? FindKeptAnchors(int width)
    {
        if (this.scannedOrigin is not { } origin || this.scannedVersion is not { } version || ByteOriginVersion.Of(origin) != version)
            return null;

        return origin.KeptIndexes.TryGet<RawRowAnchors>(RawRowAnchors.KeyFor(width), version, out var kept) ? kept : null;
    }

    /// <summary>Keeps a finished scan's anchors on the origin for the next raw view over it -
    /// unless the file changed while it was being scanned.</summary>
    private void KeepAnchors()
    {
        if (this.session?.Index.DetachAnchors() is not { } anchors ||
            this.scannedOrigin is not { } origin || this.scannedVersion is not { } version ||
            ByteOriginVersion.Of(origin) != version)
        {
            return;
        }

        origin.KeptIndexes.Keep(RawRowAnchors.KeyFor(anchors.WrapWidth), version, anchors);
    }

    // ---- saving -------------------------------------------------------------------------
    //
    // "Saving" in docs/architecture.md. The order is fixed by Windows, which cannot replace a file while any
    // mapping of it is open - yet the copy reads the original through exactly that mapping:
    //
    //   stage -> copy the document into it and flush (background) -> unmap -> commit -> reopen
    //
    // A failed commit leaves the file untouched, so the mapping is put back and the edits carry
    // on over it as if nothing happened. The caller has already stopped and joined search, the
    // only other reader of this file.

    /// <inheritdoc />
    public async Task<DocumentSaveResult> SaveAsync(IByteOrigin destination, IFileReplacer replacer, IProgressReporter? progress,
        CancellationToken stopping)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(replacer);

        if (!CanSave || Document is not { } document || this.fileBytes is not { } fileBytes)
            return DocumentSaveResult.NotSaved("The document can be saved once it has finished loading.");

        if (stopping.IsCancellationRequested)
            return DocumentSaveResult.Stopped;

        string statusBefore = StatusDetail;
        long length = document.AvailableLength;
        var conversion = this.pendingLineEnding;
        long caretOffset = Caret?.Caret.Offset ?? 0;
        long reopenedCaret = caretOffset;

        // A pending re-wrap scans the mapping the commit unmaps, so it is stopped and joined here,
        // alongside search (see "Saving" in docs/architecture.md). Its width is not lost: a save
        // that lands reopens the file straight at that width (ReopenOver, one scan in all), and
        // one that does not leaves the edits open, so the re-wrap is restarted over them.
        int? rewrapWanted = WithdrawPendingRewrap();
        IsSaving = true;

        StagedFile? stagedOrNull = null;
        try
        {
            // Stopped by the user (stopping) or by the document closing (DisposeCore).
            var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            this.saveCts = cts;

            // The live check reads the mapping the commit unmaps. No other starts while saving.
            await this.syntaxCheck.StopAndWaitAsync();
            cts.Token.ThrowIfCancellationRequested();

            // A conversion changes the length, and the stage is made for an exact length, so the
            // converted length is counted first - a read of the document, on the background like
            // the copy, and joined by disposal the same way.
            if (conversion is { } target)
            {
                progress?.Report("Preparing");
                var measuring = Task.Run(() => this.lineEndingConverter.MeasureOutput(document, target, cts.Token));
                this.saveCopy = measuring;
                length = await measuring;
            }

            stagedOrNull = replacer.Stage(destination, length);
            var stage = stagedOrNull;
            this.saveCopy = Task.Run(() =>
            {
                if (conversion is { } target)
                    reopenedCaret = this.lineEndingConverter.WriteConverted(document, target, stage.Content, progress, cts.Token, caretOffset);
                else
                    document.WriteTo(stage.Content, progress, cts.Token);

                stage.Seal();
            });

            await this.saveCopy;
        }
        catch (Exception ex)
        {
            stagedOrNull?.Dispose();
            IsSaving = false;
            if (!IsDisposed)
            {
                StatusDetail = statusBefore;
                ResumeRewrap(rewrapWanted);
            }

            if (ex is not OperationCanceledException)
                return DocumentSaveResult.NotSaved($"Couldn't save: {ex.Message}");

            return stopping.IsCancellationRequested
                ? DocumentSaveResult.Stopped
                : DocumentSaveResult.NotSaved("The document was closed before the save finished.");
        }
        finally
        {
            // The copy has ended either way, so nothing is left to cancel through it.
            this.saveCts?.Dispose();
            this.saveCts = null;
        }

        var staged = stagedOrNull;

        // Closed while the copy ran: disposal joined the copy, and the session is gone.
        if (IsDisposed)
        {
            staged.Dispose();
            return DocumentSaveResult.NotSaved("The document was closed before the save finished.");
        }

        // Stopped just as the copy finished: still before anything on disk changed, so honour it.
        if (stopping.IsCancellationRequested)
        {
            staged.Dispose();
            IsSaving = false;
            StatusDetail = statusBefore;
            ResumeRewrap(rewrapWanted);
            return DocumentSaveResult.Stopped;
        }

        bool saved = false;
        try
        {
            var result = CommitAndReopen(staged, destination, fileBytes, rewrapWanted, reopenedCaret);
            saved = result.Outcome == DocumentSaveOutcome.Saved;
            if (!saved)
                StatusDetail = statusBefore;

            return result;
        }
        finally
        {
            staged.Dispose();
            IsSaving = false;
            if (!saved)
                ResumeRewrap(rewrapWanted);
        }
    }

    /// <summary>Restarts a re-wrap a save stopped, once the save is over and left the edits open.</summary>
    private void ResumeRewrap(int? width)
    {
        if (width is int wanted && !IsDisposed && this.editor is not null)
            SetWrapWidth(wanted);
    }

    /// <summary>
    /// The synchronous middle of a save, on the UI thread so nothing draws or reads the document
    /// while its mapping is gone: unmap, swap, and either reopen over the result or put the old
    /// mapping back.
    /// </summary>
    private DocumentSaveResult CommitAndReopen(StagedFile staged, IByteOrigin destination, RemappableByteSource fileBytes,
        int? rewrapWanted, long caretOffset)
    {
        var origin = Origin!;
        long mappedLength = fileBytes.AvailableLength;

        fileBytes.Unmap();
        try
        {
            staged.Commit();
        }
        catch (Exception commitFailure)
        {
            try
            {
                fileBytes.Remap(origin.Open(), mappedLength);
            }
            catch (Exception reopenFailure)
            {
                // The swap may have failed half way (Windows can remove the destination and then
                // fail to rename the replacement into place), so the stage may be the only copy
                // of anything - the edits, and possibly the file itself. Never delete it here.
                staged.KeepStagedContent();
                return new DocumentSaveResult(DocumentSaveOutcome.NotSavedAndDocumentLost,
                    $"Couldn't save: {commitFailure.Message} The file couldn't be reopened either ({reopenFailure.Message}). " +
                    $"What was being saved is in {staged.Location}.");
            }

            return DocumentSaveResult.NotSaved($"Couldn't save: {commitFailure.Message} Your edits are still open.");
        }

        // Before reopening: a small file can finish its fresh scan synchronously inside
        // ReopenOver, and resuming edit mode from there must not find a save still running.
        IsSaving = false;
        ReopenOver(destination, rewrapWanted, caretOffset);
        return DocumentSaveResult.Saved;
    }

    /// <summary>
    /// Replaces everything this document reads with a fresh scan of <paramref name="destination"/>,
    /// which now holds exactly what was on screen - so the edits, the undo history and the piece
    /// table are all retired, and the caret goes back to <paramref name="caretOffset"/>: the same
    /// place in the saved file as it was in the edited document - its offset unchanged, or, when the
    /// save converted the line endings, where the conversion moved it to.
    ///
    /// Everything is swapped before anything is announced: the outgoing session reads a mapping
    /// that is already gone, and a property notification is what would make the view read it.
    /// </summary>
    private void ReopenOver(IByteOrigin destination, int? rewrapWanted, long caretOffset)
    {
        bool wasEditing = IsEditing;
        this.syntaxCheck.RequestStop(); // one asked for since the save stopped it, not yet reading
        this.languageToOffer = null;

        if (this.editor is { } editor)
        {
            editor.Changed -= OnDocumentEdited;
            this.editor = null;
        }

        var retiredRows = this.rows;
        var retiredSession = this.session;

        // The fresh scan is the only one, so it takes the width a stopped re-wrap was heading for.
        if (rewrapWanted is int wanted)
            this.wrapWidth = wanted;

        // Named for where it now reads from - after a Save As, the new file.
        string name = destination.DisplayName;
        var progress = this.progressBoard.Begin($"Indexing {name}");
        var session = StartSession(destination, progress);
        progress.FinishWhen(session.IndexingTask);
        this.rows = new RawRowCollection(session.Index, session.Bytes);
        retiredRows?.Dispose();
        retiredSession?.Dispose();

        this.isEditing = false;
        this.pendingLineEnding = null; // written into the file now
        Origin = destination;
        PlaceAcrossRewrap = null; // a reopen puts the caret back with a reveal instead
        IndexGeneration++;

        FilePath = destination.LocationText();
        SelectedRowIndex = null;
        IndexFailure = null;
        Caret = new RawCaretController(session.Index, session.Bytes);

        if (this.toolbar is { } toolbar)
        {
            toolbar.CanEdit = false;
            toolbar.IsEditing = false;
        }

        OnPropertyChanged(nameof(IndexGeneration));
        OnPropertyChanged(nameof(WrapWidth));
        OnPropertyChanged(nameof(Rows));
        OnPropertyChanged(nameof(RowCount));
        OnPropertyChanged(nameof(IsEditing));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(EditStatusText));
        OnPropertyChanged(nameof(PendingLineEnding));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanConvertLineEndings));

        StatusDetail = $"saved · {ContentRowCount:N0} rows indexed so far";
        MonitorIndexing();

        _ = RestoreAfterReopenAsync(caretOffset, wasEditing);
    }

    /// <summary>Turns edit mode on once the scan allows it - what a document the user made rather
    /// than opened (<see cref="IByteOrigin.StartsEditable"/>) and one saved while editing both want.</summary>
    private async Task EnterEditingWhenIndexedAsync()
    {
        var indexing = IndexingTask;
        try
        {
            await indexing;
        }
        catch
        {
            return; // failed or cancelled: OnIndexingFailed reports it, and there is nothing to edit
        }

        if (!IsDisposed && ReferenceEquals(indexing, IndexingTask) && CanEdit)
            SetEditing(true);
    }

    /// <summary>
    /// Puts the caret back where it was, then - if the save happened in edit mode - turns edit
    /// mode back on once the fresh scan allows it. One sequence rather than two independent
    /// continuations, so the caret is always placed before edit mode takes its position over.
    /// </summary>
    private async Task RestoreAfterReopenAsync(long caretOffset, bool resumeEditing)
    {
        await RevealRangeAsync(ByteRange.At(caretOffset), announceArrival: false);
        if (!resumeEditing || IsDisposed)
            return;

        await EnterEditingWhenIndexedAsync();
    }

    /// <summary>A save still copying, or a transform or syntax check still reading, when the document closes is
    /// stopped and joined here, before the session releases the mapping it reads.</summary>
    protected override void DisposeCore()
    {
        this.saveCts?.Cancel();
        this.transformCts?.Cancel();
        this.syntaxCheck.StopAndWait();
        try { this.saveCopy.Wait(); } catch { /* observed only to unblock disposal; SaveAsync reports it */ }
        try { this.transformRun.Wait(); } catch { /* observed only to unblock disposal; TransformAsync reports it */ }
    }

    public override ISearchNavigator? CreateSearchNavigator() => new RawSearchNavigator(this);

    /// <summary>
    /// Returns true if the VM can process the specified file type
    /// </summary>
    /// <param name="fileType">Type of file to query</param>
    /// <returns>True if the view model can process the specified file type</returns>
    public override bool CanHandleFileType(FileTypeDetector.FileKind fileType)
    {
        return fileType == FileTypeDetector.FileKind.Unidentified;
    }

    /// <summary>Indexing finished: reports <see cref="RowCount"/> under its real total. The
    /// base's ReferenceEquals(indexer, accessor()) guard is what
    /// <see cref="Argonaut.Features.Raw.RawViewModel.IndexGeneration"/>'s remarks call out as
    /// covering a wrap-width restart retiring this index mid-monitor.</summary>
    protected override void OnIndexingCompleted()
    {
        StatusDetail = $"{ContentRowCount:N0} rows";
        KeepAnchors();

        // Editing waits for the scan, so this is the moment the toggle becomes usable.
        if (this.toolbar is { } toolbar)
            toolbar.CanEdit = true;

        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanConvertLineEndings));

        // The last growth tick can land before the final rows are published; the view hears the
        // total here, which is also what lets a place waiting on the end of the scan settle.
        OnPropertyChanged(nameof(RowCount));
    }

    /// <summary>Indexing stopped early (failure, or cancellation on <paramref name="failure"/> null).</summary>
    protected override void OnIndexingFailed(IndexFailure? failure)
    {
        IndexFailure = failure;
        StatusDetail = failure is { } f
            ? $"indexing stopped — {f.ItemsIndexed:N0} rows shown"
            : "indexing failed";
    }
}
