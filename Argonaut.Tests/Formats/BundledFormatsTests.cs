using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Argonaut.Tests.Support;
using Ksyrt.Dump;
using Ksyrt.Input;
using Ksyrt.Specs;
using Ksyrt.Tree;
using Ksyrt.Types;

namespace Argonaut.Tests.Formats;

/// <summary>
/// The Kaitai Struct formats shipped beside the app: each loads and checks clean in Ksyrt, and
/// reads the sample built for it in <see cref="FormatSamples"/> to the values it was built with.
/// </summary>
public class BundledFormatsTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Formats");

    public static TheoryData<string> Files => new(Directory.EnumerateFiles(Folder, "*.ksy").Select(Path.GetFileName).Order()!);

    [Fact]
    public void TheFormatsAreShipped()
        => Assert.Equal(["iso9660.ksy", "mp3.ksy"], Directory.EnumerateFiles(Folder, "*.ksy").Select(Path.GetFileName).Order());

    [Theory]
    [MemberData(nameof(Files))]
    public void AFormat_LoadsAndChecks_WithoutAProblem(string file)
    {
        var spec = Load(file);

        Assert.True(spec.Diagnostics.Count == 0, string.Join(Environment.NewLine, spec.Diagnostics));
        var problems = spec.Check();
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public void Mp3_ReadsBothTags_AndEveryFrame_PastPaddingBeyondTheTag()
    {
        using var dump = Dump("mp3.ksy", FormatSamples.Mp3());
        var root = dump.RootElement;

        var tagFrames = root.GetProperty("id3v2").GetProperty("body").GetProperty("frames").EnumerateArray().ToList();
        Assert.Equal("TIT2", tagFrames[0].GetProperty("frame_id").GetString());
        Assert.Equal("Sample title", TextOf(tagFrames[0]));
        Assert.Equal("Sample artist", TextOf(tagFrames[1]));
        Assert.True(tagFrames[2].GetProperty("is_padding").GetBoolean());

        var audio = root.GetProperty("frames");
        Assert.Equal(FormatSamples.Mp3GapAfterTag, Bytes(audio.GetProperty("before_first_frame")).Length);
        var frames = audio.GetProperty("frames").EnumerateArray().ToList();
        Assert.Equal([417, 418, 208], frames.Select(frame => frame.GetProperty("len_frame").GetInt32()));
        Assert.Equal([128, 128, 64], frames.Select(frame => frame.GetProperty("bitrate_kbps").GetInt32()));
        Assert.Equal([44100, 44100, 22050], frames.Select(frame => frame.GetProperty("sample_rate").GetInt32()));
        Assert.Equal([1152, 1152, 576], frames.Select(frame => frame.GetProperty("samples_per_frame").GetInt32()));

        var v1 = root.GetProperty("id3v1");
        Assert.Equal("Old title", v1.GetProperty("title").GetString());
        Assert.Equal("1999", v1.GetProperty("year").GetString());
        Assert.Equal(7, v1.GetProperty("track").GetInt32());
        Assert.Equal(17, v1.GetProperty("genre").GetInt32());
    }

    [Fact]
    public void Iso9660_ListsADirectoryLongerThanASector_AndDoesNotFollowItsDotRecords()
    {
        using var dump = Dump("iso9660.ksy", FormatSamples.Iso9660());
        var primary = dump.RootElement.GetProperty("primary_vol_desc").GetProperty("vol_desc_primary");
        Assert.StartsWith("SAMPLE ", primary.GetProperty("volume_id").GetString(), StringComparison.Ordinal);

        var root = Records(primary.GetProperty("root_dir").GetProperty("body").GetProperty("extent_as_dir"));
        Assert.Equal(2 + FormatSamples.IsoRootFileCount + 1, root.Count);
        Assert.All(root.Take(2), dot => Assert.False(dot.TryGetProperty("extent_as_dir", out _)));
        Assert.Contains(root, record => record.GetProperty("file_name").GetString() == $"FILE{FormatSamples.IsoRootFileCount - 1:D2}.TXT;1");

        var sub = Records(root.Single(record => record.GetProperty("file_name").GetString() == "SUB").GetProperty("extent_as_dir"));
        var deep = sub.Single(record => record.GetProperty("file_name").GetString() == "DEEP.TXT;1");
        Assert.Equal("hello"u8.ToArray(), Bytes(deep.GetProperty("extent_as_file")));

        var paths = primary.GetProperty("path_table").GetProperty("entries").EnumerateArray().Select(entry => entry.GetProperty("dir_name").GetString());
        Assert.Equal(["\0", "SUB"], paths);
    }

    private static KsySpec Load(string file) => KsySpec.Load(File.ReadAllText(Path.Combine(Folder, file)));

    private static JsonDocument Dump(string file, byte[] content)
    {
        using var tree = Load(file).Open(new MemoryInput(content));
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            KsDump.Write(tree.Root, writer);
        }

        string text = Encoding.UTF8.GetString(buffer.ToArray());
        Assert.DoesNotContain("<error>", text, StringComparison.Ordinal);
        return JsonDocument.Parse(text);
    }

    /// <summary>A text frame's text: a UTF-16 text with a byte-order mark holds it one level further down.</summary>
    private static string? TextOf(JsonElement frame)
    {
        var text = frame.GetProperty("body").GetProperty("text").GetProperty("value");
        return text.ValueKind == JsonValueKind.Object ? text.GetProperty("value").GetString() : text.GetString();
    }

    /// <summary>A directory's records, without the zero padding that ends each sector.</summary>
    private static List<JsonElement> Records(JsonElement directory)
        => directory.GetProperty("entries").EnumerateArray()
            .Where(entry => entry.TryGetProperty("body", out _))
            .Select(entry => entry.GetProperty("body"))
            .ToList();

    /// <summary>A byte array as the dump writes it: hex pairs separated by spaces.</summary>
    private static byte[] Bytes(JsonElement hex)
        => hex.GetString() is { Length: > 0 } text ? Convert.FromHexString(text.Replace(" ", "", StringComparison.Ordinal)) : [];
}
