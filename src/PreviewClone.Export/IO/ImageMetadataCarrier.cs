using System.Buffers.Binary;
using System.Text;
using PreviewClone.Core.Abstractions.Imaging;

namespace PreviewClone.Export.IO;

/// <summary>
/// Carries the descriptive metadata of the original file (EXIF incl. GPS, XMP, IPTC, comments, PNG text) into a freshly encoded
/// file of the same container, so saving an edited image does not silently discard camera data, dates, copyright,
/// keywords or alt-text. The codec port only encodes pixels; this splices the metadata blocks at byte level.
/// </summary>
/// <remarks>
/// <para><b>JPEG:</b> APP1 Exif, APP1 XMP (standard and extended) and APP13 Photoshop/IPTC segments of the source replace
/// any the encoder wrote and are inserted after SOI/APP0, and so are comments. <b>PNG:</b> eXIf, iTXt, tEXt and zTXt chunks of the
/// source are inserted before the first IDAT (chunks of the same type written by the encoder are dropped), and so are the chunks
/// of other programs that are marked as safe to copy. <b>GIF:</b> comments and XMP. <b>WebP:</b> EXIF and XMP. <b>TIFF, PSD:</b>
/// see <see cref="TiffMetadataCarrier"/> and <see cref="PsdMetadataCarrier"/>. Other containers are left as encoded.</para>
/// <para>Pixels are stored upright after EXIF normalisation at open, so a carried EXIF Orientation tag is reset to 1
/// (top-left); otherwise viewers would rotate the saved pixels a second time. The small preview inside the EXIF data shows the
/// picture before the edit, also what was cropped away or covered, and is removed.</para>
/// </remarks>
internal static class ImageMetadataCarrier
{
    private const byte JpegComment = 0xFE;
    private static readonly byte[] ExifHeader = "Exif\0\0"u8.ToArray();
    private static readonly byte[] XmpHeader = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
    private static readonly byte[] XmpExtensionHeader = Encoding.ASCII.GetBytes("http://ns.adobe.com/xmp/extension/\0");
    private static readonly byte[] PhotoshopHeader = Encoding.ASCII.GetBytes("Photoshop 3.0\0");
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly string[] PngMetadataChunks = ["eXIf", "iTXt", "tEXt", "zTXt"];

    /// <summary>Marked as safe to copy, but written by the encoder (resolution) or about the position of the old picture.</summary>
    private static readonly string[] PngLayoutChunks = ["pHYs", "oFFs", "vpAg"];
    private static readonly uint[] CrcTable = CreateCrcTable();

    /// <summary>Returns whether <see cref="Carry"/> can do anything for a format.</summary>
    /// <param name="formatId">The format identifier.</param>
    /// <returns><see langword="true"/> for JPEG, PNG, GIF and WebP, which are held in memory for it.</returns>
    public static bool Supports(string formatId)
        => formatId is WellKnownFormatIds.Jpeg or WellKnownFormatIds.Png or WellKnownFormatIds.Gif or WellKnownFormatIds.WebP;

    /// <summary>Copies the metadata of a file into another one of the same format, when the format has a place for it.</summary>
    /// <param name="formatId">The format of both files.</param>
    /// <param name="source">The original file.</param>
    /// <param name="target">The new file.</param>
    /// <param name="includeXmp">Whether JPEG XMP travels too (see <see cref="Carry"/>).</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    public static async Task CarryFileAsync(string formatId, string source, string target, bool includeXmp, CancellationToken ct)
    {
        if (formatId is WellKnownFormatIds.Tiff or WellKnownFormatIds.Psd)
        {
            await Task.Run(
                () =>
                {
                    using var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var to = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    if (formatId == WellKnownFormatIds.Tiff)
                    {
                        TiffMetadataCarrier.Carry(from, to);
                    }
                    else
                    {
                        PsdMetadataCarrier.Carry(from, to);
                    }
                },
                ct).ConfigureAwait(false);
        }
        else if (Supports(formatId))
        {
            var original = await File.ReadAllBytesAsync(source, ct).ConfigureAwait(false);
            var encoded = await File.ReadAllBytesAsync(target, ct).ConfigureAwait(false);
            if (Carry(original, encoded, includeXmp) is { } combined)
            {
                await File.WriteAllBytesAsync(target, combined, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Returns <paramref name="encoded"/> with the metadata of <paramref name="source"/> spliced in, or <see langword="null"/> when nothing applies.</summary>
    /// <param name="source">The original file bytes.</param>
    /// <param name="encoded">The newly encoded file bytes (same container).</param>
    /// <param name="includeXmp">
    /// Whether JPEG XMP travels too. Pass <see langword="false"/> for an Ultra HDR file: its encoder-written XMP holds the
    /// <c>hdrgm:</c> container directory of the new gain map, which the original's XMP would contradict.
    /// </param>
    /// <returns>The combined bytes, or <see langword="null"/> when the containers differ, are unsupported or carry no metadata.</returns>
    public static byte[]? Carry(ReadOnlySpan<byte> source, ReadOnlySpan<byte> encoded, bool includeXmp = true)
    {
        if (IsJpeg(source) && IsJpeg(encoded))
        {
            return CarryJpeg(source, encoded, includeXmp);
        }

        if (source.StartsWith(PngSignature) && encoded.StartsWith(PngSignature))
        {
            return CarryPng(source, encoded);
        }

        if (IsGif(source) && IsGif(encoded))
        {
            return CarryGif(source, encoded);
        }

        return IsWebP(source) && IsWebP(encoded) ? CarryWebP(source, encoded) : null;
    }

    /// <summary>Makes EXIF data fit the edited picture, in place: upright, and without the preview of the picture before the edit.</summary>
    /// <param name="tiff">The TIFF data (starting at the byte-order mark).</param>
    internal static void MakeUpToDate(Span<byte> tiff)
    {
        ResetOrientation(tiff);
        RemovePreview(tiff);
    }

    /// <summary>Blanks the preview that the second directory describes, and removes the link to that directory.</summary>
    private static void RemovePreview(Span<byte> tiff)
    {
        const int EntrySize = 12;
        const int StripOffsets = 273, StripByteCounts = 279, JpegOffset = 0x0201, JpegLength = 0x0202;
        if (tiff.Length < 8 || tiff[0] != tiff[1] || tiff[0] is not ((byte)'I' or (byte)'M'))
        {
            return;
        }

        var little = tiff[0] == 'I';
        var main = U32(tiff, 4);
        var link = main + 2 + (U16(tiff, main) * EntrySize);
        var directory = U32(tiff, link);
        if (main < 8 || directory < 8 || directory >= tiff.Length)
        {
            return;
        }

        long offset = 0, length = 0;
        for (int i = 0, count = U16(tiff, directory); i < count; i++)
        {
            var entry = directory + 2 + (i * EntrySize);
            var value = U16(tiff, entry + 2) == 3 ? U16(tiff, entry + 8) : U32(tiff, entry + 8);
            switch (U16(tiff, entry))
            {
                case JpegOffset or StripOffsets:
                    offset = value;
                    break;
                case JpegLength or StripByteCounts:
                    length = value;
                    break;
            }
        }

        if (offset >= 8 && offset + length <= tiff.Length)
        {
            tiff.Slice((int)offset, (int)length).Clear();
        }

        tiff.Slice((int)link, 4).Clear();

        long U32(ReadOnlySpan<byte> s, long at) => at < 0 || at + 4 > s.Length ? 0 : little ? BinaryPrimitives.ReadUInt32LittleEndian(s[(int)at..]) : BinaryPrimitives.ReadUInt32BigEndian(s[(int)at..]);
        int U16(ReadOnlySpan<byte> s, long at) => at < 0 || at + 2 > s.Length ? 0 : little ? BinaryPrimitives.ReadUInt16LittleEndian(s[(int)at..]) : BinaryPrimitives.ReadUInt16BigEndian(s[(int)at..]);
    }

    /// <summary>Sets the Orientation tag (0x0112) of IFD0 in TIFF-structured EXIF data to 1, in place.</summary>
    /// <param name="tiff">The TIFF data (starting at the byte-order mark).</param>
    internal static void ResetOrientation(Span<byte> tiff)
    {
        if (tiff.Length < 8)
        {
            return;
        }

        var little = tiff[0] == (byte)'I' && tiff[1] == (byte)'I';
        if (!little && !(tiff[0] == (byte)'M' && tiff[1] == (byte)'M'))
        {
            return;
        }

        static uint ReadU32(ReadOnlySpan<byte> s, bool le) => le ? BinaryPrimitives.ReadUInt32LittleEndian(s) : BinaryPrimitives.ReadUInt32BigEndian(s);
        static ushort ReadU16(ReadOnlySpan<byte> s, bool le) => le ? BinaryPrimitives.ReadUInt16LittleEndian(s) : BinaryPrimitives.ReadUInt16BigEndian(s);
        var ifd = ReadU32(tiff[4..], little);
        if (ifd > (uint)tiff.Length - 2)
        {
            return;
        }

        var count = ReadU16(tiff[(int)ifd..], little);
        for (var i = 0; i < count; i++)
        {
            var entry = (int)ifd + 2 + (i * 12);
            if (entry + 12 > tiff.Length)
            {
                return;
            }

            if (ReadU16(tiff[entry..], little) == 0x0112 && ReadU16(tiff[(entry + 2)..], little) == 3)
            {
                var value = tiff.Slice(entry + 8, 2);
                if (little)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(value, 1);
                }
                else
                {
                    BinaryPrimitives.WriteUInt16BigEndian(value, 1);
                }

                return;
            }
        }
    }

    private static bool IsJpeg(ReadOnlySpan<byte> data) => data.Length > 4 && data[0] == 0xFF && data[1] == 0xD8;

    private static bool IsCarriedJpegSegment(byte marker, ReadOnlySpan<byte> payload, bool includeXmp)
        => (marker == 0xE1 && (payload.StartsWith(ExifHeader) || (includeXmp && (payload.StartsWith(XmpHeader) || payload.StartsWith(XmpExtensionHeader)))))
           || (marker == 0xED && payload.StartsWith(PhotoshopHeader))
           || marker == JpegComment;

    /// <summary>Enumerates the marker segments before the first SOS as (offset, total length, marker).</summary>
    private static List<(int Offset, int Length, byte Marker)> JpegSegments(ReadOnlySpan<byte> data)
    {
        var segments = new List<(int, int, byte)>();
        var at = 2;
        while (at + 4 <= data.Length && data[at] == 0xFF)
        {
            var marker = data[at + 1];
            if (marker == 0xDA || marker == 0xD9)
            {
                break;
            }

            if (marker == 0xFF)
            {
                at++;
                continue;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(at + 2)..]);
            if (length < 2 || at + 2 + length > data.Length)
            {
                break;
            }

            segments.Add((at, 2 + length, marker));
            at += 2 + length;
        }

        return segments;
    }

    private static byte[]? CarryJpeg(ReadOnlySpan<byte> source, ReadOnlySpan<byte> encoded, bool includeXmp)
    {
        var carried = new List<byte[]>();
        foreach (var (offset, length, marker) in JpegSegments(source))
        {
            var payload = source.Slice(offset + 4, length - 4);
            if (IsCarriedJpegSegment(marker, payload, includeXmp))
            {
                var segment = source.Slice(offset, length).ToArray();
                if (payload.StartsWith(ExifHeader))
                {
                    MakeUpToDate(segment.AsSpan(4 + ExifHeader.Length));
                }
                else if (payload.StartsWith(XmpHeader))
                {
                    // The video of a motion photo is not in the new file.
                    ClearFlag(segment, "MotionPhoto=\"1\""u8);
                    ClearFlag(segment, "MicroVideo=\"1\""u8);
                }

                carried.Add(segment);
            }
        }

        if (carried.Count == 0)
        {
            return null;
        }

        using var output = new MemoryStream(encoded.Length + carried.Sum(c => c.Length));
        output.Write(encoded[..2]);
        var segments = JpegSegments(encoded);
        var position = 2;
        var inserted = false;
        foreach (var (offset, length, marker) in segments)
        {
            if (!inserted && marker != 0xE0)
            {
                carried.ForEach(c => output.Write(c));
                inserted = true;
            }

            if (!IsCarriedJpegSegment(marker, encoded.Slice(offset + 4, length - 4), includeXmp))
            {
                output.Write(encoded.Slice(offset, length));
            }

            position = offset + length;
        }

        if (!inserted)
        {
            carried.ForEach(c => output.Write(c));
        }

        output.Write(encoded[position..]);
        return output.ToArray();
    }

    private static void ClearFlag(Span<byte> xmp, ReadOnlySpan<byte> flag)
    {
        if (xmp.IndexOf(flag) is >= 0 and var at)
        {
            xmp[at + flag.Length - 2] = (byte)'0';
        }
    }

    /// <summary>
    /// Returns whether a chunk of the original belongs into the edited file: descriptions, and chunks this program does not know that
    /// are marked as independent of the picture (the last letter is a small one, PNG specification 5.4).
    /// </summary>
    private static bool IsCarriedPngChunk(string type)
        => Array.IndexOf(PngMetadataChunks, type) >= 0
            || (char.IsAsciiLetterLower(type[0]) && char.IsAsciiLetterLower(type[3]) && Array.IndexOf(PngLayoutChunks, type) < 0);

    private static List<(int Offset, int Length, string Type)> PngChunks(ReadOnlySpan<byte> data)
    {
        var chunks = new List<(int, int, string)>();
        var at = PngSignature.Length;
        while (at + 12 <= data.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data[at..]);
            if (length > int.MaxValue - 12 || at + 12 + (long)length > data.Length)
            {
                break;
            }

            var type = Encoding.ASCII.GetString(data.Slice(at + 4, 4));
            chunks.Add((at, 12 + (int)length, type));
            at += 12 + (int)length;
            if (type == "IEND")
            {
                break;
            }
        }

        return chunks;
    }

    private static byte[]? CarryPng(ReadOnlySpan<byte> source, ReadOnlySpan<byte> encoded)
    {
        var carried = new List<byte[]>();
        foreach (var (offset, length, type) in PngChunks(source))
        {
            if (!IsCarriedPngChunk(type))
            {
                continue;
            }

            var chunk = source.Slice(offset, length).ToArray();
            if (type == "eXIf")
            {
                MakeUpToDate(chunk.AsSpan(8, length - 12));
                BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(length - 4), Crc32(chunk.AsSpan(4, length - 8)));
            }

            carried.Add(chunk);
        }

        if (carried.Count == 0)
        {
            return null;
        }

        var chunks = PngChunks(encoded);
        if (!chunks.Any(c => c.Type == "IDAT"))
        {
            return null;
        }

        using var output = new MemoryStream(encoded.Length + carried.Sum(c => c.Length));
        output.Write(PngSignature);
        var inserted = false;
        var position = PngSignature.Length;
        foreach (var (offset, length, type) in chunks)
        {
            if (!inserted && type == "IDAT")
            {
                carried.ForEach(c => output.Write(c));
                inserted = true;
            }

            if (Array.IndexOf(PngMetadataChunks, type) < 0)
            {
                output.Write(encoded.Slice(offset, length));
            }

            position = offset + length;
        }

        output.Write(encoded[position..]);
        return output.ToArray();
    }

    private static bool IsGif(ReadOnlySpan<byte> data) => data.Length > 13 && data.StartsWith("GIF8"u8);

    private static byte[]? CarryGif(ReadOnlySpan<byte> source, ReadOnlySpan<byte> encoded)
    {
        const byte Extension = 0x21, Comment = 0xFE, Application = 0xFF, Picture = 0x2C, Trailer = 0x3B;
        if (encoded[^1] != Trailer)
        {
            return null;
        }

        using var carried = new MemoryStream();
        var at = 13 + ColorTableLength(source[10]);
        while (at + 2 < source.Length && source[at] is Extension or Picture)
        {
            var start = at;
            var isExtension = source[at] == Extension;
            if (!isExtension && at + 11 > source.Length)
            {
                break;
            }

            at = SkipBlocks(source, isExtension ? at + 2 : at + 11 + ColorTableLength(source[at + 9]));
            if (at < 0)
            {
                break;
            }

            // XMP is not divided into blocks, but ends with bytes that lead every reader to its end.
            if (isExtension && (source[start + 1] == Comment || (source[start + 1] == Application && source[(start + 3)..].StartsWith("XMP DataXMP"u8))))
            {
                carried.Write(source[start..at]);
            }
        }

        return carried.Length == 0 ? null : [.. encoded[..^1], .. carried.ToArray(), Trailer];

        static int ColorTableLength(byte flags) => (flags & 0x80) == 0 ? 0 : 3 << ((flags & 7) + 1);

        static int SkipBlocks(ReadOnlySpan<byte> data, int at)
        {
            while (at < data.Length && data[at] != 0)
            {
                at += 1 + data[at];
            }

            return at < data.Length ? at + 1 : -1;
        }
    }

    private static bool IsWebP(ReadOnlySpan<byte> data) => data.Length > 30 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8);

    private static byte[]? CarryWebP(ReadOnlySpan<byte> source, ReadOnlySpan<byte> encoded)
    {
        const byte HasExif = 0x08, HasXmp = 0x04;
        using var carried = new MemoryStream();
        byte flags = 0;
        foreach (var (offset, length) in RiffChunks(source))
        {
            var chunk = source.Slice(offset, length);
            var flag = chunk.StartsWith("EXIF"u8) ? HasExif : chunk.StartsWith("XMP "u8) ? HasXmp : (byte)0;
            if (flag == 0 || (flags & flag) != 0)
            {
                continue;
            }

            flags |= flag;
            var copy = chunk.ToArray();
            if (flag == HasExif)
            {
                MakeUpToDate(copy.AsSpan(8 + (chunk[8..].StartsWith(ExifHeader) ? ExifHeader.Length : 0)));
            }

            carried.Write(copy);
        }

        if (flags == 0)
        {
            return null;
        }

        using var output = new MemoryStream(encoded.Length + (int)carried.Length + 18);
        output.Write(encoded[..12]);
        if (encoded[12..].StartsWith("VP8X"u8))
        {
            output.Write(encoded[12..]);
        }
        else if (ReadWebPSize(encoded[12..]) is var (width, height, hasAlpha))
        {
            // The simple form has no place for more than the picture: the extended one starts with a header.
            output.Write([.. "VP8X"u8, 10, 0, 0, 0, (byte)(hasAlpha ? 0x10 : 0), 0, 0, 0, .. Three(width - 1), .. Three(height - 1)]);
            output.Write(encoded[12..]);
        }
        else
        {
            return null;
        }

        output.Write(new byte[output.Length % 2]);
        output.Write(carried.ToArray());
        var result = output.ToArray();
        result[20] |= flags;
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), (uint)result.Length - 8);
        return result;

        static byte[] Three(int value) => [(byte)value, (byte)(value >> 8), (byte)(value >> 16)];
    }

    /// <summary>Returns the chunks of a WebP file as offset and length with the padding byte.</summary>
    private static List<(int Offset, int Length)> RiffChunks(ReadOnlySpan<byte> data)
    {
        var chunks = new List<(int, int)>();
        for (var at = 12; at + 8 <= data.Length;)
        {
            var length = 8L + BinaryPrimitives.ReadUInt32LittleEndian(data[(at + 4)..]);
            length += length % 2;
            if (at + length > data.Length)
            {
                break;
            }

            chunks.Add((at, (int)length));
            at += (int)length;
        }

        return chunks;
    }

    /// <summary>Reads the size from the header of a lossy or lossless WebP picture.</summary>
    private static (int Width, int Height, bool HasAlpha)? ReadWebPSize(ReadOnlySpan<byte> chunk)
    {
        if (chunk.Length < 18)
        {
            return null;
        }

        if (chunk.StartsWith("VP8L"u8) && chunk[8] == 0x2F)
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(chunk[9..]);
            return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1, (bits & (1 << 28)) != 0);
        }

        return chunk.StartsWith("VP8 "u8) && chunk[11] == 0x9D && chunk[12] == 0x01 && chunk[13] == 0x2A
            ? (BinaryPrimitives.ReadUInt16LittleEndian(chunk[14..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(chunk[16..]) & 0x3FFF, false)
            : null;
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
