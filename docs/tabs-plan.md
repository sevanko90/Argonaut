# Multiple document tabs

Each tab is an independent copy of what the window holds today. `Engine` and the format views barely change.

## Decisions
1. **Strip position: below the toolbar**. Finder and Safari do this. The toolbar stays the macOS title bar, so the traffic-light code is untouched and nothing moves when the strip appears. It costs about 32px. Screenshots of both positions come before building either.
2. **Hide the strip with one tab open**, so the app looks as it does now.
3. **Compare stays in its tab**. The diff already reuses the open document's origin. A new tab would need a second owner for a paste or a response.
4. **Left out:** session restore, reordering or tearing off tabs, split view, and sending a second app launch (Windows/Linux "Open with") to the running window.

## Who owns what
- **`DocumentTabViewModel`** (`Shell/Tabs`): origins, document, request pane, escaped pair, filter watch, line endings, find, open/save/close, title and status.
- **`MainWindowViewModel`** (thin): tab list, active tab, theme, font, saved sources, kept responses, open routing, quit checks. Toasts and the progress card stay window-wide.
- **Views:** one `DocumentTabView` per tab, holding the request pane, failure banner and content. All stay in a plain `Panel`, hidden when inactive, because document views dispose their document on detach.
- The toolbar, status bar and empty state stay single and bind to the active tab.

## Behaviour
- Opens use the active tab if it is empty, otherwise a new tab. The "Replace current file?" prompt goes.
- Opening a file or saved request that is already open, or still loading, switches to its tab. A file changed on disk reloads if it has no edits, since reopening is how you refresh today.
- Dropping or "Open With" on several files opens them all; today only the first is used. On the command line, two JSON files still diff; other sets open as tabs.
- Cmd/Ctrl+T new, Cmd/Ctrl+W close, Ctrl+Tab cycle, Cmd/Ctrl+1-9 jump, middle-click close, dot for unsaved. Closing the last tab shows the empty state.
- Quit and update-restart bring each unsaved tab forward and ask. Cancel stops the quit, and any running save holds it. Quit will also ask about an edited request, which it drops silently today if nothing else is unsaved.

## Traps
- **Sweeps:** the view model's constructor clears the response and unescaped folders. Per tab, that deletes files other tabs are reading. Move it to startup.
- **Kept responses:** `DeleteResponse` only spares the response open in its own view model. It must check every tab.
- **Saving over a file another tab reads** (excerpt, filter, diff side): fails on Windows, goes stale on macOS. Refuse and name the tab, and refuse opening a file while it is being saved.
- **View switcher:** its two-way binding can push null or the other tab's view during a tab switch, which blanks it or re-indexes the file. Needs its own test. (Tested in step 4: the same list of views for every tab keeps the binding from doing it.)
- **Find bar:** the term lives in the control. Move term and status into the tab.
- **Leaks:** the shell subscribes to the shared line-numbering preference and never unsubscribes, which would keep closed tabs alive.
- **Leaving a document** (text view, array table, decoded value) goes through `IDocumentNavigation`, handed over with each load. Each tab implements it, so a request reaches the tab it came from. `ToastService` stays static: toasts are window-wide.

## Steps, one PR each
1. **Done:** replace the static navigation events with `IDocumentNavigation`. No visible change.
2. **Done:** extract the tab view model, still one tab, no visible change.
3. **Done:** lift shared state to the window: sweeps, saved sources, response deletion, save conflicts, unsubscribing on close. Tested with two tab view models and no new UI.
4. **Done:** tab host and strip (attached tabs below the toolbar, chosen from screenshots), open routing, shortcuts and quit flow.
5. **Measure and document:** several multi-GB files open and indexing at once, switch time, memory returned on close. Then `architecture.md`, `CLAUDE.md` and the website. **Done**: see [tabs-benchmarks.md](tabs-benchmarks.md).

## Checks
- Tests: switching never disposes a document; scroll, selection, undo and find survive it; closing mid-index, mid-search, mid-download and mid-save; quitting with two unsaved tabs; a closed tab is collectable. Race tests must fail without their fix.
- Memory: an index keeps roughly 0.3-2.4 MB per GB of file, so idle tabs should be cheap. Measured at 24.7 MB for 12.6 GiB in five tabs, with parallel indexing faster than one at a time, so there is no eviction and background tabs index at once.
- Try the real app on macOS and Windows after step 4, especially saving with two tabs on Windows.
