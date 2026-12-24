using System.Buffers.Binary;
using System.Text;

namespace PreviewClone.Metadata.Writing;

/// <summary>
/// Replaces the metadata segments of a JPEG (APP1 EXIF, APP1 XMP, APP13 Photoshop/IPTC) with the ones of another JPEG
/// while copying every other byte of the original verbatim. Because the quantisation tables, Huffman tables, frame
/// header, scan headers and entropy-coded data are never touched, the decoded pixels are bit-identical by
/// construction. This is the final step of the lossless metadata re-encode path: WIC produces the updated metadata
/// blocks, the original image data is kept.
/// </summary>
internal static class JpegSegmentSplicer
{
    private const byte MarkerPrefix = 0xFF;
    private const byte Soi = 0xD8;
    private const byte Eoi = 0xD9;
    private const byte Sos = 0xDA;
    private const byte App0 = 0xE0;
    private const byte App1 = 0xE1;
    private const byte App13 = 0xED;

    private static readonly byte[] ExifSignature = "Exif\0\0"u8.ToArray();
    private static readonly byte[] XmpSignature = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
    private static readonly byte[] PhotoshopSignature = Encoding.ASCII.GetBytes("Photoshop 3.0\0");

    /// <summary>Returns whether <paramref name="data"/> starts with a JPEG SOI marker.</summary>
    public static bool IsJpeg(ReadOnlySpan<byte> data) => data.Length >= 3 && data[0] == MarkerPrefix && data[1] == Soi && data[2] == MarkerPrefix;

    /// <summary>
    /// Builds a JPEG made of <paramref name="original"/> with its managed metadata segments replaced by those of
    /// <paramref name="metadataSource"/>.
    /// </summary>
    /// <param name="original">The JPEG whose image data is kept.</param>
    /// <param name="metadataSource">The JPEG whose metadata segments are used.</param>
    /// <returns>The spliced JPEG.</returns>
    /// <exception cref="InvalidDataException">Either input is not a well-formed JPEG header.</exception>
    public static byte[] Splice(byte[] original, byte[] metadataSource)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(metadataSource);
        var originalSegments = ParseHeaderSegments(original, out var originalBodyStart);
        var sourceSegments = ParseHeaderSegments(metadataSource, out _);
        var replacement = sourceSegments.Where(s => IsManaged(metadataSource, s)).ToList();

        using var output = new MemoryStream(original.Length + replacement.Sum(s => s.Length));
        output.WriteByte(MarkerPrefix);
        output.WriteByte(Soi);

        var inserted = false;
        var hasManaged = originalSegments.Any(s => IsManaged(original, s));
        for (var i = 0; i < originalSegments.Count; i++)
        {
            var segment = originalSegments[i];
            if (IsManaged(original, segment))
            {
                if (!inserted)
                {
                    WriteSegments(output, metadataSource, replacement);
                    inserted = true;
                }

                continue;
            }

            // Without existing metadata segments, insert after a leading JFIF APP0 (or right after SOI).
            if (!hasManaged && !inserted && segment.Marker != App0)
            {
                WriteSegments(output, metadataSource, replacement);
                inserted = true;
            }

            output.Write(original, segment.Offset, segment.Length);
        }

        if (!inserted)
        {
            WriteSegments(output, metadataSource, replacement);
        }

        output.Write(original, originalBodyStart, original.Length - originalBodyStart);
        return output.ToArray();
    }

    /// <summary>Returns the offset at which the scan data (first SOS marker) begins, for verification.</summary>
    /// <param name="data">The JPEG.</param>
    /// <returns>The offset of the SOS marker (or EOI when there is no scan).</returns>
    public static int GetBodyStart(byte[] data)
    {
        ParseHeaderSegments(data, out var bodyStart);
        return bodyStart;
    }

    private static void WriteSegments(Stream output, byte[] source, IEnumerable<Segment> segments)
    {
        foreach (var s in segments)
        {
            output.Write(source, s.Offset, s.Length);
        }
    }

    private static bool IsManaged(byte[] data, Segment s)
    {
        var payload = data.AsSpan(s.Offset + 4, s.Length - 4);
        return (s.Marker == App1 && (payload.StartsWith(ExifSignature) || payload.StartsWith(XmpSignature)))
            || (s.Marker == App13 && payload.StartsWith(PhotoshopSignature));
    }

    private static List<Segment> ParseHeaderSegments(byte[] data, out int bodyStart)
    {
        if (!IsJpeg(data))
        {
            throw new InvalidDataException("The data is not a JPEG file (missing SOI marker).");
        }

        var segments = new List<Segment>();
        var pos = 2;
        while (true)
        {
            if (pos >= data.Length || data[pos] != MarkerPrefix)
            {
                throw new InvalidDataException("The JPEG header is malformed (expected a marker).");
            }

            var markerStart = pos;
            while (pos < data.Length && data[pos] == MarkerPrefix)
            {
                pos++; // fill bytes
            }

            if (pos >= data.Length)
            {
                throw new InvalidDataException("The JPEG header is truncated.");
            }

            var marker = data[pos++];
            if (marker is Sos or Eoi)
            {
                bodyStart = markerStart;
                return segments;
            }

            if (marker is (>= 0xD0 and <= 0xD7) or 0x01)
            {
                segments.Add(new Segment(marker, markerStart, pos - markerStart));
                continue; // stand-alone marker without length
            }

            if (pos + 2 > data.Length)
            {
                throw new InvalidDataException("The JPEG header is truncated.");
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos, 2));
            if (length < 2 || pos + length > data.Length)
            {
                throw new InvalidDataException("A JPEG segment length is invalid.");
            }

            pos += length;
            // Normalise fill bytes away: a segment always starts at its final 0xFF.
            var start = pos - length - 2;
            segments.Add(new Segment(marker, start, length + 2));
        }
    }

    private readonly record struct Segment(byte Marker, int Offset, int Length);
}
