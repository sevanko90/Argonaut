using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Settings;
using Argonaut.Shell.CommandLine;
using Argonaut.Shell.Sources;
using Argonaut.Shell.Tabs;
using Argonaut.Ui.Documents.Navigation;
using Argonaut.Ui.Notifications;
using Argonaut.Ui.ViewModels;

namespace Argonaut.Shell;

/// <summary>
/// What belongs to the window rather than to a document in it: its tabs and which is on show, which
/// tab an open goes to, closing them, and the appearance they share. Everything about one open
/// document is <see cref="DocumentTabViewModel"/>'s.
///
/// There is always at least one tab: closing the last leaves it empty, showing the empty state. An
/// open goes to the tab on show when that is unused and to a new one otherwise, so nothing that is
/// open is ever replaced; opening what a tab already shows goes to that tab.
/// </summary>
public sealed class MainWindowViewModel : ObservableObject
{
    private readonly AppearanceSettings appearance;
    private readonly OpenTabs openTabs;
    private readonly SavedSourceLibrary savedSources;
    private readonly Func<DocumentTabViewModel> createTab;
    private readonly HashSet<DocumentTabViewModel> closing = [];
    private DocumentTabViewModel activeTab;
    private bool isLettingGo;
    private ThemeMode themeMode;
    private ContentFontMode contentFontMode;

    /// <param name="settings">The app's settings; the appearance choices are kept there.</param>
    /// <param name="openTabs">Where the tabs <paramref name="createTab"/> makes add themselves.</param>
    /// <param name="savedSources">What was opened before, to open again.</param>
    /// <param name="createTab">Makes an empty tab.</param>
    public MainWindowViewModel(ISettingsStore settings, OpenTabs openTabs, SavedSourceLibrary savedSources, Func<DocumentTabViewModel> createTab)
    {
        this.openTabs = openTabs;
        this.savedSources = savedSources;
        this.createTab = createTab;
        ((INotifyCollectionChanged)openTabs.All).CollectionChanged += (_, _) => OnPropertyChanged(nameof(ShowsTabStrip));
        activeTab = createTab();
        activeTab.IsActive = true;

        appearance = settings.Get<AppearanceSettings>();
        themeMode = appearance.Theme;
        contentFontMode = appearance.ContentFont;
    }

    public ReadOnlyObservableCollection<DocumentTabViewModel> Tabs => openTabs.All;

    /// <summary>A single tab needs no strip, so the window looks as it would without tabs.</summary>
    public bool ShowsTabStrip => Tabs.Count > 1;

    /// <summary>The tab on show, which the toolbar, status bar and shortcuts act on.</summary>
    public DocumentTabViewModel ActiveTab
    {
        get => activeTab;
        set
        {
            var outgoing = activeTab;
            if (ReferenceEquals(outgoing, value))
                return;

            activeTab = value;
            outgoing.IsActive = false;
            value.IsActive = true;
            OnPropertyChanged();
        }
    }

    // ── Tabs ────────────────────────────────────────────────────────────────────────────

    /// <summary>Adds an empty tab at the end and shows it.</summary>
    public void AddTab() => ActiveTab = createTab();

    /// <summary>Shows the tab <paramref name="step"/> places along, going round at the ends.</summary>
    public void CycleTab(int step)
    {
        int count = Tabs.Count;
        ActiveTab = Tabs[((Tabs.IndexOf(ActiveTab) + step) % count + count) % count];
    }

    /// <summary>Shows the tab at <paramref name="index"/>, if there is one.</summary>
    public void ShowTabAt(int index)
    {
        if (index >= 0 && index < Tabs.Count)
            ActiveTab = Tabs[index];
    }

    /// <summary>
    /// Closes <paramref name="tab"/>, bringing it forward first if it has something to ask about. The
    /// last tab stays, empty.
    /// </summary>
    public async Task CloseTabAsync(DocumentTabViewModel tab)
    {
        // A second press while the first is still asking must not ask again.
        if (!Tabs.Contains(tab) || !this.closing.Add(tab))
            return;

        try
        {
            if (tab.HasUnsavedWork || tab.IsSaving)
                ActiveTab = tab;

            if (Tabs.Count == 1)
                await tab.CloseFileAsync();
            else if (await tab.MayCloseAsync())
                RemoveTab(tab);
        }
        finally
        {
            this.closing.Remove(tab);
        }
    }

    /// <summary>Disposes the tab, which takes it off the strip. Its neighbour is shown first, so the
    /// window is never on a tab that is gone.</summary>
    private void RemoveTab(DocumentTabViewModel tab)
    {
        if (ReferenceEquals(tab, ActiveTab))
        {
            int index = Tabs.IndexOf(tab);
            ActiveTab = Tabs[index + 1 < Tabs.Count ? index + 1 : index - 1];
        }

        tab.Dispose();
    }

    /// <summary>A save is part way through replacing a file, so the window must stay.</summary>
    public bool IsSaving => Tabs.Any(static tab => tab.IsSaving);

    public bool HasUnsavedWork => Tabs.Any(static tab => tab.HasUnsavedWork);

    /// <summary>
    /// Before the window goes: shows each tab with unsaved work in turn and asks about it. False
    /// when the user cancels at any of them, a save is running, or this is already asking.
    /// </summary>
    public async Task<bool> MayLetGoOfAllAsync(string beforeWhat)
    {
        if (this.isLettingGo)
            return false;

        this.isLettingGo = true;
        try
        {
            foreach (var tab in Tabs.ToArray())
            {
                if (!tab.HasUnsavedWork)
                    continue;

                ActiveTab = tab;
                if (!await tab.ResolveUnsavedChangesAsync(beforeWhat))
                    return false;
            }

            return !IsSaving;
        }
        finally
        {
            this.isLettingGo = false;
        }
    }

    // ── Opening ─────────────────────────────────────────────────────────────────────────

    /// <summary>Opens a file in a tab, or shows the tab that already has it - read again if it has
    /// changed on disk and has no edits to lose.</summary>
    /// <param name="view">The view to open it in, or null for the one detection picks.</param>
    public async Task OpenPathAsync(string path, FileTypeDetector.FileKind? view = null)
    {
        string full = Path.GetFullPath(path);
        if (await ShowTabWithAsync(full))
            return;

        if (!File.Exists(full))
        {
            ToastService.Show($"\"{Path.GetFileName(full)}\" doesn't exist, or isn't a file.");
            return;
        }

        await OpenInTabAsync(tab => tab.OpenPathAsync(full, view));
    }

    /// <summary>Opens several files, each in a tab, leaving the last on show.</summary>
    /// <param name="comparesPair">Two JSON files open as a comparison instead - what naming two on
    /// the command line means.</param>
    public async Task OpenPathsAsync(IReadOnlyList<string> paths, bool comparesPair = false, FileTypeDetector.FileKind? view = null)
    {
        if (comparesPair && paths.Count == 2)
        {
            bool compared = false;
            await OpenInTabAsync(async tab => compared = await tab.TryCompareAsync(paths[0], paths[1]));
            if (compared)
                return;
        }

        await Task.WhenAll(paths.Select(path => OpenPathAsync(path, view)).ToArray());
    }

    /// <summary>What the command line asked to open.</summary>
    public Task OpenStartupAsync(StartupArguments startup)
        => startup.FilterPath is not null || startup.Lines is not null || startup.Bytes is not null
            ? OpenInTabAsync(tab => tab.OpenStartupAsync(startup))
            : OpenPathsAsync(startup.Paths, comparesPair: true, startup.View);

    /// <summary>Opens a saved source, or shows the tab that already has it.</summary>
    public async Task OpenSavedSourceAsync(string id)
    {
        if (this.savedSources.Find(id) is { Locator: FileLocator file } && await ShowTabWithAsync(file.Path))
            return;

        if (Tabs.FirstOrDefault(tab => tab.IsShowingRequest(id)) is { } requesting)
        {
            ActiveTab = requesting;
            return;
        }

        await OpenInTabAsync(tab => tab.OpenSavedSourceAsync(id));
    }

    public Task PasteAsync() => OpenInTabAsync(static tab => tab.PasteAsync());

    public Task NewDocumentAsync() => OpenInTabAsync(static tab => tab.NewDocumentAsync());

    public Task NewRequestAsync() => OpenInTabAsync(static tab => tab.NewRequestAsync());

    /// <summary>Opens a document that came out of another - a decoded value.</summary>
    public Task OpenDocumentAsync(OpenDocumentRequest request)
        => OpenInTabAsync(tab => tab.OpenBytesAsync(request.Bytes, request.DisplayName, request.Description));

    private async Task<bool> ShowTabWithAsync(string path)
    {
        if (Tabs.FirstOrDefault(tab => tab.IsShowing(path)) is not { } showing)
            return false;

        ActiveTab = showing;
        if (showing.ShouldReload(path))
            await showing.OpenPathAsync(path);
        return true;
    }

    /// <summary>Runs <paramref name="open"/> on the tab on show if that is unused, and on a new one
    /// otherwise - which goes again if nothing came of it.</summary>
    private async Task OpenInTabAsync(Func<DocumentTabViewModel, Task> open)
    {
        var before = ActiveTab;
        if (!before.IsUnused)
            AddTab();

        var tab = ActiveTab;
        try
        {
            await open(tab);
        }
        finally
        {
            if (tab != before && tab.IsUnused && Tabs.Contains(tab) && Tabs.Count > 1)
            {
                bool wasOnShow = ReferenceEquals(tab, ActiveTab);
                RemoveTab(tab);
                if (wasOnShow && Tabs.Contains(before))
                    ActiveTab = before;
            }
        }
    }

    // ── Appearance ──────────────────────────────────────────────────────────────────────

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

    /// <summary>Toggles Monospace ↔ SansSerif and persists the choice - unless the document on show
    /// is always monospaced. The view reacts to <see cref="ContentFontMode"/> to swap the
    /// AppContentFontFamily resource and tooltip.</summary>
    public void ToggleContentFont()
    {
        if (!ActiveTab.CanChooseContentFont)
            return;

        ContentFontMode = ContentFontMode == ContentFontMode.Monospace
            ? ContentFontMode.SansSerif
            : ContentFontMode.Monospace;
        appearance.ContentFont = ContentFontMode;
    }
}
