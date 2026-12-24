using System.Buffers.Binary;
using System.Runtime.InteropServices;
using ImageMagick;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Codecs;

/// <summary>
/// The merged image of a PSD file with transparency. Its colours are stored blended with white (Photoshop writes them so, and
/// readers remove the white again), its transparency is the first extra channel, and a negative layer count says that this
/// channel is transparency. Magick.NET reads RGB files that way, but does not remove the white from gray ones, and it writes
/// the plain colours, so that every save changed the partly transparent pixels.
/// </summary>
internal static class PsdTransparency
{
    /// <summary>The image resource that says whether the file has a real merged image ("maximize compatibility").</summary>
    private const int VersionInfoResource = 1057;

    private const int StripRows = 64;

    /// <summary>
    /// The largest difference (of 65535) between a layer and the merged image that still counts as rounding: 8-bit files round to
    /// steps of 257, and Photoshop calculates 16-bit files with 32768 steps.
    /// </summary>
    private const float Tolerance16 = 4f;

    /// <summary>
    /// Returns the image that holds the picture of a PSD file with its plain colours: the only layer when it is the whole picture
    /// (it has the full precision, and files by writers that forget to blend with white are only right there), otherwise the
    /// merged image with the white removed.
    /// </summary>
    /// <param name="images">What Magick.NET read: the merged image, then the layers.</param>
    /// <param name="data">The file.</param>
    /// <param name="ct">Cancels between strips.</param>
    /// <returns>One of <paramref name="images"/>, changed in place when white had to be removed.</returns>
    public static IMagickImage<float> SelectPicture(IReadOnlyList<IMagickImage<float>> images, ReadOnlySpan<byte> data, CancellationToken ct)
    {
        var merged = images[0];
        if (!merged.HasAlpha || merged.ColorSpace is not (ColorSpace.sRGB or ColorSpace.Gray) || !HasMergedImage(data))
        {
            // Opaque, or put together from the layers by Magick.NET. (CMYK files stay as they are read: see the notes in
            // docs/progress/gaps-imaging.md.)
            return merged;
        }

        // Magick.NET has removed the white from RGB files only.
        var isPlain = merged.ColorSpace == ColorSpace.sRGB;
        if (images.Count == 2 && IsWholePicture(merged, isPlain, images[1], ct))
        {
            return images[1];
        }

        if (!isPlain)
        {
            RemoveWhite(merged, ct);
        }

        return merged;
    }

    /// <summary>Returns the merged image of a picture: its colours blended with white, its transparency unchanged.</summary>
    /// <param name="layer">The picture, in <see cref="PixelFormatKind.Rgba16Straight"/> or <see cref="PixelFormatKind.Bgra8Straight"/>.</param>
    /// <returns>A new frame in the same format.</returns>
    public static ImageFrameBuffer BlendWithWhite(ImageFrameBuffer layer)
    {
        var merged = layer.Clone();
        Parallel.For(0, merged.Height, y =>
        {
            var row = merged.GetRow(y);
            if (merged.Format == PixelFormatKind.Rgba16Straight)
            {
                var pixels = MemoryMarshal.Cast<byte, ushort>(row);
                for (var p = 0; p < pixels.Length; p += 4)
                {
                    uint alpha = pixels[p + 3];
                    for (var c = 0; c < 3; c++)
                    {
                        pixels[p + c] = (ushort)((((ulong)pixels[p + c] * alpha) + ((ulong)(65535 - alpha) * 65535) + 32767) / 65535);
                    }
                }
            }
            else
            {
                for (var p = 0; p < row.Length; p += 4)
                {
                    int alpha = row[p + 3];
                    for (var c = 0; c < 3; c++)
                    {
                        row[p + c] = (byte)(((row[p + c] * alpha) + ((255 - alpha) * 255) + 127) / 255);
                    }
                }
            }
        });
        return merged;
    }

    /// <summary>
    /// Returns whether <paramref name="layer"/> shows the same picture as the merged image: over white it gives the merged colours,
    /// or its plain colours are the merged ones (written without the blending). Everything that can make a layer look different
    /// (a mask, opacity, an effect, being hidden) shows up as a difference.
    /// </summary>
    private static bool IsWholePicture(IMagickImage<float> merged, bool isPlain, IMagickImage<float> layer, CancellationToken ct)
    {
        if (!layer.HasAlpha || layer.ColorSpace != merged.ColorSpace || layer.Width != merged.Width || layer.Height != merged.Height || layer.Page.X != 0 || layer.Page.Y != 0)
        {
            return false;
        }

        using var mergedPixels = merged.GetPixelsUnsafe();
        using var layerPixels = layer.GetPixelsUnsafe();
        var mergedLayout = new ChannelLayout(mergedPixels);
        var layerLayout = new ChannelLayout(layerPixels);
        if (mergedLayout.Colors.Length != layerLayout.Colors.Length)
        {
            return false;
        }

        var tolerance = Quantum.Max / 65535f * (merged.Depth <= 8 ? 257.5f : Tolerance16);
        bool blended = true, plain = true;
        for (var y = 0; y < (int)merged.Height; y += StripRows)
        {
            ct.ThrowIfCancellationRequested();
            var rows = (uint)Math.Min(StripRows, (int)merged.Height - y);
            var stored = mergedPixels.GetArea(0, y, merged.Width, rows) ?? throw new InvalidDataException("The image pixels could not be read.");
            var values = layerPixels.GetArea(0, y, layer.Width, rows) ?? throw new InvalidDataException("The image pixels could not be read.");
            for (int m = 0, l = 0; m < stored.Length; m += mergedLayout.Count, l += layerLayout.Count)
            {
                var alpha = values[l + layerLayout.Alpha];
                if (Math.Abs(stored[m + mergedLayout.Alpha] - alpha) > 0.5f)
                {
                    return false;
                }

                var opacity = alpha / Quantum.Max;
                var white = Quantum.Max - alpha;
                for (var c = 0; c < layerLayout.Colors.Length; c++)
                {
                    // What the file holds (Magick.NET leaves the colours of fully transparent pixels alone).
                    var read = stored[m + mergedLayout.Colors[c]];
                    var inFile = isPlain && alpha > 0 ? (read * opacity) + white : read;
                    var color = values[l + layerLayout.Colors[c]];
                    blended &= Math.Abs(inFile - ((color * opacity) + white)) <= tolerance;
                    plain &= Math.Abs(inFile - color) <= tolerance;
                }

                if (!blended && !plain)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void RemoveWhite(IMagickImage<float> image, CancellationToken ct)
    {
        using var pixels = image.GetPixelsUnsafe();
        var layout = new ChannelLayout(pixels);
        for (var y = 0; y < (int)image.Height; y += StripRows)
        {
            ct.ThrowIfCancellationRequested();
            var rows = (uint)Math.Min(StripRows, (int)image.Height - y);
            var values = pixels.GetArea(0, y, image.Width, rows) ?? throw new InvalidDataException("The image pixels could not be read.");
            for (var p = 0; p < values.Length; p += layout.Count)
            {
                var alpha = values[p + layout.Alpha];
                if (alpha <= 0 || alpha >= Quantum.Max)
                {
                    continue;
                }

                foreach (var c in layout.Colors)
                {
                    values[p + c] = Math.Clamp((float)((values[p + c] - (Quantum.Max - alpha)) * (double)Quantum.Max / alpha), 0f, Quantum.Max);
                }
            }

            pixels.SetArea(0, y, image.Width, rows, values);
        }
    }

    /// <summary>Returns whether the file has a real merged image; without one Magick.NET combines the layers itself, without white.</summary>
    private static bool HasMergedImage(ReadOnlySpan<byte> data)
    {
        // Header, colour mode data (length and bytes), image resources (length and blocks).
        const int headerLength = 26;
        if (!TryReadLength(data, headerLength, out var colorModeLength) || !TryReadLength(data, headerLength + 4 + colorModeLength, out var resourcesLength))
        {
            return true;
        }

        var start = headerLength + 8 + colorModeLength;
        var resources = data.Slice(start, Math.Min(resourcesLength, data.Length - start));
        var position = 0;
        while (position + 12 <= resources.Length && resources.Slice(position, 4).SequenceEqual("8BIM"u8))
        {
            var id = BinaryPrimitives.ReadUInt16BigEndian(resources[(position + 4)..]);
            var nameLength = resources[position + 6] + 1;
            position += 6 + nameLength + (nameLength % 2);
            if (!TryReadLength(resources, position, out var length))
            {
                return true;
            }

            position += 4;
            if (id == VersionInfoResource)
            {
                // The version (4 bytes), then the flag.
                return length < 5 || position + 4 >= resources.Length || resources[position + 4] != 0;
            }

            position += length + (length % 2);
        }

        return true;
    }

    /// <summary>Reads a block length that stays inside the data.</summary>
    private static bool TryReadLength(ReadOnlySpan<byte> data, int position, out int length)
    {
        length = 0;
        if (position < 0 || position > data.Length - 4)
        {
            return false;
        }

        var value = BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
        if (value > (uint)(data.Length - position - 4))
        {
            return false;
        }

        length = (int)value;
        return true;
    }

    /// <summary>
    /// Where the channels are in the pixels of an image with transparency. Gray files are read with a palette, so there is an
    /// index channel as well, which must not be touched.
    /// </summary>
    private sealed class ChannelLayout
    {
        public ChannelLayout(IPixelCollection<float> pixels)
        {
            Count = (int)pixels.Channels;
            Alpha = (int)(pixels.GetChannelIndex(PixelChannel.Alpha) ?? throw new InvalidDataException("The image has no transparency channel."));
            Colors = [.. new[] { PixelChannel.Red, PixelChannel.Green, PixelChannel.Blue }
                .Select(c => pixels.GetChannelIndex(c))
                .OfType<uint>()
                .Select(i => (int)i)
                .Where(i => i < Count && i != Alpha)
                .Distinct()];
        }

        public int Count { get; }

        public int Alpha { get; }

        public int[] Colors { get; }
    }
}
