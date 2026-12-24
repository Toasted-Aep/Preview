using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ImageMagick;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Codecs.Animation;

/// <summary>
/// Writes GIF89a files. Colours are stored exactly when a frame has no more than 256 of them (every frame decoded from a GIF
/// does); only richer frames are reduced and dithered. Frames are written one at a time, so long animations need little memory.
/// See <see cref="AnimationCanvas"/> for how transparency survives between frames.
/// </summary>
internal static class GifWriter
{
    private const int MaxCode = 4096;
    private const int HashSize = 16384;

    /// <summary>Writes the frames.</summary>
    /// <param name="frames">The frames (full pictures).</param>
    /// <param name="output">The destination.</param>
    /// <param name="options">The encode options (alpha, repeat count and profile are used).</param>
    /// <param name="descriptor">The GIF format.</param>
    /// <param name="ct">Cancels between frames.</param>
    /// <exception cref="NotSupportedException">The picture is larger than a GIF can be.</exception>
    public static void Encode(IReadOnlyList<ImageFrameBuffer> frames, Stream output, ImageEncodeOptions options, ImageFormatDescriptor descriptor, CancellationToken ct)
    {
        var (width, height) = AnimationCanvas.Measure(frames);
        if (width > ushort.MaxValue || height > ushort.MaxValue)
        {
            throw new NotSupportedException($"GIF images are limited to {ushort.MaxValue} pixels per side; this one is {width} × {height}.");
        }

        var keepAlpha = EncodePreparation.KeepsAlpha(options, descriptor);
        var repeats = options.LoopCount != 1;
        IEnumerable<AnimationPatch> Patches() => AnimationCanvas.Plan(frames, keepAlpha, repeats, ct);
        var shared = SharedPalette(Patches());

        output.Write("GIF89a"u8);
        Span<byte> screen = stackalloc byte[7];
        BinaryPrimitives.WriteUInt16LittleEndian(screen, (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(screen[2..], (ushort)height);
        screen[4] = (byte)(0x70 | (shared is null ? 0 : 0x80 | (shared.Bits - 1)));
        screen[5] = (byte)Math.Max(0, shared?.TransparentIndex ?? 0);
        output.Write(screen);
        shared?.Write(output);
        if (frames.Count > 1 && options.LoopCount != 1)
        {
            // The extension holds how often the animation repeats after the first play; 0 repeats it forever.
            var repeatsAfterFirst = options.LoopCount <= 0 ? 0 : Math.Min(options.LoopCount - 1, ushort.MaxValue);
            output.Write([0x21, 0xFF, 0x0B, .. "NETSCAPE2.0"u8, 0x03, 0x01, (byte)repeatsAfterFirst, (byte)(repeatsAfterFirst >> 8), 0x00]);
        }

        if (EncodePreparation.EmbeddableProfile(options, gray: false) is { } icc)
        {
            output.Write([0x21, 0xFF, 0x0B, .. "ICCRGBG1012"u8]);
            WriteBlocks(output, icc);
        }

        var index = 0;
        foreach (var patch in Patches())
        {
            var (palette, indices) = shared is not null ? (shared, shared.Map(patch.Pixels)) : Reduce(patch);
            WriteFrame(output, patch, palette, indices, isShared: shared is not null, frames.Count > 1 ? DelayOf(frames[index]) : 0);
            index++;
        }

        output.WriteByte(0x3B);
    }

    /// <summary>Returns the delay in hundredths of a second; a delay shorter than one tick stays a delay.</summary>
    private static int DelayOf(ImageFrameBuffer frame)
    {
        var ticks = (frame.FrameDelay ?? TimeSpan.Zero).TotalMilliseconds / 10.0;
        return ticks <= 0 ? 0 : (int)Math.Clamp(Math.Round(ticks), 1, ushort.MaxValue);
    }

    /// <summary>Returns one palette for the whole file when all patches together fit into it, otherwise <see langword="null"/>.</summary>
    private static Palette? SharedPalette(IEnumerable<AnimationPatch> patches)
    {
        var colours = new HashSet<uint>();
        foreach (var patch in patches)
        {
            var last = 1u;
            foreach (var pixel in patch.Pixels)
            {
                if (pixel != last && colours.Add(last = pixel) && colours.Count > AnimationCanvas.MaxColours)
                {
                    return null;
                }
            }
        }

        return new Palette(colours);
    }

    private static (Palette Palette, byte[] Indices) Reduce(AnimationPatch patch)
    {
        if (AnimationCanvas.CountColours(patch.Pixels, AnimationCanvas.MaxColours) <= AnimationCanvas.MaxColours)
        {
            var exact = new Palette(new HashSet<uint>(patch.Pixels));
            return (exact, exact.Map(patch.Pixels));
        }

        // Too many colours: reduce what the viewer sees. Transparent pixels repeat their neighbour so that they add no
        // colour of their own, and are put back afterwards.
        var transparent = Array.IndexOf(patch.Pixels, 0u) >= 0;
        var opaque = new uint[patch.Shown.Length];
        var last = Array.Find(patch.Shown, p => p != 0);
        for (var i = 0; i < opaque.Length; i++)
        {
            opaque[i] = last = patch.Shown[i] != 0 ? patch.Shown[i] : last;
        }

        using var image = new MagickImage(MagickColors.Black, (uint)patch.Width, (uint)patch.Height);
        image.ImportPixels(MemoryMarshal.AsBytes<uint>(opaque).ToArray(), new PixelImportSettings((uint)patch.Width, (uint)patch.Height, StorageType.Char, PixelMapping.BGRA));
        image.Alpha(AlphaAction.Off);
        image.Quantize(new QuantizeSettings { Colors = (uint)(AnimationCanvas.MaxColours - (transparent ? 1 : 0)) });
        using var pixels = image.GetPixelsUnsafe();
        var reduced = pixels.ToByteArray(PixelMapping.BGRA) ?? throw new InvalidDataException("The reduced colours could not be read.");
        var result = MemoryMarshal.Cast<byte, uint>(reduced).ToArray();
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = patch.Pixels[i] == 0 ? 0 : result[i] | 0xFF000000u;
        }

        var palette = new Palette(new HashSet<uint>(result));
        return (palette, palette.Map(result));
    }

    private static void WriteFrame(Stream output, AnimationPatch patch, Palette palette, byte[] indices, bool isShared, int delay)
    {
        var disposal = patch.ClearAfter ? 2 : 1;
        output.Write([0x21, 0xF9, 0x04, (byte)((disposal << 2) | (palette.TransparentIndex >= 0 ? 1 : 0)), (byte)delay, (byte)(delay >> 8), (byte)Math.Max(0, palette.TransparentIndex), 0x00]);
        Span<byte> descriptor = stackalloc byte[10];
        descriptor[0] = 0x2C;
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[1..], (ushort)patch.Left);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[3..], (ushort)patch.Top);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[5..], (ushort)patch.Width);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[7..], (ushort)patch.Height);
        descriptor[9] = (byte)(isShared ? 0 : 0x80 | (palette.Bits - 1));
        output.Write(descriptor);
        if (!isShared)
        {
            palette.Write(output);
        }

        var codeSize = Math.Max(2, palette.Bits);
        output.WriteByte((byte)codeSize);
        WriteBlocks(output, Compress(indices, codeSize));
    }

    private static void WriteBlocks(Stream output, ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            var length = Math.Min(255, data.Length);
            output.WriteByte((byte)length);
            output.Write(data[..length]);
            data = data[length..];
        }

        output.WriteByte(0);
    }

    /// <summary>GIF's variable-width LZW: codes grow from <paramref name="codeSize"/> + 1 to 12 bits, then the table restarts.</summary>
    private static byte[] Compress(ReadOnlySpan<byte> indices, int codeSize)
    {
        var clear = 1 << codeSize;
        var data = new MemoryStream(Math.Max(16, indices.Length / 4));
        var keys = new int[HashSize];
        var codes = new short[HashSize];
        Array.Fill(keys, -1);
        int bits = codeSize + 1, next = clear + 2, buffer = 0, used = 0;
        void Put(int code)
        {
            buffer |= code << used;
            used += bits;
            while (used >= 8)
            {
                data.WriteByte((byte)buffer);
                buffer >>= 8;
                used -= 8;
            }
        }

        Put(clear);
        int prefix = indices[0];
        foreach (var index in indices[1..])
        {
            var key = (prefix << 8) | index;
            var slot = (int)((uint)key * 2654435761u >> 18);
            while (keys[slot] >= 0 && keys[slot] != key)
            {
                slot = (slot + 1) & (HashSize - 1);
            }

            if (keys[slot] == key)
            {
                prefix = codes[slot];
                continue;
            }

            Put(prefix);
            prefix = index;
            if (next == MaxCode)
            {
                Put(clear);
                Array.Fill(keys, -1);
                bits = codeSize + 1;
                next = clear + 2;
                continue;
            }

            if (next == 1 << bits)
            {
                bits++;
            }

            keys[slot] = key;
            codes[slot] = (short)next++;
        }

        Put(prefix);
        if (next == 1 << bits && bits < 12)
        {
            bits++;
        }

        Put(clear + 1);
        if (used > 0)
        {
            data.WriteByte((byte)buffer);
        }

        return data.ToArray();
    }

    /// <summary>A GIF colour table with an optional transparent entry (the last one).</summary>
    private sealed class Palette
    {
        private readonly uint[] _colours;
        private readonly Dictionary<uint, byte> _indexOf;

        public Palette(HashSet<uint> values)
        {
            _colours = [.. values.Where(v => v != 0).Order()];
            _indexOf = new Dictionary<uint, byte>(values.Count);
            for (var i = 0; i < _colours.Length; i++)
            {
                _indexOf[_colours[i]] = (byte)i;
            }

            TransparentIndex = -1;
            if (values.Contains(0))
            {
                TransparentIndex = _colours.Length;
                _indexOf[0] = (byte)TransparentIndex;
            }

            Bits = 1;
            while (1 << Bits < _indexOf.Count)
            {
                Bits++;
            }
        }

        /// <summary>Gets the index of the transparent entry, or -1.</summary>
        public int TransparentIndex { get; }

        /// <summary>Gets the bits per index: the table has 2^Bits entries.</summary>
        public int Bits { get; }

        public byte[] Map(uint[] pixels)
        {
            var result = new byte[pixels.Length];
            var last = pixels[0];
            var index = _indexOf[last];
            for (var i = 0; i < pixels.Length; i++)
            {
                if (pixels[i] != last)
                {
                    last = pixels[i];
                    index = _indexOf[last];
                }

                result[i] = index;
            }

            return result;
        }

        public void Write(Stream output)
        {
            var table = new byte[3 << Bits];
            for (var i = 0; i < _colours.Length; i++)
            {
                table[i * 3] = (byte)(_colours[i] >> 16);
                table[(i * 3) + 1] = (byte)(_colours[i] >> 8);
                table[(i * 3) + 2] = (byte)_colours[i];
            }

            output.Write(table);
        }
    }
}
