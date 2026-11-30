# Kaitai Struct formats in the hex view

Goal: read any binary format a Kaitai Struct `.ksy` file describes - ZIP, ISO, MKV, a game's save
files - and show it in the hex view's struct panel, lazily, over files of many gigabytes. This is
the "structure templates" item on the roadmap: what a C or C# struct definition cannot say (an
array sized by an earlier field, a string ending at a NUL, a chunk list running to the end of the
file, an offset followed elsewhere).

The reading is done by **Ksyrt**, a Kaitai Struct runtime in a repository and NuGet package of its
own, with no reference to Argonaut or Avalonia. It interprets a `.ksy` at run time rather than
generating code, reads only what is asked for, and reads through `IBinaryInput` - whose members
are exactly `IByteSource`'s reading members, with the same contracts. Its design, testing and
steps are in its own `docs/plan.md`. This plan is the Argonaut side: driving the hex view's struct
panel with `.ksy` files, replacing the C and C# struct templates it decodes today, then the UX
that general formats need, in iterations. C and C# come back later, translated to Kaitai.

Status: planned. Ksyrt 0.1.0 is released and referenced; the app ships two formats
(`Formats/mp3.ksy`, `Formats/iso9660.ksy`) with tests that read them through Ksyrt. The panel waits
on Ksyrt 0.2.0 (its step 10, bounded caching).

What Argonaut relies on from Ksyrt, so this plan can be read alone:

- **A lazy tree.** Nodes with a name, kind, type text, range (bit-precise for bit fields), value
  decoded on demand, enum name, `doc` and `-` keys; children resolved only when asked for;
  arrays indexable; a stable identity per node (its path), equal across re-reads.
- **Bounded caching** (0.2.0). Elements of an array are kept up to `ReadOptions`'
  `ElementsKeptPerArray` and read again from a checkpoint when dropped. Ksyrt knows nothing of
  what the host shows: the host caches its own rows.
- **Budgets.** Every query takes a budget and comes back ready, failed, incomplete (the input has
  not arrived) or pending; `Settle(node, stopping)` does pending work on a background thread and
  publishes it lock-free.
- **It never blocks and never throws out of the tree.** Waiting for a growing source, and
  scheduling, are the host's.
- **Specs built in code**, and written back out as YAML.
- **Hooks**: an import resolver, a store for large decoded buffers, custom processors.

---

# Argonaut

## Decided

- **`.ksy` replaces the struct templates.** The app has no users yet, so the C and C# decoding is
  removed rather than run beside Ksyrt, and kept on the branch `struct-templates` for reference.
  Driving the panel from a general tree changes its architecture anyway (row keys, scrolling,
  background work), so keeping the old path alive would mean maintaining two. C and C# come back
  later as a translator to a code-built Kaitai spec.
- **The scrollbar counts rows, not bytes.** A Kaitai tree is not in byte order - a `pos:`
  instance can sit anywhere in the file - so a byte-synced scrollbar means nothing. A scrollbar
  says how far through the rows known so far you are: an `eos`/`until` array grows as its walk
  goes, so the thumb shrinks while it walks, and rows above never move.
- **Instances expand in place**, under their parent, with their real offset in the gutter. No
  re-rooting and no breadcrumb.
- **The panel caches its own rows.** Ksyrt bounds what it keeps and knows nothing of what is on
  screen; the panel keeps the rows it has drawn, keyed by node path, with its own bound, as the
  JSON view keeps its own.
- **A format is picked from a list**, the bundled formats beside the app and the user's own
  folder, as JSON Schemas are. No pasting and no definition editor for now: `.ksy` files are
  longer than struct definitions and the panel's editor is not a fit. Revisited with C and C#.
- **The choice is remembered per document**, by locator, as a schema binding is. Not offered for
  other files.
- **Placement is the existing one**: a format is applied at byte 0, pinned; unpinning makes it
  follow the caret. Where it was placed is never remembered - a variable format's layout differs
  from file to file. Kaitai has no notion of a "whole file" spec: a spec reads from the start of
  whatever stream it is given, so placement is the host's choice, not the spec's.
- **The Values tab and the panel share formatting**, so a `u4` reads the same in both.

## Steps

### 2.1 The reference and the boundary

`IByteSource` extends `IBinaryInput`. `ArchitectureTests` gains a rule that Ksyrt's namespaces
are used only in `Features/Hex` and through `IBinaryInput` in `Engine/Bytes`, so the app could
change runtimes without reaching every layer. Argonaut pins Ksyrt 0.2.0 once it is released; no
panel work starts on 0.1.0.

### 2.2 Removing the struct templates

- Branch `struct-templates` from the commit before the removal, and leave it.
- `Features/Hex/Structs` goes: the parsers, the layout pass, `StructNodes`, `StructTree`, the
  definition folder store, the decoder view model and its view. Reading a selection as an array
  of structs goes with it.
- **What the Values tab needs moves first**: the formatting in `StructValueText` that both
  surfaces use moves beside `ByteReading` in `Features/Hex/Values`, so it is shared by the
  Values tab and the Kaitai panel and survives the removal.
- The panel shows "No format" with the format picker until 2.3 fills it.

### 2.3 Formats: the list, the binding, the sandbox

- **The list** merges `Formats/*.ksy` shipped beside the app with the user's own formats folder,
  a user file shadowing a bundled one of the same name - `JsonSchemaCatalog`'s rules. Listing
  never parses a spec; applying one does.
- **The binding** is remembered by `SourceLocator.Identity`, most recent first and capped, as
  `SchemaBindings` does - including "No format", so a cleared choice stays cleared. A document
  with no locator remembers nothing.
- **These are shared, so they move down**: the bundled-plus-user catalog and the locator-keyed
  binding become one generic pair in `Ui` (or `Engine/Settings` for the binding), used by JSON
  Schemas and formats alike, rather than a Kaitai copy beside the JSON one.
- **Sandboxing.** The composition root gives the list both folders and how to reveal one, as for
  schemas, so a sandboxed build can point them elsewhere. Imports resolve only inside the folder
  the spec came from (Ksyrt's import resolver), so access to that folder is all a sandboxed build
  needs - never a path the spec names outside it.
- **Problems** in a spec (diagnostics, `Check()`) show in the panel header when it is applied,
  each with its line and column; a spec with errors is not opened.
- **A format whose memory grows with what is read** - an array whose elements read earlier ones
  by arbitrary index, which Ksyrt 0.2.0 keeps unbounded (`AnalyseRepeats` says which) - is
  applied with a warning in the panel header, so a large file's memory is expected.

### 2.4 The panel

- **A tree source over Ksyrt nodes** implements `ITreeRowSource` with a row count: an array
  collapsed is one row, expanded is its elements plus whatever is expanded under them; a
  fixed-count array's rows are known up front, an `eos`/`until` array's are "found so far", and a
  "Decoding… n%" row stands at the end of what the walk has reached. Expanded state is a set of
  node paths.
- **Rows are read with a small budget.** A pending value shows `…` and its work goes to a
  background `Settle`; when it publishes, the row redraws through `RowSurface.OutsideRenderPass`.
- **Row cache**: the label, type, offset, size and value text of rows drawn, keyed by node path,
  bounded, dropped when the spec or the bytes change.
- **Pinned at 0**, the panel stays rooted at the file's start, and as the caret moves it asks
  `tree.Locate` which node holds that byte: its ancestors expand and it scrolls into view. Only
  the `seq` outline is searched; a byte reached only through an instance is not located.
- **Unpinned**, the tree is opened at the caret, debounced, as a C struct followed it.
- **Selecting a row** selects its bytes in the dump.
- **A failure** - bad magic, a size past the end, an expression that fails - shows in the panel
  header with a "Go to" link, as a JSON parse error does, and as a red row in place. Everything
  read before it stays readable.

### 2.5 Background work

Ksyrt produces the structure's index; Argonaut runs it. Ksyrt has no threads: `StructureWalk`
does one bounded slice per `Advance` call on whatever thread calls it.

- **A structure index is one more `IBackgroundIndex`.** Its scan body drives the walk -
  `Advance(4 MB, stopping)` in a loop, progress through the existing reporter, and on `Incomplete`
  the source's `WaitForLength` before carrying on (blocking stays Argonaut's, on the background
  thread, as CLAUDE.md requires).
- **It starts when a format is applied**, including a remembered binding when the document opens
  in Hex. **One walk per document**: applying another format stops and joins the current one;
  leaving Hex stops it.
- **It is a new background reader of the document's file**, so it joins the document session's
  cancel → join → release order and the save's stop-and-join list (`RawViewModel.SaveAsync`, see
  CLAUDE.md). Missing that fails saves on Windows only.
- **It is kept across view switches** through `KeptIndexes`: the checkpoints
  (`tree.DetachIndex()`) are kept under the origin, the spec's fingerprint and the start, checked
  against `ByteOriginVersion` like every kept index, and handed back to `spec.Open`. Leaving Hex
  and coming back does not walk again.
- **A growing source** shows the not-yet-arrived state, and the walk carries on as it grows.

### 2.6 Seeing it in the dump

- The selected node's range is outlined in the hex dump, as the pinned field is now; a bit field
  outlines its bits within the byte.
- A node under a processed (decompressed) attribute outlines the raw attribute it came from, and
  says so.
- Clicking in the dump selects the deepest node holding the caret, reading only along that path.

### 2.7 Later iterations

To be planned once the above is in use:

- **C and C# structs back**, as a translator from a laid-out struct to a code-built spec (the
  table in this plan as of commit `8a4d98e`), with the definition editor reconsidered for
  both languages and `.ksy`.
- `doc` on hover, `-webide-representation` as the row's summary text.
- Choosing a format automatically by extension and magic bytes.
- Save a C or C# struct as `.ksy`; Copy as JSON in `ksdump`'s shape.

## Open questions

- **Unpinned and the walk.** Following the caret opens a new tree at each stop, and a kept index
  is keyed by start, so it is never reused. Walk each stop's tree in the background (stopped at
  the next move), or walk only pinned trees and let an unpinned one read on demand?
- **Where a large decoded buffer spills**: a temp file beside the response folder's, with the
  origin's lifetime, or the document session's.
