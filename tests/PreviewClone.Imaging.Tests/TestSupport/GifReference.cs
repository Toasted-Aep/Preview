using System.Buffers.Binary;

namespace PreviewClone.Imaging.Tests.TestSupport;

/// <summary>One frame of a GIF as a browser shows it: the whole canvas after the frame was drawn.</summary>
/// <param name="Rgba">The canvas pixels, 4 bytes each (R, G, B, A; a transparent pixel is all zero).</param>
/// <param name="Delay">The delay in hundredths of a second.</param>
/// <param name="Disposal">The disposal code of the graphic control extension.</param>
/// <param name="Left">The left edge of the stored sub-image.</param>
/// <param name="Top">The top edge of the stored sub-image.</param>
/// <param name="Width">The width of the stored sub-image.</param>
/// <param name="Height">The height of the stored sub-image.</param>
internal sealed record GifReferenceFrame(byte[] Rgba, int Delay, int Disposal, int Left, int Top, int Width, int Height);

/// <summary>
/// A small GIF89a decoder and compositor written from the specification. It shares no code with the App's decoder, so the
/// animation tests compare a saved file with what another program shows.
/// </summary>
internal sealed class GifReference
{
    private GifReference(int width, int height, int? netscapeLoop, IReadOnlyList<GifReferenceFrame> frames)
    {
        Width = width;
        Height = height;
        NetscapeLoop = netscapeLoop;
        Frames = frames;
    }

    /// <summary>Gets the canvas width.</summary>
    public int Width { get; }

    /// <summary>Gets the canvas height.</summary>
    public int Height { get; }

    /// <summary>Gets the raw NETSCAPE2.0 repeat value (0 = forever), or <see langword="null"/> without the extension (play once).</summary>
    public int? NetscapeLoop { get; }

    /// <summary>Gets the frames.</summary>
    public IReadOnlyList<GifReferenceFrame> Frames { get; }

    /// <summary>Decodes a GIF file.</summary>
    public static GifReference Decode(byte[] gif)
    {
        Assert.Equal("GIF89a"u8.ToArray(), gif[..6]);
        int width = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(6)), height = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(8));
        var p = 13;
        byte[]? global = null;
        if ((gif[10] & 0x80) != 0)
        {
            var size = 3 * (1 << ((gif[10] & 7) + 1));
            global = gif[p..(p + size)];
            p += size;
        }

        int? loop = null;
        int delay = 0, disposal = 0, transparent = -1;
        var canvas = new byte[width * height * 4];
        var frames = new List<GifReferenceFrame>();
        while (gif[p] != 0x3B)
        {
            if (gif[p] == 0x21)
            {
                if (gif[p + 1] == 0xF9)
                {
                    disposal = (gif[p + 3] >> 2) & 7;
                    delay = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(p + 4));
                    transparent = (gif[p + 3] & 1) != 0 ? gif[p + 6] : -1;
                }
                else if (gif[p + 1] == 0xFF && gif.AsSpan(p + 3, 11).SequenceEqual("NETSCAPE2.0"u8))
                {
                    loop = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(p + 16));
                }

                p += 2;
                Blocks(gif, ref p);
                continue;
            }

            Assert.Equal(0x2C, gif[p]);
            int left = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(p + 1)), top = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(p + 3));
            int w = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(p + 5)), h = BinaryPrimitives.ReadUInt16LittleEndian(gif.AsSpan(p + 7));
            var flags = gif[p + 9];
            p += 10;
            var palette = global;
            if ((flags & 0x80) != 0)
            {
                var size = 3 * (1 << ((flags & 7) + 1));
                palette = gif[p..(p + size)];
                p += size;
            }

            var minimum = gif[p++];
            var indices = Lzw(Blocks(gif, ref p), minimum, w * h);
            var before = (byte[])canvas.Clone();
            for (var y = 0; y < h; y++)
            {
                var row = (flags & 0x40) != 0 ? InterlacedRow(y, h) : y;
                for (var x = 0; x < w; x++)
                {
                    int index = indices[(y * w) + x];
                    if (index == transparent || left + x >= width || top + row >= height)
                    {
                        continue;
                    }

                    var o = (((top + row) * width) + left + x) * 4;
                    canvas[o] = palette![index * 3];
                    canvas[o + 1] = palette[(index * 3) + 1];
                    canvas[o + 2] = palette[(index * 3) + 2];
                    canvas[o + 3] = 255;
                }
            }

            frames.Add(new GifReferenceFrame((byte[])canvas.Clone(), delay, disposal, left, top, w, h));
            if (disposal == 2)
            {
                for (var y = top; y < Math.Min(height, top + h); y++)
                {
                    canvas.AsSpan(((y * width) + left) * 4, Math.Min(w, width - left) * 4).Clear();
                }
            }
            else if (disposal == 3)
            {
                canvas = before;
            }

            (delay, disposal, transparent) = (0, 0, -1);
        }

        return new GifReference(width, height, loop, frames);
    }

    /// <summary>Returns the colour of a pixel as R, G, B, A.</summary>
    public (byte R, byte G, byte B, byte A) Pixel(int frame, int x, int y)
    {
        var o = ((y * Width) + x) * 4;
        var p = Frames[frame].Rgba;
        return (p[o], p[o + 1], p[o + 2], p[o + 3]);
    }

    private static int InterlacedRow(int y, int height)
    {
        foreach (var (start, step) in new[] { (0, 8), (4, 8), (2, 4), (1, 2) })
        {
            var rows = height > start ? ((height - start - 1) / step) + 1 : 0;
            if (y < rows)
            {
                return start + (y * step);
            }

            y -= rows;
        }

        throw new InvalidDataException("Bad interlaced row.");
    }

    private static byte[] Blocks(byte[] gif, ref int p)
    {
        using var data = new MemoryStream();
        while (gif[p] != 0)
        {
            data.Write(gif, p + 1, gif[p]);
            p += gif[p] + 1;
        }

        p++;
        return data.ToArray();
    }

    private static byte[] Lzw(byte[] data, int minimum, int count)
    {
        var clear = 1 << minimum;
        var end = clear + 1;
        var table = new List<byte[]>();
        void Reset()
        {
            table.Clear();
            for (var i = 0; i < clear; i++)
            {
                table.Add([(byte)i]);
            }

            table.Add([]);
            table.Add([]);
        }

        Reset();
        var result = new byte[count];
        int written = 0, bits = minimum + 1, buffer = 0, available = 0, position = 0;
        byte[]? previous = null;
        while (true)
        {
            while (available < bits && position < data.Length)
            {
                buffer |= data[position++] << available;
                available += 8;
            }

            if (available < bits)
            {
                break;
            }

            var code = buffer & ((1 << bits) - 1);
            buffer >>= bits;
            available -= bits;
            if (code == clear)
            {
                Reset();
                bits = minimum + 1;
                previous = null;
                continue;
            }

            if (code == end)
            {
                break;
            }

            byte[] entry;
            if (code < table.Count)
            {
                entry = table[code];
            }
            else
            {
                Assert.NotNull(previous);
                entry = [.. previous, previous[0]];
            }

            foreach (var value in entry)
            {
                if (written < count)
                {
                    result[written++] = value;
                }
            }

            if (previous is not null && table.Count < 4096)
            {
                table.Add([.. previous, entry[0]]);
                if (table.Count == 1 << bits && bits < 12)
                {
                    bits++;
                }
            }

            previous = entry;
        }

        Assert.Equal(count, written);
        return result;
    }
}
