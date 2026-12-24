using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ImageMagick;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Tests.TestSupport;

/// <summary>How the synthetic file's MPF index is written.</summary>
public enum MpfMode
{
    /// <summary>A valid big-endian index.</summary>
    BigEndian,

    /// <summary>A valid little-endian index.</summary>
    LittleEndian,

    /// <summary>No MPF segment.</summary>
    None,

    /// <summary>An index whose secondary offset points past the end of the file.</summary>
    BadOffset,
}

/// <summary>
/// Builds Ultra HDR JPEGs by hand, independently of the production writer: base and gain-map JPEGs come from Magick.NET,
/// the XMP strings, MPF index and ISO 21496-1 box (non-common-denominator form) are assembled here.
/// </summary>
internal static class UltraHdrFixture
{
    /// <summary>The sRGB value of the left half of the base image.</summary>
    public const byte LeftValue = 100;

    /// <summary>The sRGB value of the right half of the base image.</summary>
    public const byte RightValue = 200;

    /// <summary>The default scalar XMP: GainMapMax 2 stops, HDR capacity 0..2 stops, default offsets.</summary>
    public static string ScalarXmp(string gainMapMin = "0", string gainMapMax = "2", string capacityMax = "2", string version = "1.0") =>
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
        "<rdf:Description rdf:about=\"\" xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" " +
        $"hdrgm:Version=\"{version}\" hdrgm:GainMapMin=\"{gainMapMin}\" hdrgm:GainMapMax=\"{gainMapMax}\" hdrgm:Gamma=\"1\" " +
        $"hdrgm:OffsetSDR=\"0.015625\" hdrgm:OffsetHDR=\"0.015625\" hdrgm:HDRCapacityMin=\"0\" hdrgm:HDRCapacityMax=\"{capacityMax}\" " +
        "hdrgm:BaseRenditionIsHDR=\"False\"/></rdf:RDF></x:xmpmeta>";

    /// <summary>Per-channel XMP written with child elements and <c>rdf:Seq</c> lists.</summary>
    public static string PerChannelXmp() =>
        "<?xpacket begin=\"﻿\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>" +
        "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
        "<rdf:Description rdf:about=\"\" xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\">" +
        "<hdrgm:Version>1.0</hdrgm:Version>" +
        "<hdrgm:GainMapMin><rdf:Seq><rdf:li>0</rdf:li><rdf:li>-0.5</rdf:li><rdf:li>0</rdf:li></rdf:Seq></hdrgm:GainMapMin>" +
        "<hdrgm:GainMapMax><rdf:Seq><rdf:li>2</rdf:li><rdf:li>1</rdf:li><rdf:li>0.5</rdf:li></rdf:Seq></hdrgm:GainMapMax>" +
        "<hdrgm:Gamma><rdf:Seq><rdf:li>1</rdf:li><rdf:li>2</rdf:li><rdf:li>1</rdf:li></rdf:Seq></hdrgm:Gamma>" +
        "<hdrgm:HDRCapacityMin>0</hdrgm:HDRCapacityMin><hdrgm:HDRCapacityMax>2</hdrgm:HDRCapacityMax>" +
        "</rdf:Description></rdf:RDF></x:xmpmeta><?xpacket end=\"w\"?>";

    /// <summary>Primary XMP with <c>hdrgm:Version</c> and, optionally, a container directory.</summary>
    public static string PrimaryXmp(long? gainMapLength = null)
    {
        var directory = gainMapLength is { } length
            ? "<Container:Directory><rdf:Seq><rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>" +
              $"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"GainMap\" Item:Mime=\"image/jpeg\" Item:Length=\"{length.ToString(CultureInfo.InvariantCulture)}\"/></rdf:li></rdf:Seq></Container:Directory>"
            : string.Empty;
        return "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            "<rdf:Description rdf:about=\"\" xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" " +
            "xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" hdrgm:Version=\"1.0\">" + directory + "</rdf:Description></rdf:RDF></x:xmpmeta>";
    }

    /// <summary>A single-channel ISO 21496-1 payload in the per-value-denominator form (forward direction).</summary>
    public static byte[] IsoPayload(double gainMapMax, double capacityMax)
    {
        using var s = new MemoryStream();
        void U16(ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
        void S32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
        void Ratio(double v, int d) { S32((int)Math.Round(v * d)); S32(d); }
        U16(0);
        U16(0);
        s.WriteByte(0); // single channel, own denominators, forward direction
        Ratio(0, 1);                // base HDR headroom
        Ratio(capacityMax, 1000);   // alternate HDR headroom
        Ratio(0, 1);                // GainMapMin
        Ratio(gainMapMax, 1000);    // GainMapMax
        Ratio(1, 1);                // Gamma
        Ratio(1.0 / 64, 64000);     // base offset
        Ratio(1.0 / 64, 64000);     // alternate offset
        return s.ToArray();
    }

    /// <summary>Creates the base frame: left half <see cref="LeftValue"/>, right half <see cref="RightValue"/> (gray).</summary>
    public static ImageFrameBuffer BaseFrame(int width = 64, int height = 64)
    {
        var frame = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var v = x < width / 2 ? LeftValue : RightValue;
                var px = frame.GetPixel(x, y);
                px[0] = px[1] = px[2] = v;
                px[3] = 255;
            }
        }

        return frame;
    }

    /// <summary>Creates a gain-map plane: left half <paramref name="left"/>, right half <paramref name="right"/> (B, G, R).</summary>
    public static ImageFrameBuffer MapFrame(int width, int height, (byte B, byte G, byte R) left, (byte B, byte G, byte R) right)
    {
        var frame = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var c = x < width / 2 ? left : right;
                var px = frame.GetPixel(x, y);
                (px[0], px[1], px[2], px[3]) = (c.B, c.G, c.R, 255);
            }
        }

        return frame;
    }

    /// <summary>Encodes a frame as a quality-95 JPEG with Magick.NET (one component when <paramref name="grayscale"/>).</summary>
    public static byte[] Jpeg(ImageFrameBuffer frame, bool grayscale = false)
    {
        using var image = Fixtures.ToMagick(frame, keepAlpha: false);
        image.Quality = 95;
        if (grayscale)
        {
            image.ColorType = ColorType.Grayscale;
        }

        return Fixtures.Encode(image, MagickFormat.Jpeg);
    }

    /// <summary>Builds an APPn segment.</summary>
    public static byte[] Segment(byte marker, ReadOnlySpan<byte> identifier, ReadOnlySpan<byte> body)
    {
        var length = 2 + identifier.Length + body.Length;
        var segment = new byte[2 + length];
        segment[0] = 0xFF;
        segment[1] = marker;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), (ushort)length);
        identifier.CopyTo(segment.AsSpan(4));
        body.CopyTo(segment.AsSpan(4 + identifier.Length));
        return segment;
    }

    /// <summary>Builds an XMP APP1 segment.</summary>
    public static byte[] XmpSegment(string xml) => Segment(0xE1, "http://ns.adobe.com/xap/1.0/\0"u8, Encoding.UTF8.GetBytes(xml));

    /// <summary>Builds an ISO 21496-1 APP2 segment.</summary>
    public static byte[] IsoSegment(ReadOnlySpan<byte> payload) => Segment(0xE2, "urn:iso:std:iso:ts:21496:-1\0"u8, payload);

    /// <summary>Inserts segments right after the SOI marker of <paramref name="jpeg"/>.</summary>
    public static byte[] InsertAfterSoi(byte[] jpeg, params byte[][] segments)
    {
        using var s = new MemoryStream();
        s.Write(jpeg, 0, 2);
        foreach (var segment in segments)
        {
            s.Write(segment);
        }

        s.Write(jpeg, 2, jpeg.Length - 2);
        return s.ToArray();
    }

    /// <summary>
    /// Assembles an Ultra HDR file: primary = base JPEG with primary XMP, an ISO version box and an MPF index;
    /// secondary = gain-map JPEG with its own XMP and/or ISO box.
    /// </summary>
    public static byte[] Assemble(byte[] baseJpeg, byte[] gainJpeg, string? primaryXmp, string? secondaryXmp, byte[]? secondaryIso, MpfMode mpf = MpfMode.BigEndian)
    {
        var secondarySegments = new List<byte[]>();
        if (secondaryXmp is not null)
        {
            secondarySegments.Add(XmpSegment(secondaryXmp));
        }

        if (secondaryIso is not null)
        {
            secondarySegments.Add(IsoSegment(secondaryIso));
        }

        var secondary = InsertAfterSoi(gainJpeg, [.. secondarySegments]);
        var primarySegments = new List<byte[]>();
        if (primaryXmp is not null)
        {
            primarySegments.Add(XmpSegment(primaryXmp));
        }

        if (secondaryIso is not null)
        {
            primarySegments.Add(IsoSegment([0, 0, 0, 0]));
        }

        var endianField = 2 + primarySegments.Sum(p => p.Length) + 8;
        if (mpf != MpfMode.None)
        {
            primarySegments.Add(MpfSegment(0, 0, 0, mpf == MpfMode.LittleEndian));
        }

        var primary = InsertAfterSoi(baseJpeg, [.. primarySegments]);
        if (mpf != MpfMode.None)
        {
            var offset = (uint)(primary.Length - endianField) + (mpf == MpfMode.BadOffset ? 100_000u : 0u);
            MpfSegment((uint)primary.Length, (uint)secondary.Length, offset, mpf == MpfMode.LittleEndian).CopyTo(primary, endianField - 8);
        }

        return [.. primary, .. secondary];
    }

    private static byte[] MpfSegment(uint primarySize, uint secondarySize, uint secondaryOffset, bool littleEndian)
    {
        var body = new byte[8 + 2 + 36 + 4 + 32];
        var s = body.AsSpan();
        void U16(int at, ushort v) { if (littleEndian) { BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(at), v); } else { BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(at), v); } }
        void U32(int at, uint v) { if (littleEndian) { BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(at), v); } else { BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(at), v); } }
        if (littleEndian)
        {
            "II*\0"u8.CopyTo(s);
        }
        else
        {
            "MM\0*"u8.CopyTo(s);
        }

        U32(4, 8);
        U16(8, 3);
        U16(10, 0xB000); U16(12, 7); U32(14, 4); "0100"u8.CopyTo(s[18..]);
        U16(22, 0xB001); U16(24, 4); U32(26, 1); U32(30, 2);
        U16(34, 0xB002); U16(36, 7); U32(38, 32); U32(42, 50);
        U32(46, 0);
        U32(50, 0x030000); U32(54, primarySize); U32(58, 0);
        U32(66, 0); U32(70, secondarySize); U32(74, secondaryOffset);
        return Segment(0xE2, "MPF\0"u8, body);
    }
}
