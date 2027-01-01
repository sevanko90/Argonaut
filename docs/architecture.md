# Argonaut architecture — shell, views, view models, mmap & disposal

Reference for how a loaded file flows from disk to screen, and — the part that has bitten us
repeatedly — who owns and releases the bytes (origins, sources, and the memory mappings behind
them). Keep this in sync when the ownership chain changes.

## Shell

- `MainWindow` (`Shell/MainWindow.axaml[.cs]`) is a thin view: window input (tab and find
  shortcuts, drag/drop), file picker, dialogs, toast, and the theme-mode reaction
  (variant + toggle icon). No file-open/close or status logic.
- `MainWindowViewModel` holds what belongs to the window: the tabs and which is on show
  (`ActiveTab`, never null), the theme and the content font.
- **Opening goes through the window, which picks the tab.** An open takes the tab on show if that is
  unused (`IsUnused`) and a new one otherwise, so it never replaces a document; a tab added for an
  open that came to nothing goes again. A file or saved request a tab already shows, or is still
  opening, brings that tab forward, and the file is read again if it changed on disk and has no
  edits. Several files open in a tab each; two JSON files named on the command line are compared.
- **Closing the last tab leaves it empty**, and the strip (`TabStripView`) shows only with two or
  more. Quitting and restarting to update go through `MayLetGoOfAllAsync`, which brings each tab with
  unsaved work forward and asks; a running save in any tab holds the window.
- **Every open tab has its `DocumentTabView` in the window, hidden unless on show**, in a plain
  `Panel`: a document view disposes its document when it leaves the window, so a host that swapped
  them in and out would close what it hid. Disposing a tab takes it out of `OpenTabs`, which takes its
  view out - after its document is gone. The toolbar, status bar, find bar and empty state are single
  and follow the tab on show; the find term and status live in the tab for that reason.
- `DocumentTabViewModel` (`Shell/Tabs`) is one open input and everything about it: the open/close
  lifecycle, `CurrentDocument`, status line, title, toolbar visibility, find controller,
  the view switcher (`SelectedView`) and the failure banner
  (`IsFailureBannerVisible`). The window's content binds to the active tab. Disposing it closes its
  document and stops it listening to what tabs share, so a closed tab is collectable.
  `--tabs` measures it ([tabs-benchmarks.md](tabs-benchmarks.md)).
- **What tabs share is built once, by `MainWindow`, and injected into each**: the
  `SavedSourceLibrary`, the `LineNumberingPreference`, the `DocumentViewCatalog` and `OpenTabs`. The
  response and unescaped folders are swept there too, before any tab can write to them.
- **`OpenTabs` is what one tab can ask about the others.** A tab joins it when built and leaves when
  disposed. A save asks whether another tab reads the file it would replace - open, still opening, as
  an excerpt or selection, or as a comparison's side - and is refused if so; an open is refused while
  another tab is saving that file, checked again as reading starts (`TryStartOpening`), since a
  question to the user may have been answered in between.
- `DocumentTabView.axaml` binds `ContentControl.Content="{Binding CurrentDocument}"`; implicit
  `DataTemplate`s map each document view model to its view (`JsonViewModel`→`JsonView`, etc.),
  including `IncompatibleViewModel`→`IncompatibleView`. `EmptyStateView` shows when `!IsFileOpen`.
- File loading is injectable via `DocumentTabViewModel.DocumentLoader`, shaped
  `(FileKind, IByteOrigin, IProgressReporter)` (tests supply fakes; the real default is
  `DocumentViewCatalog.LoadAsync`). A loader is handed an **origin**, never a path or a source -
  see "Origins and sources" below.
- **Progress goes to `ProgressBoard`, not the status line.** Every long operation - a load, a
  re-index, a diff, a search, a save - calls `ProgressBoard.Begin` and reports through the
  `ProgressEntry` it gets back (the entry is the `IProgressReporter`), finishing it when the work
  ends (`FinishWhen(task)` is the usual way). `MainWindow` draws the board as a card above the
  status bar, but only for work that outlasts `ShowAfter`, keeping it for at least `ShowAtLeast`,
  so the everyday instant operations never flash it. An entry given a stop action gets a Stop
  button: a load's closes the document, a search's stops the search, a save's stops the copy
  (the file and the edits are left exactly as they were). The shell's board is injectable;
  documents reach `ProgressBoard.Shared`. The status line carries only final and summary text.
- Every input enters through `OpenOriginAsync`: `OpenPathAsync` wraps a path in a
  `FileByteOrigin`, `PasteAsync` wraps the clipboard's bytes in a `MemoryByteOrigin` (declined
  past `MaxPasteBytes`, 64 MB), and `OpenDiffAsync` takes two. From there detection runs on the
  bytes, not the extension, so a paste with no name is detected the same way a file is.
- **Binary documents and the hex view** (`Features/Hex`, `Engine/Detection/BinaryContent`).
  Detection decides binary first: a response's media type (`IByteOrigin.MediaType`) when it is
  decisive (an image, PDF, archive - or a text type, which rules binary out), otherwise the first
  8 KB - a known signature, or a NUL outside a UTF-16/32 BOM. A binary document opens in Hex, which
  any document can also be switched to (and `--view hex`), unless it is an image the image view
  reads (below). `HexRows` is the geometry - 16 bytes a
  row, every position arithmetic on the offset, rows as `long` - so there is no index and any size
  opens at once; `HexSurface` draws the rows on screen with `RowSurface`'s exact scroll model in
  three panels (a pinned offset gutter, the bytes, their text) under a pinned header, colouring
  bytes by class. Each byte value's digits are laid out once and placed by arithmetic, which is
  what lets a grouping (1/2/4/8, display only, remembered in `HexViewSettings`) put 2 px between
  a group's bytes. The text panel reads ASCII or UTF-8 (`HexUtf8`: each character at its first
  byte's cell, a faint band behind a multi-byte character's cells, at most three bytes looked at
  either side of a row, so no scan). The caret and selection are `HexCursor` - two boundaries
  between bytes, moved by click, drag and key a group or a byte at a time - drawn as a solid
  accent block in the panel the keys act in and an outline in the other; the pointer's mark is
  softer. `HexViewModel` is `IByteRangeNavigable`, so a view switch keeps the selection; copy
  (`HexCopy`) puts hex text, the text column or binary data (`Ui/Clipboard/ClipboardFormats`) on
  the clipboard, and paste-to-open reads binary data first. The status strip names the caret's
  character and its offset in decimal and hex; clicking the offset, or Ctrl/Cmd+L, opens a go-to
  entry (`HexOffsetEntry`). The side panel's Values tab (`Features/Hex/Values`) reads a 1-8 byte
  selection, else the caret's group, as the types its width holds, one byte order at a time;
  the decoding is `ByteReading`, for the structure decoder to share. A streamed document follows
  its growth through `IndexGrowthMonitor`, driven by a background wait for its length to settle.
  The toolbar names the format (from the signature) and media type and offers Save as… and Open
  in default app through `IDocumentExportActions`; the shell's `DocumentExport` implements them
  over `IOriginExporter` (`Engine/Saving`), which copies through the origin on the background,
  and over `ISystemLauncher.OpenFile`. A document with no file of its own is staged for opening
  under its suggested name in the app's `Opened` folder, cleared at each start. The line-ending
  indicator is not shown in Hex. Find in hex is still to come: [hex-view-plan.md](hex-view-plan.md).
- **The image view** (`Features/Images`, `Engine/Images/ImageHeader`). A binary document whose
  first megabyte holds a PNG, JPEG, GIF or WebP header with a size in it opens as the picture
  (`--view image`). `ImageHeader` reads the format and pixel size without decoding; the decode
  runs on the background from a source it owns and releases, waits for a streamed response to
  settle first, and scales anything over 4,096 px on its longer side down as it decodes, so the
  picture costs 64 MB at most. Nothing over 512 MB is decoded. It shares the hex toolbar's
  Save as… and Open in default app (`IDocumentExportActions`, in `Ui/Documents` since both use
  it), and like Hex shows no line endings.
- **The struct decoder** (`Features/Hex/Structs`) reads the bytes at the caret as a pasted C/C++
  or C# struct, in the hex side panel's Structures (the definition) and Struct (the tree) tabs.
  `StructParser` picks the language from the text and reads the declarations only - structs,
  unions, enums, typedefs, bitfields, packing, `[StructLayout]`/`[FieldOffset]`/`[MarshalAs]` -
  skipping anything else by brace matching, and reporting what it cannot read with its line and
  column. `StructLayoutPass` lays a declared struct out under its language's rules and a
  `StructTarget` (LP64 or LLP64: `long`, `wchar_t`, pointers, the bitfield rule) without touching
  the document; the C layouts are checked against Clang's record layouts and the C# ones against
  the runtime's, from fixtures. `StructNodes` works the rows out rather than storing them - a
  row's key is its place in the fully expanded tree, and an array element's is arithmetic - so
  an array of a million structs costs nothing until scrolled; `StructTree` is the
  `ITreeRowSource` `TreeSurface` draws, reading each row's value as it is drawn through
  `StructValueText`, which decodes with the Values tab's `ByteReading`. A 1-byte array reads as
  text when its bytes are printable up to a NUL, and any text-capable array can be switched.
  `StructDecoderViewModel` follows the caret (a selection of two or more structs reads as an
  array of them), or stays pinned while the caret moves inside it; a move changes only where the
  tree reads from, so the surface keeps its place. In the dump the struct is one outlined, washed
  shape (`HexSurface.OutlineRange`) and the hovered field - or, pinned, the caret's - carries the
  Values tab's mark; selecting a row selects its bytes, and pinned, the caret selects its field.
  Hovering a row says how its type is stored (`StructStorageNotes`). Definitions are saved, one
  `.h` or `.cs` file each, through `IStructDefinitionStore` (`StructDefinitionFolderStore`,
  composed in `App`); the recent ones are kept as text in a sealed settings block
  (`RecentStructDefinitions`). `StructJsonWriter` copies a struct or a row as JSON, bounded.
- **Requests** (`Features/Requests`, `Engine/Http`). New request (empty state, toolbar,
  Ctrl/Cmd+L) opens the request pane. Ctrl/Cmd+L reaches the shell by bubbling, after the views:
  where the focused view has a go-to entry (the tree views' path bar, the hex view's offset) the
  key opens that instead. The pane is `RequestEditorViewModel`, docked above the document area.
  The shell owns it while the input is a request and implements its `IRequestSender`: Send builds
  an `HttpRequestSpec` (GET or POST, the URL, a POST body from a hosted raw editor), downloads the
  response off the UI thread with `ResponseDownloader` over the injected `IHttpFetcher` (one
  shared `HttpClient`; it decompresses gzip, deflate, Brotli and Zstandard itself so progress can count wire
  bytes against `Content-Length`), and opens it as the document below, replacing the last; any
  other input closes the pane. The URL and its query arguments stay in step both ways through
  `UrlQuery`, which keeps each argument's text so an edit rewrites only what changed. A failed
  send replaces the response with a `RequestFailure` - the status, what it means, and the server's
  own message shown through a `HostedDocument` (JSON or XML fully expanded with no schema, raw
  otherwise; a toggle swaps only that view), built by `DocumentViewCatalog.LoadHostedAsync`.
  Saving: a new request is saved on its first successful send; a pane remembers the saved request
  it edits and is dirty once its method, URL or body differ, which sending never resolves -
  closing asks Update / Save as new / Don't save. A response answering its saved request as saved
  is kept in the response folder (`ResponseStore`, 1 GB for all, oldest and unpinned first) and
  reopens with it. Opening a saved request never sends it, kept response or not: only Send does.
- **Saved sources** (`Shell/Sources`) are what the empty state lists. `SavedSourceLibrary`, one for
  the window, keeps the entries and the kept responses in step and raises the changes the empty state
  shows; a response no entry keeps is deleted, unless a tab has it open (`IOpenResponses`), which
  then deletes it on closing. Beneath it is one `SavedSourceStore`
  of entries - id, name, kind, location, pinned - with the recent list (newest first, capped at
  `MaxRecent` unpinned) and the pinned list (in pin order) as two views of it. Opening or saving
  a document with a locator touches its entry; reopening goes back through the entry's locator.
  The list lives in one settings block holding a single string sealed by the injected
  `ISettingsSealer` (`SettingsSealers.ForThisPlatform`: DPAPI on Windows, AES-GCM with the key in
  a user-only `sealing.key` file in the config folder on macOS and Linux - not the Keychain, whose
  data-protection flavour needs a restricted entitlement that vpk would also give the updater,
  which macOS then kills at launch; a Debug build keeps its own `settings.debug.json`, seeded from
  `settings.json` on its first run), so neither paths nor
  URLs are readable from
  `settings.json`; a block that will not open is an empty list.
- **The shell owns the origins for the open input** (`ownedOrigins`, one per input, two when
  diffing) and releases them only when the input actually changes, in `AdoptOrigins`. A view
  switch keeps them, which is what stops JSON → Raw from re-materialising a paste.

## Documents

- `IDocumentViewModel` (`Ui/Documents/IDocumentViewModel.cs`) is the shell's slim view of one open
  document: `FilePath`, observable `StatusDetail`, `CreateSearchNavigator()` (nullable — null for
  a document with nothing searchable), `CanHandleFileType(FileKind)`, observable
  `IndexFailure`, and `Toolbar`. Implemented by `JsonViewModel`, `NdJsonViewModel`,
  `CsvViewModel`, `RawViewModel`, `JsonDiffViewModel`, `JsonArrayTableViewModel`, and the
  placeholder `IncompatibleViewModel`.
- The status bar is the shell's. A document supplies only `StatusDetail`, what its view has to
  say (`1,234 rows`, `indexing…`, a failure); `DocumentTabViewModel` puts the document's location
  in front (`DocumentStatusLine.Compose`) and shows facts about the input beside it. Line endings
  are one: counted by the injected `ILineEndingDetector` (`Engine/Detection`) from the first 1 MB
  of each origin the shell adopts, so a view switch, which re-adopts the same origin, does not
  count again, and a comparison of two inputs shows none.
- Each document view model owns its detail through every state (initial, live indexing,
  complete, failed, and — NDJSON — the selected line); the shell recomposes the line whenever it
  changes.
- **A document that writes line breaks implements `ILineEndingDocument`** (`Ui/Documents`; today
  only `RawViewModel`). The shell hands it the count of its own input (`UseInputLineEndings`) - so
  Enter inserts the prevailing break, the platform's (`LineEndingBytes.OperatingSystemDefault`)
  when there is none to follow, and pasted CRLF/LF takes it too - and reads back the conversion
  its next save will make (`PendingLineEnding`), which the indicator shows as `LF → CRLF`.
  Conversion is offered from the Transform menu and by clicking the indicator.
- **Per-view toolbars are injected, not type-switched.** `IDocumentViewModel.Toolbar` is
  `object?` — null for a document with no toolbar (CSV) — and `MainWindow.axaml` binds
  `DocumentToolbarArea.Content` straight to `CurrentDocument.Toolbar`, resolving it through
  `Window.DataTemplates` keyed on the concrete toolbar type (`JsonToolbarViewModel` →
  `JsonToolbarView`, `RawToolbarViewModel` → `RawToolbarView`). `object?` is the honest
  contract because the shell never calls a member on it; the toolbar region therefore swaps
  with the document itself, and adding a new document view means adding one toolbar view
  model plus one `DataTemplate`, with no shell logic to touch.
- Consequently the shell never reaches into a document view model **by concrete type**. Where it
  needs a behaviour only some documents can honour, it asks for an opt-in capability interface
  the document declares — `IPathNavigable` (reveal a path; `TreeDocumentViewModel`) and
  `IByteRangeNavigable` (report and reveal a byte range of the input; `RawViewModel`,
  `TreeDocumentViewModel`, `NdJsonViewModel`), both in `Ui/Documents/Navigation`. These stay
  *off* `IDocumentViewModel`, whose job is the surface every document genuinely shares, but a
  new view that can honour one implements it with no shell edit. Toolbar-driven state is passed
  *down* at construction instead: the owning document view model builds its
  `JsonToolbarViewModel` in `LoadAsync`, handing it that document's own `DateHintSettings`
  and `JsonSchemaSettings` instances plus a `SetDefaultExpandDepth` callback (and, JSON only,
  a `NavigateToPathAsync` callback — NDJSON omits it, which hides the path entry via
  `SupportsPathNavigation`). The toolbar mutates the settings objects it was given; the
  document observes them.
- That "hand down the settings object" shape is what lets one toolbar serve a view hosting
  another view: `NdJsonViewModel` keeps *master* `HintSettings`/`SchemaSettings`/
  `DefaultExpandDepth` for the whole file and fans them into the currently selected line's
  nested `JsonViewModel` — `SetDefaultExpandDepth` forwards to it directly, the parsed
  `JsonSchemaDocument` is pushed by reference (parsed once, not once per line), and the
  hint-settings pair is mirrored in both directions with an `IsUserSelected` guard so an
  inferred default flowing up doesn't ping-pong against the master flowing down. A future
  multi-pane view (e.g. a diff) follows the same pattern rather than adding shell knowledge.
- **Matching schemas to a document.** A schema is bound one of three ways, in this order: the
  binding remembered for the document (`SchemaBindings`, keyed by its locator's identity and
  sealed like the saved sources; it also remembers "No schema" as a choice), the user's pick this
  session, or a match. `SchemaCatalogMeasurement` - one per JSON
  or NDJSON document, built only for a shell document - samples the outermost object's property
  names (`JsonDocumentKeySampler` over the tree; `JsonTextKeySampler` over the first 64 KB of an
  NDJSON file's first line) at open and again when indexing completes, and hands them to the
  injected `ISchemaMatcher`. `CachedSchemaMatcher` keeps a `SchemaFingerprint` per catalog file
  (each bindable type's sorted property and `required` names, nothing else), keyed by path,
  last-write time and length, so the catalog is parsed once per change rather than per open.
  The result ranks the schema list by fit (`JsonSchemaSettings.Fits`) and, when
  `SchemaAutoMatchRule` finds one clear winner and "Open matched schemas"
  (`JsonViewSettings.OpenMatchedSchemas`) is on, binds it through
  `JsonSchemaSettings.SelectMatchedAsync`. A matched binding is marked `IsMatched`, never
  remembered, and becomes a choice once the user picks a schema or a type. `required` is read
  as matching evidence only - nothing validates a document against a schema. Only an object
  root is matched, since a type cannot be bound as an array root's items.

## View catalog & the view switcher

- `DocumentViewCatalog` (`Shell/DocumentViewCatalog.cs`) is the single kind ↔ view model
  mapping in the app: a static `(Create, Load)` registration table per view model, with the
  `FileKind → registration` map *derived* once at startup by probing each registration's
  throwaway instance with `CanHandleFileType` — not restated by hand. `Options` (JSON, NDJSON,
  XML, CSV, TSV, Raw text, Hex) drives the status-bar `ComboBox`; `LoadAsync` has the exact shape of
  `DocumentTabViewModel.DocumentLoader`, so it's both the production default and the same seam
  tests fake.
- The switcher's `SelectedView` setter fires `DocumentTabViewModel.SwitchViewAsync(kind)` when
  the user picks a different kind; it's naturally inert when code sets it to mirror the
  already-current kind (on open, or after a switch completes), because the shell always updates
  `currentKind` before reassigning `SelectedView`.
- `SwitchViewAsync` re-indexes the *same* origin as a different kind, opening a fresh source
  over it rather than re-materialising anything: unlike `OpenPathAsync`, it
  doesn't touch saved sources, but otherwise shares the exact
  publish path (`LoadAndPublishAsync`) — including the staleness guard and the pre-flight/failure
  handling below.

## Index failures & the incompatible-file placeholder

- `IBackgroundIndex.Failure` (`Engine/Indexing/IBackgroundIndex.cs`, record in
  `Engine/Indexing/IndexFailure.cs`) is non-null when a background scan
  stopped because of an error, null on success *and* on cancellation. `AppendLogIndexBase.RunIndexing`
  is the one place that catches a scan's exception, records it (via the overridable
  `DescribeFailure`), and rethrows — so `IndexingTask` faults as if nothing had caught it. The
  JSON tree's `JsonSparseIndex` does not validate as it scans; `JsonDocumentValidator` reads the
  document beside it and reports the reader's message, line, column and trouble offset (through
  `JsonFailureLocation`), with `ItemsIndexed` counting the tokens read before the error.
- Forcing an incompatible kind onto a file (via the switcher) is classified in two stages:
  1. **Pre-flight** — `FileTypeDetector.IsPlausibleFor(kind, origin, out reason)` is a cheap header
     check (no indexing) that rejects an obvious mismatch (e.g. CSV content forced to JSON)
     instantly.
  2. **Zero-progress rule** — if indexing still fails, `Failure.ItemsIndexed == 0` means nothing
     ever rendered, so the shell treats it the same as a pre-flight rejection; `ItemsIndexed > 0`
     means some of the file *is* valid, so the shell publishes the document with a warning
     banner (`IsFailureBannerVisible`) instead of discarding it.
- Both rejection paths swap in `IncompatibleViewModel` (`Shell/IncompatibleViewModel.cs`) via
  `DocumentTabViewModel.ShowIncompatible`, which keeps `currentFilePath` set (so `IsFileOpen`,
  the switcher, and the close button all keep working) but never calls `FindController.Attach`
  — the caller already detached find before attempting the load, and the placeholder's
  `CreateSearchNavigator()` returns null (mirrored by `IsFindAvailable` hiding the find bar).
  `IncompatibleViewModel.Dispose()` is a no-op: it has no source or session to release, so it
  needs no special handling in the disposal ownership chain below beyond the normal
  outgoing-document dispose. The origin it was classified from is still adopted by the shell, so
  switching to a view that can read it re-opens the same input.
- A *late* failure (the initial batch loaded clean, but a background scan later throws) is
  caught the same way, via `DocumentTabViewModel.OnDocumentPropertyChanged` watching
  `IndexFailure`: zero items swaps to the placeholder, some items just raises the banner.
- `IsFailureBannerVisible`, `FailureLocationText`, and `CanJumpToFailureLocation` are all
  computed straight from `CurrentDocument?.IndexFailure` (no backing fields, no dismiss) - the
  banner has **no dismiss affordance**: once a document is showing partial results, the warning
  stays up for that document's whole lifetime, since it only goes away by fixing/switching away
  from the actual problem. `SetCurrentDocument` and `OnDocumentPropertyChanged` both call
  `NotifyFailurePropertiesChanged()` to raise change notification for the three whenever
  `CurrentDocument` (or its `IndexFailure`) changes.
- Where a failure carries a byte offset (a JSON parse failure always sets one; a pre-flight rejection never does, since it never got as far as reading a token),
  its "Line N" location is a clickable link — in the banner (`MainWindow.axaml`'s
  `JumpToFailureLineButton`) and in `IncompatibleView`'s location panel alike — that calls
  `DocumentTabViewModel.JumpToRawOffsetAsync(byteOffset)`: switches to the raw viewer (if
  not already showing it) and reveals that offset there, through the view switch below.
- **A view switch carries the position across.** `SwitchViewAsync` - what the view switcher
  calls - asks the outgoing document for the `IByteRangeNavigable` capability (a query, not a
  type test) and reads its `SelectedByteRange`: the JSON view's selected node (a string with its
  quotes, a container bracket to bracket, never the property name; a closing row stands for its
  container), NDJSON's nested node or selected line, the raw view's selection or caret. File
  offsets are the one coordinate every view of the same input shares, so a nested NDJSON line's
  tree adds its `ScanTarget.Offset` going out and subtracts it coming in. Once the incoming
  document is published it is asked to `RevealByteRangeAsync` that range: the raw view selects it
  with the caret at its start (waiting for its scan to cover the whole range first, since a caret
  snaps against indexed rows); the JSON view reveals the range's start exactly as a search hit;
  NDJSON reveals it as a search hit too. A JSON container whose end is not cheap to know - still
  open, or not yet reached by the index, so possibly gigabytes long - goes out as a position
  only, never a scan on the UI thread. Nothing is carried while unsaved edits the user chose to
  discard are still on screen - their offsets describe text the new view never shows. A resolve
  that outlives the document surfaces as a catchable `ObjectDisposedException` (raw) or a
  `TearingDown` cancellation (JSON), both swallowed.
- **Showing one node in the text view** is that switch with the range picked for the user.  The
  JSON view's node menu (right-click) has "Show in text view", and a display-truncated value (see
  `MaxDisplayTextLength` above) ends in a "view in raw" link (`ViewInRawLink`, from
  `JsonTreePainter`); both ask `IDocumentNavigation.ShowInTextView(range)`, which
  `DocumentTabViewModel` answers with `RevealInTextViewAsync`: it switches with that range in place of the carried selection.

- **Leaving a document goes through `IDocumentNavigation`** (`Ui/Documents/Navigation`): its bytes
  in the text view, an array as a table, a decoded value as a document. The shell implements it and
  passes itself with each load (`DocumentViewCatalog.LoadAsync`), so a request reaches the host the
  document was opened in. A view never calls it: it asks its view model. Tests pass
  `RecordingDocumentNavigation`.

## Views ↔ view models

- Views are dumb: `JsonView` / `NdJsonView` / `CsvView` render bindings and forward input.
  Selection/scroll sync lives in code-behind; all behavior is in the view model.
- `NdJsonViewModel` hosts a nested per-line `JsonViewModel` (`SelectedLineJsonViewModel`) for
  the right-hand JSON pane. That nested VM has its own single-line sub-range source
  (`JsonViewModel.LoadAsync(origin, offset, length)`, which calls `origin.OpenRange`).
- `JsonArrayTableViewModel` renders one JSON array as a CSV-style grid, over its own sub-range
  session covering exactly the array's `[`…`]` bytes — so it shares nothing with the JSON
  document it was opened from, which is required rather than tidy, since the shell disposes the
  outgoing document before publishing this one. Entered explicitly from a JSON array row's
  "view as table" link (asked for through `IDocumentNavigation`) and published like a diff:
  directly, with `FileKind.Unknown`, never via `DocumentViewCatalog`. It reuses the
  shared grid types (`TableStructure`, `TableCell`, `TableRow`, in `Ui/TableGrid`) plus its own
  `JsonArrayRowCollection`, and renders through the same grid `CsvView` does: `TableSurface`, a
  `RowSurface` that draws itself — a pinned header, an optional pinned line-number gutter, and
  only the rows and columns on screen, with no control per cell. Rows are a fixed height and
  their count is known, so the rows on screen are arithmetic on the scroll offset; columns are
  placed by a `TableColumnLayout`, so the columns on screen are a binary search on the pan. The
  surface asks the row collection only for the rows it draws, and holds a screen's worth of
  laid-out cell text, pruned as it scrolls.
  Columns are data, not markup, so each view hands the surface its view model's
  `TableStructure`. The same columns relabelled — CSV's "first row is header" tickbox — keep
  every width, including the ones the user set; a structure of a different shape starts again
  from the discovered widths. The array table also hands over its route headers
  (`TableColumnHeader`: pieces, some of them links), and a new header list is new columns even at
  the same count and widths, which is where expanding a column can land. A header's right edge
  drags to resize its column, and a double-click there fits it to the longest text its
  already-realized rows hold (`IColumnFitSource`, implemented by both row collections over their
  caches — never a file scan, since the true widest value in a multi-GB array is a full walk
  away). The array table's cells and header links are clickable: the surface raises
  `CellClicked` and `HeaderLinkClicked` after it has finished with the click, so a handler may
  re-shape the grid inline, and a grid given a `CellClickHint` teaches the gesture under the
  pointer — a tint, a hand, an "open" mark drawn over the cell's right edge, and the hint in the
  tooltip — none of which costs the column any width.
  Seed widths come from the text a cell will actually render, not the raw token: a container's own
  token is one byte (the brace) while its cell shows `{ 6 members }`, which is why every nested
  column used to open at the minimum width. `TableStructure` keeps only a character count per
  column, and the surface turns it into pixels with the widest advance of the font it is drawing
  with, so a swap of the content font from the status bar re-widths every column the user has not
  sized; `TableCell` carries only text, so a realized row holds no geometry and nothing goes stale
  when a column is resized or the font changes. Columns come from the sampled
  elements: property names for an array of objects, a single `value` column otherwise — and the
  toolbar's reshape-into-N-columns picker is offered *only* in the second case, since an object
  array is already columned by its own data. Back reloads the origin as
  JSON and reveals the origin path through `IPathNavigable`. The link is hidden on the per-line
  documents NDJSON nests, whose token offsets are mapping-relative and therefore not file
  offsets.

## Origins and sources

The reading contracts themselves (`GetContiguousSpan` truncation, `AvailableLength` growth,
`RequireContiguous`) are specified in CLAUDE.md; this section is about who owns what.

- **`IByteOrigin` (`Engine/Bytes/IByteOrigin.cs`) is where the bytes came from.** It carries
  `DisplayName`, `Locator` (where it can be fetched again - a `FileLocator` for a file, null
  for a paste, an excerpt or a diff side) and the arrival state
  (`AvailableLength`/`LengthSettled`/`WaitForLength`), and it is the only thing that hands out
  sources: `Open()` for the whole document, `OpenRange(offset, length)` for one NDJSON line, an
  array's bytes as a table, or one search chunk. Implemented by `FileByteOrigin` (holds no
  handle; every `Open` is a new `MMapFile`), `MemoryByteOrigin` (a paste) and
  `HttpResponseOrigin` (a downloaded response - a complete file in the response folder, read as
  a file is, reporting its request's `HttpLocator`, and deleting the file when it closes unless
  the response is kept). It lives as long as the open input and is owned by the shell (above).
- **An origin also keeps finished indexes that are cheap to hold** (`IByteOrigin.KeptIndexes`,
  cleared on dispose), so a view closed and reopened over the same input - a switch to the text
  view and back, a wrap width tried and undone - skips its scan. Every document index is sparse,
  so every one is kept:
  - the raw view's row anchors (`RawRowAnchors`, about 16 bytes per 64 rows, one entry per wrap
    width): `RawViewModel` keeps them when a scan runs to the end, and `RawIndexSession` builds
    the next index from them with `RawSegmentIndex.Reopen`;
  - the line anchors (`FileLineAnchors`, about 0.3 MB per GB), shared by CSV and NDJSON since
    both read the same lines - a switch between the two scans once - and reopened with
    `FileOffsetIndex.Reopen`;
  - the JSON view's sparse structure (`JsonKeptStructure`, under 1 MB per GB), reopened with
    `JsonSparseIndex.Reopen`. An invalid document is scanned again, since a reopened index would
    not report its failure, and an NDJSON line's document is never kept - its structure covers
    only its line.

  CSV, NDJSON and JSON reach the store through `IndexBasis` (`Engine/Bytes`): the origin at the
  version it had when the view opened it, whose `FindKept` feeds the session's factory
  (`StartIndexing(source, kept, …)` reopens when there is something kept) and whose `Keep`
  takes the detached index on completion. A reopened index shares the finished log rather than
  copying it. What is kept holds no source - the session that built it releases its source as
  usual, and the next one binds the records to its own. Every entry is stamped with the
  `ByteOriginVersion` it was built at (length, plus last-write time for a file) and is dropped
  rather than returned once that no longer matches: a file edited by another program or replaced
  by a save - the text view's included - is scanned again. Edits discarded in the text view never
  reach the file, so they leave what is kept valid.
- **The line index is sparse like the others** (`FileOffsetIndex`, `Engine/Indexing/Lines`). It
  anchors a line start once 64 KB or 1024 lines have passed since the last anchor, and finds the
  lines between by searching forward for newlines, so a lookup reads at most about that much
  however long the lines are, and remembers the last line it reached so a screen of consecutive
  rows walks on from the previous one. The line count is published per scan chunk, never ahead of
  the anchors it relies on, and `AppendLogIndexBase`'s waits follow it (`PublishedCount`) rather
  than the anchor count.
- **`IByteSource` (`Engine/Bytes/IByteSource.cs`) is one session's reader.** Every consumer is
  typed to it. Implemented by `MMapFile`, `RawPieceTable` (a piece table over (mapping,
  scratch), which is why a span can come back short) and `MemoryByteSource`, the in-memory
  source behind `MemoryByteOrigin`. A caller that opened a source owns it and calls `Release()`
  (`ByteSourceReading`); nobody releases a source handed to them.
- `MMapFile` (`Engine/Bytes/MMapFile.cs`) is the file-backed source: a read-only zero-copy
  view, whole-file or `(path, offset, length)`. `AvailableLength` always comes from `FileInfo`,
  never the accessor capacity (see CLAUDE.md), and a mapping never grows. `GetContiguousSpan`
  throws `ObjectDisposedException` after `Dispose` — a use-after-free is a catchable managed
  error, never a silent access violation.
- **Sequential scans hint ahead of themselves.** A cold file read through a mapping is one page
  fault at a time, each waiting on its own read - about a quarter of what the disk can deliver.
  So the background scans (`RawSegmentIndex`, `FileOffsetIndex`, `JsonSparseIndex`) carry a
  `ReadAhead` (`Engine/Bytes`) that keeps one to two 64 MB windows hinted ahead of their
  position through `IByteSource.Prefetch` - `madvise(MADV_WILLNEED)` or
  `PrefetchVirtualMemory` on a mapping, a no-op on everything else - and search hints each chunk
  as it opens it. Cold raw indexing runs 1.7-2.3x faster for it; warm reads are unchanged.
- `IndexedSourceSession<TIndex>` (`Engine/Indexing/IndexedSourceSession.cs`) owns the trio
  {source, background index, CancellationTokenSource} and encodes teardown ordering:
  cancel → join indexing task → join dependent tasks → release source. It owns the source once
  `Start` is called (releases it even if the index factory throws). `StartDependentRead`
  starts date-hint inference and JSON path resolution on the pool and joins those background
  readers before releasing the mapping. Their UI continuations are awaited separately and
  never joined by disposal, avoiding a wait on the UI thread from the UI thread itself. `RawIndexSession` is the wrap-width-restartable variant, with
  two cancellation sources: `mappingCts` for the document's lifetime and `indexCts` (linked from
  it) for the index `RestartIndex` recycles; `JsonDiffSession` composes two
  `IndexedSourceSession<JsonSparseIndex>`s; `JsonArrayTableSession` wraps one
  `IndexedSourceSession<JsonSparseIndex>` over the array's own byte range, with the readers and
  `JsonArrayElements` the table reads it through. All four implement
  `IDocumentSession`, which
  `IndexedDocumentViewModel` (below) drives — the teardown pair (`TearingDown` + `RequestStop()`
  + `Dispose()`) plus the two members the status line is driven from, `IndexingTask` and
  `Failure`. `TearingDown` is named for the moment it fires, per CLAUDE.md's naming convention.
- **`IDocumentSession` is deliberately not an index.** Two implementations own an `IBackgroundIndex`
  and the diff owns a `JsonDiffIndex` that isn't one, so exposing `session.Index` would force a
  nullable indexer accessor plus virtual escape hatches on `IndexingTask` and `MonitorIndexing`
  to route around the odd one out. All a document needs from an index is a task to await and a
  failure to report, so those are the members — stated at the level all three can answer them. `IndexingTask` is read **live**, never cached:
  `RawIndexSession` swaps it on a wrap-width restart, which is exactly what lets the completion
  monitor recognise a retired scan. `JsonDiffSession.Failure` is always null on purpose — a diff
  failure belongs to the left or right file, and only `JsonDiffViewModel` knows the display
  names to attribute it with.
- **A composed session is how a document waits on the right task.** `IndexedDocumentViewModel.IndexingTask`
  is non-virtual and reads `Session.IndexingTask`, so a document whose "still growing" signal is
  not its own file scan's expresses that one layer down. `JsonDiffSession` reports the diff's
  task rather than either side's, and owns a teardown ordering its view model would otherwise
  have to hand-encode: cancel the diff, join it (after which nothing reads the source indexes),
  then dispose the file sessions and release the mappings.
- **A scan's completion signal must be unconditional.** Every index starts its scan through
  `AppendLogIndexBase.StartScan` / `StartStreamingScan`, which deliberately do NOT pass the
  cancellation token to `Task.Run`: a token already cancelled when the pool dequeues the work
  item makes `Task.Run` skip the body, so `MarkAllItemsPublished` would never run,
  `AllItemsPublished` would stay false forever, and every waiter would hang for the life of the process. The body observes
  cancellation itself and still reaches the `finally`.

## The JSON tree

- **Sparse index, re-parse on demand.** `JsonSparseIndex` (`Features/Json/Indexing`) records only
  containers that reach 64 KB and a resume point per 64 KB of a recorded container's children,
  in the format-agnostic `SparseContainerIndex` (`Engine/Indexing/Trees`). Its size follows the
  file's size, not its token count. Everything between records is read from the bytes when a row
  is shown, by `JsonTreeReader` and the vectorised `JsonStructuralScanner`.
- **Rows are a cursor, not a list.** `TreeCursor` steps forward, backward and to an offset over
  the expanded tree through a format's `ITreeFormatReader`; `TreeExpandState` is a default depth
  plus offset-keyed overrides. A row's identity is its value's byte offset (`TreeRow.Key`), and so
  is everything that points at one: selection, reveals, path segments, date-hint overrides.
- **The view needs no index to draw.** The tree is shown as soon as the file is open; the index
  only makes jumps fast and grows underneath, and the view model tells the surface when it has
  grown. Before the view model releases the mapping, `TreeDocument.Close` makes every surface
  drawing it let go.
- **What a format supplies is small.** A reader (next child, first-child position, value end,
  close start), a painter (`ITreeRowPainter`: styled runs per row, and an optional marker) and
  gutters (`ITreeGutter`). JSON's are `JsonTreeReader`, `JsonTreePainter` and `JsonSchemaGutter`
  (`Features/Json/Tree`); XML's are `XmlTreeReader` and `XmlTreePainter`, with no gutter.
- **The tree view model, path bar, search navigator and toolbar controls are shared.**
  `TreeDocumentViewModel` (`Ui/Tree`, on `IndexedDocumentViewModel`) holds everything about showing
  a tree: the `TreeDocument` and expansion, selection, reveals (and the pending reveal a view
  consumes), find highlighting, the growth monitor, the shell hand-offs and the generic shell of
  go-to-path. A format derives from it and supplies the index it starts (an `ITreeIndex`), the
  reader, painter and gutters (`ShowTree`), the path segments for a cursor, the path string, its
  resolution and the value text of a row. `JsonViewModel` adds schema, date hints, value hints and
  the array table on top. `TreePathBar` is the foot-of-view bar over its data context (segments as
  `TreePathSegment`, the click-to-edit entry, go-to, copy value, copy path, Ctrl/Cmd+L); the format
  tells it only its icon, placeholder, empty text and tooltips. `TreeSearchNavigator` reveals a find
  match through the base view model, and `TreeToolbarControls` (over `TreeToolbarState`) is the
  expand-depth button and indent-guides toggle a format's toolbar hosts.
- **The array table reads the same way.** `JsonArrayTableSession` indexes the array's own
  range sparsely; `JsonArrayElements` finds element `i` from the nearest resume point, counting
  only elements known to have ended while the scan runs; rows, column discovery and cells read
  element children through `JsonTreeReader` and `JsonTreeText`. A container cell's pane
  (`JsonArrayCellDetail`) is a `TreeDocument` over that cell's bytes on its own `TreeSurface`.
- **The diff compares by content hash on the same budget.** `JsonDiffSession` indexes both
  files with `JsonSparseIndex.StartIndexingWithContentHashes`: the validation pass, which reads
  every token anyway, records the hash of each container of 64 KB or more (`JsonContentHashes`,
  by `JsonContentHasher`'s rules), and anything smaller is hashed from its bytes when the diff
  asks. `JsonDiffIndex` records differences, not nodes: a run of consecutive unchanged sibling
  pairs is one record, so the log grows with the number of changes rather than the width of a
  changed level. A changed level is trimmed first - its common prefix and suffix streamed as
  runs, backward through the sparse index's checkpoints for the suffix - and only the middle is
  aligned (objects by name, arrays by identity key or histogram anchors); an array middle past
  `MaxAlignableArrayElements` is compared in place with a bounded look-ahead, and past a record
  budget ends in one range record. Records hold nodes by offset (`JsonDiffNode`: row start and
  value start) and read children through `JsonDiffDocument`; the worker and the view each hold
  their own `JsonDiffDocument`, since the readers are not shared across threads. A move whose
  content changed is paired by similarity after the descent and descended then, so its children
  sit after the descent's records in the log (`FirstChild`/`ChildrenEnd`), anchored where it is;
  `MainRecordCount` marks where the descent's own records end.
- **The diff draws on the tree surface.** `JsonDiffTree` is an `ITreeRowSource` whose cursor
  (`JsonDiffCursor`) walks the record log in merged order and, inside a record's regions - a
  run's pairs, a removed or added node's children, a range's sides - hands over to a
  `TreeCursor` on that side. `JsonDiffPainter` draws each row two panes wide. A row's key (its
  `Start`) is `record << 39`, plus the region and the row's offset within it, so keys follow
  merged order and find orders its stops by them. The scrollbar is estimated over the left
  document: each record carries a left anchor, and anchors never decrease along the log.

## The XML tree

The XML view is the same tree machinery with XML's index, reader and painter
(`Features/Xml`); the design record is [xml-view-options.md](xml-view-options.md).

- **One pass indexes and checks.** `XmlSparseIndex` (`Features/Xml/Indexing`) feeds
  `SparseContainerIndexBuilder` from a resumable state machine over `XmlStructuralScanner`'s
  span-level primitives, so no construct is ever required contiguous and a source split into
  one-byte pieces gives the same index. There is no second validator: the same pass reports what
  breaks the tree - a close tag not matching its start tag, elements left open, an unterminated
  tag, comment, CDATA, instruction or DOCTYPE, a second root, text outside the root - with line
  and column, and carries on. A mismatched close tag closes up to the open element of that name,
  or is skipped when there is none, so one bad tag does not nest the rest of the file deeper.
- **An element holding only text is one row.** Only an element whose content holds an element,
  comment or processing instruction is a container (`XmlNodeKind.Element`); one of text and
  CDATA is a `TextElement` leaf, one of whitespace an `EmptyElement`. Whitespace-only text is
  never a row. The scanner holds a start tag until its next markup decides, opening the
  container only then, so a 20 MB `gml:posList` is never recorded; `XmlTreeReader` classifies by
  the same rule, since the cursor trusts the index's containers.
- **XPaths as written, numbered from snapshots.** `XmlTreePaths` spells a row's path with the
  document's own prefixes (`/core:CityModel/core:cityObjectMember[1234]/bldg:Building`) and
  resolves the subset `XmlPathSyntax` reads, matching names lexically. A step's `[k]` counts
  same-name siblings: the index snapshots each recorded container's child-name counts at its
  checkpoints and totals at its close (`XmlSiblingCounts`, up to 16 distinct names), so a path
  costs at most a checkpoint stride of reading per level, and `[1]` is left out for a name that
  is unique once that is known.
- **Rows show markup as written.** `XmlTreeText` decodes on demand under the display cap and
  folds whitespace holding a line break or tab to one space; entity references stay as written,
  so find highlights line up with the bytes. `XmlTreePainter` gives namespace prefixes and
  declarations a run style of their own (`TreeRunStyle.Namespace`), drawn muted by
  `XmlTreePalette` so local names lead. `TreeSurface` draws every tree with ligatures and
  contextual alternates off, so a font never turns `-->` into an arrow.
- **Attribute lines are rows of the view, not nodes of the tree.** The surface draws an
  `XmlRowSource`, whose `XmlRowCursor` wraps the `TreeCursor` and, with the toolbar's choice on
  (`XmlViewSettings.AttributesOnOwnLines`), adds a row per attribute under each open element and
  each leaf. A default `xmlns="..."` stays on the element's row wherever in the tag it is written,
  since an element has at most one; `xmlns:prefix` declarations get rows. The index, ordinals and expansion never see them, and no list of attributes is kept:
  `XmlAttributeScanner` reads the tag again for each step. A collapsed element stays one line. The
  last attribute's row carries the rest of the tag and a text-only element's text, so rows stay in
  document order and an offset maps to the row showing it. An attribute's path is its element's
  and `/@name`, which go-to accepts either way.
- **Hints read decoded text.** A text-only element's content and a text node are offered to the
  value-hint providers with their entities decoded (`XmlUnescape`) and escaped as JSON string
  content (`XmlHintText`), the form the providers and decoders read - so `?a=1&amp;b=2` opens as
  `?a=1&b=2`. The hint card is composed from `Features/Json/Preview` as the raw view does.

## Value hints

- **What a value reads as is the engine's; how it shows is the view's.** The providers
  (`Engine/Hints`, behind `IValueHintProvider`) classify a scalar's raw bytes - a string's
  content as written, or a number - by a `ValueShape`, never by its format's token kinds or a
  property's name, and return a `ValueHint`: its text, a symbol, chip or action, and any colour,
  address or hidden document it carries. `ValueHints.Read` runs a value past a list of them, the
  first to read it winning. Date-shaped providers read their scheme from `IDateHintSettings`,
  which `DateHintSettings` (`Ui/Hints`) implements per document. `ValueHintLook` turns a hint's
  symbol and colour into the icon and swatch every view draws, and `ChipPainter` (`Ui/Rows`)
  draws the chip itself.
- **The tree hints a row's scalar.** `JsonTreePainter` offers a leaf's value to the providers and
  adds the hint as a chip or action run after the text, with the link that clicking it follows;
  `XmlTreePainter` does the same for text (see "The XML tree"). Both take the provider list from
  `ValueHintProviders.Standard` (`Ui/Hints`), and both toolbars host the shared
  `DateHintToolbarControls`.
- **The raw view hints what its lexer finds.** `RawValueHints` (`Features/Raw/Hints`) takes a
  row's string and number spans as the starts of values and reads each value whole from the
  document's bytes - to its closing quote, the end of its number, or for a bare config value the
  end of its line less a comment - so a value wrapped over rows is classified once. Values are
  kept by where they start and forgotten on an edit. A value continuing onto the next row is
  carried there beside the lexer state, by the same lookback. A value that is its line's only one,
  with only punctuation or a comment after it, is a chip after the line's text, as the tree shows
  it; any other is marked in place by a line under it. `RawHintLayer` keeps each row's marks and
  chips with the surface's layouts, draws them, and finds the one under the pointer.
- **Text no lexer reads is taken word by word, strictly.** A file with no lexer, and the
  comments of one with a lexer, are read as words (`RawValueHints.MarkWords`). A word is
  classified only when it starts as an unambiguous kind must, and only an address, an ISO date
  (not one opening a line - a log's timestamp), a JWT, a hex colour or Base64 of a known format
  is hinted. Words are always marked in place; hovering one shows its chip in a popup under it
  (`HintChip`, `Ui/Hints`), which follows the hint when clicked.
- **One card.** A hint that hides a document opens `HintCard` (`Features/Json/Preview`), which
  decodes through `HintPreviews` off the UI thread and shows a `ValuePreview`. The raw view
  composes it as NDJSON composes the tree.

## Virtualized ItemsSources

- `VirtualizingItemsSourceBase` (`Ui/Documents/VirtualizingItemsSourceBase.cs`) is the shared
  base for the list ItemsSources: `NdJsonLineCollection`, `CsvRowCollection`,
  `JsonArrayRowCollection` and `RawRowCollection`. It supplies the
  read-only `IList` + `INotifyCollectionChanged` surface Avalonia's `VirtualizingStackPanel` needs.
- **The raw view and the trees are the exceptions, and deliberately so.** They draw their own
  rows on `RowSurface` (`Ui/Rows`), which owns fixed row height, the appearance properties,
  horizontal pan, the wheel and one scroll interface. The JSON tree is `TreeSurface` (`Ui/Tree`)
  over an `ITreeRowSource` - a `TreeDocument`, or the diff's `JsonDiffTree`: it holds a cursor on
  its top row and walks from it, so there is no row collection and no row count at all - see
  "The JSON tree" above. `RawTextSurface`
  (`Features/Raw/RawTextSurface.cs`) draws every visible row itself rather than templating a
  control per row, because a caret needs the text layout and a ListBox does not give it up: its
  selection is whole rows, and moving a caret between rows would mean coordinating dozens of
  recycled containers around one piece of state. `RawRowCollection` survives as the row cache it
  reads by index and whose growth notifications it follows, but nothing binds it as an
  `ItemsSource`.
- **The raw view's colours are line-local lexers over the drawn text.** An `IRawLexer`
  (`Features/Raw/Highlighting`: JSON, and one config lexer for YAML and the `key = value`
  formats, whose colon separates only before a blank) turns one row's text into styled
  spans and returns a small state for the next row of the same line; the state resets at every
  line start, so nothing is coloured across lines. `RawTextSurface` lexes the rows it lays out,
  from `RawVisibleRow.Text` rather than from bytes, and keeps each row's exit state beside its
  text layout, clearing both together. A row that begins mid-line (a forced wrap) takes its entry
  state from the row above, or by lexing its line forward from the line start at most 16 rows
  back; a line start further back leaves that row and the rest of its line plain, never guessed.
  The scan index is not involved: no state is stored on anchors. Edit mode needs nothing extra,
  because an edited row's text already comes through the piece table and every edit drops the
  surface's layout cache, so the viewport is re-lexed on each keystroke. `RawLexerChoice` picks
  the lexer from the file's name, or by sniffing the first line starts for a document with no
  path; the toolbar picker overrides it per document.
- **One scroll interface, two position models, no `ScrollViewer`.** A surface's position is a
  fraction of its document (`ScrollFraction`, `ViewportFraction`, `ShowsEnd`), moved by
  `ScrollByPixels`, `ScrollToFraction` and `ScrollToEnd`, and announced by
  `ScrollPositionChanged`. `RowScrollBars` (`Ui/Rows`) wires any surface to a view's vertical and
  pan scrollbars the same way - the JSON tree, the raw view and the array table's cell pane - and
  the bars only drive and follow: a held thumb is not told where the view went, which is what
  made one stutter when a `ScrollViewer` shared an offset with the surface. The raw view uses the
  **exact** model (it knows its row count, so the fraction is its pixel offset over rows x height
  and a dragged thumb is row-accurate); the trees use the **estimated** one (the top row's byte
  position, since they have no row count).
- **The surface decides its visible range during layout, never during rendering.** Beyond being
  the more honest place for it, headless has no renderer - so choosing the range inside `Render`
  would make virtualization, the one guarantee most worth testing, untestable. `RawViewVirtualizationTests`
  asserts on the surface's realized row range, which says *which* rows are held rather than merely
  how many.
- **Scroll extents are computed live, never cached.** A cached extent is stale by however long it
  has been since the last refresh, and the surface clamps every move against it. During
  a full-speed scan one 120ms growth tick is over a million rows, so a reveal deep in a large file
  clamps short and stays there.
- Subclasses implement only `GetCount()`, `GetItem(int)` and, if they hold anything, `DisposeCore()`. The base owns the
  `disposed` flag: `Count` returns 0 and the indexer returns null once disposed, and it
  short-circuits *before* calling the subclass — so a subclass cannot forget the guard.
- Why the guard exists: on a content swap Avalonia walks the outgoing ItemsSource once. On a
  multi-GB file a live walk both stalls for seconds (materializing every row) and, if the
  mapping is already gone, reads freed memory. Reporting empty makes that walk a no-op.

## Disposal ownership chain (the load-bearing part)

- **The shell (`DocumentTabViewModel`) owns document disposal.** It disposes:
  - stale open losers (a newer open bumped `openRequest`, a `RequestTicket` — see "Staleness
    primitive" below — mid-load) and failed loads — before they ever become `CurrentDocument`;
  - the outgoing `CurrentDocument`, **before** the swap, in `SetCurrentDocument`.
- Disposing before the swap is critical: once disposed, the document's collections report
  empty, so Avalonia's trailing walk of the outgoing ItemsSource is a no-op — instant, and
  touching no unmapped memory — regardless of Avalonia's detach/enumerate ordering.
- The hosting view's `DetachedFromVisualTree` also disposes its `DataContext`, as an
  idempotent safety net for teardown the shell doesn't drive (e.g. window close). "The shell
  always stops find first" is therefore an unsafe assumption, and nothing depends on it: search
  reads its own sources (below), and the one part that does touch document state (the reveal)
  links `TearingDown`.
- `Dispose` is idempotent on every document VM and on `IndexedSourceSession` / `RawIndexSession`
  / `JsonDiffSession` / `JsonArrayTableSession` / the collections, so the two owners touching the same instance is
  harmless.
- Nested per-line `JsonViewModel` (inside NDJSON) is owned by `NdJsonViewModel`: disposed on
  each new line selection (`LoadSelectedLine` disposes the previous) and in its `DisposeCore`.
- `IndexedDocumentViewModel` (`Ui/Documents/IndexedDocumentViewModel.cs`) is the base class
  behind `JsonViewModel`/`CsvViewModel`/`NdJsonViewModel`/`RawViewModel`/`JsonDiffViewModel`/
  `JsonArrayTableViewModel`.
  Its `Dispose()` is the one place the ordering above is encoded for a document:
  `session.RequestStop()` → `rows.Dispose()` → subclass `DisposeCore()` → `session.Dispose()`.
  It also owns `FilePath`/`StatusDetail`/`IndexFailure` and the indexing-completion monitor
  (`MonitorIndexing()`, started from `LoadAsync` before it returns, so it is registered ahead of
  the shell's own continuation that finishes the load's progress entry);
  subclasses react to completion/failure via `OnIndexingCompleted()`/`OnIndexingFailed(failure)`,
  not by hand-rolling their own monitor loop. There are no escape hatches: `IndexingTask` and
  `MonitorIndexing` are non-virtual, so even `JsonDiffViewModel` expresses its difference
  through the hooks — pointing both at one method, because a side failure completes the diff
  **normally** over an empty index and so has to be attributed on the success path too.
- **The session and the row collection are abstract members** (`Session`, `MappedRows`), not
  registered by the subclass calling an `Attach…` during load. They are the two things the base
  exists to sequence, and an imperative registration can be silently forgotten — a load path
  that built its rows but never announced them would leave a growth monitor reading a mapping
  the session had already released, with nothing failing to point at it. Abstract members make
  that a compiler error. They're properties rather than constructor arguments because both are
  created partway through `LoadAsync`, after an await; reading them live also means
  `RawViewModel`'s wrap-width restart just replaces its field.
- `OnIndexingCompleted()` takes no argument on purpose: every subclass reports from state it
  already has, so handing it the `IBackgroundIndex` would only widen what a hook can reach into.
- **A row collection samples "is the scan still running?" BEFORE its first walk, never after.**
  Everything with an `IndexGrowthMonitor` (`JsonArrayRowCollection`, `JsonDiffViewModel`)
  attaches one only when the scan was
  unfinished — and a scan that finishes *during* that first walk would, on a check made
  afterwards, read as "already complete, nothing to monitor", leaving the rows frozen on
  what they showed mid-scan with nothing left to rebuild them (for the diff: the preview of
  the left document, permanently). Monitoring an already-finished task costs one immediate
  final refresh, which is exactly what that window loses. `IndexGrowthMonitor.FinalRefreshTask`
  completes once that refresh has run: dispatcher-free tests await it, because with no
  `SynchronizationContext` installed the refresh resumes on a pool thread and would otherwise
  rebuild the collection while the test reads it.

## Search interaction

- The vocabulary splits in two: **search** is bytes (`ScanTarget`, `ISearchMatcher`,
  `SearchSession` — no display knowledge), **find** is what the user steps through
  (`FindCursor`, `FindStatusText`, `FindController`). `ISearchNavigator` is the seam: targets
  down, order keys and reveals up.
- `FindController` owns one `SearchSession` per searched target. A navigator hands over
  `ScanTarget`s (an `IByteOrigin`, plus offset/length for a sub-document), never sources —
  `ISearchNavigator.ScanTarget`/`ScanTargets`. A scan target is what is searched *in*; the term
  being searched *for* reaches the engine as an `ISearchMatcher`, never through the navigator.
- `FindCursor` owns the ordered stop list and the position in it: incremental folding, sorting
  by the navigator's opaque `OrderKey`, dropping matches the viewer cannot show, collapsing
  equal keys to one stop per row, and re-finding the selection by KEY after each fold (a match
  found late can sort ahead of it, so an index would not survive). It knows nothing about files,
  scans or view models — matches arrive through `IMatchSource` — so its subtleties are tested
  directly against plain lists. `FindStatusText` composes the status line as a pure function.
  What remains in `FindController` is orchestration: scan lifetime, waiting for more results,
  the reveal, and the press queue.
- **Each scan opens its own source, one 4MB chunk at a time (`ScanTarget.Origin.OpenRange`), and
  releases it before taking the next.** That is why a target carries an origin rather than a
  source: a scan that is cancelled and never joined must own everything it reads. So a search's lifetime is fully independent of the document's: a document can be torn
  down while a scan over the same path runs, and stopping a scan is never a precondition for
  releasing anything. `FindController.StopSearch()`/`Detach()` are synchronous — they ask the
  scans to stop and return; nothing joins them.
- **Why per-chunk and not one whole-file source** (do not "simplify" this back): a second
  whole-file mapping would double-count every touched page in RSS — a full search of a 4.5GB
  file would report ~9GB — and its eventual multi-GB unmap would contend for the process-wide
  address-space lock with the document's own unmap on the UI thread at close. One chunk caps
  both.
- `ISearchNavigator.DocumentTearingDown` deliberately has **no default implementation**, unlike
  every other optional member on that interface. The others default to correct single-file
  behaviour; the only possible default here is a token that never fires, which is not a weaker
  right answer but precisely the bug the member prevents. A navigator with no session writes
  `=> default` explicitly — greppable; an omission would not be. Do not add a default.
- **The reveal is the one document-scoped part of find.** It runs on the UI thread, awaits index
  coverage, and touches the document's index and rows, so `FindController` links
  `ISearchNavigator.DocumentTearingDown` (the document session's `TearingDown`) and swallows the
  cancellation. `MMapFile.GetContiguousSpan`'s `ObjectDisposedException` remains the backstop.
- The shell stops find before a content swap — it clears the highlight term and find-bar
  status. That is UI state, not safety.
- A range `ScanTarget` reports offsets relative to the range start, so a sub-document (one
  NDJSON line, whose index is zero-based at the line start) is searched in the coordinate system
  its own index speaks. Nothing creates a navigator over a nested view model today; the range
  exists so that it would be correct if something did.

## Staleness primitive

- `RequestTicket` (`Ui/ViewModels/RequestTicket.cs`) formalizes the codebase's "monotonic
  counter + comparison" idiom used to detect a newer request superseding an in-flight one:
  `Begin()` issues a ticket, `IsCurrent(ticket)` reads it back, `Current` reads the active
  ticket without issuing one. Backs `DocumentTabViewModel.openRequest`,
  `NdJsonViewModel.selectionRequest`, and `FindController.findRequest`. Sealed class, not a
  struct — `Begin()` mutates, so a struct copy would silently start its own counter.

## Threading convention (see CLAUDE.md)

- UI-originated async resumes on the UI thread (Avalonia's SynchronizationContext); no explicit
  dispatch after an await, and `ConfigureAwait(false)` is banned in app code.
- Only code physically on a background thread marshals back, via `Dispatcher.UIThread.Post`
  (fire-and-forget), never `InvokeAsync`.

## Saving

The raw view's save (`RawViewModel.SaveAsync`) copies the document into a stage on the
background, then on the UI thread unmaps, swaps through an `IFileReplacer` and reopens - see
CLAUDE.md for why every reader of the file is let go of first. `WindowsFileReplacer`,
`UnixFileReplacer` and `MacFileReplacer` implement the swap over the shared `SiblingFileReplacer`,
which stages beside the file, and every implementation must:

- **Stage on the destination's volume**, beside it or in a directory the OS guarantees is on it -
  never `Path.GetTempPath()`, or the swap is not atomic.
- **Be durable before the swap.** `Seal()` flushes to stable storage - on macOS `F_FULLFSYNC`, not
  plain `fsync` - on the background copy, so `Commit()` is only the swap.
- **Leave the destination untouched unless the commit succeeded.** `RawViewModel` depends on it:
  a failed commit remaps the original and the edits carry on over it.
- **Replace a symlink's target, not the link.** Hard links are broken by any rename-based save;
  accepted.
- **Fail before writing** when the volume lacks room for the whole new file.
- **Never delete a stage that may be the only copy.** `KeepStagedContent()` is called when a
  failed commit also left the original unreadable.

A save that converts line endings (`ILineEndingConverter`, `Engine/Transforms`) streams the
conversion into the stage instead of copying, through one pooled buffer - never a rewrite in
memory, so a multi-GB document costs no more than any save. The stage is made for an exact length,
so the converted length is measured first by a counting pass over the document, on the background
and joined by disposal like the copy. The caret's offset is mapped through the conversion for the
reopen; a failed or stopped save keeps the conversion pending with the edits.

While a document is edited, `LiveSyntaxCheck` checks it after each pause in typing. The languages are
`ISyntaxChecker`s (`Engine/Checking`), implemented in the Json and Xml features over the checks their
trees already run and handed in by `DocumentViewCatalog`. A check reads `RawPieceTable.Freeze()`, a copy
of the piece list that later edits do not change. It still reads the file's mapping, so a save and
disposal both stop and join it before the file is let go of.

The Transform menu's formatters are `IDocumentFormatter`s (`Engine/Transforms/Formatting`), which the
raw view lists and runs without knowing their languages. `JsonFormatter` and `XmlFormatter` live with
the features whose syntax they read, and `DocumentViewCatalog` hands them in. Each names the pieces of
a document and what goes between them; `IndentedLayoutWriter` does the writing, replaces only
whitespace, and copies anything a formatter skipped, so broken input and a formatter's own mistakes
cost layout and never content. The output is held in memory, as every transform's is.
