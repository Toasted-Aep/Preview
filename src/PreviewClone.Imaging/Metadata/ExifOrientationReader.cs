using System.Buffers.Binary;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Imaging.Metadata;

/// <summary>
/// Managed fallback reader for the EXIF <c>Orientation</c> tag (0x0112) in containers whose WIC decoder does not expose
/// it through <c>System.Photo.Orientation</c> (notably PNG <c>eXIf</c>). Also understands JPEG APP1, WebP <c>EXIF</c>
/// chunks and plain TIFF IFD0. Never throws on malformed data; returns <see langword="null"/> instead.
/// </summary>
internal static class ExifOrientationReader
{
    private const ushort OrientationTag = 0x0112;

    /// <summary>Reads the orientation tag from a whole file, or <see langword="null"/> when absent or unreadable.</summary>
    /// <param name="data">The file bytes.</param>
    /// <returns>The orientation, or <see langword="null"/>.</returns>
    public static ExifOrientation? TryRead(ReadOnlySpan<byte> data)
    {
        try
        {
            if (data.Length >= 8 && data[0] == 0x89 && data[1..8].SequenceEqual("PNG\r\n\x1a\n"u8))
            {
                return FromPng(data);
            }

            if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            {
                return FromJpeg(data);
            }

            if (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8))
            {
                return FromWebP(data);
            }

            if (data.Length >= 8 && (data[..4].SequenceEqual("II*\0"u8) || data[..4].SequenceEqual("MM\0*"u8)))
            {
                return FromTiff(data);
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // Truncated or malformed structure.
        }

        return null;
    }

    /// <summary>Reads the orientation from a TIFF-structured EXIF block (starting with the byte-order mark).</summary>
    /// <param name="tiff">The TIFF header and IFDs.</param>
    /// <returns>The orientation, or <see langword="null"/>.</returns>
    public static ExifOrientation? FromTiff(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8)
        {
            return null;
        }

        var little = tiff[0] == (byte)'I' && tiff[1] == (byte)'I';
        if (!little && !(tiff[0] == (byte)'M' && tiff[1] == (byte)'M'))
        {
            return null;
        }

        var ifd = ReadUInt32(tiff, 4, little);
        if (ifd < 8 || ifd + 2 > (uint)tiff.Length)
        {
            return null;
        }

        var count = ReadUInt16(tiff, (int)ifd, little);
        for (var i = 0; i < count; i++)
        {
            var entry = (int)ifd + 2 + (i * 12);
            if (entry + 12 > tiff.Length)
            {
                return null;
            }

            if (ReadUInt16(tiff, entry, little) != OrientationTag)
            {
                continue;
            }

            var type = ReadUInt16(tiff, entry + 2, little);
            int value = type switch
            {
                3 => ReadUInt16(tiff, entry + 8, little), // SHORT
                4 => (int)Math.Min(int.MaxValue, ReadUInt32(tiff, entry + 8, little)), // LONG (non-standard)
                1 => tiff[entry + 8], // BYTE (non-standard)
                _ => 0,
            };
            return value is >= 1 and <= 8 ? (ExifOrientation)value : null;
        }

        return null;
    }

    private static ExifOrientation? FromPng(ReadOnlySpan<byte> data)
    {
        var offset = 8;
        while (offset + 12 <= data.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
            var type = data.Slice(offset + 4, 4);
            if (length > (uint)(data.Length - offset - 12))
            {
                return null;
            }

            if (type.SequenceEqual("eXIf"u8))
            {
                return FromTiff(data.Slice(offset + 8, (int)length));
            }

            if (type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8))
            {
                // eXIf must precede IDAT; stop scanning image data.
                return null;
            }

            offset += 12 + (int)length;
        }

        return null;
    }

    private static ExifOrientation? FromJpeg(ReadOnlySpan<byte> data)
    {
        var offset = 2;
        while (offset + 4 <= data.Length)
        {
            if (data[offset] != 0xFF)
            {
                return null;
            }

            var marker = data[offset + 1];
            if (marker == 0xFF)
            {
                offset++;
                continue;
            }

            if (marker is 0xD9 or 0xDA)
            {
                return null;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(data[(offset + 2)..]);
            if (length < 2 || offset + 2 + length > data.Length)
            {
                return null;
            }

            var segment = data.Slice(offset + 4, length - 2);
            if (marker == 0xE1 && segment.Length > 6 && segment[..6].SequenceEqual("Exif\0\0"u8))
            {
                return FromTiff(segment[6..]);
            }

            offset += 2 + length;
        }

        return null;
    }

    private static ExifOrientation? FromWebP(ReadOnlySpan<byte> data)
    {
        var offset = 12;
        while (offset + 8 <= data.Length)
        {
            var type = data.Slice(offset, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(data[(offset + 4)..]);
            if (length > (uint)(data.Length - offset - 8))
            {
                return null;
            }

            if (type.SequenceEqual("EXIF"u8))
            {
                var exif = data.Slice(offset + 8, (int)length);
                if (exif.Length > 6 && exif[..6].SequenceEqual("Exif\0\0"u8))
                {
                    exif = exif[6..];
                }

                return FromTiff(exif);
            }

            offset += 8 + (int)length + ((int)length & 1);
        }

        return null;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset, bool little)
        => little ? BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]) : BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset, bool little)
        => little ? BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]) : BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
}
