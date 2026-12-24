namespace PreviewClone.QuickLook.Media;

/// <summary>
/// The memory of a decoded video picture: brightness for every pixel, then the two colour values for every four pixels in turn (NV12,
/// or P010 with two bytes for each value).
/// </summary>
/// <param name="Pitch">The bytes from one line to the next.</param>
/// <param name="Lines">The lines of brightness that are stored; decoders round them up.</param>
/// <param name="Depth">The bytes of a value, 1 or 2.</param>
/// <param name="Width">The width that is shown.</param>
/// <param name="Height">The height that is shown.</param>
/// <param name="IsHighDefinition">Whether the colours are those of HD video (BT.709), and not of older video (BT.601).</param>
/// <param name="IsFullRange">Whether black is 0, and not 16.</param>
internal readonly record struct VideoPixels(int Pitch, int Lines, int Depth, int Width, int Height, bool IsHighDefinition, bool IsFullRange)
{
    private const int MostSamples = 4;

    /// <summary>Makes a small picture for the screen.</summary>
    /// <param name="data">The memory.</param>
    /// <param name="width">The width of the small picture before it is turned.</param>
    /// <param name="height">Its height before it is turned.</param>
    /// <param name="rotation">How it is turned, in degrees to the right.</param>
    /// <returns>The picture.</returns>
    public FilmstripPicture ToPicture(ReadOnlySpan<byte> data, int width, int height, int rotation)
    {
        if (Pitch < Width * Depth || Lines < Height || data.Length < (long)Pitch * (Lines + (Lines / 2)))
        {
            throw new InvalidDataException("The picture is incomplete.");
        }

        var (shownWidth, shownHeight) = rotation is 90 or 270 ? (height, width) : (width, height);
        var pixels = new byte[width * height * 4];
        var (across, down) = (Count(Width, width), Count(Height, height));
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (light, blue, red) = (0, 0, 0);
                for (var j = 0; j < down; j++)
                {
                    var line = (int)(((y * down) + j + 0.5) * Height / (height * down));
                    for (var i = 0; i < across; i++)
                    {
                        // Of a value with two bytes the second one is the larger part.
                        var column = (int)(((x * across) + i + 0.5) * Width / (width * across));
                        var colour = (Pitch * (Lines + Math.Min(line / 2, (Lines / 2) - 1))) + (column / 2 * 2 * Depth);
                        light += data[(Pitch * line) + (column * Depth) + Depth - 1];
                        blue += data[colour + Depth - 1];
                        red += data[colour + (2 * Depth) - 1];
                    }
                }

                var (toX, toY) = rotation switch
                {
                    90 => (height - 1 - y, x),
                    180 => (width - 1 - x, height - 1 - y),
                    270 => (y, width - 1 - x),
                    _ => (x, y),
                };
                double samples = across * down;
                Write(pixels.AsSpan(((toY * shownWidth) + toX) * 4, 4), light / samples, (blue / samples) - 128, (red / samples) - 128);
            }
        }

        return new FilmstripPicture(shownWidth, shownHeight, pixels);

        static int Count(int source, int target) => Math.Clamp(source / Math.Max(1, target), 1, MostSamples);
    }

    private void Write(Span<byte> pixel, double light, double blue, double red)
    {
        if (!IsFullRange)
        {
            light = (light - 16) * 255 / 219;
            blue = blue * 255 / 224;
            red = red * 255 / 224;
        }

        var (toRed, greenOfBlue, greenOfRed, toBlue) = IsHighDefinition ? (1.5748, 0.1873, 0.4681, 1.8556) : (1.402, 0.3441, 0.7141, 1.772);
        pixel[0] = ToByte(light + (toBlue * blue));
        pixel[1] = ToByte(light - (greenOfBlue * blue) - (greenOfRed * red));
        pixel[2] = ToByte(light + (toRed * red));
        pixel[3] = 255;

        static byte ToByte(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
    }
}
