using System;
using System.IO;
using System.Threading.Tasks;
using Argonaut.Engine.Logging;
using Argonaut.Features.Csv.Markdown;
using Argonaut.Ui.Notifications;

namespace Argonaut.Shell.Files;

/// <summary>
/// The shell's side of <see cref="IExportDestination"/>: the save picker, then the write on the
/// background into the file chosen. The file is written in place rather than staged beside it,
/// because a sandboxed app may write only the file the picker granted; a write that fails deletes
/// what it had written, and a toast says how it went.
/// </summary>
public sealed class PickedFileExport(Func<string, Task<string?>> pickDestination, IDiagnosticLog log) : IExportDestination
{
    public async Task SaveAsync(string suggestedFileName, Action<Stream> write)
    {
        string? destination = await pickDestination(suggestedFileName);
        if (destination is null)
            return;

        string name = Path.GetFileName(destination);
        try
        {
            await Task.Run(() =>
            {
                using var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1, FileOptions.SequentialScan);
                write(file);
            });
            ToastService.Show($"Saved {name}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log.Write($"Export: writing {destination} failed: {ex}");
            TryDelete(destination);
            ToastService.Show($"Couldn't save {name}: {ex.Message}");
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Write($"Export: removing the partial {path} failed: {ex}");
        }
    }
}
