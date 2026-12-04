using System.Text;
using Argonaut.Shell.Files;
using Argonaut.Tests.Support;

namespace Argonaut.Tests.Shell.Files;

/// <summary>The shell's side of a view saving a file it writes itself: the picker's answer, the
/// write into it, and no half-written file left when the write fails.</summary>
public sealed class PickedFileExportTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "ArgonautTests", Guid.NewGuid().ToString("N"));

    public PickedFileExportTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); }
        catch { /* best-effort test cleanup */ }
    }

    [Fact]
    public async Task TheWrite_GoesToThePickedFile_OfferedUnderTheSuggestedName()
    {
        string destination = Path.Combine(root, "table.md");
        string? offered = null;
        var export = new PickedFileExport(name => { offered = name; return Task.FromResult<string?>(destination); }, new RecordingDiagnosticLog());

        await export.SaveAsync("people.md", output => output.Write("| a |\n"u8));

        Assert.Equal("people.md", offered);
        Assert.Equal("| a |\n", File.ReadAllText(destination, Encoding.UTF8));
    }

    [Fact]
    public async Task ACancelledPicker_WritesNothing()
    {
        bool wrote = false;
        var export = new PickedFileExport(_ => Task.FromResult<string?>(null), new RecordingDiagnosticLog());

        await export.SaveAsync("people.md", _ => wrote = true);

        Assert.False(wrote);
    }

    [Fact]
    public async Task AWriteThatFails_LeavesNoFile_AndIsLogged()
    {
        string destination = Path.Combine(root, "table.md");
        var log = new RecordingDiagnosticLog();
        var export = new PickedFileExport(_ => Task.FromResult<string?>(destination), log);

        await export.SaveAsync("people.md", output =>
        {
            output.Write("| partial"u8);
            throw new IOException("disk full");
        });

        Assert.False(File.Exists(destination));
        Assert.Contains(log.Lines, line => line.Contains("disk full"));
    }
}
