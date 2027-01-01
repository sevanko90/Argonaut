using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Http;
using Argonaut.Engine.Logging;
using Argonaut.Shell.Files;
using Argonaut.Ui.Launching;
using Argonaut.Ui.Notifications;
using Argonaut.Ui.ViewModels;

namespace Argonaut.Shell.Sources;

/// <summary>
/// The saved sources as the window offers them, and the responses saved requests keep: one of
/// each, shared by every tab. <see cref="SavedSourceStore"/> holds the entries and
/// <see cref="ResponseStore"/> the files; this keeps the two in step - a response no entry points
/// to is deleted, unless a tab has it open, which then deletes it on closing. UI thread only.
/// </summary>
public sealed class SavedSourceLibrary : ObservableObject
{
    /// <summary>What a toast about a saved source that cannot be reopened offers.</summary>
    public const string RemoveFromListLabel = "Remove from list";

    private readonly SavedSourceStore entries;
    private readonly IOpenResponses openResponses;
    private readonly ResponseStore? responses;
    private readonly IFileAccess fileAccess;
    private readonly ISystemLauncher? launcher;
    private readonly Func<string, Task<string?>>? pickCopyDestination;
    private readonly IDiagnosticLog log;
    private IReadOnlyList<SavedSourceRow> recent = [];
    private IReadOnlyList<SavedSourceRow> pinned = [];

    /// <param name="responses">Where kept responses are; null keeps none. Swept here, so build the
    /// library before anything downloads, and only one over a folder.</param>
    /// <param name="fileAccess">Describes and reopens remembered files; null goes by path.</param>
    /// <param name="launcher">Shows a saved file in the file manager; null shows nothing.</param>
    /// <param name="pickCopyDestination">Asks where to save a copy of a kept response, offering the
    /// file name given; null when the user cancels. Without one there is no saving a copy.</param>
    public SavedSourceLibrary(SavedSourceStore entries, IOpenResponses openResponses, ResponseStore? responses = null,
        IFileAccess? fileAccess = null, ISystemLauncher? launcher = null, Func<string, Task<string?>>? pickCopyDestination = null,
        IDiagnosticLog? log = null)
    {
        this.entries = entries;
        this.openResponses = openResponses;
        this.responses = responses;
        this.fileAccess = fileAccess ?? new PlainFileAccess();
        this.launcher = launcher;
        this.pickCopyDestination = pickCopyDestination;
        this.log = log ?? NullDiagnosticLog.Instance;

        // Whatever no saved request keeps is a crash's leftovers.
        responses?.Sweep(entries.KeptResponses.Select(static k => k.FileName).ToHashSet());
        Refresh();
    }

    /// <summary>Unpinned sources, most recent first.</summary>
    public IReadOnlyList<SavedSourceRow> Recent
    {
        get => recent;
        private set => SetField(ref recent, value);
    }

    /// <summary>Pinned sources, in the order they were pinned.</summary>
    public IReadOnlyList<SavedSourceRow> Pinned
    {
        get => pinned;
        private set => SetField(ref pinned, value);
    }

    /// <summary>Whether any saved request keeps a response - what "Clear kept responses" offers to
    /// clear.</summary>
    public bool HasKeptResponses => entries.KeptResponses.Count > 0;

    public SavedSource? Find(string id) => entries.Find(id);

    /// <summary>Records that <paramref name="locator"/> was opened or saved to: its entry, new or
    /// moved to the front. A file is described by the file access, so it is remembered with its
    /// bookmark.</summary>
    public SavedSource Touch(SourceLocator locator)
    {
        var entry = entries.Touch(locator is FileLocator { Bookmark: null } file ? fileAccess.Describe(file.Path) : locator);
        Refresh();
        return entry;
    }

    /// <summary>Pins the source if it is not pinned, unpins it if it is.</summary>
    public void TogglePin(string id)
    {
        entries.TogglePin(id);
        Refresh();
    }

    /// <summary>Renames a source; a blank name goes back to its locator's own.</summary>
    public void Rename(string id, string name)
    {
        entries.Rename(id, name);
        Refresh();
    }

    public void Remove(string id)
    {
        DeleteResponses(entries.Remove(id));
        Refresh();
    }

    public void ClearRecent()
    {
        DeleteResponses(entries.ClearRecent());
        Refresh();
    }

    /// <summary>
    /// Permission to read a saved file, and where it is now - or null, with a toast offering to
    /// remove the entry, when it is gone. It is not forgotten unasked: a file on a drive that is
    /// not mounted right now is still worth keeping. Through the file access, so a bookmark finds a
    /// file that was moved - and the entry follows it there - and a sandboxed build may reach it.
    /// The caller owns the grant.
    /// </summary>
    public FileAccessGrant? OpenFile(string id)
    {
        if (entries.Find(id) is not { Locator: FileLocator file } source)
            return null;

        var grant = fileAccess.Open(file);
        if (!grant.Locator.IsSamePlace(file))
        {
            entries.Relocate(id, grant.Locator);
            Refresh();
        }

        if (File.Exists(grant.Path))
            return grant;

        grant.Dispose();
        ToastService.Show($"Couldn't find {source.Name}", new ToastAction(RemoveFromListLabel, () => Remove(id)));
        return null;
    }

    /// <summary>Shows a saved file selected in the platform's file manager.</summary>
    public void RevealFile(string id)
    {
        if (launcher is null)
            return;

        using var grant = OpenFile(id);
        if (grant is not null)
            launcher.RevealFile(grant.Path);
    }

    /// <summary>
    /// The response saved request <paramref name="id"/> keeps, ready to open - or null when it keeps
    /// none, or its file is gone. The caller owns the origin.
    /// </summary>
    public HttpResponseOrigin? OpenKeptResponse(string id)
        => entries.Find(id) is { Locator: HttpLocator locator, ResponseFile: { } file } entry && responses?.PathOf(file) is { } path
            ? new HttpResponseOrigin(locator, path, entry.ResponseMediaType, kept: true)
            : null;

    /// <summary>
    /// Keeps <paramref name="response"/> as saved request <paramref name="id"/>'s last response -
    /// when it answers that request as saved - replacing the one it kept, and lets the oldest go if
    /// that takes the kept responses past the budget.
    /// </summary>
    /// <returns>False when it is larger than the whole budget, and so is not kept.</returns>
    public bool KeepResponse(string id, HttpResponseOrigin response)
    {
        if (responses is null || entries.Find(id)?.Locator is not { } saved || !saved.IsSamePlace(response.Locator))
            return true;

        long size = response.AvailableLength;
        if (size > ResponseStore.Budget)
            return false;

        response.MarkKept();
        if (entries.SetResponse(id, response.ResponseFileName, size, DateTimeOffset.Now, response.MediaType) is { } replaced)
            DeleteResponse(replaced);

        foreach (var evicted in ResponseStore.ChooseEvictions(entries.KeptResponses, ResponseStore.Budget, id))
            DropResponse(evicted.EntryId);

        Refresh();
        return true;
    }

    /// <summary>
    /// Changes saved request <paramref name="id"/> to <paramref name="request"/>. The response it
    /// kept answered the request as it was, so that goes.
    /// </summary>
    public void UpdateRequest(string id, HttpLocator request)
    {
        DropResponse(id);
        entries.Relocate(id, request);
        Refresh();
    }

    /// <summary>
    /// Saves a copy of saved request <paramref name="id"/>'s kept response where the user picks,
    /// offering the request's name with the extension its media type implies. The kept file stays
    /// in the response folder - this is a copy for the user to keep or send, not a reveal of the
    /// app's own file.
    /// </summary>
    public async Task SaveResponseAsAsync(string id)
    {
        if (responses is null || pickCopyDestination is null || entries.Find(id) is not { ResponseFile: { } file } source)
            return;

        string? destination = await pickCopyDestination(ResponseFileNames.Suggest(source.Name, source.ResponseMediaType));
        if (destination is null)
            return;

        try
        {
            await responses.CopyAsync(file, destination);
            ToastService.Show($"Saved {Path.GetFileName(destination)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Write($"Save response: copying {file} to {destination} failed: {ex}");
            ToastService.Show($"Couldn't save the response: {ex.Message}");
        }
    }

    /// <summary>Deletes every kept response, leaving the saved requests themselves.</summary>
    public void ClearKeptResponses()
    {
        foreach (var kept in entries.KeptResponses)
            DropResponse(kept.EntryId);

        Refresh();
    }

    private void DropResponse(string id)
    {
        if (entries.DropResponse(id) is { } file)
            DeleteResponse(file);
    }

    private void DeleteResponses(IEnumerable<string> files)
    {
        foreach (string file in files)
            DeleteResponse(file);
    }

    /// <summary>Deletes a kept response - unless a tab has it open, whose own origin then deletes
    /// it when it closes.</summary>
    private void DeleteResponse(string file)
    {
        bool isOpen = false;
        foreach (var open in openResponses.OpenResponses)
        {
            if (!open.IsKept || open.ResponseFileName != file)
                continue;

            open.ReleaseKept();
            isOpen = true;
        }

        if (!isOpen)
            responses?.Delete(file);
    }

    private void Refresh()
    {
        Pinned = entries.Pinned.Select(Row).ToList();
        Recent = entries.Recent.Select(Row).ToList();
        OnPropertyChanged(nameof(HasKeptResponses));
    }

    /// <summary>A saved source as the empty state shows it - a pill for anything but a file.</summary>
    private static SavedSourceRow Row(SavedSource source)
        => new(source.Id, source.Name, source.Locator!.DisplayText, source.Locator is FileLocator ? null : source.Kind, source.IsPinned,
            HasKeptResponse: source.ResponseFile is not null, IsFile: source.Locator is FileLocator);
}
