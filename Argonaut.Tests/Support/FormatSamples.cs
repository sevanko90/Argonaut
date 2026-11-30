using System.Buffers.Binary;
using System.Text;

namespace Argonaut.Tests.Support;

/// <summary>
/// Small files of the formats in <c>Argonaut/Formats</c>, built byte by byte so no binary sample
/// is committed. Each holds the cases its spec has to get right, not a playable or mountable file.
/// </summary>
public static class FormatSamples
{
    /// <summary>Bytes of zero padding between <see cref="Mp3"/>'s ID3v2 tag and its first frame.</summary>
    public const int Mp3GapAfterTag = 20;

    /// <summary>Files in <see cref="Iso9660"/>'s root directory, more than one 2 KB sector holds.</summary>
    public const int IsoRootFileCount = 50;

    /// <summary>
    /// An ID3v2.3 tag (a Latin-1 title, a UTF-16 artist, padding), zero bytes past the tag's
    /// declared size, three MPEG frames - MPEG-1 Layer III at 128 kbps unpadded (417 bytes) and
    /// padded (418), MPEG-2 Layer III at 64 kbps (208) - and an ID3v1.1 tag with track 7.
    /// </summary>
    public static byte[] Mp3()
    {
        var file = new MemoryStream();

        var frames = new MemoryStream();
        WriteId3Frame(frames, "TIT2", [0x00, .. Encoding.Latin1.GetBytes("Sample title")]);
        WriteId3Frame(frames, "TPE1", [0x01, 0xFF, 0xFE, .. Encoding.Unicode.GetBytes("Sample artist")]);
        frames.Write(new byte[10]);
        byte[] tagBody = frames.ToArray();
        file.Write("ID3"u8);
        file.Write([3, 0, 0]);
        file.Write(Synchsafe(tagBody.Length));
        file.Write(tagBody);

        file.Write(new byte[Mp3GapAfterTag]);

        WriteMpegFrame(file, [0xFF, 0xFB, 0x90, 0x00], 417);
        WriteMpegFrame(file, [0xFF, 0xFB, 0x92, 0x00], 418);
        WriteMpegFrame(file, [0xFF, 0xF3, 0x80, 0x00], 208);

        var v1 = new byte[128];
        "TAG"u8.CopyTo(v1);
        Encoding.Latin1.GetBytes("Old title").CopyTo(v1, 3);
        Encoding.Latin1.GetBytes("Old artist").CopyTo(v1, 33);
        Encoding.Latin1.GetBytes("1999").CopyTo(v1, 93);
        v1[126] = 7;
        v1[127] = 17;
        file.Write(v1);

        return file.ToArray();
    }

    private static void WriteId3Frame(Stream output, string id, byte[] body)
    {
        output.Write(Encoding.ASCII.GetBytes(id));
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, body.Length);
        output.Write(size);
        output.Write([0, 0]);
        output.Write(body);
    }

    private static void WriteMpegFrame(Stream output, byte[] header, int length)
    {
        output.Write(header);
        output.Write(new byte[length - header.Length]);
    }

    private static byte[] Synchsafe(int value)
        => [(byte)(value >> 21 & 0x7F), (byte)(value >> 14 & 0x7F), (byte)(value >> 7 & 0x7F), (byte)(value & 0x7F)];

    private const int Sector = 2048;
    private const int PathTableSector = 18;
    private const int RootSector = 20;
    private const int RootSectors = 2;
    private const int SubSector = 22;
    private const int DataSector = 23;
    private const int IsoSectors = 24;

    /// <summary>
    /// An ISO 9660 volume "SAMPLE": a root directory of two sectors holding <see cref="IsoRootFileCount"/>
    /// files (<c>FILE00.TXT;1</c>...) and a directory <c>SUB</c>, which holds <c>DEEP.TXT;1</c>. Every
    /// file's content is "hello".
    /// </summary>
    public static byte[] Iso9660()
    {
        var image = new byte[IsoSectors * Sector];

        Span<byte> pvd = image.AsSpan(16 * Sector, Sector);
        pvd[0] = 1;
        "CD001"u8.CopyTo(pvd[1..]);
        pvd[6] = 1;
        Pad(pvd.Slice(8, 32));
        Pad(pvd.Slice(40, 32), "SAMPLE");
        BothEndian32(pvd[80..], IsoSectors);
        BothEndian16(pvd[120..], 1);
        BothEndian16(pvd[124..], 1);
        BothEndian16(pvd[128..], Sector);
        int pathTableLength = WritePathTable(image.AsSpan(PathTableSector * Sector, Sector));
        BothEndian32(pvd[132..], pathTableLength);
        BinaryPrimitives.WriteUInt32LittleEndian(pvd[140..], PathTableSector);
        BinaryPrimitives.WriteUInt32BigEndian(pvd[148..], PathTableSector + 1);
        WriteRecord(pvd[156..], RootSector, RootSectors * Sector, isDirectory: true, [0]);
        Pad(pvd.Slice(190, 623));
        for (int at = 813; at < 813 + 4 * 17; at += 17)
        {
            "0000000000000000"u8.CopyTo(pvd[at..]);
        }

        pvd[881] = 1;

        Span<byte> terminator = image.AsSpan(17 * Sector, Sector);
        terminator[0] = 255;
        "CD001"u8.CopyTo(terminator[1..]);
        terminator[6] = 1;

        var root = new DirectoryWriter(image.AsSpan(RootSector * Sector, RootSectors * Sector));
        root.Add(RootSector, RootSectors * Sector, isDirectory: true, [0]);
        root.Add(RootSector, RootSectors * Sector, isDirectory: true, [1]);
        for (int i = 0; i < IsoRootFileCount; i++)
        {
            root.Add(DataSector, 5, isDirectory: false, Encoding.ASCII.GetBytes($"FILE{i:D2}.TXT;1"));
        }

        root.Add(SubSector, Sector, isDirectory: true, "SUB"u8);

        var sub = new DirectoryWriter(image.AsSpan(SubSector * Sector, Sector));
        sub.Add(SubSector, Sector, isDirectory: true, [0]);
        sub.Add(RootSector, RootSectors * Sector, isDirectory: true, [1]);
        sub.Add(DataSector, 5, isDirectory: false, "DEEP.TXT;1"u8);

        "hello"u8.CopyTo(image.AsSpan(DataSector * Sector));
        return image;
    }

    private static int WritePathTable(Span<byte> table)
    {
        int at = WritePathEntry(table, RootSector, parent: 1, [0]);
        return at + WritePathEntry(table[at..], SubSector, parent: 1, "SUB"u8);
    }

    private static int WritePathEntry(Span<byte> entry, int sector, int parent, ReadOnlySpan<byte> name)
    {
        entry[0] = (byte)name.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(entry[2..], (uint)sector);
        BinaryPrimitives.WriteUInt16LittleEndian(entry[6..], (ushort)parent);
        name.CopyTo(entry[8..]);
        return 8 + name.Length + (name.Length % 2);
    }

    private static int WriteRecord(Span<byte> record, int sector, int length, bool isDirectory, ReadOnlySpan<byte> name)
    {
        int size = RecordLength(name);
        record[0] = (byte)size;
        BothEndian32(record[2..], sector);
        BothEndian32(record[10..], length);
        record[25] = isDirectory ? (byte)2 : (byte)0;
        BothEndian16(record[28..], 1);
        record[32] = (byte)name.Length;
        name.CopyTo(record[33..]);
        return size;
    }

    private static int RecordLength(ReadOnlySpan<byte> name) => 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0);

    /// <summary>Writes a directory's records, starting the next sector where a record would cross one.</summary>
    private ref struct DirectoryWriter(Span<byte> extent)
    {
        private readonly Span<byte> extent = extent;
        private int at;

        public void Add(int sector, int length, bool isDirectory, ReadOnlySpan<byte> name)
        {
            int size = RecordLength(name);
            if (at / Sector != (at + size - 1) / Sector)
            {
                at = (at / Sector + 1) * Sector;
            }

            at += WriteRecord(extent[at..], sector, length, isDirectory, name);
        }
    }

    private static void Pad(Span<byte> field, string text = "")
    {
        field.Fill((byte)' ');
        Encoding.ASCII.GetBytes(text).CopyTo(field);
    }

    private static void BothEndian16(Span<byte> field, int value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(field, (ushort)value);
        BinaryPrimitives.WriteUInt16BigEndian(field[2..], (ushort)value);
    }

    private static void BothEndian32(Span<byte> field, int value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(field, (uint)value);
        BinaryPrimitives.WriteUInt32BigEndian(field[4..], (uint)value);
    }
}
