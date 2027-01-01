using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Http;
using Argonaut.Engine.Logging;
using Argonaut.Engine.Saving;
using Argonaut.Engine.Settings;
using Argonaut.Features.Json.Schema;
using Argonaut.Shell;
using Argonaut.Shell.CommandLine;
using Argonaut.Shell.Dialogs;
using Argonaut.Shell.Files;
using Argonaut.Shell.Sources;
using Argonaut.Shell.Tabs;
using Argonaut.Ui.Documents;
using Argonaut.Ui.Documents.Navigation;
using Argonaut.Ui.Documents.Numbering;
using Argonaut.Ui.Launching;
using Argonaut.Ui.Progress;

namespace Argonaut.Tests.Support;

/// <summary>What a window's tabs share, for a test that opens more than one.</summary>
internal sealed class SharedTabState
{
    public SharedTabState(ISettingsStore settings, ResponseStore? responseStore = null, IFileAccess? fileAccess = null,
        ISystemLauncher? launcher = null, Func<string, Task<string?>>? pickCopyDestination = null, ISettingsSealer? settingsSealer = null,
        IDiagnosticLog? log = null)
    {
        Settings = settings;
        LineNumbers = new LineNumberingPreference(settings.Get<LineNumberingSettings>());
        SavedSources = new SavedSourceLibrary(new SavedSourceStore(settings.Get<SavedSourcesBlock>(), settingsSealer), Tabs,
            responseStore, fileAccess, launcher, pickCopyDestination, log);
    }

    public ISettingsStore Settings { get; }

    public OpenTabs Tabs { get; } = new();

    public LineNumberingPreference LineNumbers { get; }

    public SavedSourceLibrary SavedSources { get; }
}

/// <summary>Builds a tab with everything it shares made for it alone, unless the test gives it
/// <c>shared</c> state.</summary>
internal static class TestTabs
{
    public static DocumentTabViewModel Create(ISettingsStore settings, JsonSchemaCatalog schemaCatalog,
        Func<Task<byte[]?>>? readClipboardBytes = null, DocumentTabViewModel.DocumentLoader? documentLoader = null,
        Func<IByteOrigin, Task<string?>>? pickSaveDestination = null,
        Func<string, Task<UnsavedChangesChoice>>? askAboutUnsavedChanges = null,
        Func<string, Task>? reportFailure = null,
        ProgressBoard? progressBoard = null,
        IDiagnosticLog? log = null,
        ISelectionFilterFiles? filterFiles = null,
        ISystemLauncher? launcher = null,
        ILineEndingDetector? lineEndings = null,
        ISettingsSealer? settingsSealer = null,
        IFileAccess? fileAccess = null,
        ResponseDownloader? responseDownloader = null,
        Func<RequestSaveQuestion, Task<RequestSaveChoice>>? askAboutRequest = null,
        Func<FileTypeDetector.FileKind, IByteOrigin, Task<IDocumentViewModel>>? hostedDocumentLoader = null,
        ResponseStore? responseStore = null,
        Func<string, Task<string?>>? pickCopyDestination = null,
        DecodedFileStore? decodedFiles = null,
        Action<OpenDocumentRequest>? openInNewTab = null,
        SharedTabState? shared = null)
    {
        shared ??= new SharedTabState(settings, responseStore, fileAccess, launcher, pickCopyDestination, settingsSealer, log);
        var views = documentLoader is null ? new DocumentViewCatalog(settings, schemaCatalog, shared.LineNumbers, launcher: launcher) : null;
        return new DocumentTabViewModel(settings, shared.SavedSources, shared.LineNumbers, shared.Tabs, views,
            readClipboardBytes: readClipboardBytes,
            documentLoader: documentLoader,
            pickSaveDestination: pickSaveDestination,
            askAboutUnsavedChanges: askAboutUnsavedChanges,
            reportFailure: reportFailure,
            progressBoard: progressBoard,
            log: log,
            filterFiles: filterFiles,
            lineEndings: lineEndings,
            responseDownloader: responseDownloader,
            askAboutRequest: askAboutRequest,
            hostedDocumentLoader: hostedDocumentLoader,
            decodedFiles: decodedFiles,
            openInNewTab: openInNewTab);
    }
}
