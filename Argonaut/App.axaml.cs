using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Locations;
using Argonaut.Engine.Logging;
using Argonaut.Engine.Saving;
using Argonaut.Engine.Settings;
using Argonaut.Engine.Transforms;
using Argonaut.Features.Hex.Structs;
using Argonaut.Features.Json.Schema;
using Argonaut.Engine.Http;
using Argonaut.Shell;
using Argonaut.Shell.Files;
using Argonaut.Shell.Sealing;
using Argonaut.Shell.CommandLine;
using Argonaut.Shell.Launching;
using Argonaut.Shell.Updates;
using Argonaut.Ui.Launching;

namespace Argonaut;

public partial class App : Application
{
    private MainWindow? mainWindow;

    // Program owns the log, so a crash before this exists is recorded too.
    private readonly IDiagnosticLog log;

    // macOS re-signals each CLI-launched path as its own IActivatableLifetime.Activated /
    // FileActivatedEventArgs on top of argv - one event per path, fired moments after this
    // process starts. Left unfiltered, those duplicate events race the argv-driven open in
    // DocumentTabViewModel (both sides bump openRequest / currentFilePath concurrently) and
    // the window never finishes coming up. Paths handled from desktop.Args are recorded here
    // and each is consumed (removed) the first time a matching Activated event arrives, so
    // only genuine later "Open With" activations reach OpenFilesAsync.
    private readonly HashSet<string> startupArgPaths = new(StringComparer.OrdinalIgnoreCase);

    public App(IDiagnosticLog log)
    {
        this.log = log;
    }

    /// <summary>For Avalonia's runtime XAML loader and the designer, which construct the app
    /// themselves; they keep no log. The app itself is built by <c>Program</c>, with its log.</summary>
    public App()
        : this(NullDiagnosticLog.Instance)
    {
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    /// <summary>
    /// Ends the process from .NET when macOS asked the app to quit - Quit in the Dock or the menu,
    /// or logging out. Left to itself, AppKit calls C's <c>exit</c> once the app agrees to go, which
    /// takes the runtime down before it has shut down: Avalonia's native library then calls back
    /// into it as it is unloaded, and the runtime aborts - "quit unexpectedly", on every quit.
    /// <see cref="Environment.Exit"/> shuts the runtime down first. Subscribe this after anything
    /// else that acts on <c>Exit</c>: nothing after it runs. Closing the window does not come this
    /// way; <c>Main</c> returns.
    /// </summary>
    private static void EndProcessOnceQuit(IClassicDesktopStyleApplicationLifetime desktop)
    {
        bool quitRequested = false;
        desktop.ShutdownRequested += (_, _) => quitRequested = true;
        desktop.Exit += (_, e) =>
        {
            if (quitRequested)
                Environment.Exit(e.ApplicationExitCode);
        };
    }

    /// <summary>
    /// Loads the bold of the monospaced font before anything asks for its semibold, which it does
    /// not have. Avalonia 12.1 then answers every semibold request with the one bold; with no bold
    /// loaded it makes a new font for each - every table header laid out, every schema label drawn -
    /// and never lets go of it, at about 120 KB a time. The tabs measurement (TabsBaseline) shows
    /// it as memory kept after closing tables.
    /// </summary>
    private void LoadMonoBold()
    {
        if (Resources["AppMonoFontFamily"] is FontFamily mono)
            FontManager.Current.TryGetGlyphTypeface(new Typeface(mono, weight: FontWeight.Bold), out _);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        log.Write($"OnFrameworkInitializationCompleted: ApplicationLifetime={ApplicationLifetime?.GetType().Name}");
        LoadMonoBold();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // The composition root: where every file location and OS action is decided, then
            // handed down to what uses it.
            var settings = SettingsStore.Open(AppDataPaths.SettingsFile, AppDataPaths.SettingsSeedFile);
            desktop.Exit += (_, _) => settings.Save();
            if (OperatingSystem.IsMacOS())
                EndProcessOnceQuit(desktop);

            var launcher = SystemLaunchers.ForThisBuild();
            var schemaCatalog = new JsonSchemaCatalog(JsonSchemaCatalog.BundledDirectoryBesideApp, AppDataPaths.SchemasDirectory,
                revealDirectory: launcher.ShowFolder);

            var recipes = new RecipeFolderStore(RecipeFolderStore.BundledDirectoryBesideApp, AppDataPaths.RecipesDirectory);
            var structDefinitions = new StructDefinitionFolderStore(AppDataPaths.StructDefinitionsDirectory, launcher.ShowFolder);

            // Sealed blocks replaced these unsealed path lists; dropping them is what keeps the
            // paths out of settings.json now that their replacements are sealed.
            settings.Forget("recentFiles");
            settings.Forget("favouriteFiles");
            settings.Forget("schemaBindings");

            var window = new MainWindow(settings, schemaCatalog, log, OpenLogFolderAction(launcher),
                ConfigLocationSource.ForCurrentPlatform(), recipes, launcher,
                SettingsSealers.ForThisPlatform(AppDataPaths.SealingKeyFile), FileAccesses.ForThisPlatform(),
                new ResponseDownloader(new HttpClientFetcher(new System.Net.Http.HttpClient()), AppDataPaths.ResponsesDirectory),
                new ResponseStore(AppDataPaths.ResponsesDirectory),
                OpenedCopies(),
                structDefinitions,
                new DecodedFileStore(AppDataPaths.UnescapedDirectory),
                new UpdateService(settings.Get<UpdateSettings>(),
                    new GitHubReleaseNotes(new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) })));
            mainWindow = window;
            desktop.MainWindow = window;

            log.Write($"desktop.Args = [{string.Join(", ", desktop.Args ?? [])}]");

            // Each positional path opens in a tab, except that two JSON files open as a comparison
            // (see MainWindowViewModel.OpenPathsAsync). --lines/--bytes/--filter/--view shape how the first opens. Program has already answered
            // --help and a bad command line wherever there was a terminal to answer in; one that
            // reaches here is shown in the window (see MainWindow.OpenStartupAsync).
            var startup = StartupArguments.Parse(desktop.Args ?? []);

            // The filter file is a file argument too, which macOS re-signals like the others -
            // and opening it as a document would replace the selection it describes.
            foreach (var arg in startup.FilterPath is { } filter ? [.. startup.Paths, filter] : startup.Paths)
            {
                try { startupArgPaths.Add(Path.GetFullPath(arg)); }
                catch { /* malformed path - let OpenPathsAsync reject it normally */ }
            }

            if (startup.Paths.Count > 0 || startup.ShowHelp || startup.Error is not null)
                _ = window.OpenStartupAsync(startup);
        }

        // macOS launches "Open With" via a document-open activation event rather than argv.
        // IActivatableLifetime is NOT implemented by ClassicDesktopStyleApplicationLifetime
        // (Application.ApplicationLifetime) - it's a separate optional platform feature.
        var activatable = this.TryGetFeature<IActivatableLifetime>();
        log.Write($"TryGetFeature<IActivatableLifetime> = {activatable?.GetType().FullName ?? "<null>"}");
        if (activatable is not null)
        {
            activatable.Activated += OnActivated;
            log.Write("Subscribed to IActivatableLifetime.Activated");
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>What the status bar's log-folder button does: Debug builds only, since no other
    /// build writes a log. Creates the folder first, because the log's writer creates it in the
    /// background and may not have got there yet.</summary>
    /// <summary>The exporter the binary view saves and opens through, with what an earlier run
    /// staged for opening in another app cleared.</summary>
    private static OriginExporter OpenedCopies()
    {
        var exporter = new OriginExporter(AppDataPaths.OpenedDirectory);
        exporter.Sweep();
        return exporter;
    }

    private static Action? OpenLogFolderAction(ISystemLauncher launcher)
    {
#if DEBUG
        return () =>
        {
            string folder = Path.GetDirectoryName(AppDataPaths.DebugLogFile)!;
            Directory.CreateDirectory(folder);
            launcher.ShowFolder(folder);
        };
#else
        return null;
#endif
    }

    private void OnActivated(object? sender, ActivatedEventArgs e)
    {
        log.Write($"OnActivated: kind={e.GetType().Name}");

        if (mainWindow is null || e is not FileActivatedEventArgs fileArgs)
            return;

        log.Write($"FileActivatedEventArgs.Files.Count = {fileArgs.Files.Count}");

        var paths = new List<string>();
        foreach (var file in fileArgs.Files)
        {
            if (file.TryGetLocalPath() is not { } path)
                continue;

            if (startupArgPaths.Remove(Path.GetFullPath(path)))
                log.Write($"OnActivated: ignoring duplicate of startup arg '{path}'");
            else
                paths.Add(path);
        }

        if (paths.Count > 0)
            _ = mainWindow.OpenFilesAsync(paths);
    }
}