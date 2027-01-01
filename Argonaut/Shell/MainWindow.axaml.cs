using System;
using System.Collections.Generic;
using Argonaut.Features.Hex.Structs;
using Argonaut.Engine.Detection;
using System.ComponentModel;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Locations;
using Argonaut.Shell.FilePicking;
using Argonaut.Engine.Logging;
using Argonaut.Engine.Saving;
using Argonaut.Engine.Settings;
using Argonaut.Engine.Transforms;
using Argonaut.Features.Json.Schema;
using Argonaut.Shell.CommandLine;
using Argonaut.Shell.Dialogs;
using Argonaut.Shell.Launching;
using Argonaut.Shell.Sources;
using Argonaut.Shell.Tabs;
using Argonaut.Ui.Documents.Numbering;
using Argonaut.Ui.Launching;
using Argonaut.Shell.Updates;
using Argonaut.Ui.Clipboard;
using Argonaut.Ui.Notifications;
using Argonaut.Ui.Progress;
using System.Threading.Tasks;
using Velopack;

using Argonaut.Engine.Http;
using Argonaut.Shell.Files;

namespace Argonaut.Shell;

/// <summary>
/// Thin view over <see cref="MainWindowViewModel"/>: window-level input (tab and find shortcuts,
/// drag-and-drop), the file picker and dialogs (which need the window),
/// the toast overlay, and the Avalonia-specific reactions to the view model's theme mode
/// (theme variant, toggle icon, tooltip). All file-open/close and status logic lives in the
/// tab (<see cref="DocumentTabViewModel"/>).
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainWindowViewModel viewModel;

    /// <summary>The tab on show, which the toolbar, the shortcuts and everything opened act on.</summary>
    private DocumentTabViewModel Tab => viewModel.ActiveTab;

    // The tab this window listens to: Tab, except while it moves from one to the next.
    private DocumentTabViewModel tabOnShow;

    private DocumentTabView? TabView => (TabHost.ContainerFromItem(Tab) as ContentPresenter)?.Child as DocumentTabView;

    private readonly UpdateService? updateService;
    private readonly ISettingsStore settings;
    private readonly IDiagnosticLog log;
    private readonly IFilePicker filePicker;
    private readonly Action? openLogFolder;
    private readonly ISystemLauncher launcher;
    private readonly UpdateSettings updateSettings;
    private readonly SavedSourceLibrary savedSources;
    private DispatcherTimer? toastTimer;

    // What the toast showing now offers to do, if anything.
    private ToastAction? toastAction;

    /// <summary>For the XAML runtime loader and the designer only - settings go nowhere. The app
    /// constructs the window through the other constructor.</summary>
    public MainWindow() : this(SettingsStore.InMemory(), new JsonSchemaCatalog(
        JsonSchemaCatalog.BundledDirectoryBesideApp, AppDataPaths.SchemasDirectory, revealDirectory: _ => { }),
        NullDiagnosticLog.Instance)
    {
    }

    /// <param name="configLocations">Where configuration files live, offered beside Open file; null
    /// hides the button.</param>
    /// <param name="openLogFolder">Shows the folder <paramref name="log"/> writes to, or null
    /// when there is none to show - which hides the status bar's button for it.</param>
    /// <param name="recipes">The recipes the raw view offers; null offers none.</param>
    /// <param name="settingsSealer">Seals the saved sources in the settings file; null keeps them
    /// for this run only.</param>
    /// <param name="fileAccess">Describes and reopens remembered files - by bookmark on macOS; null
    /// goes by path.</param>
    /// <param name="responseDownloader">Sends requests; null offers the request pane but cannot
    /// send.</param>
    /// <param name="responseStore">Keeps saved requests' last responses; null keeps none.</param>
    /// <param name="decodedFiles">Where a file's unescaped text is written; null unescapes pastes only.</param>
    /// <param name="launcher">Opens folders and links - About, Notices and the views' value hints;
    /// null takes this build's own
    /// (see <see cref="SystemLaunchers.ForThisBuild"/>).</param>
    /// <param name="updates">Checks for and installs new versions; null never does.</param>
    public MainWindow(ISettingsStore settings, JsonSchemaCatalog schemaCatalog, IDiagnosticLog log, Action? openLogFolder = null,
        IConfigLocationSource? configLocations = null, IRecipeStore? recipes = null, ISystemLauncher? launcher = null,
        ISettingsSealer? settingsSealer = null, IFileAccess? fileAccess = null, ResponseDownloader? responseDownloader = null,
        ResponseStore? responseStore = null, IOriginExporter? exporter = null, IStructDefinitionStore? structDefinitions = null,
        DecodedFileStore? decodedFiles = null, UpdateService? updates = null)
    {
        InitializeComponent();

        // On macOS the title bar is drawn by the app (see TitleBar in the XAML), so it keeps
        // clear of the traffic lights, which are re-centred in it. Elsewhere the platform's own
        // title bar stays, and the strip is an ordinary toolbar below it.
        UnifyTitleBarOnMac();
        PadTitleBar();
        Opened += (_, _) =>
        {
            Dispatcher.UIThread.Post(RecentreTrafficLights, DispatcherPriority.Background);
            // Out of AppKit's layout pass, which is where a frame change is reported from.
            trafficLightWatch = MacUnifiedTitleBar.Watch(this, () => Dispatcher.UIThread.Post(PutBackTrafficLights, DispatcherPriority.Background));
        };
        Closed += (_, _) => trafficLightWatch?.Dispose();
        Resized += (_, _) => RecentreTrafficLights();

        this.settings = settings;
        this.log = log;
        var windowPicker = new AvaloniaFilePicker(this);
        filePicker = OperatingSystem.IsMacOS() ? new MacFilePicker(windowPicker) : windowPicker;
        this.openLogFolder = openLogFolder;
        this.launcher = launcher ?? SystemLaunchers.ForThisBuild();
        OpenLogFolderButton.IsVisible = openLogFolder is not null;
        updateSettings = settings.Get<UpdateSettings>();
        updateService = updates;

        // What every tab shares, built once - and before any tab can write to the folders it sweeps.
        decodedFiles?.Sweep();
        var openTabs = new OpenTabs();
        savedSources = new SavedSourceLibrary(new SavedSourceStore(settings.Get<SavedSourcesBlock>(), settingsSealer), openTabs,
            responseStore, fileAccess, this.launcher, PickCopyDestinationAsync, log);
        var lineNumbers = new LineNumberingPreference(settings.Get<LineNumberingSettings>());
        var views = new DocumentViewCatalog(settings, schemaCatalog, lineNumbers, recipes, this.launcher, settingsSealer: settingsSealer,
            exportActions: exporter is null ? null : new DocumentExport(exporter, PickCopyDestinationAsync, this.launcher, log),
            structDefinitions: structDefinitions,
            exportDestination: new PickedFileExport(PickCopyDestinationAsync, log));

        DocumentTabViewModel CreateTab() => new(settings, savedSources, lineNumbers, openTabs,
            views,
            readClipboardBytes: ReadClipboardBytesAsync,
            pickSaveDestination: PickSaveDestinationAsync,
            askAboutUnsavedChanges: message => UnsavedChangesDialog.Show(this, message),
            askAboutRequest: question => RequestSaveDialog.Show(this, question),
            reportFailure: message => ConfirmDialog.Inform(this, message),
            log: log,
            responseDownloader: responseDownloader,
            decodedFiles: decodedFiles,
            configLocations: configLocations,
            filterFiles: new SelectionFilterFiles(),
            openInNewTab: request => _ = viewModel!.OpenDocumentAsync(request));
        viewModel = new MainWindowViewModel(settings, openTabs, savedSources, CreateTab);
        DataContext = viewModel;
        TabStrip.DataContext = viewModel;
        TabHost.DataContext = viewModel;
        TabStrip.IsVisible = viewModel.ShowsTabStrip;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        tabOnShow = Tab;
        tabOnShow.PropertyChanged += OnTabPropertyChanged;
        savedSources.PropertyChanged += OnSavedSourcesChanged;

        ToastService.Requested += ShowToast;
        ToastService.ActionRequested += ShowToast;
        var progress = Tab.Progress;
        progress.WorkStarted += OnWorkStarted;

        // Both outlive the window, and would go on calling it.
        Closed += (_, _) =>
        {
            ToastService.Requested -= ShowToast;
            ToastService.ActionRequested -= ShowToast;
            progress.WorkStarted -= OnWorkStarted;
        };

        // The platform's own modifier, so the menu shows the shortcut the key handler honours.
        // Reached through the button rather than by name: a control named inside a flyout is not
        // reliably in the window's name scope, and would be null here.
        if (SaveOptionsButton.Flyout is MenuFlyout { Items: [MenuItem saveAs, ..] })
        {
            saveAs.InputGesture = new KeyGesture(Key.S,
                (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control) | KeyModifiers.Shift);
        }

        EmptyState.ChooseFileRequested += async (_, _) => await BrowseForFile();
        EmptyState.PasteRequested += async (_, _) => await viewModel.PasteAsync();
        EmptyState.NewDocumentRequested += async (_, _) => await viewModel.NewDocumentAsync();
        EmptyState.NewRequestRequested += async (_, _) => await viewModel.NewRequestAsync();
        EmptyState.SetPasteAvailable(Tab.CanPaste);
        EmptyState.OpenSavedSourceRequested += async (_, id) => await viewModel.OpenSavedSourceAsync(id);
        EmptyState.ClearRecentRequested += (_, _) => savedSources.ClearRecent();
        EmptyState.ClearKeptResponsesRequested += (_, _) => savedSources.ClearKeptResponses();
        EmptyState.SetHasKeptResponses(savedSources.HasKeptResponses);
        EmptyState.TogglePinRequested += (_, id) => savedSources.TogglePin(id);
        EmptyState.RenameRequested += (_, rename) => savedSources.Rename(rename.Id, rename.Name);
        EmptyState.RemoveRequested += (_, id) => savedSources.Remove(id);
        EmptyState.SaveResponseRequested += async (_, id) => await savedSources.SaveResponseAsAsync(id);
        EmptyState.RevealRequested += (_, id) => savedSources.RevealFile(id);
        EmptyState.LocationsRequested += (_, _) => EmptyState.SetLocations(Tab.GetConfigLocations());
        EmptyState.BrowseFromFolderRequested += async (_, folder) => await BrowseForFile(folder);
        EmptyState.SetLocations(Tab.GetConfigLocations());
        EmptyState.SetPinned(savedSources.Pinned);
        EmptyState.SetRecent(savedSources.Recent);

        ApplyThemeMode(viewModel.ThemeMode);
        ApplyContentFontMode(viewModel.ContentFontMode);

        FindBarControl.FindRequested += (term, direction) => _ = Tab.FindAsync(term, direction);
        FindBarControl.ResetRequested += CloseFindBar;
        FindBarControl.TermChanged += term => Tab.FindTerm = term;

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(KeyDownEvent, OnGlobalKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnUnclaimedKeyDown, Avalonia.Interactivity.RoutingStrategies.Bubble);

        _ = CheckForUpdatesOnStartupAsync();
    }

    /// <summary>
    /// The clipboard's bytes - binary data, or its text as UTF-8 - or null when there is none (or
    /// no clipboard at all).
    /// Passed to the view model as a delegate so it stays free of Avalonia's TopLevel, and so
    /// tests can supply clipboard contents without one.
    ///
    /// There is no way to ask how large the contents are first, and no way to read them
    /// incrementally: every path here returns the whole payload in one allocation. That is a
    /// limit of the clipboard APIs rather than of this method - the platform ones that could do
    /// better (Windows can report an HGLOBAL's size before copying it; X11's INCR protocol and
    /// Wayland's file descriptor are genuinely incremental) disagree with each other enough that
    /// three native backends would be needed to exploit it, for a case the size cap already
    /// bounds. See DocumentTabViewModel.PasteAsync.
    /// </summary>
    private async Task<byte[]?> ReadClipboardBytesAsync()
    {
        var clipboard = GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return null;

        var transfer = await clipboard.TryGetDataAsync();
        if (transfer is null)
            return null;

        try
        {
            // Formats can be inspected without fetching anything, so preferring a byte format
            // costs nothing when the clipboard does not offer one. Binary data first - bytes
            // copied from the hex view open again exactly - then text as UTF-8, which skips the
            // UTF-16 string a text read builds (two bytes an ASCII character, on the large object
            // heap at any size worth worrying about) and its transcoding back.
            foreach (var identifier in ClipboardFormats.Binary.Concat(ClipboardFormats.Utf8Text))
            {
                var format = DataFormat.CreateBytesPlatformFormat(identifier);
                if (!transfer.Contains(format))
                    continue;

                if (await transfer.TryGetValueAsync(format) is { Length: > 0 } utf8)
                    return utf8;
            }

            string? text = await transfer.TryGetTextAsync();
            return text is null ? null : Encoding.UTF8.GetBytes(text);
        }
        finally
        {
            (transfer as IDisposable)?.Dispose();
        }
    }

    /// <summary>Re-centres the traffic lights after AppKit has finished leaving full screen.
    /// AppKit lays the title bar out again at the end of the transition, after the last resize
    /// the window hears about, so a re-centre on that resize alone is undone.</summary>
    private DispatcherTimer? trafficLightSettle;
    private IDisposable? trafficLightWatch;

    /// <summary>
    /// Extends the client area under the window controls on macOS only, making the strip the
    /// title bar as a native unified toolbar does. Windows and Linux keep their own title bar:
    /// extended there, Avalonia draws caption buttons of its own over the strip, which collide
    /// with the toolbar and offer no way out of full screen.
    /// </summary>
    private void UnifyTitleBarOnMac()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = TitleBar.Height;
        WindowDecorationProperties.SetElementRole(TitleBar, WindowDecorationsElementRole.TitleBar);
    }

    /// <summary>
    /// Keeps the strip clear of macOS's traffic lights at the left. Full screen hides them in a
    /// title bar of its own, so the strip takes its normal margin there, as it always does on
    /// a platform that keeps its own title bar.
    /// </summary>
    private void PadTitleBar()
    {
        if (!OperatingSystem.IsMacOS())
            TitleBar.Padding = new Thickness(12, 0, 12, 0);
        else
            TitleBar.Padding = WindowState == WindowState.FullScreen ? new Thickness(12, 0, 12, 0) : new Thickness(84, 0, 12, 0);
    }

    /// <summary>
    /// AppKit puts the traffic lights back wherever it likes on every resize, title change and
    /// change of key status, so they are re-centred each time, and once more when that has
    /// settled. Never in full screen: the
    /// lights live in AppKit's separate full-screen title bar there, and moving them would push
    /// them out of it.
    /// </summary>
    private void RecentreTrafficLights()
    {
        if (!OperatingSystem.IsMacOS() || WindowState == WindowState.FullScreen)
            return;

        MacUnifiedTitleBar.Apply(this, TitleBar.Height);

        trafficLightSettle ??= new DispatcherTimer(TimeSpan.FromMilliseconds(400), DispatcherPriority.Background, (_, _) =>
        {
            trafficLightSettle!.Stop();
            if (WindowState != WindowState.FullScreen)
                MacUnifiedTitleBar.Apply(this, TitleBar.Height);
        });
        trafficLightSettle.Stop();
        trafficLightSettle.Start();
    }

    /// <summary>AppKit moved the title bar container or the buttons; puts them back if they are
    /// out of place. Checked rather than applied outright, because putting them back is itself
    /// a frame change that is reported here.</summary>
    private void PutBackTrafficLights()
    {
        if (WindowState != WindowState.FullScreen && !MacUnifiedTitleBar.IsInPlace(this, TitleBar.Height))
            MacUnifiedTitleBar.Apply(this, TitleBar.Height);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (TitleBar is null)
            return;

        if (change.Property == WindowStateProperty)
        {
            PadTitleBar();
            RecentreTrafficLights();
        }
        else if (change.Property == TitleProperty || change.Property == IsActiveProperty)
        {
            // AppKit lays its title bar out again when the title is set (opening or closing a
            // file) and when the window gains or loses key status, putting the lights back.
            RecentreTrafficLights();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(MainWindowViewModel.ThemeMode))
            ApplyThemeMode(viewModel.ThemeMode);

        if (e.PropertyName is null or nameof(MainWindowViewModel.ContentFontMode))
            ApplyContentFontMode(viewModel.ContentFontMode);

        if (e.PropertyName is nameof(MainWindowViewModel.ShowsTabStrip))
            TabStrip.IsVisible = viewModel.ShowsTabStrip;

        if (e.PropertyName is nameof(MainWindowViewModel.ActiveTab))
            FollowActiveTab();
    }

    /// <summary>What is bound follows the tab by itself; this is the rest.</summary>
    private void FollowActiveTab()
    {
        tabOnShow.PropertyChanged -= OnTabPropertyChanged;
        tabOnShow = Tab;
        tabOnShow.PropertyChanged += OnTabPropertyChanged;

        FindBarControl.Show(Tab.FindTerm, Tab.FindStatus);
        ShowContentFontTip(viewModel.ContentFontMode);
#if DEBUG
        DetachInternalsInspector();
#endif

        // Once its view is there to take the focus and the strip has laid the tab out.
        Dispatcher.UIThread.Post(() =>
        {
            TabStrip.Reveal(Tab);
            TabView?.RestoreFocus();
        }, DispatcherPriority.Input);
    }

    private void OnSavedSourcesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(SavedSourceLibrary.Recent))
            EmptyState.SetRecent(savedSources.Recent);

        if (e.PropertyName is null or nameof(SavedSourceLibrary.Pinned))
            EmptyState.SetPinned(savedSources.Pinned);

        if (e.PropertyName is null or nameof(SavedSourceLibrary.HasKeptResponses))
            EmptyState.SetHasKeptResponses(savedSources.HasKeptResponses);
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentTabViewModel.CanChooseContentFont))
            ShowContentFontTip(viewModel.ContentFontMode);

        if (e.PropertyName is nameof(DocumentTabViewModel.FindTerm) or nameof(DocumentTabViewModel.FindStatus))
            FindBarControl.Show(Tab.FindTerm, Tab.FindStatus);

#if DEBUG
        if (e.PropertyName is null or nameof(DocumentTabViewModel.CurrentDocument))
            DetachInternalsInspector();
#endif
    }

    /// <summary>
    /// Acts on the command line once the window is up: opens what it names, or - when it asked
    /// for help, or could not be acted on, and there was no terminal to say so in (see Program) -
    /// says it here instead.
    /// </summary>
    public async Task OpenStartupAsync(StartupArguments startup)
    {
        log.Write($"OpenStartupAsync: paths=[{string.Join(", ", startup.Paths)}], lines={startup.Lines}, view={startup.View}, help={startup.ShowHelp}, error={startup.Error}");
        try
        {
            if (startup.ShowHelp)
            {
                await WhenOpenedAsync();
                await CommandLineDialog.ShowUsage(this);
                return;
            }

            if (startup.Error is { } error)
            {
                ToastService.Show(error);
                return;
            }

            await viewModel.OpenStartupAsync(startup);
        }
        catch (Exception ex)
        {
            log.Write($"OpenStartupAsync threw: {ex}");
        }
    }

    /// <summary>Completes once the window has opened - a dialog needs a visible owner.</summary>
    private Task WhenOpenedAsync()
    {
        if (IsVisible)
            return Task.CompletedTask;

        var opened = new TaskCompletionSource();
        void OnOpened(object? sender, EventArgs e)
        {
            Opened -= OnOpened;
            opened.TrySetResult();
        }

        Opened += OnOpened;
        return opened.Task;
    }

    /// <summary>Opens files the system handed over, each in a tab.</summary>
    public async Task OpenFilesAsync(IReadOnlyList<string> paths)
    {
        log.Write($"OpenFilesAsync: [{string.Join(", ", paths)}]");
        try
        {
            await viewModel.OpenPathsAsync(paths);
        }
        catch (Exception ex)
        {
            log.Write($"OpenFilesAsync threw: {ex}");
        }
    }

    /// <summary>
    /// Window-wide find shortcuts. Tunneling so they fire regardless of which control has
    /// focus (including the find bar's own TextBox, which never sees a handled event).
    /// </summary>
    /// <summary>
    /// Whether the focused element is somewhere the user types, so a window-wide shortcut that
    /// would act on the same keystroke (Ctrl+V opening the clipboard as a document) must leave it
    /// to the control. Every text entry in the app is a <see cref="TextBox"/> or hosts one.
    /// </summary>
    internal static bool TakesTypedText(IInputElement? focused) => focused is TextBox;

    /// <summary>
    /// Window-wide shortcuts a view may claim first. These bubble rather than tunnel, so they only
    /// reach the window when nothing under it handled the key: Ctrl/Cmd+L is a view's go-to
    /// entry where it has one (a path bar, the hex view's offset), and a new request elsewhere.
    /// </summary>
    private void OnUnclaimedKeyDown(object? sender, KeyEventArgs e)
    {
        bool cmdOrCtrl = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;

        // A new request, as a browser's address bar is reached.
        if (e.Key == Key.L && cmdOrCtrl)
        {
            _ = viewModel.NewRequestAsync();
            e.Handled = true;
        }
    }

    /// <summary>Ctrl/Cmd+T, W and 1-9 (9 being the last tab, as in a browser), and Ctrl+Tab.</summary>
    private bool HandleTabShortcut(KeyEventArgs e, bool cmdOrCtrl)
    {
        // Ctrl+Alt is AltGr, which types characters on many layouts.
        if (!cmdOrCtrl || (e.KeyModifiers & KeyModifiers.Alt) != 0)
            return false;

        bool shift = (e.KeyModifiers & KeyModifiers.Shift) != 0;
        switch (e.Key)
        {
            case Key.Tab when (e.KeyModifiers & KeyModifiers.Control) != 0:
                viewModel.CycleTab(shift ? -1 : 1);
                return true;
            case Key.T when !shift:
                viewModel.AddTab();
                return true;
            case Key.W when !shift:
                _ = viewModel.CloseTabAsync(Tab);
                return true;
            case Key.D9 when !shift:
                viewModel.ShowTabAt(viewModel.Tabs.Count - 1);
                return true;
            case >= Key.D1 and <= Key.D8 when !shift:
                viewModel.ShowTabAt(e.Key - Key.D1);
                return true;
            default:
                return false;
        }
    }

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        bool cmdOrCtrl = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;

        if (HandleTabShortcut(e, cmdOrCtrl))
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.S && cmdOrCtrl)
        {
            if (Tab.IsSaveAvailable)
            {
                _ = (e.KeyModifiers & KeyModifiers.Shift) != 0 ? Tab.SaveAsAsync() : Tab.SaveAsync();
                e.Handled = true;
            }

            return;
        }

        if (e.Key == Key.F && cmdOrCtrl)
        {
            if (Tab.IsFileOpen)
            {
                FindBarControl.FocusTerm();
                e.Handled = true;
            }

            return;
        }

        if (e.Key == Key.N && cmdOrCtrl)
        {
            _ = viewModel.NewDocumentAsync();
            e.Handled = true;
            return;
        }

        // Only while the empty state shows. This handler tunnels, so it sees the keystroke before
        // the focused control: with a document open Ctrl+V means "paste into it", and with the
        // request pane open it means "paste into the URL or the body" - never "replace what is
        // here". The empty state's button is the affordance that always works. Text input wins
        // even on the empty state: a focused text box (renaming a saved source) takes the paste.
        if (e.Key == Key.V && cmdOrCtrl && Tab.CanPasteAsNewDocument
            && !TakesTypedText(FocusManager?.GetFocusedElement()))
        {
            _ = viewModel.PasteAsync();
            e.Handled = true;
            return;
        }

#if DEBUG
        // Development only - the whole Diagnostics folder is excluded from the build outside
        // Debug (see Argonaut.csproj), so this shortcut cannot exist in a shipped binary.
        if (e.Key == Key.D && cmdOrCtrl && (e.KeyModifiers & KeyModifiers.Shift) != 0)
        {
            ShowInternalsInspector();
            e.Handled = true;
            return;
        }
#endif

        if (e.Key == Key.Escape && Tab.IsFileOpen)
        {
            // Escape is the way out of the raw editor's edit mode, and this handler tunnels -
            // it sees the key before the surface does. Dismissing the find bar also pulls focus
            // back to the content area, so handling it here while the user is typing would end
            // the edit session's focus as well as its mode.
            if (Tab.CurrentDocument is Features.Raw.RawViewModel { IsEditing: true } editing)
            {
                editing.SetEditing(false);
                e.Handled = true;
                return;
            }

            // The nearer thing to let go of goes first: a focused surface's selection, which
            // the surface clears itself.
            if (FocusManager?.GetFocusedElement() is Ui.Rows.RowSurface { ClaimsEscape: true })
                return;

            CloseFindBar();
            e.Handled = true;
            return;
        }

        if ((e.Key == Key.F3 || (e.Key == Key.G && cmdOrCtrl)) && Tab.IsFileOpen)
        {
            FindBarControl.RequestFind((e.KeyModifiers & KeyModifiers.Shift) != 0 ? -1 : 1);
            e.Handled = true;
        }
    }

#if DEBUG
    private Diagnostics.RawEditInspectorWindow? internalsInspector;

    /// <summary>
    /// Opens the raw editor's internals inspector, or brings the open one forward. Re-opened
    /// rather than re-targeted when the document has changed: a snapshot copies what it shows,
    /// so the old window is still readable, but it belongs to a document that is gone.
    /// </summary>
    private void ShowInternalsInspector()
    {
        if (Tab.CurrentDocument is not Features.Raw.RawViewModel raw)
        {
            ToastService.Show("Internals inspector: open a file in the raw viewer first.");
            return;
        }

        if (internalsInspector is { } open && open.IsVisible)
        {
            open.Activate();
            return;
        }

        internalsInspector = new Diagnostics.RawEditInspectorWindow(raw);
        internalsInspector.Closed += (_, _) => internalsInspector = null;
        internalsInspector.Show(this);
    }

    /// <summary>The inspector follows one document; when that document goes, it stops following
    /// rather than reading a view model that is being torn down.</summary>
    private void DetachInternalsInspector() => internalsInspector?.Detach();
#endif

    private void CloseFindBar()
    {
        Tab.StopFind();
        Tab.FindTerm = string.Empty;
        TabView?.FocusContent();
    }

    private void OnToggleTheme(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        viewModel.ToggleTheme();
    }

    private void ApplyThemeMode(ThemeMode mode)
    {
        Application.Current!.RequestedThemeVariant = mode switch
        {
            ThemeMode.Light => ThemeVariant.Light,
            ThemeMode.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };

        ThemeToggleIcon.Data = this.FindResource(mode switch
        {
            ThemeMode.Light => "Icon.ThemeLight",
            ThemeMode.Dark => "Icon.ThemeDark",
            _ => "Icon.ThemeSystem"
        }) as Geometry;

        ToolTip.SetTip(ThemeToggleButton, mode switch
        {
            ThemeMode.Light => "Theme: Light (click for Dark)",
            ThemeMode.Dark => "Theme: Dark (click to follow System)",
            _ => "Theme: System (click for Light)"
        });
    }

    private void OnToggleContentFont(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        viewModel.ToggleContentFont();
    }

    /// <summary>
    /// Repoints the AppContentFontFamily application resource at the mono or sans family.
    /// Content views consume it via DynamicResource, so replacing the entry re-fonts them
    /// all live — the same mechanism the theme brushes use.
    /// </summary>
    private void ApplyContentFontMode(ContentFontMode mode)
    {
        var app = Application.Current!;
        string sourceKey = mode == ContentFontMode.SansSerif ? "AppSansFontFamily" : "AppMonoFontFamily";
        app.Resources["AppContentFontFamily"] = app.Resources[sourceKey];
        ShowContentFontTip(mode);
    }

    private void ShowContentFontTip(ContentFontMode mode)
        => ToolTip.SetTip(FontToggleButton, !Tab.CanChooseContentFont
            ? "This view is always monospaced - the content font applies to the other views"
            : mode == ContentFontMode.SansSerif
                ? "Content font: Sans-serif (click for Monospace)"
                : "Content font: Monospace (click for Sans-serif)");

    private void OnNewTab(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => viewModel.AddTab();

    private async void OnCloseFile(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await viewModel.CloseTabAsync(Tab);
    }

    private async void OnSaveFile(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await Tab.SaveOrSaveAsAsync();
    }

    /// <summary>
    /// The line-ending indicator's menu: LF and CRLF, the one the next save writes checked. Built
    /// when clicked rather than bound, so it shows what is true at that moment; a menu item's click
    /// is not a selection commit, so acting on it at once is safe.
    /// </summary>
    private void OnLineEndingClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var menu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedRight };
        foreach (var (style, name) in new[] { (LineEndingStyle.Lf, "LF"), (LineEndingStyle.CrLf, "CRLF") })
        {
            var item = new MenuItem
            {
                Header = name,
                ToggleType = MenuItemToggleType.Radio,
                IsChecked = Tab.SavedLineEnding == style,
            };
            item.Click += (_, _) => Tab.ConvertLineEndings(style);
            menu.Items.Add(item);
        }

        menu.ShowAt(LineEndingButton);
    }

    private async void OnSaveFileAs(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await Tab.SaveAsAsync();
    }

    /// <summary>
    /// Asks where to save <paramref name="current"/>, starting beside its file and under its name
    /// when it has one. The picker asks about overwriting an existing file itself.
    /// </summary>
    private async Task<string?> PickSaveDestinationAsync(IByteOrigin current)
    {
        var options = new FilePickerSaveOptions
        {
            Title = "Save as",
            SuggestedFileName = DocumentExport.SuggestedFileName(current),
            ShowOverwritePrompt = true,
        };

        if (current.Locator is FileLocator file && System.IO.Path.GetDirectoryName(file.Path) is { } folder)
            options.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(folder);

        var picked = await StorageProvider.SaveFilePickerAsync(options);
        return picked?.TryGetLocalPath();
    }

    private async Task<string?> PickCopyDestinationAsync(string suggestedFileName)
    {
        var picked = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save a copy as",
            SuggestedFileName = suggestedFileName,
            ShowOverwritePrompt = true,
        });
        return picked?.TryGetLocalPath();
    }

    // Set once the user has dealt with unsaved changes, so the Close that follows goes through.
    private bool closeAgreed;

    /// <summary>
    /// Closing the window would drop unsaved edits, so it is held while the user is asked -
    /// Avalonia's close cannot wait on a dialog, so this cancels it and closes again once the
    /// answer allows. A save still running holds the close outright: it is part way through
    /// swapping the user's file.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || this.closeAgreed)
            return;

        if (viewModel.IsSaving)
        {
            e.Cancel = true;
            ToastService.Show("Wait for the save to finish.");
            return;
        }

        if (!viewModel.HasUnsavedWork)
            return;

        e.Cancel = true;
        _ = CloseAfterResolvingUnsavedChangesAsync();
    }

    private async Task CloseAfterResolvingUnsavedChangesAsync()
    {
        if (!await viewModel.MayLetGoOfAllAsync("quitting"))
            return;

        this.closeAgreed = true;
        Close();
    }

    private void OnToggleEscaped(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _ = Tab.ToggleEscapedAsync();

    private void OnOpenWholeFile(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => _ = Tab.OpenWholeFileAsync();

    private async void OnShowAbout(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        await AboutDialog.ShowAbout(this, updateSettings, launcher);
    }

    /// <summary>
    /// Silent, throttled startup check: no toast/dialog when there's nothing new, so a normal
    /// launch is undisturbed. Errors (offline, rate-limited, etc.) are swallowed here since
    /// there's no user action driving this check to report failure against.
    /// </summary>
    private async Task CheckForUpdatesOnStartupAsync()
    {
        if (updateService is not { IsInstalled: true } updates || !updates.ShouldCheckOnStartup())
            return;

        updates.RecordStartupCheck();

        UpdateInfo? info;
        try
        {
            info = await updates.CheckForUpdatesAsync();
        }
        catch
        {
            return;
        }

        if (info is not null)
            await OfferUpdateAsync(updates, info);
    }

    private async void OnCheckForUpdates(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (updateService is not { IsInstalled: true } updates)
        {
            ToastService.Show("Auto-update isn't available for this build");
            return;
        }

        UpdateInfo? info;
        try
        {
            info = await updates.CheckForUpdatesAsync();
        }
        catch (Exception ex)
        {
            ToastService.Show($"Update check failed: {ex.Message}");
            return;
        }

        if (info is null)
        {
            ToastService.Show("You're up to date");
            return;
        }

        await OfferUpdateAsync(updates, info);
    }

    /// <summary>
    /// Shared confirm-download-restart flow, driven either by the silent startup check or the
    /// manual toolbar button. Declining either prompt just leaves the update for next time
    /// (re-offered on the next check) rather than tracking a separate "staged" state.
    /// </summary>
    private async Task OfferUpdateAsync(UpdateService updates, UpdateInfo info)
    {
        string version = info.TargetFullRelease.Version.ToString();

        bool download = await ConfirmDialog.Show(
            this, $"Update available (v{version}). Download and install now?", "Download");
        if (!download)
            return;

        try
        {
            await updates.DownloadUpdatesAsync(
                info, progress => ToastService.Show($"Downloading update... {progress}%"));
        }
        catch (Exception ex)
        {
            ToastService.Show($"Update download failed: {ex.Message}");
            return;
        }

        bool restart = await ConfirmDialog.Show(
            this, $"Update downloaded (v{version}). Restart Argonaut now to apply it?", "Restart");
        if (restart && await viewModel.MayLetGoOfAllAsync("restarting"))
        {
            // Velopack ends the process without the app's Exit, which is where settings are saved.
            settings.Save();
            updates.ApplyUpdatesAndRestart(info);
        }
    }

    private void OnOpenLogFolder(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        this.openLogFolder?.Invoke();
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Items.Count > 0 ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var paths = (e.DataTransfer.TryGetFiles() ?? []).Select(static file => file.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count > 0)
            await viewModel.OpenPathsAsync(paths);
    }

    private async void OnCompareFile(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var path = await filePicker.PickFileAsync("Choose the JSON file to compare with", showsHiddenFiles: false);
        if (path is null)
            return;

        await Tab.CompareWithAsync(path);
    }

    /// <param name="startFolder">Where the picker opens, or null for the platform's default.</param>
    private async Task BrowseForFile(string? startFolder = null)
    {
        var path = await filePicker.PickFileAsync("Open JSON, NDJSON, CSV, or TSV file", startFolder);
        if (path is null)
            return;

        await viewModel.OpenPathAsync(path);
    }

    private DispatcherTimer? progressTimer;

    private void OnWorkStarted(object? sender, ProgressEntry e) => StartProgressTicks();

    /// <summary>
    /// Drives the progress board's show/hide rules while it has anything to decide - pending,
    /// shown or fading - and stops once it has not, so an idle app runs no timer.
    /// </summary>
    private void StartProgressTicks()
    {
        progressTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, OnProgressTick);
        progressTimer.Start();
    }

    private void OnProgressTick(object? sender, EventArgs e)
    {
        var board = Tab.Progress;
        board.Tick();
        if (!board.HasWork)
            progressTimer!.Stop();
    }

    private void OnStopProgress(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ProgressEntry entry)
            entry.RequestStop();
    }

    private void ShowToast(string message) => ShowToast(message, action: null);

    /// <summary>
    /// Shows <paramref name="message"/> - with <paramref name="action"/>, as a toast that can be
    /// clicked and stays up long enough to be read and acted on. A plain toast cannot be clicked,
    /// so it never gets in the way of what is under it.
    /// </summary>
    private void ShowToast(string message, ToastAction? action)
    {
        ToastText.Text = message;
        toastAction = action;
        ToastActionButton.Content = action?.Label;
        ToastActionButton.IsVisible = action is not null;
        ToastBorder.IsHitTestVisible = action is not null;
        ToastBorder.IsVisible = true;

        toastTimer ??= new DispatcherTimer();
        toastTimer.Interval = TimeSpan.FromSeconds(action is null ? 1.5 : 6);
        toastTimer.Stop();
        toastTimer.Tick -= OnToastTimerTick;
        toastTimer.Tick += OnToastTimerTick;
        toastTimer.Start();
    }

    private void OnToastTimerTick(object? sender, EventArgs e)
    {
        toastTimer!.Stop();
        ToastBorder.IsVisible = false;
        toastAction = null;
    }

    private void OnNewRequest(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => _ = viewModel.NewRequestAsync();

    private void OnToastActionClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var action = toastAction;
        toastTimer?.Stop();
        ToastBorder.IsVisible = false;
        toastAction = null;
        action?.Run();
    }
}
