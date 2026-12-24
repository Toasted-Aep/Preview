using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Pixels;

namespace PreviewClone.Imaging.Commands;

/// <summary>Clears pixels inside or outside a <see cref="SelectionMask"/> to full transparency.</summary>
internal static class PixelMasking
{
    /// <summary>Returns a copy with every pixel inside <paramref name="mask"/> transparent.</summary>
    public static ImageFrameBuffer ClearInside(ImageFrameBuffer frame, SelectionMask mask, int offsetX = 0, int offsetY = 0)
        => Clear(frame, mask, offsetX, offsetY, inside: true);

    /// <summary>Returns a copy with every pixel outside <paramref name="mask"/> transparent.</summary>
    public static ImageFrameBuffer ClearOutside(ImageFrameBuffer frame, SelectionMask mask, int offsetX = 0, int offsetY = 0)
        => Clear(frame, mask, offsetX, offsetY, inside: false);

    private static ImageFrameBuffer Clear(ImageFrameBuffer frame, SelectionMask mask, int offsetX, int offsetY, bool inside)
    {
        // Premultiplied formats store a transparent pixel as all zeros, and the straight formats treat alpha 0 as
        // transparent; gray has no alpha and is widened to colour of the same depth first.
        var result = frame.Format switch
        {
            PixelFormatKind.Gray8 => PixelConverter.Convert(frame, PixelFormatKind.Bgra8Premultiplied),
            PixelFormatKind.Gray16 => SixteenBitPixels.ToRgba(frame),
            _ => frame.Clone(),
        };

        var bpp = result.BytesPerPixel;
        for (var y = 0; y < result.Height; y++)
        {
            var row = result.GetRow(y);
            var iy = y + offsetY;
            for (var x = 0; x < result.Width; x++)
            {
                if (mask.ContainsPixel(x + offsetX, iy) == inside)
                {
                    row.Slice(x * bpp, bpp).Clear();
                }
            }
        }

        return result;
    }
}
