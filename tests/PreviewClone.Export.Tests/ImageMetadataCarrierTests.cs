using System.Buffers.Binary;
using System.Text;
using PreviewClone.Export.IO;

namespace PreviewClone.Export.Tests;

/// <summary>Tests that saving an edited image keeps the original's metadata blocks (R9).</summary>
public sealed class ImageMetadataCarrierTests
{
    /// <summary>Builds big-endian TIFF data whose IFD0 has Orientation = <paramref name="orientation"/> and an Artist string.</summary>
    private static byte[] Tiff(ushort orientation)
    {
        var artist = Encoding.ASCII.GetBytes("Jane\0");
        var data = new byte[8 + 2 + (2 * 12) + 4 + artist.Length];
        "MM\0*"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(8), 2);
        var e = 10;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(e), 0x0112);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(e + 2), 3);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(e + 4), 1);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(e + 8), orientation);
        e += 12;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(e), 0x013B);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(e + 2), 2);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(e + 4), (uint)artist.Length);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(e + 8), (uint)(data.Length - artist.Length));
        artist.CopyTo(data.AsSpan(data.Length - artist.Length));
        return data;
    }

    private static byte[] Segment(byte marker, byte[] payload)
    {
        var segment = new byte[4 + payload.Length];
        segment[0] = 0xFF;
        segment[1] = marker;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), (ushort)(payload.Length + 2));
        payload.CopyTo(segment.AsSpan(4));
        return segment;
    }

    private static byte[] Jpeg(params byte[][] segments)
    {
        byte[] scan = [0xFF, 0xDA, 0x00, 0x02, 0x11, 0x22, 0x33, 0xFF, 0xD9];
        return [0xFF, 0xD8, .. segments.SelectMany(s => s), .. scan];
    }

    private static ushort ReadOrientation(ReadOnlySpan<byte> tiff) => BinaryPrimitives.ReadUInt16BigEndian(tiff[18..]);

    /// <summary>The PNG chunk CRC (CRC-32, ISO 3309), computed bitwise as an independent reference.</summary>
    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
        }

        return ~crc;
    }

    [Fact]
    public void Carry_Jpeg_CopiesExifAndXmpAfterApp0_AndResetsOrientation()
    {
        var app0 = Segment(0xE0, [.. "JFIF\0"u8, 1, 2, 0, 0, 1, 0, 1, 0, 0]);
        var exif = Segment(0xE1, [.. "Exif\0\0"u8, .. Tiff(6)]);
        var xmp = Segment(0xE1, [.. Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0"), .. "<x:xmpmeta keywords='cat'/>"u8]);
        var source = Jpeg(app0, exif, xmp, Segment(0xDB, [0, 1, 2]));
        var encoded = Jpeg(app0, Segment(0xDB, [9, 9, 9]));

        var result = ImageMetadataCarrier.Carry(source, encoded);

        Assert.NotNull(result);
        var exifAt = result.AsSpan().IndexOf("Exif\0\0"u8);
        Assert.True(exifAt > 2 + app0.Length - 1, "EXIF must follow SOI and APP0.");
        Assert.Equal(1, ReadOrientation(result.AsSpan(exifAt + 6)));
        Assert.True(result.AsSpan().IndexOf("keywords='cat'"u8) > 0);
        Assert.True(result.AsSpan().IndexOf(new byte[] { 0xFF, 0xDB, 0x00, 0x05, 9, 9, 9 }) > exifAt, "The encoder's tables and scan are kept.");
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0xFF, 0xD9 }, result[^5..]);
    }

    [Fact]
    public void Carry_Png_InsertsMetadataChunksBeforeIdat_WithValidCrc()
    {
        static byte[] Chunk(string type, byte[] data)
        {
            var chunk = new byte[12 + data.Length];
            BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)data.Length);
            Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
            data.CopyTo(chunk, 8);
            BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), Crc(chunk.AsSpan(4, 4 + data.Length)));
            return chunk;
        }

        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        var ihdr = Chunk("IHDR", new byte[13]);
        var source = signature.Concat(ihdr).Concat(Chunk("eXIf", Tiff(8))).Concat(Chunk("tEXt", [.. "Author\0Jane"u8])).Concat(Chunk("IDAT", [1, 2])).Concat(Chunk("IEND", [])).ToArray();
        var encoded = signature.Concat(ihdr).Concat(Chunk("IDAT", [3, 4])).Concat(Chunk("IEND", [])).ToArray();

        var result = ImageMetadataCarrier.Carry(source, encoded);

        Assert.NotNull(result);
        var exifAt = result.AsSpan().IndexOf("eXIf"u8);
        var idatAt = result.AsSpan().IndexOf("IDAT"u8);
        Assert.InRange(exifAt, 0, idatAt);
        Assert.True(result.AsSpan().IndexOf("Author\0Jane"u8) is var text && text > 0 && text < idatAt);
        var length = (int)BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(exifAt - 4));
        Assert.Equal(1, ReadOrientation(result.AsSpan(exifAt + 4)));
        Assert.Equal(Crc(result.AsSpan(exifAt, 4 + length)), BinaryPrimitives.ReadUInt32BigEndian(result.AsSpan(exifAt + 4 + length)));
        Assert.Equal(new byte[] { 3, 4 }, result.AsSpan(idatAt + 4, 2).ToArray());
    }

    [Fact]
    public void Carry_UltraHdrOutput_KeepsTheEncodersXmpAndCarriesExifOnly()
    {
        var app0 = Segment(0xE0, [.. "JFIF\0"u8, 1, 2, 0, 0, 1, 0, 1, 0, 0]);
        var exif = Segment(0xE1, [.. "Exif\0\0"u8, .. Tiff(1)]);
        var xmpHeader = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
        var source = Jpeg(app0, exif, Segment(0xE1, [.. xmpHeader, .. "hdrgm:old"u8]));
        var encoded = Jpeg(app0, Segment(0xE1, [.. xmpHeader, .. "hdrgm:new"u8]));

        var result = ImageMetadataCarrier.Carry(source, encoded, includeXmp: false);

        Assert.NotNull(result);
        Assert.True(result.AsSpan().IndexOf("Exif\0\0"u8) > 0);
        Assert.True(result.AsSpan().IndexOf("hdrgm:new"u8) > 0);
        Assert.True(result.AsSpan().IndexOf("hdrgm:old"u8) < 0);
    }

    [Fact]
    public void Carry_DifferentContainers_ReturnsNull()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];
        Assert.Null(ImageMetadataCarrier.Carry(Jpeg(Segment(0xE1, [.. "Exif\0\0"u8, .. Tiff(1)])), png));
    }
}
