using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Commands;

/// <summary>
/// Adjust Size: resamples every frame to new pixel dimensions and sets the resolution. When the pixel size is unchanged
/// (Resample unchecked in the dialog, see <see cref="AdjustSizeCalculator"/>) only the DPI changes and the pixel arrays
/// are shared, not copied. Additional frames of different sizes are scaled by the same factors as the first frame.
/// </summary>
public sealed class ResizeImageCommand : ImageFramesCommand
{
    private readonly IImageTransformService _transforms;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="state">The image payload.</param>
    /// <param name="pixelWidth">The target width in pixels.</param>
    /// <param name="pixelHeight">The target height in pixels.</param>
    /// <param name="dpiX">The target horizontal resolution.</param>
    /// <param name="dpiY">The target vertical resolution.</param>
    /// <param name="filter">The resampling filter.</param>
    /// <param name="transforms">The transform service.</param>
    public ResizeImageCommand(ImageDocState state, int pixelWidth, int pixelHeight, double dpiX, double dpiY, ResampleFilter filter, IImageTransformService transforms)
        : base("Adjust Size", state)
    {
        _transforms = transforms ?? throw new ArgumentNullException(nameof(transforms));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelHeight);
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        DpiX = AdjustSizeCalculator.SanitizeDpi(dpiX);
        DpiY = AdjustSizeCalculator.SanitizeDpi(dpiY);
        Filter = filter;
    }

    /// <summary>Gets the target width in pixels.</summary>
    public int PixelWidth { get; }

    /// <summary>Gets the target height in pixels.</summary>
    public int PixelHeight { get; }

    /// <summary>Gets the target horizontal resolution.</summary>
    public double DpiX { get; }

    /// <summary>Gets the target vertical resolution.</summary>
    public double DpiY { get; }

    /// <summary>Gets the resampling filter.</summary>
    public ResampleFilter Filter { get; }

    /// <summary>Creates the command for an Adjust Size dialog result.</summary>
    /// <param name="state">The image payload.</param>
    /// <param name="result">The calculator result.</param>
    /// <param name="transforms">The transform service.</param>
    /// <param name="filter">The resampling filter.</param>
    /// <returns>The command.</returns>
    public static ResizeImageCommand FromAdjustSize(ImageDocState state, AdjustSizeResult result, IImageTransformService transforms, ResampleFilter filter = ResampleFilter.Lanczos)
    {
        ArgumentNullException.ThrowIfNull(result);
        return new ResizeImageCommand(state, result.PixelWidth, result.PixelHeight, result.DpiX, result.DpiY, filter, transforms);
    }

    internal override ImageStateSnapshot Apply(ImageStateSnapshot before, CancellationToken ct)
    {
        var frames = new ImageFrameBuffer[before.Frames.Length];
        var scaleX = before.Frames.Length > 0 ? (double)PixelWidth / before.Frames[0].Width : 1;
        var scaleY = before.Frames.Length > 0 ? (double)PixelHeight / before.Frames[0].Height : 1;
        for (var i = 0; i < frames.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var source = before.Frames[i];
            var width = i == 0 ? PixelWidth : Math.Max(1, (int)Math.Round(source.Width * scaleX));
            var height = i == 0 ? PixelHeight : Math.Max(1, (int)Math.Round(source.Height * scaleY));
            ImageFrameBuffer result;
            if (width == source.Width && height == source.Height)
            {
                result = new ImageFrameBuffer(source.Width, source.Height, source.Stride, source.Format, source.Pixels, DpiX, DpiY, source.FrameDelay);
            }
            else
            {
                result = _transforms.Resize(source, width, height, Filter);
                result.DpiX = DpiX;
                result.DpiY = DpiY;
            }

            frames[i] = result;
        }

        return before with { Frames = frames, DpiX = DpiX, DpiY = DpiY, Selection = null };
    }
}
