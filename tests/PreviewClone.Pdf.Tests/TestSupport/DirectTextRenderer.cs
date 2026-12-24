using System.Drawing;
using System.Globalization;
using System.Numerics;
using System.Text;
using PreviewClone.Core.Geometry;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Vortice.WIC;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>
/// Draws text with Direct2D into a bitmap: what the canvas shows, made without any code of the PDF engine. The tests compare
/// PDFium's rendering of a saved file with it.
/// </summary>
internal static class DirectTextRenderer
{
    /// <summary>One piece of text and where it is drawn, in points from the top left corner of the picture.</summary>
    /// <param name="Text">The text.</param>
    /// <param name="Font">The font family.</param>
    /// <param name="Size">The font size.</param>
    /// <param name="Left">The left edge.</param>
    /// <param name="Top">The top of the layout box; with <paramref name="Baseline"/>, the baseline of the first line.</param>
    /// <param name="Width">The width at which lines wrap, or <see langword="null"/> for no wrapping.</param>
    /// <param name="Baseline">Whether <paramref name="Top"/> is the baseline of the first line.</param>
    /// <param name="CenterWidth">The width of the cell the text is centred in, or 0.</param>
    internal sealed record Piece(string Text, string Font, float Size, double Left, double Top, double? Width = null, bool Baseline = false, double CenterWidth = 0);

    /// <summary>A text box as the canvas shows it: the text wraps inside the padding and is cut off at the edge of the box.</summary>
    /// <param name="Text">The text.</param>
    /// <param name="Font">The font family.</param>
    /// <param name="Size">The font size.</param>
    /// <param name="Place">The box in points from the top left corner of the picture (y down).</param>
    /// <param name="Rotation">The clockwise quarter turns of the text on the picture, in degrees.</param>
    /// <param name="Alignment">The alignment.</param>
    /// <param name="Padding">The padding.</param>
    internal sealed record Box(string Text, string Font, double Size, RectD Place, int Rotation = 0, TextAlignment Alignment = TextAlignment.Leading, double Padding = 4);

    /// <summary>Draws black text on white.</summary>
    /// <param name="width">The picture width in points.</param>
    /// <param name="height">The picture height in points.</param>
    /// <param name="scale">The pixels per point.</param>
    /// <param name="pieces">The texts.</param>
    /// <returns>Whether each pixel is ink (row by row).</returns>
    public static bool[,] Draw(double width, double height, double scale, params IReadOnlyList<Piece> pieces)
        => Paint(width, height, scale, (target, brush, directWrite) =>
        {
            foreach (var piece in pieces)
            {
                using var format = directWrite.CreateTextFormat(piece.Font, null!, FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, piece.Size, string.Empty);
                format.WordWrapping = piece.Width is null ? WordWrapping.NoWrap : WordWrapping.Wrap;
                using var layout = directWrite.CreateTextLayout(piece.Text, format, (float)(piece.Width ?? 10_000), 10_000);
                var x = piece.CenterWidth > 0 ? piece.Left + ((piece.CenterWidth - layout.Metrics.WidthIncludingTrailingWhitespace) / 2) : piece.Left;
                var y = piece.Baseline ? piece.Top - layout.LineMetrics[0].Baseline : piece.Top;
                target.Transform = Matrix3x2.CreateTranslation((float)x, (float)y) * Matrix3x2.CreateScale((float)scale);
                target.DrawTextLayout(Vector2.Zero, layout, brush, DrawTextOptions.NoSnap);
            }
        });

    /// <summary>Draws text boxes, black on white, without their borders.</summary>
    /// <param name="width">The picture width in points.</param>
    /// <param name="height">The picture height in points.</param>
    /// <param name="scale">The pixels per point.</param>
    /// <param name="boxes">The boxes.</param>
    /// <returns>Whether each pixel is ink (row by row).</returns>
    public static bool[,] DrawBoxes(double width, double height, double scale, params IReadOnlyList<Box> boxes)
        => Paint(width, height, scale, (target, brush, directWrite) =>
        {
            foreach (var box in boxes)
            {
                var place = box.Place;
                var (w, h) = box.Rotation % 180 == 0 ? (place.Width, place.Height) : (place.Height, place.Width);
                using var format = directWrite.CreateTextFormat(box.Font, null!, FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal, FontStretch.Normal, (float)box.Size, string.Empty);
                format.WordWrapping = WordWrapping.Wrap;
                format.TextAlignment = box.Alignment;
                using var layout = directWrite.CreateTextLayout(box.Text, format, (float)Math.Max(1, w - (2 * box.Padding)), 10_000);
                target.Transform = Matrix3x2.CreateTranslation((float)(-w / 2), (float)(-h / 2))
                    * Matrix3x2.CreateRotation((float)(box.Rotation * Math.PI / 180))
                    * Matrix3x2.CreateTranslation((float)place.Center.X, (float)place.Center.Y)
                    * Matrix3x2.CreateScale((float)scale);
                target.PushAxisAlignedClip(new Vortice.RawRectF(0, 0, (float)w, (float)h), AntialiasMode.Aliased);
                target.DrawTextLayout(new Vector2((float)box.Padding, (float)box.Padding), layout, brush, DrawTextOptions.NoSnap);
                target.PopAxisAlignedClip();
            }
        });

    private static bool[,] Paint(double width, double height, double scale, Action<ID2D1RenderTarget, ID2D1Brush, IDWriteFactory> paint)
    {
        var (w, h) = ((int)Math.Round(width * scale), (int)Math.Round(height * scale));
        using var imaging = new IWICImagingFactory();
        using var bitmap = imaging.CreateBitmap((uint)w, (uint)h, Vortice.WIC.PixelFormat.Format32bppPBGRA, BitmapCreateCacheOption.CacheOnLoad);
        using var direct2D = D2D1.D2D1CreateFactory<ID2D1Factory>();
        using var directWrite = DWrite.DWriteCreateFactory<IDWriteFactory>();
        using (var target = direct2D.CreateWicBitmapRenderTarget(bitmap, new RenderTargetProperties(new Vortice.DCommon.PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied))))
        using (var brush = target.CreateSolidColorBrush(new Color4(0, 0, 0, 1)))
        using (var unhinted = directWrite.CreateCustomRenderingParams(1, 0, 0, PixelGeometry.Flat, RenderingMode.Outline))
        {
            target.BeginDraw();
            target.TextRenderingParams = unhinted;
            target.Clear(new Color4(1, 1, 1, 1));
            target.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
            paint(target, brush, directWrite);
            target.EndDraw();
        }

        var pixels = new byte[w * h * 4];
        bitmap.CopyPixels((uint)(w * 4), pixels);
        var ink = new bool[h, w];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                ink[y, x] = pixels[((y * w) + x) * 4] < 128;
            }
        }

        return ink;
    }

    /// <summary>Skips the test when no installed font has the visible characters of a text.</summary>
    /// <param name="text">The text.</param>
    public static void RequireFonts(string text)
    {
        using var directWrite = DWrite.DWriteCreateFactory<IDWriteFactory>();
        using var fonts = directWrite.GetSystemFontCollection(false);
        var missing = text.EnumerateRunes()
            .Where(r => Rune.GetUnicodeCategory(r) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.SpaceSeparator or UnicodeCategory.NonSpacingMark))
            .Distinct()
            .ToHashSet();
        for (uint f = 0; f < fonts.FontFamilyCount && missing.Count > 0; f++)
        {
            using var family = fonts.GetFontFamily(f);
            using var font = family.GetFirstMatchingFont(FontWeight.Normal, FontStretch.Normal, Vortice.DirectWrite.FontStyle.Normal);
            missing.RemoveWhere(r => font.HasCharacter((uint)r.Value));
        }

        Assert.SkipWhen(missing.Count > 0, $"No installed font has these characters: {string.Join(' ', missing.Take(10))}");
    }

    /// <summary>
    /// Returns which part of the ink of one picture has ink of the other one at most one pixel away: 1 for the same shapes in
    /// the same places, whatever the two renderers do at the edges.
    /// </summary>
    /// <param name="ink">The picture.</param>
    /// <param name="other">The other picture, of the same size.</param>
    /// <returns>The covered part, and the number of ink pixels.</returns>
    public static (double Covered, int Count) Coverage(bool[,] ink, bool[,] other)
    {
        var (h, w) = (ink.GetLength(0), ink.GetLength(1));
        Assert.Equal((h, w), (other.GetLength(0), other.GetLength(1)));
        var (count, covered) = (0, 0);
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (!ink[y, x])
                {
                    continue;
                }

                count++;
                var near = false;
                for (var dy = Math.Max(0, y - 1); dy <= Math.Min(h - 1, y + 1) && !near; dy++)
                {
                    for (var dx = Math.Max(0, x - 1); dx <= Math.Min(w - 1, x + 1) && !near; dx++)
                    {
                        near = other[dy, dx];
                    }
                }

                covered += near ? 1 : 0;
            }
        }

        return (count == 0 ? 0 : (double)covered / count, count);
    }
}
