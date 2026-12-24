using System.Buffers.Binary;
using ImageMagick;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Pixels;

namespace PreviewClone.Imaging.Codecs.Animation;

/// <summary>
/// Reads animated WebP files into full pictures. The container (<c>ANIM</c> / <c>ANMF</c> chunks) is read here and each frame's
/// bitstream is decoded as a still image: Magick.NET paints the part of the canvas a first opaque partial frame does not cover
/// black instead of leaving it transparent.
/// </summary>
internal static class WebPAnimationReader
{
    private const int ChunkHeader = 8;

    /// <summary>Returns whether the file is an animated WebP.</summary>
    /// <param name="data">The file bytes (or at least its first 21).</param>
    /// <returns>Whether the animation flag is set.</returns>
    public static bool IsAnimated(ReadOnlySpan<byte> data)
        => data.Length >= 21 && data.StartsWith("RIFF"u8) && data.Slice(8, 8).SequenceEqual("WEBPVP8X"u8) && (data[20] & 0x02) != 0;

    /// <summary>Decodes every frame.</summary>
    /// <param name="data">The file bytes.</param>
    /// <param name="ct">Cancels between frames.</param>
    /// <returns>The decode result: one full, premultiplied BGRA8 picture per frame.</returns>
    /// <exception cref="InvalidDataException">The container is damaged or holds no frame.</exception>
    public static RawDecode Decode(byte[] data, CancellationToken ct)
    {
        if (!IsAnimated(data) || data.Length < 30)
        {
            throw new InvalidDataException("The file is not an animated WebP.");
        }

        var width = ReadUInt24(data, 24) + 1;
        var height = ReadUInt24(data, 27) + 1;
        var canvas = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
        var frames = new List<ImageFrameBuffer>();
        byte[]? icc = null;
        var loopCount = 0;
        var clear = (X: 0, Y: 0, Width: 0, Height: 0);
        foreach (var (id, start, length) in Chunks(data, 12, data.Length))
        {
            ct.ThrowIfCancellationRequested();
            switch (id)
            {
                case "ICCP" when length > 0:
                    icc = data.AsSpan(start, length).ToArray();
                    break;
                case "ANIM" when length >= 6:
                    loopCount = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(start + 4));
                    break;
                case "ANMF" when length > 16:
                    Clear(canvas, clear);
                    int x = ReadUInt24(data, start) * 2, y = ReadUInt24(data, start + 3) * 2;
                    int w = ReadUInt24(data, start + 6) + 1, h = ReadUInt24(data, start + 9) + 1;
                    if (x + w > width || y + h > height)
                    {
                        throw new InvalidDataException("A WebP frame lies outside the canvas.");
                    }

                    var flags = data[start + 15];
                    Draw(canvas, DecodeFrame(data, start + 16, start + length, w, h), x, y, blend: (flags & 0x02) == 0);
                    var picture = canvas.Clone();
                    picture.FrameDelay = TimeSpan.FromMilliseconds(ReadUInt24(data, start + 12));
                    frames.Add(picture);
                    clear = (flags & 0x01) != 0 ? (x, y, w, h) : default;
                    break;
            }
        }

        return frames.Count == 0
            ? throw new InvalidDataException("The animated WebP contains no frames.")
            : new RawDecode { Frames = frames, Backend = CodecBackend.Magick, IccProfile = icc, LoopCount = loopCount };
    }

    private static ImageFrameBuffer DecodeFrame(byte[] data, int start, int end, int width, int height)
    {
        using var file = new MemoryStream();
        file.Write("RIFF\0\0\0\0WEBP"u8);
        var parts = Chunks(data, start, end).Where(c => c.Id is "ALPH" or "VP8 " or "VP8L").ToArray();
        if (parts.Any(p => p.Id == "ALPH"))
        {
            // A lossy picture with a separate alpha plane needs the extended header.
            Span<byte> extended = stackalloc byte[ChunkHeader + 10];
            "VP8X"u8.CopyTo(extended);
            BinaryPrimitives.WriteInt32LittleEndian(extended[4..], 10);
            extended[8] = 0x10;
            WriteUInt24(extended[12..], width - 1);
            WriteUInt24(extended[15..], height - 1);
            file.Write(extended);
        }

        foreach (var part in parts)
        {
            file.Write(data, part.Start - ChunkHeader, ChunkHeader + part.Length);
            if ((part.Length & 1) != 0)
            {
                file.WriteByte(0);
            }
        }

        var bytes = file.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - ChunkHeader);
        using var image = new MagickImage(bytes, MagickFormat.WebP);
        if (image.Width != width || image.Height != height)
        {
            throw new InvalidDataException("A WebP frame does not have the size its header states.");
        }

        using var pixels = image.GetPixelsUnsafe();
        var bgra = pixels.ToByteArray(PixelMapping.BGRA) ?? throw new InvalidDataException("The WebP frame could not be read.");
        PixelConverter.PremultiplyBgra8(bgra);
        return new ImageFrameBuffer(width, height, width * 4, PixelFormatKind.Bgra8Premultiplied, bgra);
    }

    private static void Draw(ImageFrameBuffer canvas, ImageFrameBuffer frame, int left, int top, bool blend)
    {
        for (var y = 0; y < frame.Height; y++)
        {
            var source = frame.GetRowReadOnly(y);
            var target = canvas.GetRow(top + y).Slice(left * 4, source.Length);
            if (!blend)
            {
                source.CopyTo(target);
                continue;
            }

            for (var i = 0; i < source.Length; i += 4)
            {
                var rest = 255 - source[i + 3];
                for (var c = i; c < i + 4; c++)
                {
                    target[c] = (byte)Math.Min(255, source[c] + (((target[c] * rest) + 127) / 255));
                }
            }
        }
    }

    private static void Clear(ImageFrameBuffer canvas, (int X, int Y, int Width, int Height) area)
    {
        for (var y = area.Y; y < area.Y + area.Height; y++)
        {
            canvas.GetRow(y).Slice(area.X * 4, area.Width * 4).Clear();
        }
    }

    private static IEnumerable<(string Id, int Start, int Length)> Chunks(byte[] data, int position, int end)
    {
        while (position <= end - ChunkHeader)
        {
            var id = System.Text.Encoding.Latin1.GetString(data, position, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(position + 4));
            var start = position + ChunkHeader;
            if (length > end - start)
            {
                // Truncated: the frames before it can still be shown.
                yield break;
            }

            yield return (id, start, (int)length);
            position = start + (int)length + (int)(length & 1);
        }
    }

    private static int ReadUInt24(byte[] data, int offset) => data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16);

    private static void WriteUInt24(Span<byte> target, int value)
    {
        target[0] = (byte)value;
        target[1] = (byte)(value >> 8);
        target[2] = (byte)(value >> 16);
    }
}
