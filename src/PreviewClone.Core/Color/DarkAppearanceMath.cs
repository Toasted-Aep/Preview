using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Color;

/// <summary>
/// The CPU reference of PDF Dark Appearance (M2-DESIGN §1 and §3): a hue- and chroma-preserving OKLCH lightness inversion
/// <c>L' = PaperL + (InkL − PaperL)·(1 − L)</c>, with chroma scaled by <see cref="DarkAppearanceParameters.ChromaScale"/>
/// and then reduced at constant L' and hue until the colour fits the sRGB gamut.
/// </summary>
/// <remarks>
/// Tile mixing (<see cref="ApplyToTile"/>): each pixel is un-premultiplied, decoded to linear light, mapped, then mixed with
/// the original <b>in linear light</b> by the photo-mask coverage <c>m = mask / 255</c>
/// (<c>out = mapped·(1 − m) + original·m</c>), re-encoded and re-premultiplied. Alpha is preserved. The renderer's tile
/// shader implements exactly this.
/// </remarks>
public static class DarkAppearanceMath
{
    /// <summary>Maps an OKLab lightness through the inversion (input clamped to [0, 1]).</summary>
    /// <param name="l">The source lightness.</param>
    /// <param name="parameters">The parameters.</param>
    /// <returns>The mapped lightness.</returns>
    public static double MapLightness(double l, DarkAppearanceParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var clamped = double.IsNaN(l) ? 0 : Math.Clamp(l, 0.0, 1.0);
        return parameters.PaperL + ((parameters.InkL - parameters.PaperL) * (1.0 - clamped));
    }

    /// <summary>Maps an OKLCH colour (hue kept; chroma scaled and fitted to the sRGB gamut).</summary>
    /// <param name="color">The source colour.</param>
    /// <param name="parameters">The parameters.</param>
    /// <returns>The mapped, in-gamut colour.</returns>
    public static OkLch Map(OkLch color, DarkAppearanceParameters parameters)
        => ColorSpaces.FitChromaToSrgbGamut(new OkLch(MapLightness(color.L, parameters), color.C * parameters.ChromaScale, color.H));

    /// <summary>Maps a linear sRGB colour.</summary>
    /// <param name="color">The source colour (linear light).</param>
    /// <param name="parameters">The parameters.</param>
    /// <returns>The mapped colour in linear light, inside the sRGB gamut.</returns>
    public static LinearRgb Map(LinearRgb color, DarkAppearanceParameters parameters)
    {
        var mapped = Map(ColorSpaces.ToOkLch(ColorSpaces.LinearSrgbToOkLab(color)), parameters);
        var rgb = ColorSpaces.OkLabToLinearSrgb(ColorSpaces.ToOkLab(mapped));
        return new LinearRgb(Math.Clamp(rgb.R, 0, 1), Math.Clamp(rgb.G, 0, 1), Math.Clamp(rgb.B, 0, 1));
    }

    /// <summary>Maps an 8-bit sRGB colour (straight alpha, preserved).</summary>
    /// <param name="srgb">The source colour.</param>
    /// <param name="parameters">The parameters.</param>
    /// <returns>The mapped colour.</returns>
    public static ColorRgba Map(ColorRgba srgb, DarkAppearanceParameters parameters)
        => ColorSpaces.ToSrgb(Map(ColorSpaces.ToLinear(srgb), parameters), srgb.A);

    /// <summary>
    /// Applies Dark Appearance to a tile, keeping masked photo pixels in their original colours (see the class remarks).
    /// </summary>
    /// <param name="tile">The tile (BGRA8 premultiplied/straight, Gray8 or float formats).</param>
    /// <param name="parameters">The parameters.</param>
    /// <param name="photoMask">A Gray8 mask of the same size (255 = photo, kept), or <see langword="null"/> to map everything.</param>
    /// <returns>A new buffer in the tile's format.</returns>
    /// <exception cref="ArgumentException">The mask is not Gray8 or its size differs from the tile.</exception>
    public static ImageFrameBuffer ApplyToTile(ImageFrameBuffer tile, DarkAppearanceParameters parameters, ImageFrameBuffer? photoMask = null)
    {
        ArgumentNullException.ThrowIfNull(tile);
        ArgumentNullException.ThrowIfNull(parameters);
        if (photoMask is not null && (photoMask.Format != PixelFormatKind.Gray8 || photoMask.Width != tile.Width || photoMask.Height != tile.Height))
        {
            throw new ArgumentException("The photo mask must be Gray8 and the same size as the tile.", nameof(photoMask));
        }

        var output = ImageFrameBuffer.Create(tile.Width, tile.Height, tile.Format, tile.DpiX, tile.DpiY);
        var row = new float[tile.Width * 4];
        var cache = new Dictionary<(float, float, float), LinearRgb>();
        for (var y = 0; y < tile.Height; y++)
        {
            PixelRows.Read(tile, y, row);
            var maskRow = photoMask is null ? default : photoMask.GetRowReadOnly(y);
            for (var x = 0; x < tile.Width; x++)
            {
                var o = x * 4;
                var m = photoMask is null ? 0.0 : maskRow[x] / 255.0;
                if (m >= 1.0)
                {
                    continue;
                }

                var key = (row[o], row[o + 1], row[o + 2]);
                if (!cache.TryGetValue(key, out var mapped))
                {
                    mapped = Map(new LinearRgb(key.Item1, key.Item2, key.Item3), parameters);
                    if (cache.Count < 65536)
                    {
                        cache[key] = mapped;
                    }
                }

                row[o] = (float)((mapped.R * (1 - m)) + (row[o] * m));
                row[o + 1] = (float)((mapped.G * (1 - m)) + (row[o + 1] * m));
                row[o + 2] = (float)((mapped.B * (1 - m)) + (row[o + 2] * m));
            }

            PixelRows.Write(output, y, row);
        }

        return output;
    }
}
