using System.Runtime.InteropServices;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Pixels;

/// <summary>Whole-buffer measurements: meaningful alpha, HDR peak and background flattening.</summary>
internal static class PixelAnalysis
{
    /// <summary>The smallest peak (relative to SDR white) that counts as extended-range content.</summary>
    public const double HdrThreshold = 1.0 + (1.0 / 1024.0);

    /// <summary>Returns <see langword="true"/> when any pixel is not fully opaque.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <returns>Whether the buffer has meaningful alpha.</returns>
    public static bool HasTransparency(ImageFrameBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        switch (buffer.Format)
        {
            case PixelFormatKind.Bgra8Premultiplied:
            case PixelFormatKind.Bgra8Straight:
                for (var y = 0; y < buffer.Height; y++)
                {
                    var row = buffer.GetRowReadOnly(y);
                    for (var p = 3; p < row.Length; p += 4)
                    {
                        if (row[p] != 255)
                        {
                            return true;
                        }
                    }
                }

                return false;

            case PixelFormatKind.Rgba16Float:
                for (var y = 0; y < buffer.Height; y++)
                {
                    var row = MemoryMarshal.Cast<byte, Half>(buffer.GetRowReadOnly(y));
                    for (var p = 3; p < row.Length; p += 4)
                    {
                        if ((float)row[p] < 1f)
                        {
                            return true;
                        }
                    }
                }

                return false;

            case PixelFormatKind.Rgba32Float:
                for (var y = 0; y < buffer.Height; y++)
                {
                    var row = MemoryMarshal.Cast<byte, float>(buffer.GetRowReadOnly(y));
                    for (var p = 3; p < row.Length; p += 4)
                    {
                        if (row[p] < 1f)
                        {
                            return true;
                        }
                    }
                }

                return false;

            default:
                return SixteenBitPixels.HasTransparency(buffer);
        }
    }

    /// <summary>
    /// Returns the brightest finite colour value relative to SDR white (premultiplied, i.e. as composited over black),
    /// at least 1. Integer formats always return 1.
    /// </summary>
    /// <param name="buffer">The buffer.</param>
    /// <returns>The peak headroom.</returns>
    public static double MeasurePeak(ImageFrameBuffer buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var peak = 1f;
        switch (buffer.Format)
        {
            case PixelFormatKind.Rgba16Float:
                for (var y = 0; y < buffer.Height; y++)
                {
                    var row = MemoryMarshal.Cast<byte, Half>(buffer.GetRowReadOnly(y));
                    for (var p = 0; p < row.Length; p += 4)
                    {
                        peak = MaxFinite(peak, (float)row[p], (float)row[p + 1], (float)row[p + 2]);
                    }
                }

                break;

            case PixelFormatKind.Rgba32Float:
                for (var y = 0; y < buffer.Height; y++)
                {
                    var row = MemoryMarshal.Cast<byte, float>(buffer.GetRowReadOnly(y));
                    for (var p = 0; p < row.Length; p += 4)
                    {
                        peak = MaxFinite(peak, row[p], row[p + 1], row[p + 2]);
                    }
                }

                break;
        }

        return peak;
    }

    /// <summary>Composites the buffer over an opaque background colour and returns an opaque copy.</summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="backgroundR">The background red component (gamma-encoded, 0..255).</param>
    /// <param name="backgroundG">The background green component.</param>
    /// <param name="backgroundB">The background blue component.</param>
    /// <returns>An opaque buffer in the same format (gray buffers are returned unchanged as a copy).</returns>
    public static ImageFrameBuffer Flatten(ImageFrameBuffer buffer, byte backgroundR = 255, byte backgroundG = 255, byte backgroundB = 255)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var result = buffer.Clone();
        switch (result.Format)
        {
            case PixelFormatKind.Bgra8Premultiplied:
                for (var y = 0; y < result.Height; y++)
                {
                    var row = result.GetRow(y);
                    for (var p = 0; p < row.Length; p += 4)
                    {
                        var inv = 255 - row[p + 3];
                        if (inv == 0)
                        {
                            continue;
                        }

                        row[p] = (byte)Math.Min(255, row[p] + PixelConverter.Premultiply(backgroundB, (byte)inv));
                        row[p + 1] = (byte)Math.Min(255, row[p + 1] + PixelConverter.Premultiply(backgroundG, (byte)inv));
                        row[p + 2] = (byte)Math.Min(255, row[p + 2] + PixelConverter.Premultiply(backgroundR, (byte)inv));
                        row[p + 3] = 255;
                    }
                }

                break;

            case PixelFormatKind.Bgra8Straight:
                for (var y = 0; y < result.Height; y++)
                {
                    var row = result.GetRow(y);
                    for (var p = 0; p < row.Length; p += 4)
                    {
                        var a = row[p + 3];
                        if (a == 255)
                        {
                            continue;
                        }

                        var inv = (byte)(255 - a);
                        row[p] = (byte)Math.Min(255, PixelConverter.Premultiply(row[p], a) + PixelConverter.Premultiply(backgroundB, inv));
                        row[p + 1] = (byte)Math.Min(255, PixelConverter.Premultiply(row[p + 1], a) + PixelConverter.Premultiply(backgroundG, inv));
                        row[p + 2] = (byte)Math.Min(255, PixelConverter.Premultiply(row[p + 2], a) + PixelConverter.Premultiply(backgroundR, inv));
                        row[p + 3] = 255;
                    }
                }

                break;

            case PixelFormatKind.Rgba16Straight:
                for (var y = 0; y < result.Height; y++)
                {
                    var row = MemoryMarshal.Cast<byte, ushort>(result.GetRow(y));
                    for (var p = 0; p < row.Length; p += 4)
                    {
                        var a = row[p + 3];
                        if (a == ushort.MaxValue)
                        {
                            continue;
                        }

                        row[p] = Over(row[p], a, backgroundR);
                        row[p + 1] = Over(row[p + 1], a, backgroundG);
                        row[p + 2] = Over(row[p + 2], a, backgroundB);
                        row[p + 3] = ushort.MaxValue;
                    }
                }

                break;

            case PixelFormatKind.Rgba16Float:
                {
                    float br = ColorTransfer.SrgbToLinear(backgroundR), bg = ColorTransfer.SrgbToLinear(backgroundG), bb = ColorTransfer.SrgbToLinear(backgroundB);
                    for (var y = 0; y < result.Height; y++)
                    {
                        var row = MemoryMarshal.Cast<byte, Half>(result.GetRow(y));
                        for (var p = 0; p < row.Length; p += 4)
                        {
                            var inv = 1f - Math.Clamp((float)row[p + 3], 0f, 1f);
                            row[p] = (Half)((float)row[p] + (br * inv));
                            row[p + 1] = (Half)((float)row[p + 1] + (bg * inv));
                            row[p + 2] = (Half)((float)row[p + 2] + (bb * inv));
                            row[p + 3] = (Half)1f;
                        }
                    }

                    break;
                }

            case PixelFormatKind.Rgba32Float:
                {
                    float br = ColorTransfer.SrgbToLinear(backgroundR), bg = ColorTransfer.SrgbToLinear(backgroundG), bb = ColorTransfer.SrgbToLinear(backgroundB);
                    for (var y = 0; y < result.Height; y++)
                    {
                        var row = MemoryMarshal.Cast<byte, float>(result.GetRow(y));
                        for (var p = 0; p < row.Length; p += 4)
                        {
                            var inv = 1f - Math.Clamp(row[p + 3], 0f, 1f);
                            row[p] += br * inv;
                            row[p + 1] += bg * inv;
                            row[p + 2] += bb * inv;
                            row[p + 3] = 1f;
                        }
                    }

                    break;
                }
        }

        return result;

        static ushort Over(ushort value, ushort alpha, byte background)
            => (ushort)((((ulong)value * alpha) + ((ulong)SixteenBitPixels.FromByte(background) * (ulong)(65535 - alpha)) + 32767) / 65535);
    }

    private static float MaxFinite(float current, float r, float g, float b)
    {
        if (float.IsFinite(r) && r > current)
        {
            current = r;
        }

        if (float.IsFinite(g) && g > current)
        {
            current = g;
        }

        if (float.IsFinite(b) && b > current)
        {
            current = b;
        }

        return current;
    }
}
