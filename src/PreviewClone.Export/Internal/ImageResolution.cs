using PreviewClone.Core.Documents;

namespace PreviewClone.Export.Internal;

/// <summary>Chooses the resolution Save / Export write for the frames of an image document.</summary>
internal static class ImageResolution
{
    /// <summary>
    /// Returns the document resolution, or <see langword="null"/> for both axes when the written frames carry different
    /// resolutions of their own (a multi-page TIFF whose pages were scanned at different DPI) and the document resolution
    /// is still the first frame's: the encoders then write each frame's own resolution, so per-page metadata survives.
    /// </summary>
    /// <param name="image">The image payload.</param>
    /// <param name="frames">The frames about to be written.</param>
    /// <returns>The resolution to put in the encode options.</returns>
    public static (double? DpiX, double? DpiY) ForFrames(ImageDocState image, IReadOnlyList<ImageFrameBuffer> frames)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count > 1 && image.Frames.Count > 0)
        {
            var first = image.Frames[0];
            var mixed = frames.Any(f => !Same(f.DpiX, frames[0].DpiX) || !Same(f.DpiY, frames[0].DpiY));
            if (mixed && Same(image.DpiX, first.DpiX) && Same(image.DpiY, first.DpiY))
            {
                return (null, null);
            }
        }

        return (image.DpiX, image.DpiY);
    }

    private static bool Same(double a, double b) => Math.Abs(a - b) < 1e-6;
}
