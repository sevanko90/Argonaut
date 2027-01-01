using System;
using System.ComponentModel;
using System.Threading.Tasks;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Indexing;
using Argonaut.Ui.Find;

namespace Argonaut.Ui.Documents;

/// <summary>
/// The shell's contract for one open document (JSON, NDJSON, CSV/TSV). Each document view
/// model owns what its status bar says about the view (<see cref="StatusDetail"/>), including
/// reacting to its own selection changes and its background indexing completing or failing.
/// The shell builds the line around it: the document's location before it, and facts about the
/// input itself (its line endings) beside it.
///
/// Lifetime contract: instances are created and loaded by DocumentTabViewModel, which owns
/// disposal. It disposes any instance that never becomes CurrentDocument (a stale open
/// superseded by a newer request, or a failed load), and it disposes the outgoing document
/// when CurrentDocument changes - crucially, before the swap, not after (see
/// DocumentTabViewModel.SetCurrentDocument).
///
/// Disposing before the swap matters because setting CurrentDocument makes Avalonia tear down
/// the outgoing view, and that teardown enumerates the old ListBox's whole-file, mmap-backed
/// ItemsSource once. The collections report themselves empty once disposed (see
/// NdJsonLineCollection / CsvRowCollection), so an
/// already-disposed document turns that walk into a no-op instead of a multi-second, whole-file
/// materialization that also read freed memory and crashed. The hosting view's
/// DetachedFromVisualTree handler also disposes its DataContext, as an idempotent safety net
/// for teardown paths the shell doesn't drive (e.g. window close); <see cref="IDisposable.Dispose"/>
/// is idempotent on every implementation, so the double-dispose is harmless.
/// </summary>
public interface IDocumentViewModel : INotifyPropertyChanged, IDisposable
{
    /// <summary>
    /// Where this document's bytes came from - the one thing that knows whether it has a path on
    /// disk at all. Null only before a load has begun. The shell owns its lifetime (it outlives
    /// this view model, across a view swap), so a document reads it and never disposes it.
    /// </summary>
    IByteOrigin? Origin { get; }

    /// <summary>Full path of the loaded file, or its display name when it has no path (a paste,
    /// a download). Shown to the user; use <see cref="Origin"/>'s Path for anything that has to
    /// touch the file system.</summary>
    string FilePath { get; }

    /// <summary>
    /// What the window title should read for this document, or null to take the shell's
    /// default of the app name and the file name. The diff overrides it because a single file
    /// name cannot describe a document that is about two, and the pair belongs in the title
    /// rather than repeated across the toolbar and status bar. Read once, when the document
    /// is published - not observable.
    /// </summary>
    string? WindowTitle => null;

    /// <summary>
    /// What the title bar names this document by, or null for the file name. The diff names
    /// both files, for the same reason as <see cref="WindowTitle"/>. Read once, when the document
    /// is published - not observable.
    /// </summary>
    string? HeaderTitle => null;

    /// <summary>
    /// Whether the view draws in the content font the user chooses (monospace or sans-serif).
    /// False for a view that must be monospaced to make sense - the hex dump's columns - where the
    /// choice would do nothing visible here and only change the other views; the shell then greys
    /// the font toggle out.
    /// </summary>
    bool FollowsContentFont => true;

    /// <summary>
    /// What the status bar says about this view of the document - <c>1,234 rows</c>,
    /// <c>indexing…</c>, a failure - without its location, which the shell puts in front.
    /// Observable.
    /// </summary>
    string StatusDetail { get; }

    /// <summary>
    /// This document's header toolbar view model, or null for a document with no toolbar
    /// (e.g. CSV). The shell renders it via a DataTemplate keyed on the concrete type, in a
    /// region that swaps alongside the document itself - so <c>object?</c> is the honest
    /// contract here rather than a typed marker interface the shell never calls members on.
    /// Shares this document's lifetime: created during load, torn down with the document.
    /// </summary>
    object? Toolbar { get; }

    /// <summary>
    /// Creates the search navigator the shell attaches to its FindController, or null if this
    /// document has nothing searchable (e.g. an incompatible-file placeholder with no backing
    /// mapping).
    /// </summary>
    ISearchNavigator? CreateSearchNavigator();

    /// <summary>
    /// Returns true if the VM can process the specified file type
    /// </summary>
    /// <param name="fileType">Type of file to query</param>
    /// <returns>True if the view model can process the specified file type</returns>
    bool CanHandleFileType(FileTypeDetector.FileKind fileType);

    /// <summary>
    /// Non-null when this document's background indexing stopped early because of an error;
    /// null on success and on cancellation. Observable via <see cref="INotifyPropertyChanged"/>,
    /// like <see cref="StatusDetail"/>.
    /// </summary>
    IndexFailure? IndexFailure { get; }

    /// <summary>
    /// Completes when this document's background indexing stops (finished, failed, or
    /// cancelled); already-completed for a document that never indexes anything. The shell
    /// needs this to know when to stop writing scan progress over the status line, since past
    /// that point <see cref="StatusDetail"/> holds the document's own final total. Faults are
    /// this document's to report via <see cref="IndexFailure"/>/<see cref="StatusDetail"/> - the
    /// shell only ever awaits completion, never the result.
    /// </summary>
    Task IndexingTask { get; }
}
