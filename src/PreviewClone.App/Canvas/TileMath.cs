namespace PreviewClone.App.Canvas;

/// <summary>Pure tiling arithmetic shared by the canvas controller and the thumbnail service.</summary>
public static class TileMath
{
    /// <summary>The PDF tile edge in pixels.</summary>
    public const int PdfTileSize = 512;

    /// <summary>The image tile edge in pixels (large tiles keep filtering seams rare).</summary>
    public const int ImageTileSize = 2048;

    /// <summary>The level used for the whole-page low-resolution preview of a PDF page.</summary>
    public const int PreviewLevel = int.MinValue;

    /// <summary>The longest side of a whole-page preview in pixels.</summary>
    public const int PreviewMaxSide = 384;

    /// <summary>Levels per doubling of scale (4 ⇒ 19 % steps).</summary>
    public const int LevelsPerOctave = 4;

    /// <summary>The smallest and largest supported render scales (pixels per PDF point).</summary>
    public const double MinPixelsPerPoint = 1.0 / 64, MaxPixelsPerPoint = 48;

    /// <summary>Quantizes a scale (pixels per point) to a level so small zoom changes reuse tiles.</summary>
    /// <param name="pixelsPerPoint">The exact scale.</param>
    /// <returns>The level.</returns>
    public static int QuantizeLevel(double pixelsPerPoint)
    {
        var clamped = Math.Clamp(double.IsFinite(pixelsPerPoint) ? pixelsPerPoint : 1, MinPixelsPerPoint, MaxPixelsPerPoint);
        return (int)Math.Round(Math.Log2(clamped) * LevelsPerOctave);
    }

    /// <summary>Returns the scale of a level.</summary>
    /// <param name="level">The level.</param>
    /// <returns>Pixels per point.</returns>
    public static double ScaleOfLevel(int level) => Math.Pow(2, (double)level / LevelsPerOctave);

    /// <summary>Returns the inclusive range of tile indices covering [<paramref name="start"/>, <paramref name="end"/>) pixels.</summary>
    /// <param name="start">The first pixel.</param>
    /// <param name="end">The pixel after the last.</param>
    /// <param name="total">The total pixel extent.</param>
    /// <param name="tileSize">The tile edge.</param>
    /// <returns>The first and last tile index, or (0, -1) when empty.</returns>
    public static (int First, int Last) TileRange(double start, double end, int total, int tileSize)
    {
        var s = Math.Max(0, (int)Math.Floor(start));
        var e = Math.Min(total, (int)Math.Ceiling(end));
        if (e <= s)
        {
            return (0, -1);
        }

        return (s / tileSize, (e - 1) / tileSize);
    }

    /// <summary>Combines hash inputs into a stable 64-bit value.</summary>
    /// <param name="values">The values.</param>
    /// <returns>The hash.</returns>
    public static long Combine(params ReadOnlySpan<long> values)
    {
        // FNV-1a over the 64-bit inputs: deterministic across runs (unlike HashCode).
        var hash = unchecked((long)14695981039346656037UL);
        foreach (var v in values)
        {
            for (var i = 0; i < 8; i++)
            {
                hash ^= (v >> (i * 8)) & 0xFF;
                hash = unchecked(hash * 1099511628211L);
            }
        }

        return hash;
    }

    /// <summary>Hashes a double bit pattern.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The bits.</returns>
    public static long Bits(double value) => BitConverter.DoubleToInt64Bits(value);

    /// <summary>Hashes a GUID.</summary>
    /// <param name="value">The value.</param>
    /// <returns>A 64-bit hash.</returns>
    public static long Bits(Guid value)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes);
        return BitConverter.ToInt64(bytes) ^ BitConverter.ToInt64(bytes[8..]);
    }
}
