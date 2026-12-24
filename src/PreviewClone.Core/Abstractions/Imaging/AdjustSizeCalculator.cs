using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Imaging;

/// <summary>
/// The pure Adjust Size model (SPEC §5): width/height in px, %, pt, in, cm or mm, Fit-into presets, proportional lock,
/// resolution and the Resample switch.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Resample on:</b> the requested size is converted to pixels at the requested resolution (percent is relative
/// to the source pixels); with the proportional lock the edited dimension drives and the other follows the source
/// aspect ratio. The resolution becomes the requested one.</item>
/// <item><b>Resample off:</b> the pixel dimensions never change. Editing a physical width/height derives the resolution
/// (<c>dpi = pixels / inches</c>); percent scales the print size (<c>dpi = sourceDpi × 100 / percent</c>); editing the
/// resolution changes the print size. Non-square source resolutions keep their ratio.</item>
/// <item><b>Fit into:</b> the image is scaled uniformly (up or down) to the largest size that fits the preset box; with
/// Resample off, a physical box derives the resolution so the print size fits.</item>
/// </list>
/// </remarks>
public sealed class AdjustSizeCalculator
{
    /// <summary>The largest pixel dimension the calculator produces.</summary>
    public const int MaxPixelDimension = 1_000_000;

    /// <summary>The resolution assumed when a source has none.</summary>
    public const double FallbackDpi = ImageFrameBuffer.DefaultDpi;

    /// <summary>
    /// Applies the scale factors of a result computed for a reference image to another image of a batch, so every image
    /// keeps its own aspect ratio (a 50 % resize halves each image instead of forcing the reference's pixel size).
    /// </summary>
    /// <param name="result">The result computed for the reference image.</param>
    /// <param name="referenceWidth">The reference image width in pixels.</param>
    /// <param name="referenceHeight">The reference image height in pixels.</param>
    /// <param name="width">The width of the image to resize.</param>
    /// <param name="height">The height of the image to resize.</param>
    /// <returns>The target pixel size (at least 1 x 1, at most <see cref="MaxPixelDimension"/>).</returns>
    public static (int Width, int Height) ScaleLikeReference(AdjustSizeResult result, int referenceWidth, int referenceHeight, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(referenceWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(referenceHeight);
        if (width == referenceWidth && height == referenceHeight)
        {
            return (result.PixelWidth, result.PixelHeight);
        }

        var sx = (double)result.PixelWidth / referenceWidth;
        var sy = (double)result.PixelHeight / referenceHeight;
        static int Clamp(double v) => (int)Math.Clamp(Math.Round(v), 1, MaxPixelDimension);
        return (Clamp(width * sx), Clamp(height * sy));
    }

    /// <summary>Computes the target size.</summary>
    /// <param name="request">The inputs.</param>
    /// <returns>The result.</returns>
    /// <exception cref="ArgumentOutOfRangeException">A source dimension is not positive, or a requested value is negative or not finite.</exception>
    public AdjustSizeResult Calculate(AdjustSizeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.SourcePixelWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.SourcePixelHeight);
        RequireNonNegativeFinite(request.Width, nameof(request.Width));
        RequireNonNegativeFinite(request.Height, nameof(request.Height));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.BytesPerPixel);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.FrameCount);

        var srcW = request.SourcePixelWidth;
        var srcH = request.SourcePixelHeight;
        var srcDpiX = SanitizeDpi(request.SourceDpiX);
        var srcDpiY = SanitizeDpi(request.SourceDpiY);
        var resolution = request.Resolution > 0 && double.IsFinite(request.Resolution) ? request.Resolution : srcDpiX;

        int pixelW, pixelH;
        double dpiX, dpiY;
        if (request.FitPreset is { } preset)
        {
            (pixelW, pixelH, dpiX, dpiY) = request.Resample
                ? FitResampled(preset, srcW, srcH, resolution)
                : FitWithoutResampling(preset, srcW, srcH, srcDpiX, srcDpiY, resolution);
        }
        else if (request.Resample)
        {
            (pixelW, pixelH) = ResampledPixels(request, srcW, srcH, resolution);
            dpiX = resolution;
            dpiY = resolution;
        }
        else
        {
            pixelW = srcW;
            pixelH = srcH;
            (dpiX, dpiY) = ResolutionWithoutResampling(request, srcW, srcH, srcDpiX, srcDpiY, resolution);
        }

        var printW = pixelW / dpiX;
        var printH = pixelH / dpiY;
        var bytes = checked((long)pixelW * pixelH * request.BytesPerPixel * request.FrameCount);
        var (width, height) = request.Unit switch
        {
            LengthUnit.Pixels => ((double)pixelW, (double)pixelH),
            LengthUnit.Percent => request.Resample
                ? (pixelW * 100.0 / srcW, pixelH * 100.0 / srcH)
                : (srcDpiX * 100.0 / dpiX, srcDpiY * 100.0 / dpiY),
            _ => (UnitConverter.FromInches(printW, request.Unit), UnitConverter.FromInches(printH, request.Unit)),
        };

        return new AdjustSizeResult(pixelW, pixelH, dpiX, dpiY, printW, printH, bytes, width, height, request.Unit)
        {
            ChangesPixels = pixelW != srcW || pixelH != srcH,
            ChangesResolution = !NearlyEqual(dpiX, srcDpiX) || !NearlyEqual(dpiY, srcDpiY),
        };
    }

    /// <summary>Returns <paramref name="dpi"/> when positive and finite, otherwise <see cref="FallbackDpi"/>.</summary>
    /// <param name="dpi">The resolution.</param>
    /// <returns>A usable resolution.</returns>
    public static double SanitizeDpi(double dpi) => dpi > 0 && double.IsFinite(dpi) ? dpi : FallbackDpi;

    private static (int Width, int Height) ResampledPixels(AdjustSizeRequest request, int srcW, int srcH, double resolution)
    {
        var w = UnitConverter.ToPixels(request.Width, request.Unit, resolution, srcW);
        var h = UnitConverter.ToPixels(request.Height, request.Unit, resolution, srcH);
        if (request.ScaleProportionally)
        {
            var aspect = (double)srcW / srcH;
            if (request.Driver == AdjustSizeDriver.Height)
            {
                w = h * aspect;
            }
            else
            {
                h = w / aspect;
            }
        }

        return (ClampPixels(w), ClampPixels(h));
    }

    private static (double DpiX, double DpiY) ResolutionWithoutResampling(AdjustSizeRequest request, int srcW, int srcH, double srcDpiX, double srcDpiY, double resolution)
    {
        if (request.Driver == AdjustSizeDriver.Resolution || request.Unit == LengthUnit.Pixels)
        {
            // Pixels are fixed, so a pixel-valued edit cannot change anything but the resolution field itself.
            return (resolution, resolution * srcDpiY / srcDpiX);
        }

        var useHeight = request.Driver == AdjustSizeDriver.Height;
        var value = useHeight ? request.Height : request.Width;
        var pixels = useHeight ? srcH : srcW;
        var axisDpi = useHeight ? srcDpiY : srcDpiX;
        double newAxisDpi;
        if (request.Unit == LengthUnit.Percent)
        {
            newAxisDpi = value > 0 ? axisDpi * 100.0 / value : axisDpi;
        }
        else
        {
            var inches = UnitConverter.ToInches(value, request.Unit);
            newAxisDpi = inches > 0 ? pixels / inches : axisDpi;
        }

        var factor = newAxisDpi / axisDpi;
        return (srcDpiX * factor, srcDpiY * factor);
    }

    private static (int Width, int Height, double DpiX, double DpiY) FitResampled(AdjustSizeFitPreset preset, int srcW, int srcH, double resolution)
    {
        var boxW = UnitConverter.ToPixels(preset.Width, preset.Unit, resolution, srcW);
        var boxH = UnitConverter.ToPixels(preset.Height, preset.Unit, resolution, srcH);
        var scale = Math.Min(boxW / srcW, boxH / srcH);
        if (!(scale > 0) || !double.IsFinite(scale))
        {
            scale = 1;
        }

        return (ClampPixels(srcW * scale), ClampPixels(srcH * scale), resolution, resolution);
    }

    private static (int Width, int Height, double DpiX, double DpiY) FitWithoutResampling(
        AdjustSizeFitPreset preset, int srcW, int srcH, double srcDpiX, double srcDpiY, double resolution)
    {
        double factor;
        if (preset.Unit.IsPhysical())
        {
            var boxWIn = UnitConverter.ToInches(preset.Width, preset.Unit);
            var boxHIn = UnitConverter.ToInches(preset.Height, preset.Unit);
            if (!(boxWIn > 0) || !(boxHIn > 0))
            {
                return (srcW, srcH, srcDpiX, srcDpiY);
            }

            // The larger resolution yields the smaller print size, which fits both box dimensions.
            var required = Math.Max(srcW / boxWIn / srcDpiX, srcH / boxHIn / srcDpiY);
            factor = required;
        }
        else if (preset.Unit == LengthUnit.Percent)
        {
            var percent = Math.Min(preset.Width, preset.Height);
            factor = percent > 0 ? 100.0 / percent : 1.0;
        }
        else
        {
            return (srcW, srcH, resolution, resolution * srcDpiY / srcDpiX);
        }

        return (srcW, srcH, srcDpiX * factor, srcDpiY * factor);
    }

    private static int ClampPixels(double value)
    {
        if (!double.IsFinite(value))
        {
            return MaxPixelDimension;
        }

        return (int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 1, MaxPixelDimension);
    }

    private static void RequireNonNegativeFinite(double value, string name)
    {
        if (!double.IsFinite(value) || value < 0)
        {
            throw new ArgumentOutOfRangeException(name, value, "The value must be a finite, non-negative number.");
        }
    }

    private static bool NearlyEqual(double a, double b) => Math.Abs(a - b) <= 1e-9 * Math.Max(1.0, Math.Max(Math.Abs(a), Math.Abs(b)));
}
