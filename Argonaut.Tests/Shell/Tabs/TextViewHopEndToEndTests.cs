using System.Text;
using Argonaut.Engine.Bytes;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Hints;
using Argonaut.Engine.Settings;
using Argonaut.Features.Hex;
using Argonaut.Features.Json;
using Argonaut.Features.Json.ArrayTable;
using Argonaut.Features.Raw;
using Argonaut.Shell;
using Argonaut.Shell.Tabs;
using Argonaut.Tests.Support;

namespace Argonaut.Tests.Shell.Tabs;

/// <summary>A switch to the text view and back through the real view models the catalog builds -
/// no fakes between the shell and the documents.</summary>
public sealed class TextViewHopEndToEndTests
{
    [Fact]
    public async Task SwitchToTextAndBack_CarriesTheCaret()
    {
        var sb = new StringBuilder("{\"items\": [\n");
        for (int i = 0; i < 3000; i++)
            sb.Append(i == 0 ? "" : ",\n").Append($"  {{\"id\": {i}, \"name\": \"item{i}\"}}");
        sb.Append("\n]}\n");
        string json = sb.ToString();
        string path = Path.Combine(Path.GetTempPath(), $"hop-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);

        var shell = new DocumentTabViewModel(SettingsStore.InMemory(), TestSchemas.Catalog(), _ => Task.FromResult(true));
        try
        {
            await shell.OpenPathAsync(path);
            var jsonDoc = Assert.IsType<JsonViewModel>(shell.CurrentDocument);
            await jsonDoc.IndexingTask;

            await shell.SwitchViewAsync(FileTypeDetector.FileKind.Unidentified);
            var raw = Assert.IsType<RawViewModel>(shell.CurrentDocument);
            await raw.IndexingTask;

            long target = json.IndexOf("\"item2500\"", StringComparison.Ordinal) + 3;
            await raw.JumpToByteOffsetAsync(target);
            Assert.Equal(ByteRange.At(target), raw.SelectedByteRange);

            await shell.SwitchViewAsync(FileTypeDetector.FileKind.Json);
            var back = Assert.IsType<JsonViewModel>(shell.CurrentDocument);

            // The first JSON view's structure was kept, so this one opens complete and the caret is
            // ready to show at once; the view then resolves it to a row
            // (JsonByteRangeNavigationTests).
            Assert.True(back.IndexingTask.IsCompletedSuccessfully);
            Assert.Equal(target, back.PendingReveal);
        }
        finally
        {
            await shell.CloseFileAsync();
            File.Delete(path);
        }
    }

    /// <summary>A document's requests to leave it go to the shell that loaded it, and no other.</summary>
    [Fact]
    public async Task ADocumentsRequests_ReachOnlyTheShellThatLoadedIt()
    {
        byte[] json = Encoding.UTF8.GetBytes("""{"items": [1, 2, 3]}""");
        DocumentTabViewModel Shell() => new(SettingsStore.InMemory(), TestSchemas.Catalog(), _ => Task.FromResult(true));
        var asked = Shell();
        var other = Shell();
        try
        {
            await asked.OpenBytesAsync(json, "asked.json", "a document");
            await other.OpenBytesAsync(json, "other.json", "a document");
            var untouched = other.CurrentDocument;

            var document = Assert.IsType<JsonViewModel>(asked.CurrentDocument);
            await document.IndexingTask;
            document.RequestArrayTable("{\"items\": ".Length);
            await HeadlessUi.WaitUntilAsync(() => asked.CurrentDocument is JsonArrayTableViewModel);

            await asked.SwitchViewAsync(FileTypeDetector.FileKind.Json);
            Assert.IsType<JsonViewModel>(asked.CurrentDocument).ShowOffsetInText(0);
            await HeadlessUi.WaitUntilAsync(() => asked.CurrentDocument is RawViewModel);

            Assert.IsType<RawViewModel>(asked.CurrentDocument)
                .OpenDecodedValue(new ExpandedValue(ExpandedKind.Json, json, "decoded"));
            await HeadlessUi.WaitUntilAsync(() => asked.FileName == "decoded");

            Assert.Same(untouched, other.CurrentDocument);
            Assert.Equal("other.json", other.FileName);
        }
        finally
        {
            await asked.CloseFileAsync();
            await other.CloseFileAsync();
        }
    }

    [Fact]
    public async Task SwitchToHexAndBack_CarriesTheSelection()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 5000; i++)
            sb.Append($"line {i}\n");
        string text = sb.ToString();
        string path = Path.Combine(Path.GetTempPath(), $"hop-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, text);

        // Switching back from Hex starts the shell's line-ending count, which close cancels but does
        // not join; a fake keeps that background read of the file from racing the delete below on
        // Windows.
        var shell = new DocumentTabViewModel(SettingsStore.InMemory(), TestSchemas.Catalog(), _ => Task.FromResult(true),
            lineEndings: new FakeLineEndingDetector());
        try
        {
            await shell.OpenPathAsync(path, FileTypeDetector.FileKind.Unidentified);
            var raw = Assert.IsType<RawViewModel>(shell.CurrentDocument);
            await raw.IndexingTask;

            long target = text.IndexOf("line 4000", StringComparison.Ordinal);
            await raw.RevealByteRangeAsync(new ByteRange(target, 9));

            await shell.SwitchViewAsync(FileTypeDetector.FileKind.Hex);
            var hex = Assert.IsType<HexViewModel>(shell.CurrentDocument);
            Assert.Equal(new ByteRange(target, 9), hex.SelectedByteRange);
            Assert.Equal(target, hex.Cursor.Caret!.Value.Byte);

            hex.Cursor.Place(target + 2);
            await shell.SwitchViewAsync(FileTypeDetector.FileKind.Unidentified);
            var back = Assert.IsType<RawViewModel>(shell.CurrentDocument);
            await back.IndexingTask;
            Assert.Equal(ByteRange.At(target + 2), back.SelectedByteRange);
        }
        finally
        {
            await shell.CloseFileAsync();
            File.Delete(path);
        }
    }
}
