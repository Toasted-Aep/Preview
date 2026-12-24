using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Imaging.Commands;

/// <summary>
/// Destructively crops every frame to a pixel rectangle. With a non-rectangular <see cref="Mask"/> (ellipse, lasso,
/// bitmap) the pixels outside the mask become transparent, which <see cref="ImageEditService"/> routes through the
/// alpha guardrail first.
/// </summary>
public sealed class CropImageCommand : ImageFramesCommand
{
    private readonly IImageTransformService _transforms;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="state">The image payload.</param>
    /// <param name="rect">The crop rectangle in image pixels (clipped to the image).</param>
    /// <param name="transforms">The transform service.</param>
    /// <param name="mask">An optional non-rectangular selection in image pixels; outside pixels become transparent.</param>
    /// <exception cref="ArgumentException"><paramref name="rect"/> does not intersect the image.</exception>
    public CropImageCommand(ImageDocState state, PixelRect rect, IImageTransformService transforms, SelectionMask? mask = null)
        : base("Crop", state)
    {
        _transforms = transforms ?? throw new ArgumentNullException(nameof(transforms));
        Rect = rect.Intersect(new PixelRect(0, 0, state.PixelWidth, state.PixelHeight));
        if (Rect.IsEmpty)
        {
            throw new ArgumentException($"The crop rectangle {rect} does not intersect the image.", nameof(rect));
        }

        Mask = mask is RectSelection ? null : mask;
    }

    /// <summary>Gets the effective (clipped) crop rectangle.</summary>
    public PixelRect Rect { get; }

    /// <summary>Gets the non-rectangular mask, or <see langword="null"/> for a plain rectangular crop.</summary>
    public SelectionMask? Mask { get; }

    /// <summary>Gets a value indicating whether the crop makes pixels transparent.</summary>
    public bool IntroducesTransparency => Mask is not null;

    internal override ImageStateSnapshot Apply(ImageStateSnapshot before, CancellationToken ct)
    {
        var frames = new ImageFrameBuffer[before.Frames.Length];
        for (var i = 0; i < frames.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var source = before.Frames[i];
            var clipped = Rect.Intersect(new PixelRect(0, 0, source.Width, source.Height));
            var cropped = clipped.IsEmpty ? source : _transforms.Crop(source, clipped);
            frames[i] = Mask is null ? cropped : PixelMasking.ClearOutside(cropped, Mask, clipped.X, clipped.Y);
        }

        var gainMap = before.Frames.Length > 0 ? GainMapEdits.Crop(before.GainMap, Rect, before.Frames[0].Width, before.Frames[0].Height, _transforms) : before.GainMap;
        return before with { Frames = frames, Selection = null, SourceHasAlpha = before.SourceHasAlpha || Mask is not null, GainMap = gainMap };
    }
}
