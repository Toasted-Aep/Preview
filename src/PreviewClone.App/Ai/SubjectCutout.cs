using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Ai;

/// <summary>Applies subject masks to pixels (Copy Subject, Remove Background on PDF image objects).</summary>
internal static class SubjectCutout
{
    /// <summary>
    /// Returns the image with the mask applied as straight alpha (BGRA8, or RGBA16 for 16-bit images; same size): the result
    /// alpha is the source alpha times the mask. A mask of another size is sampled bilinearly.
    /// </summary>
    /// <param name="image">The source pixels.</param>
    /// <param name="mask">The subject mask (255 = keep).</param>
    /// <returns>The cut-out.</returns>
    public static ImageFrameBuffer Apply(ImageFrameBuffer image, AlphaMask mask)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(mask);

        // The Imaging cut-out multiplies the source coverage by the mask and re-estimates soft-edge colours.
        var masked = PreviewClone.Imaging.Subject.SubjectCutout.ApplyMask(image, mask);
        if (masked.Format == PixelFormatKind.Rgba16Straight)
        {
            return masked;
        }

        var straight = ClipboardWriter.ToStraightBgra(masked);
        var result = ImageFrameBuffer.Create(image.Width, image.Height, PixelFormatKind.Bgra8Straight, image.DpiX, image.DpiY);
        var stride = image.Width * 4;
        for (var y = 0; y < image.Height; y++)
        {
            straight.AsSpan(y * stride, stride).CopyTo(result.GetRow(y));
        }

        return result;
    }

    /// <summary>Applies the mask and crops to the subject's bounds (with a small margin); the whole image when the mask is empty.</summary>
    /// <param name="image">The source pixels.</param>
    /// <param name="mask">The subject mask.</param>
    /// <returns>The cropped cut-out.</returns>
    public static ImageFrameBuffer ApplyAndCrop(ImageFrameBuffer image, AlphaMask mask)
    {
        var cut = Apply(image, mask);
        var sx = mask.Width / (double)image.Width;
        var sy = mask.Height / (double)image.Height;
        if (mask.GetBounds(32) is not { } bounds)
        {
            return cut;
        }

        var margin = 2;
        var left = Math.Clamp((int)Math.Floor(bounds.X / sx) - margin, 0, image.Width - 1);
        var top = Math.Clamp((int)Math.Floor(bounds.Y / sy) - margin, 0, image.Height - 1);
        var right = Math.Clamp((int)Math.Ceiling((bounds.X + bounds.Width) / sx) + margin, left + 1, image.Width);
        var bottom = Math.Clamp((int)Math.Ceiling((bounds.Y + bounds.Height) / sy) + margin, top + 1, image.Height);
        var cropped = ImageFrameBuffer.Create(right - left, bottom - top, cut.Format, image.DpiX, image.DpiY);
        var bpp = cut.BytesPerPixel;
        for (var y = top; y < bottom; y++)
        {
            cut.GetRowReadOnly(y).Slice(left * bpp, (right - left) * bpp).CopyTo(cropped.GetRow(y - top));
        }

        return cropped;
    }
}
