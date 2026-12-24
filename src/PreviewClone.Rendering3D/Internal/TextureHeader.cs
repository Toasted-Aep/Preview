using System.Buffers.Binary;
using System.Buffers.Text;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>
/// The size an encoded image declares, read without decoding it: a file of a few kilobytes can declare gigabytes of pixels,
/// so the memory for a texture is reserved from this before any codec runs.
/// </summary>
/// <param name="Width">The declared width.</param>
/// <param name="Height">The declared height.</param>
/// <param name="IsDeep">Whether the channels have more than 8 bits (decoded as half or full floats).</param>
/// <param name="Frames">The number of images a codec would decode (<see cref="Animated"/> for animations).</param>
internal readonly record struct TextureHeader(long Width, long Height, bool IsDeep, int Frames = 1)
{
    /// <summary>The frame count of animated formats, which no scene format allows as a texture.</summary>
    public const int Animated = int.MaxValue;

    private const int MaxDirectories = 256;

    /// <summary>Reads the header of the image formats scenes use.</summary>
    /// <param name="data">The encoded image.</param>
    /// <returns>The header, or <see langword="null"/> when the format or its size is not recognised.</returns>
    public static TextureHeader? TryRead(ReadOnlySpan<byte> data)
    {
        try
        {
            var header = Read(data);
            return header is { Width: > 0, Height: > 0 } ? header : null;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            return null; // truncated
        }
    }

    private static TextureHeader? Read(ReadOnlySpan<byte> d)
    {
        if (d.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]))
        {
            return new TextureHeader(BinaryPrimitives.ReadUInt32BigEndian(d[16..]), BinaryPrimitives.ReadUInt32BigEndian(d[20..]), d[24] > 8);
        }

        if (d.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8]))
        {
            return Jpeg(d);
        }

        if (d.StartsWith((ReadOnlySpan<byte>)[0x76, 0x2F, 0x31, 0x01]))
        {
            return OpenExr(d);
        }

        if (d.StartsWith("#?"u8))
        {
            return Radiance(d);
        }

        if (d.StartsWith("GIF8"u8))
        {
            return new TextureHeader(BinaryPrimitives.ReadUInt16LittleEndian(d[6..]), BinaryPrimitives.ReadUInt16LittleEndian(d[8..]), false, Animated);
        }

        if (d.StartsWith("BM"u8))
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(d[14..]) == 12
                ? new TextureHeader(BinaryPrimitives.ReadUInt16LittleEndian(d[18..]), BinaryPrimitives.ReadUInt16LittleEndian(d[20..]), false)
                : new TextureHeader(BinaryPrimitives.ReadInt32LittleEndian(d[18..]), Math.Abs((long)BinaryPrimitives.ReadInt32LittleEndian(d[22..])), false);
        }

        if (d.StartsWith("RIFF"u8) && d[8..].StartsWith("WEBP"u8))
        {
            return WebP(d);
        }

        if (d.StartsWith("II*\0"u8) || d.StartsWith("MM\0*"u8))
        {
            return Tiff(d, littleEndian: d[0] == (byte)'I');
        }

        if (d.StartsWith("DDS "u8))
        {
            return new TextureHeader(BinaryPrimitives.ReadUInt32LittleEndian(d[16..]), BinaryPrimitives.ReadUInt32LittleEndian(d[12..]), false);
        }

        return d.Length > 12 && d[4..].StartsWith("ftyp"u8) ? IsoMedia(d) : null;
    }

    private static TextureHeader? Jpeg(ReadOnlySpan<byte> d)
    {
        var at = 2;
        while (at + 9 < d.Length)
        {
            if (d[at] != 0xFF)
            {
                return null;
            }

            var marker = d[at + 1];
            if (marker is 0xFF)
            {
                at++; // fill byte
                continue;
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD8))
            {
                at += 2;
                continue;
            }

            // SOF0…SOF15 except DHT (C4), JPG (C8) and DAC (CC).
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                return new TextureHeader(BinaryPrimitives.ReadUInt16BigEndian(d[(at + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(d[(at + 5)..]), d[at + 4] > 8);
            }

            at += 2 + BinaryPrimitives.ReadUInt16BigEndian(d[(at + 2)..]);
        }

        return null;
    }

    private static TextureHeader? OpenExr(ReadOnlySpan<byte> d)
    {
        var at = 8;
        while (d[at] != 0)
        {
            var name = d[at..][..d[at..].IndexOf((byte)0)];
            at += name.Length + 1;
            at += d[at..].IndexOf((byte)0) + 1; // the type name
            var size = BinaryPrimitives.ReadInt32LittleEndian(d[at..]);
            at += 4;
            if (name.SequenceEqual("dataWindow"u8))
            {
                var box = d.Slice(at, 16);
                return new TextureHeader(
                    1L + BinaryPrimitives.ReadInt32LittleEndian(box[8..]) - BinaryPrimitives.ReadInt32LittleEndian(box),
                    1L + BinaryPrimitives.ReadInt32LittleEndian(box[12..]) - BinaryPrimitives.ReadInt32LittleEndian(box[4..]),
                    true);
            }

            if (size < 0)
            {
                return null;
            }

            at = checked(at + size);
        }

        return null;
    }

    private static TextureHeader? Radiance(ReadOnlySpan<byte> d)
    {
        var end = d.IndexOf("\n\n"u8);
        if (end < 0)
        {
            return null;
        }

        // "-Y 512 +X 1024"
        var line = d[(end + 2)..];
        line = line[..Math.Max(line.IndexOf((byte)'\n'), 0)];
        long first = 0, second = 0;
        for (var i = 0; i < 2; i++)
        {
            var space = line.IndexOf((byte)' ');
            if (space < 0 || !Utf8Parser.TryParse(line[(space + 1)..], out long value, out var used))
            {
                return null;
            }

            (first, second) = (second, value);
            line = line[Math.Min(line.Length, space + 1 + used + 1)..];
        }

        return new TextureHeader(second, first, true);
    }

    private static TextureHeader? WebP(ReadOnlySpan<byte> d)
    {
        var chunk = d[12..];
        if (chunk.StartsWith("VP8X"u8))
        {
            var width = 1L + (d[24] | (d[25] << 8) | (d[26] << 16));
            var height = 1L + (d[27] | (d[28] << 8) | (d[29] << 16));
            return new TextureHeader(width, height, false, (d[20] & 2) != 0 ? Animated : 1);
        }

        if (chunk.StartsWith("VP8L"u8))
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(d[21..]);
            return new TextureHeader((bits & 0x3FFF) + 1, ((bits >> 14) & 0x3FFF) + 1, false);
        }

        return chunk.StartsWith("VP8 "u8)
            ? new TextureHeader(BinaryPrimitives.ReadUInt16LittleEndian(d[26..]) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(d[28..]) & 0x3FFF, false)
            : null;
    }

    private static TextureHeader? Tiff(ReadOnlySpan<byte> d, bool littleEndian)
    {
        long width = 0, height = 0;
        var deep = false;
        var frames = 0;
        for (var ifd = U32(d, 4, littleEndian); ifd != 0 && frames < MaxDirectories; frames++)
        {
            var at = checked((int)ifd);
            var count = U16(d, at, littleEndian);
            at += 2;
            for (var i = 0; i < count; i++, at += 12)
            {
                var tag = U16(d, at, littleEndian);
                var isShort = U16(d, at + 2, littleEndian) == 3;
                switch (tag)
                {
                    case 256:
                        width = Math.Max(width, isShort ? U16(d, at + 8, littleEndian) : U32(d, at + 8, littleEndian));
                        break;
                    case 257:
                        height = Math.Max(height, isShort ? U16(d, at + 8, littleEndian) : U32(d, at + 8, littleEndian));
                        break;
                    case 258:
                        // One or two values are stored in place, more behind an offset.
                        var bits = U32(d, at + 4, littleEndian) <= 2 ? U16(d, at + 8, littleEndian) : U16(d, checked((int)U32(d, at + 8, littleEndian)), littleEndian);
                        deep |= bits > 8;
                        break;
                }
            }

            ifd = U32(d, at, littleEndian);
        }

        return new TextureHeader(width, height, deep, Math.Max(frames, 1));

        static uint U32(ReadOnlySpan<byte> d, int at, bool le) => le ? BinaryPrimitives.ReadUInt32LittleEndian(d[at..]) : BinaryPrimitives.ReadUInt32BigEndian(d[at..]);
        static ushort U16(ReadOnlySpan<byte> d, int at, bool le) => le ? BinaryPrimitives.ReadUInt16LittleEndian(d[at..]) : BinaryPrimitives.ReadUInt16BigEndian(d[at..]);
    }

    /// <summary>AVIF and HEIF: the largest image spatial extents property (<c>ispe</c>) of the metadata box.</summary>
    private static TextureHeader? IsoMedia(ReadOnlySpan<byte> d)
    {
        long width = 0, height = 0;
        for (var at = d.IndexOf("ispe"u8); at >= 0 && at + 16 <= d.Length;)
        {
            width = Math.Max(width, BinaryPrimitives.ReadUInt32BigEndian(d[(at + 8)..]));
            height = Math.Max(height, BinaryPrimitives.ReadUInt32BigEndian(d[(at + 12)..]));
            var next = d[(at + 4)..].IndexOf("ispe"u8);
            at = next < 0 ? -1 : at + 4 + next;
        }

        return new TextureHeader(width, height, true);
    }
}
