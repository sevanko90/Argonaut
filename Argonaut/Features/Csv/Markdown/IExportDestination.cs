using System;
using System.IO;
using System.Threading.Tasks;

namespace Argonaut.Features.Csv.Markdown;

/// <summary>
/// Where a view saves a file it writes itself, such as the CSV view's Markdown table. The shell
/// implements it: asking where to save is its business, and so is reporting how it went, so the
/// view only says what to call the file and how to write it.
/// </summary>
public interface IExportDestination
{
    /// <summary>
    /// Asks where to save, offering <paramref name="suggestedFileName"/>, then runs
    /// <paramref name="write"/> into the file off the UI thread. Nothing happens when the user
    /// cancels the picker. A write that fails leaves no file behind, and the failure is reported
    /// here, never thrown to the view.
    /// </summary>
    Task SaveAsync(string suggestedFileName, Action<Stream> write);
}
