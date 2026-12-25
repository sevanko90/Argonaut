using System.Text;
using Argonaut.Engine.Detection;
using Argonaut.Engine.Progress;
using Argonaut.Features.Csv;
using Argonaut.Features.Hex;
using Argonaut.Features.Json;
using Argonaut.Features.NdJson;
using Argonaut.Features.Raw;
using Argonaut.Features.Xml;
using Argonaut.Shell;
using Argonaut.Tests.Support;
using Argonaut.Ui.Documents;
using Avalonia.Headless.XUnit;

namespace Argonaut.Tests.Shell;

/// <summary>
/// Verifies the catalog's kind -> view model mapping (derived by probing
/// <see cref="IDocumentViewModel.CanHandleFileType"/>, not restated) covers every switchable
/// <see cref="FileTypeDetector.FileKind"/> exactly once, and that CSV/TSV route through the
/// same <see cref="CsvViewModel"/> with the correct delimiter.
/// </summary>
public class DocumentViewCatalogTests
{
    private static string WriteTempFile(string content)
    {
        string path = Path.GetTempFileName();
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(content));
        return path;
    }

    [Fact]
    public void Options_CoversEveryKindExceptUnknown()
    {
        var kinds = DocumentViewCatalog.Options.Select(o => o.Kind).ToList();

        Assert.DoesNotContain(FileTypeDetector.FileKind.Unknown, kinds);
        Assert.Contains(FileTypeDetector.FileKind.Json, kinds);
        Assert.Contains(FileTypeDetector.FileKind.Ndjson, kinds);
        Assert.Contains(FileTypeDetector.FileKind.Csv, kinds);
        Assert.Contains(FileTypeDetector.FileKind.Tsv, kinds);
        Assert.Contains(FileTypeDetector.FileKind.Xml, kinds);
        Assert.Contains(FileTypeDetector.FileKind.Unidentified, kinds);
        Assert.Contains(FileTypeDetector.FileKind.Hex, kinds);
        Assert.Contains(FileTypeDetector.FileKind.Image, kinds);
        Assert.Equal(8, kinds.Count);
    }

    [Fact]
    public void Options_DisplayNames_AreHumanReadable()
    {
        var byKind = DocumentViewCatalog.Options.ToDictionary(o => o.Kind, o => o.DisplayName);

        Assert.Equal("JSON", byKind[FileTypeDetector.FileKind.Json]);
        Assert.Equal("NDJSON", byKind[FileTypeDetector.FileKind.Ndjson]);
        Assert.Equal("CSV", byKind[FileTypeDetector.FileKind.Csv]);
        Assert.Equal("TSV", byKind[FileTypeDetector.FileKind.Tsv]);
        Assert.Equal("Raw text", byKind[FileTypeDetector.FileKind.Unidentified]);
        Assert.Equal("XML", byKind[FileTypeDetector.FileKind.Xml]);
        Assert.Equal("Hex", byKind[FileTypeDetector.FileKind.Hex]);
        Assert.Equal("Image", byKind[FileTypeDetector.FileKind.Image]);
    }

    [Fact]
    public void Options_ListTheTreesFirst()
        => Assert.Equal(["JSON", "NDJSON", "XML", "CSV", "TSV", "Raw text", "Hex", "Image"], DocumentViewCatalog.Options.Select(o => o.DisplayName).ToList());

    // On the UI thread, as the app loads and closes documents: a view model reads its mapping there
    // after an await, which is safe only because closing cannot happen meanwhile. Without one, the
    // close below could release the mapping under that read and take the test process down.
    [AvaloniaTheory]
    [InlineData(FileTypeDetector.FileKind.Json, typeof(JsonViewModel))]
    [InlineData(FileTypeDetector.FileKind.Ndjson, typeof(NdJsonViewModel))]
    [InlineData(FileTypeDetector.FileKind.Csv, typeof(CsvViewModel))]
    [InlineData(FileTypeDetector.FileKind.Tsv, typeof(CsvViewModel))]
    [InlineData(FileTypeDetector.FileKind.Unidentified, typeof(RawViewModel))]
    [InlineData(FileTypeDetector.FileKind.Xml, typeof(XmlViewModel))]
    [InlineData(FileTypeDetector.FileKind.Hex, typeof(HexViewModel))]
    [InlineData(FileTypeDetector.FileKind.Image, typeof(Argonaut.Features.Images.ImageViewModel))]
    public async Task LoadAsync_ResolvesToTheViewModelThatClaimsTheKind(FileTypeDetector.FileKind kind, Type expectedType)
    {
        string path = WriteTempFile("""{"a":1}"""); // structurally valid enough for every loader to succeed
        try
        {
            var reporter = new NullProgressReporter();
            using var document = await LoadFromPath.LoadDocumentAsync(kind, path, reporter);

            Assert.IsType(expectedType, document);
            Assert.True(document.CanHandleFileType(kind));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task LoadAsync_Tsv_UsesTabDelimiter()
    {
        string path = WriteTempFile("a\tb\tc\n1\t2\t3\n");
        try
        {
            var reporter = new NullProgressReporter();
            using var document = await LoadFromPath.LoadDocumentAsync(FileTypeDetector.FileKind.Tsv, path, reporter);

            var csv = Assert.IsType<CsvViewModel>(document);
            Assert.Equal((byte)'\t', csv.Delimiter);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [AvaloniaFact]
    public async Task LoadAsync_Csv_UsesCommaDelimiter()
    {
        string path = WriteTempFile("a,b,c\n1,2,3\n");
        try
        {
            var reporter = new NullProgressReporter();
            using var document = await LoadFromPath.LoadDocumentAsync(FileTypeDetector.FileKind.Csv, path, reporter);

            var csv = Assert.IsType<CsvViewModel>(document);
            Assert.Equal((byte)',', csv.Delimiter);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class NullProgressReporter : IProgressReporter
    {
        public void Report(string message, long? current = null, long? max = null) { }
    }
}
