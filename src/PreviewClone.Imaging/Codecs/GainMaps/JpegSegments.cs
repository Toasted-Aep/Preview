using System.Buffers.Binary;

namespace PreviewClone.Imaging.Codecs.GainMaps;

/// <summary>One marker segment of a JPEG header (everything before the first SOS).</summary>
/// <param name="Marker">The marker code (the byte after <c>0xFF</c>).</param>
/// <param name="Offset">The offset of the <c>0xFF</c> byte.</param>
/// <param name="TotalLength">The segment length including the marker and the length field.</param>
internal readonly record struct JpegSegment(byte Marker, int Offset, int TotalLength)
{
    /// <summary>Gets the offset of the payload (after the two-byte length field).</summary>
    public int PayloadOffset => Offset + 4;

    /// <summary>Gets the payload length.</summary>
    public int PayloadLength => TotalLength - 4;

    /// <summary>Gets the offset just past the segment.</summary>
    public int End => Offset + TotalLength;
}

/// <summary>
/// Minimal JPEG marker-segment walker and builder used by the Ultra HDR reader and writer. It never touches
/// entropy-coded data: walking stops at the first SOS, so re-muxing keeps the scan bytes exactly.
/// </summary>
internal static class JpegSegments
{
    /// <summary>The APP1 marker (EXIF, XMP).</summary>
    public const byte App1 = 0xE1;

    /// <summary>The APP2 marker (ICC, MPF, ISO 21496-1).</summary>
    public const byte App2 = 0xE2;

    /// <summary>The APP0 marker (JFIF).</summary>
    public const byte App0 = 0xE0;

    /// <summary>The start-of-scan marker.</summary>
    public const byte Sos = 0xDA;

    /// <summary>The largest payload one marker segment can carry (the 16-bit length counts itself).</summary>
    public const int MaxPayloadLength = ushort.MaxValue - 2;

    /// <summary>The standard XMP APP1 identifier, including the terminating NUL.</summary>
    public static ReadOnlySpan<byte> XmpIdentifier => "http://ns.adobe.com/xap/1.0/\0"u8;

    /// <summary>The MPF APP2 identifier, including the terminating NUL.</summary>
    public static ReadOnlySpan<byte> MpfIdentifier => "MPF\0"u8;

    /// <summary>The ISO 21496-1 APP2 identifier, including the terminating NUL.</summary>
    public static ReadOnlySpan<byte> IsoIdentifier => "urn:iso:std:iso:ts:21496:-1\0"u8;

    /// <summary>Returns whether <paramref name="data"/> starts with the SOI marker.</summary>
    /// <param name="data">The bytes.</param>
    /// <returns>Whether the bytes start a JPEG stream.</returns>
    public static bool StartsWithSoi(ReadOnlySpan<byte> data) => data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

    /// <summary>
    /// Reads the marker segments between SOI and the first SOS (the SOS segment itself is included last). Malformed
    /// or truncated headers yield the segments read so far; nothing throws.
    /// </summary>
    /// <param name="jpeg">The JPEG bytes.</param>
    /// <returns>The header segments, or an empty list when <paramref name="jpeg"/> is not a JPEG stream.</returns>
    public static List<JpegSegment> ReadHeader(ReadOnlySpan<byte> jpeg)
    {
        var segments = new List<JpegSegment>();
        if (!StartsWithSoi(jpeg))
        {
            return segments;
        }

        var pos = 2;
        while (pos + 4 <= jpeg.Length)
        {
            if (jpeg[pos] != 0xFF)
            {
                break;
            }

            var marker = jpeg[pos + 1];
            if (marker == 0xFF)
            {
                // Fill byte.
                pos++;
                continue;
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                // Stand-alone markers carry no length.
                pos += 2;
                continue;
            }

            if (marker == 0xD9)
            {
                break;
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(jpeg[(pos + 2)..]);
            if (length < 2 || pos + 2 + length > jpeg.Length)
            {
                break;
            }

            segments.Add(new JpegSegment(marker, pos, length + 2));
            if (marker == Sos)
            {
                break;
            }

            pos += 2 + length;
        }

        return segments;
    }

    /// <summary>Returns whether <paramref name="segment"/> is an APPn segment whose payload starts with <paramref name="identifier"/>.</summary>
    /// <param name="jpeg">The JPEG bytes the segment was read from.</param>
    /// <param name="segment">The segment.</param>
    /// <param name="marker">The APPn marker.</param>
    /// <param name="identifier">The identifier, including its NUL.</param>
    /// <returns>Whether the segment matches.</returns>
    public static bool Is(ReadOnlySpan<byte> jpeg, JpegSegment segment, byte marker, ReadOnlySpan<byte> identifier)
        => segment.Marker == marker && segment.PayloadLength >= identifier.Length
            && jpeg.Slice(segment.PayloadOffset, identifier.Length).SequenceEqual(identifier);

    /// <summary>Returns the payload after <paramref name="identifier"/>.</summary>
    /// <param name="jpeg">The JPEG bytes.</param>
    /// <param name="segment">A segment that matched <see cref="Is"/>.</param>
    /// <param name="identifier">The identifier.</param>
    /// <returns>The payload bytes after the identifier.</returns>
    public static ReadOnlySpan<byte> Body(ReadOnlySpan<byte> jpeg, JpegSegment segment, ReadOnlySpan<byte> identifier)
        => jpeg.Slice(segment.PayloadOffset + identifier.Length, segment.PayloadLength - identifier.Length);

    /// <summary>Finds the first APPn segment with the identifier.</summary>
    /// <param name="jpeg">The JPEG bytes.</param>
    /// <param name="segments">The header segments.</param>
    /// <param name="marker">The APPn marker.</param>
    /// <param name="identifier">The identifier.</param>
    /// <returns>The segment, or <see langword="null"/>.</returns>
    public static JpegSegment? Find(ReadOnlySpan<byte> jpeg, List<JpegSegment> segments, byte marker, ReadOnlySpan<byte> identifier)
    {
        foreach (var segment in segments)
        {
            if (Is(jpeg, segment, marker, identifier))
            {
                return segment;
            }
        }

        return null;
    }

    /// <summary>Reads the component count from the first SOFn segment (1 = grayscale, 3 = colour).</summary>
    /// <param name="jpeg">The JPEG bytes.</param>
    /// <returns>The component count, or 0 when no frame header was found.</returns>
    public static int ReadComponentCount(ReadOnlySpan<byte> jpeg)
    {
        foreach (var segment in ReadHeader(jpeg))
        {
            // SOF0..SOF15 except DHT (C4), JPG (C8) and DAC (CC).
            if (segment.Marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC && segment.PayloadLength >= 6)
            {
                return jpeg[segment.PayloadOffset + 5];
            }
        }

        return 0;
    }

    /// <summary>Builds an APPn segment.</summary>
    /// <param name="marker">The APPn marker.</param>
    /// <param name="identifier">The identifier, including its NUL.</param>
    /// <param name="body">The body after the identifier.</param>
    /// <returns>The complete segment (marker, length, payload).</returns>
    /// <exception cref="InvalidOperationException">The payload exceeds one segment.</exception>
    public static byte[] Build(byte marker, ReadOnlySpan<byte> identifier, ReadOnlySpan<byte> body)
    {
        var payload = identifier.Length + body.Length;
        if (payload > MaxPayloadLength)
        {
            throw new InvalidOperationException($"A JPEG marker segment cannot carry {payload} bytes.");
        }

        var segment = new byte[payload + 4];
        segment[0] = 0xFF;
        segment[1] = marker;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), (ushort)(payload + 2));
        identifier.CopyTo(segment.AsSpan(4));
        body.CopyTo(segment.AsSpan(4 + identifier.Length));
        return segment;
    }

    /// <summary>
    /// Rebuilds <paramref name="jpeg"/> with <paramref name="inserted"/> segments placed after SOI (and after a leading
    /// JFIF APP0) and every header segment matching <paramref name="remove"/> dropped. Scan data is copied verbatim.
    /// </summary>
    /// <param name="jpeg">The source JPEG.</param>
    /// <param name="inserted">The complete segments to insert, in order.</param>
    /// <param name="remove">Selects header segments to drop.</param>
    /// <returns>The rebuilt JPEG.</returns>
    /// <exception cref="InvalidDataException">The source has no SOS segment.</exception>
    public static byte[] Rebuild(ReadOnlySpan<byte> jpeg, IReadOnlyList<byte[]> inserted, Func<JpegSegment, bool> remove)
    {
        var segments = ReadHeader(jpeg);
        if (segments.Count == 0 || segments[^1].Marker != Sos)
        {
            throw new InvalidDataException("The JPEG stream has no scan.");
        }

        using var output = new MemoryStream(jpeg.Length + inserted.Sum(s => s.Length));
        output.Write(jpeg[..2]);
        var index = 0;
        if (segments[0].Marker == App0)
        {
            output.Write(jpeg.Slice(segments[0].Offset, segments[0].TotalLength));
            index = 1;
        }

        foreach (var segment in inserted)
        {
            output.Write(segment);
        }

        for (; index < segments.Count - 1; index++)
        {
            var segment = segments[index];
            if (!remove(segment))
            {
                output.Write(jpeg.Slice(segment.Offset, segment.TotalLength));
            }
        }

        output.Write(jpeg[segments[^1].Offset..]);
        return output.ToArray();
    }
}
