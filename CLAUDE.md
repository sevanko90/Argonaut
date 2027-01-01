# CLAUDE.md

## Concept: Be mindful of memory footprint and performance
This application is designed to handle multi-gb files fast and with a low memory footprint. 
Feature design should take this into account and consider algorithms and types that minimise .NET
allocations and GC pressure. Operations that require heavy processing or full file scans should be
done on the background to keep the UI responsive. 

## Project structure: four layers, dependencies point down

Folders are namespaces, and each is named for what it holds. The top level is four layers, and a
layer may only reference the ones below it:

- **`Shell`** - the window that hosts documents: `MainWindow`, its document tabs (`Shell/Tabs`), `DocumentViewCatalog`, dialogs,
  updates.
- **`Features`** - the user-facing views (Csv, Json, NdJson, Raw), each owning its view models,
  its own format's indexes, and the `ISearchNavigator` that lets find step through it.
- **`Ui`** - shared Avalonia plumbing every view builds on: the document contracts and base view
  model (`Ui/Documents`), the find bar, the table grid, progress, toasts.
- **`Engine`** - format-agnostic logic with no Avalonia reference: byte sources, background
  indexing, search, saving, settings, text.

`App`, `Program` and `AppInfo` sit in the root namespace. `Diagnostics` is Debug-only and may
reach anything. `ArchitectureTests` enforces the direction, so a violation fails the build's tests
rather than waiting for review.

- **An interface lives with the code that consumes it, in the lowest layer that uses it** - never
  in a `Contracts`/`Interfaces` folder. `ISearchNavigator` is in `Ui/Find` because find consumes
  it, and every feature implements it from above. In a single assembly a namespace buys no
  dependency isolation; what matters is that the interface is below everything that implements it.
- **No loose files at the root of `Engine` or `Ui`.** Every file goes in a subfolder named for its
  concern. A shared root that accepts anything is how `Infrastructure` became a 49-file dumping
  ground; `ArchitectureTests` rejects a type in `Argonaut.Engine` or `Argonaut.Ui` itself.
- **Something two features share moves down, not sideways.** When a feature needs another's code,
  that code is either generic (the line index went to `Engine/Indexing/Lines`) or shared UI (the
  grid went to `Ui/TableGrid`). A feature referencing another is legitimate only as composition -
  NdJson hosting a `JsonViewModel` for the selected line.
- **A doc-comment `cref` must not pull in a `using` from a higher layer.** Refer to an upper
  layer's type with `<c>Name</c>` instead.
- **Tests mirror the source** (`Argonaut.Tests/Features/Raw/Rows` tests `Argonaut/Features/Raw/Rows`);
  shared test helpers go in `Support`, BenchmarkDotNet suites in `Benchmarks`.

## Memory-mapped files: always use explicit, OS-reported data length

When working with `MemoryMappedFile`/`MemoryMappedViewAccessor` (see `Argonaut/Engine/Bytes/MMapFile.cs`), never treat
`MemoryMappedViewAccessor.Capacity` as the file's data length. `Capacity` is rounded up to the platform's memory
allocation granularity (this rounding differs between Windows and macOS), so it can be larger than the actual file
size and expose trailing zero-padding bytes as if they were real content.

Always source the true length from the file itself (e.g. `new FileInfo(path).Length`) and use that explicit value
everywhere data bounds matter (indexing loops, readers, length reported to callers — `MMapFile.AvailableLength`).
Only use the accessor/view capacity for the mechanics of the mapping itself, never as a stand-in for "how much real
data is here."

This has caused a real bug before: the JSON indexer read past the real end of file on Windows (using
`MMapFile.Length` which returned `_accessor.Capacity`), fed trailing `0x00` padding into `Utf8JsonReader`, and
threw `JsonReaderException: '0x00' is invalid after a single JSON value`. It did not repro on macOS because the
padding rounding happened to align differently there. Fixed by storing `Length` from `FileInfo(path).Length` in
`MMapFile`'s constructor instead of deriving it from the accessor.

## Reading bytes: `IByteSource`, and why a whole range needs asking for

Every consumer of a document's bytes is typed to `IByteSource`, never to `MMapFile`. The concrete
mapping is named only by the sites that construct one; readers, indexes and row collections take
the interface, which is what lets a clipboard array or a downloaded payload be substituted without
touching them.

Two of its members do not promise what a caller naively expects, and both traps are silent.

`GetContiguousSpan(offset, maxLength)` returns **up to** what was asked for, truncated at an
internal boundary, because a span is a pointer and a length - it can only describe one contiguous
run of memory, and a piece table's logical range may live in two buffers.

`AvailableLength` is how much is readable **right now**, not a total: a streamed source is still
receiving, and `LengthSettled` is what says the value is final. It is named `AvailableLength`
rather than `Length` precisely because four scan loops had snapshotted it once at entry, which
over a growing source stops at whatever had arrived and then publishes a *complete* index over a
partial document. So:

- **Scan loops advance by the length returned, not the length requested**, and treat an empty
  return as the termination signal (`FileOffsetIndex.ProduceAnchors`, `FileTypeDetector`'s three
  finders, `SearchSession.Scan`). A loop that assumes it got its whole chunk silently skips
  bytes over a split source.
- **Never snapshot `AvailableLength`.** Re-read it each turn, and when the scan reaches it, ask
  `LengthSettled` whether that was the end or only the end so far - if not, block in
  `WaitForLength` and carry on. `WaitForLength` is blocking by design: its callers are the
  background scan bodies, which already run off the UI thread, so waiting there keeps those parse
  loops synchronous. Never call it from the UI thread. Anything a scan finalises at the end of the
  data - `FileOffsetIndex`'s trailing newline-less line, `RawSegmentIndex`'s last row, the JSON
  reader's `isFinalBlock` - is conditional on `LengthSettled`, or it freezes a partial answer into
  an append-only index.
- **Read `LengthSettled` before `AvailableLength`**, every turn, and use those two values for the
  turn. The other way round, a source that receives its last bytes and settles between the reads
  hands the scan an old length with a settled flag, and the scan ends - or parses a final block -
  at the old length. Six loops had it backwards; it surfaced only as a Windows CI failure.
  `GrowingByteSource.SettleBehindTheNextLengthRead` makes the race deterministic in a test. And
  where a step reads the source itself (a row advance), a length that moved since the step began
  means doing the step again, not accepting where it stopped. `GrowingByteSource` in the tests is the only source that exercises this;
  every other one is settled from birth, so a regression here is invisible without it.
- **A whole range comes from `ByteSourceReading.RequireContiguous`**, which returns exactly the
  range or throws - the contract the old `MMapFile.GetSpan` had, and over any single-buffer source
  the identical zero-copy span. `ByteAt` is the single-byte peek (one byte can never straddle),
  and `GetUtf8String` is the one decode-on-demand idiom.
- **There is deliberately no pooled-gather helper.** Only `RawPieceTable` can split a range, and
  the raw viewer gathers inline at the four places it needs to (`RawRowReader.ReadRow` is the
  pattern: try contiguous, else `ArrayPool` + `CopyTo`) because only it knows each range's display
  cap. Everything else reads whole ranges of unbounded size - a whole NDJSON line, the JSON parse
  window - where renting would cost more memory than the read saves. If editing ever reaches those
  views, `RequireContiguous`'s call sites are the worklist.
- **`Release()` is for the one owner of a source**, the document session, and only after its
  cancel → join → release ordering (see `IndexedSourceSession`). It is a no-op for a source holding
  no OS resource, which is why `IByteSource` does not extend `IDisposable`. Sub-range readers and
  search own their own sources and release those; nobody releases a source handed to them.

Where the parser already holds the bytes, take them from it rather than re-reading the source by
absolute offset - `JsonContentHashRecorder` hashes `reader.ValueSpan` from the validation
pass's reader rather than reading each token again.

## Origins own where bytes came from; sources own reading them

Two types, deliberately not one, because they have different lifetimes:

- **`IByteOrigin`** lives as long as the open **input** - across view swaps included. The shell
  owns one per input (two when diffing) plus the materialised backing (the file, a temp-file
  spill, a pinned array), and releases it only when the input changes (`AdoptOrigins`). That is
  what stops switching from JSON to Raw re-downloading a URL or re-materialising a paste.
- **`IByteSource`** lives as long as one **session**, which releases it. Unchanged, and what keeps
  teardown safe: a session joins its scans before releasing what it owns.

So a caller that needs bytes asks the origin for **its own** source and releases it; nobody
releases a source handed to them. Do not collapse these into one type, and do not hand sessions a
shared source - that turns the release ordering into a reference count, and a reference count got
wrong here is a native use-after-free rather than an exception.

`SearchSession` is the call site that proves it: its scan runs on a background thread that
`FindController` cancels and forgets, never joins, so it must own every chunk it reads - which
means it needs a factory, not a source. `OpenRange` is also why it keeps one source per chunk
rather than opening the whole document (RSS double-counting, and a multi-GB unmap contending with
the document's own on the UI thread at close).

Other rules that fall out of the split:

- **A sub-range is always settled.** `OpenRange` is only legal for bytes that have already
  arrived, so growth (`AvailableLength`/`LengthSettled`) lives on the origin and on the whole
  document source. A mapping is a fixed snapshot of a byte range and can never grow, so an
  in-flight streamed source is never an `MMapFile`.
- **`Locator` says where a document can be fetched again, and a file is one kind of it.**
  `IByteOrigin.Locator` is a `SourceLocator` - a `FileLocator` for a file on disk, an
  `HttpLocator` for a request's response - or null for a document with nowhere to go back to (a
  paste, an excerpt, a diff side). A response is read from a file in the response folder, but its
  locator is the request: that file is never the user's to save over or reveal. There is no separate
  path: a path is the file locator's. The place-keyed features (saved sources, the remembered
  schema binding) skip a document with no locator; never key anything by `DisplayName` (two
  pastes would collide). Anything that touches the file system
  asks for the file kind - `origin.Locator is FileLocator file` - and degrades without it.
- **`FilePath` on a view model is display text** (`origin.LocationText()`: the locator's text, or
  the display name). Anything that touches the file system reads the `FileLocator` instead.

## Raw row boundaries are cap-anchored

A forced break in the raw view is measured from the **line's arithmetic cap**, not from the
previous row's end: a line's caps sit at `lineStart + k·W`, the break at a cap backs off 0..3 bytes
so a UTF-8 character is not split, and the next cap is `W` further on whatever that backoff was
(`RawRowBoundary`). Each boundary depends only on the four bytes at its own cap, which is what
makes a line's rows arithmetic from its start (`RawLineRows`) and lets `RawEditedRowIndex` hold
one record per edited line instead of walking the line on every keystroke.

- **New code that walks rows uses `RawRowCursor`**, which carries the cap from row to row. Never
  derive a boundary from the previous row's end, and never start a walk mid-line without the
  cap - `RawSegmentIndex.AnchorAt` returns a cursor with the anchor's stored backoff for exactly
  this reason.
- **Rows are W-3..W+3 bytes** (W+4 with a peek-extended newline), not at most `W`. Anything that
  sizes a buffer or asserts a row length from the wrap width allows for the backoff.
- `RawLineRowsTests` checks the geometry against a cursor walk; if the rule ever changes, that test
  and `RawSegmentIndexTests.NaiveScan` change with it.

## Saving swaps the file out from under every reader of it

A save (`RawViewModel.SaveAsync`) copies the document into a stage beside the file on the
background, then - on the UI thread, in one synchronous step - unmaps the file, commits the swap
through `IFileReplacer`, and reopens. Windows cannot replace a file while any mapping of it is
open, so every reader of the document's file must be let go of first:

- **The raw document reads through `RemappableByteSource`**, so one `Unmap()` releases the mapping
  under the index, the piece table and the rows together, and one `Remap()` puts it back if the
  commit fails. Anything new that holds the raw document's bytes must hold them through it, not a
  separate `origin.Open()`.
- **Anything else reading the file must be stopped and joined by the save.** Today that is
  search (`FindController.StopSearchAndWaitAsync`), the shell's line-ending count
  (`DocumentTabViewModel.StopLineEndingDetectionAndWaitAsync`, which counts again after the save),
  the live syntax check (`LiveSyntaxCheck.StopAndWaitAsync`, asked for again if the save fails),
  and an edited document's pending re-wrap scan (`RawViewModel.SaveAsync` withdraws it, and the
  reopen scans at its width). A new background
  reader of an origin's file (a sidecar indexer, a checksum) must be added to that join, or saves
  fail on Windows only.
- **A file another tab reads is not saved over at all**: the save is refused (`OpenTabs.OtherReading`),
  and a tab does not start reading a file another is saving (`DocumentTabViewModel.TryStartOpening`).
  Anything new in a tab that reads a file which is not its open input must show up in `IsReading`.
- **A failed commit leaves the destination untouched** - every `IFileReplacer` must guarantee it,
  because the recovery is to remap and carry on with the edits. If the original cannot be reopened
  either, the stage is kept (`KeepStagedContent`) and never deleted: it may be the only copy.

## Several documents are open at once

Every open tab is a whole document: its view model, its index, its mapping and its view, which stays in
the window hidden.

- **What tabs share outlives every one of them.** A tab, document or view that subscribes to a shared
  object (`SavedSourceLibrary`, `LineNumberingPreference`, a settings block) unsubscribes when disposed,
  or closing the tab leaks the document.
- **A static or a shared service must not assume one document.** Ask the tab (`ActiveTab`), or
  `OpenTabs` for what the others are doing.
- **After changing what a tab holds or how it closes, run the `--tabs` measurement**
  (`docs/tabs-benchmarks.md`): what is kept after closing must not grow from round to round.

## UI-threading convention: rely on the dispatcher's SynchronizationContext

Avalonia installs a `SynchronizationContext` on the UI thread, so an `await` in a method that *started* on the
UI thread resumes on the UI thread. The app leans on that guarantee as its one convention:

- **UI-originated async flows never dispatch explicitly.** No `Dispatcher.UIThread.InvokeAsync` wrappers around
  control access after an await — the await already resumed on the UI thread. Corollary: `ConfigureAwait(false)`
  is banned in app code, since it silently breaks this guarantee.
- **The one exception is code physically executing on a background thread** (e.g. `IProgressReporter.Report`
  called from inside an indexing scan, or a `Task.Run` body). That code marshals with `Dispatcher.UIThread.Post`
  — fire-and-forget, never `InvokeAsync`, because no worker should ever block on (or await) the UI thread.

If a method can be entered from either kind of thread, split it or document which side it belongs to rather
than sprinkling `CheckAccess`.

## Selection-bound setters must defer their side effects (`UiDeferral.AfterCurrentInput`)

A two-way binding on `SelectedIndex`/`SelectedItem` pushes into the view model *inside* Avalonia's selection
commit for the click that made the choice: `SelectingItemsControl.UpdateSelection` holds an open batch update
while the setter runs, and only afterwards enumerates `SelectedItems` against the control's `ItemsSourceView`.
So a setter that closes the popup hosting the list, or replaces the collection bound to its `ItemsSource`,
destroys the list the still-open commit is about to index into — and the commit throws
`ArgumentOutOfRangeException` out of `SelectedItems.GetEnumerator` on the dispatcher's input path, which is
unhandled and kills the process.

This is not the threading rule above (nothing is off-thread); it is re-entrancy. Such setters decide what was
chosen synchronously, then hand the *acting on it* to `UiDeferral.AfterCurrentInput` so it runs a dispatcher
turn later. Real bug: picking "Open schema folder…" in the schema flyout closed the flyout inline and crashed
the app on the next commit (`JsonToolbarViewModel.SelectedSchemaIndex`,
`SchemaRootPickerViewModel.SelectedPick`). Tests run that turn with
`Dispatcher.UIThread.RunJobs()`.

## Render only draws: work a surface does while painting acts outside the pass (`RowSurface.OutsideRenderPass`)

The self-drawn surfaces (`RawTextSurface`, `TableSurface`, `TreeSurface`) lay out lazily, so a
row reached for the first time while painting is read, laid out and measured *inside* the render
pass. Avalonia throws `InvalidOperationException: Visual was invalidated during the render pass`
at any visual change made there, unhandled, killing the app. It only happens when rows arrive
between the layout pass and the frame - scrolling, slow reads off a network drive - so it slips
past ordinary use and tests.

- **Anything lazy work sets off that changes what is drawn goes through `OutsideRenderPass`**:
  a notification another control reacts to, a handler that drops caches and redraws. It acts at
  once outside a render, and a dispatcher turn later from inside one. Decide synchronously, act
  outside the pass.
- **`RowSurface` hides `InvalidateVisual` with a guarded version** (`new`, because Avalonia's is
  not virtual), so a surface's redraws of itself are safe without each call site remembering.
  It cannot cover a *different* control changed mid-render - that is what the helper is for.
- **`Render` is sealed on `RowSurface`**; a surface draws in `RenderRows`. That is what lets the
  base know it is mid-render.

Real bugs, twice: measuring rows raised `WidestRowWidthChanged` and the host resized the pan
scrollbar; and the first epoch number laid out chose the raw view's date scheme, whose
`HintsChanged` handler invalidated the surface - a field crash scrolling up through
`wide-object-sample.json`. Test it the way `RowSurfaceTests` and
`RawViewHintsTests.AnEpochFirstMetWhileRendering_…` do: scroll, then `CaptureRenderedFrame()`
without a layout pass in between, so the lazy work runs inside the frame. Never assert on how
many frames rendered - the headless compositor coalesces them depending on what else ran.

## JSON-read types: settable properties, never `init`, when a file may leave fields out

Whether an `init`-only property keeps its initialiser when the file leaves it out depends on the
`System.Text.Json` version, not on the code. The .NET 10 source generator treated `init`-only
properties like constructor parameters: it assigned **every** one, so a property missing from the
file got `null`/`false`/`0`, not the initialiser written on the property. The .NET 11 generator
keeps the initialiser. A rule that holds only on some runtimes is a trap for code that is copied,
multi-targeted or moved back, so settable properties are the rule here regardless. Positional
record parameters are constructor parameters on every version, and are filled the constructor way.

Real bug, on .NET 10: `Recipe`'s properties were `init`, and the Comma-separated list preset leaves out `open`
and `close`. They loaded as `null`, so applying the preset threw inside `Encoding.GetBytes`, the
recipe dialog (which loads the first recipe) failed before its window appeared, and every file
without `trimLines`/`skipBlankLines` had both quietly turned off. The presets that set every field
worked, which hid it.

- **A type read from a file someone may hand-edit, or that a later build may add fields to, uses
  `{ get; set; }`.** Every reader then constructs it with its initialisers and sets only what the
  file has. A record keeps `with` and value equality either way.
- **Test it with a sparse file**, not only a full one: `RecipeFolderStoreTests.ARecipeFileThatLeavesSettingsOut_GetsTheirDefaults`
  is the pattern - load `{ "separator": ", " }` and assert it equals `new Recipe { Separator = ", " }`.
- The settings blocks (`ISettingsBlock`) are all settable classes already; keep new ones that way.

## Tests run on the UI thread, every one of them

`[assembly: AvaloniaTestFramework]` (`Argonaut.Tests/AssemblyInfo.cs`) runs every test, plain `[Fact]` and
`[Theory]` included, on Avalonia's headless UI thread, so what a test awaits resumes there exactly as it does
in the app. `[AvaloniaFact]` means the same and is not needed. `UiThreadTests` fails if that is ever lost.

Why: view models are safe because loading, reading and closing share one thread. Tests without that thread
resumed on pool threads, where a close could release a mapping under a read and end the whole run (exit 134).

- **Load, use and close a document on the test's own thread.** Never `Task.Run(vm.Dispose)`: the app does not
  close from a pool thread, and doing so brings that race back.
- **Wait for a condition with `HeadlessUi.WaitUntilAsync`** (`using static Argonaut.Tests.Support.HeadlessUi;`),
  never a fixed delay or a file-local loop. It fails naming the condition. `PumpAsync` is for letting a view
  lay out. To hold work in progress, use a gate (`GrowingByteSource`), not an input large enough to be slow.
- **Never block the test's thread on work that has to come back to it** (`.Result`, `.Wait()`): it deadlocks,
  as it would in the app. Blocking on an index's own scan task is safe, as it runs wholly on the pool; a wrapper such as
  `Assert.ThrowsAnyAsync(...)` around it is not.
- `HeadlessUnitTestSession.Dispatch` is banned (`Argonaut.Tests/BannedSymbols.txt`, a build error): an async
  body handed to it without a result completes at its first `await`, so later assertions could not fail.
- **A new test for a race or a teardown ordering must be seen to fail without its fix** before it is
  trusted. A test that passes vacuously looks exactly like one that passes.

## Naming: say what it means, not what it is

Names carry intent. A member named for its *type* or its *mechanism* forces every reader to go
find out what it is for; a member named for what it represents answers that at the call site.

- **Banned as a whole name**: `Token`, `Cancel`, `Handle`, `Data`, `Info`, `Item`, `Value`,
  `Manager`, `Helper`, `Process`, `Update`. Each names a category, not a role.
- **Cancellation tokens are named for the event that fires them**, in the present participle,
  the way `IHostApplicationLifetime` does it (`ApplicationStopping`, not `StoppingToken`). So
  `IDocumentSession.TearingDown`, not `IDocumentSession.Token` — `CreateLinkedTokenSource(
  session.TearingDown)` then reads as a sentence, and a reader who has never seen the type knows
  when it fires.
- **Methods say what stops, not that something is cancelled.** `SearchSession.RequestStop()`,
  not `Cancel()` — and it matches `IDocumentSession.RequestStop`, so the same verb means the same
  thing (cooperative, returns immediately, joins nothing) everywhere in the codebase.
- **Two things of the same type in one class must be distinguished by name.**
  `RawIndexSession`'s `mappingCts`/`indexCts`, never `mappingCts`/`cts`: the bare one always
  reads as "the" one, and the whole point is that there are two with different lifetimes.
- **Type-suffixed private fields are fine** where the type genuinely is the meaning and only one
  exists (`revealCts`, `diffCts`). The rule bites hardest on public and internal members, and on
  anything crossing a type boundary — that is where a reader has no surrounding context to
  recover the intent from.

Applies to new code and to any name being touched anyway. Not a licence for sweeping renames of
settled internals.
