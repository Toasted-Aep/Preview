using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Imaging;

/// <summary>Which Adjust Size field the user edited last (decides which values are derived).</summary>
public enum AdjustSizeDriver
{
    /// <summary>The width field; the height follows when scaling proportionally.</summary>
    Width,

    /// <summary>The height field; the width follows when scaling proportionally.</summary>
    Height,

    /// <summary>The resolution field.</summary>
    Resolution,
}

/// <summary>An Adjust Size "Fit into" preset: the image is scaled uniformly to fit inside the box.</summary>
/// <param name="Name">The display name.</param>
/// <param name="Width">The box width.</param>
/// <param name="Height">The box height.</param>
/// <param name="Unit">The unit of the box.</param>
public sealed record AdjustSizeFitPreset(string Name, double Width, double Height, LengthUnit Unit)
{
    /// <summary>Gets the standard presets (pixel boxes from 320 × 240 to 3840 × 2160, plus Letter and A4 print sizes).</summary>
    public static IReadOnlyList<AdjustSizeFitPreset> Standard { get; } =
    [
        new("320 × 240 pixels", 320, 240, LengthUnit.Pixels),
        new("640 × 480 pixels", 640, 480, LengthUnit.Pixels),
        new("800 × 600 pixels", 800, 600, LengthUnit.Pixels),
        new("1024 × 768 pixels", 1024, 768, LengthUnit.Pixels),
        new("1280 × 1024 pixels", 1280, 1024, LengthUnit.Pixels),
        new("1920 × 1080 pixels", 1920, 1080, LengthUnit.Pixels),
        new("3840 × 2160 pixels", 3840, 2160, LengthUnit.Pixels),
        new("8.5 × 11 inches", 8.5, 11, LengthUnit.Inches),
        new("A4 (210 × 297 mm)", 210, 297, LengthUnit.Millimeters),
    ];
}

/// <summary>The inputs of <see cref="AdjustSizeCalculator.Calculate"/>.</summary>
/// <param name="SourcePixelWidth">The current width in pixels.</param>
/// <param name="SourcePixelHeight">The current height in pixels.</param>
/// <param name="SourceDpiX">The current horizontal resolution (pixels per inch).</param>
/// <param name="SourceDpiY">The current vertical resolution (pixels per inch).</param>
/// <param name="Width">The requested width in <paramref name="Unit"/>.</param>
/// <param name="Height">The requested height in <paramref name="Unit"/>.</param>
/// <param name="Unit">The unit of <paramref name="Width"/> and <paramref name="Height"/>.</param>
/// <param name="Resolution">The requested resolution in pixels per inch (≤ 0 keeps the source resolution).</param>
public sealed record AdjustSizeRequest(
    int SourcePixelWidth,
    int SourcePixelHeight,
    double SourceDpiX,
    double SourceDpiY,
    double Width,
    double Height,
    LengthUnit Unit,
    double Resolution)
{
    /// <summary>Gets a value indicating whether the aspect ratio is locked (Scale proportionally).</summary>
    public bool ScaleProportionally { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether pixels are resampled. When <see langword="false"/> the pixel dimensions are fixed
    /// and only the resolution (print size) changes.
    /// </summary>
    public bool Resample { get; init; } = true;

    /// <summary>Gets the field the user edited last.</summary>
    public AdjustSizeDriver Driver { get; init; } = AdjustSizeDriver.Width;

    /// <summary>Gets the selected "Fit into" preset; when set, it overrides <see cref="Width"/> and <see cref="Height"/>.</summary>
    public AdjustSizeFitPreset? FitPreset { get; init; }

    /// <summary>Gets the bytes per pixel used for the uncompressed size estimate (4 for BGRA8).</summary>
    public int BytesPerPixel { get; init; } = 4;

    /// <summary>Gets the number of frames used for the size estimate.</summary>
    public int FrameCount { get; init; } = 1;

    /// <summary>Creates a request describing the current size (no change) with values expressed in <paramref name="unit"/>.</summary>
    /// <param name="pixelWidth">The width in pixels.</param>
    /// <param name="pixelHeight">The height in pixels.</param>
    /// <param name="dpiX">The horizontal resolution.</param>
    /// <param name="dpiY">The vertical resolution.</param>
    /// <param name="unit">The unit for <see cref="Width"/> and <see cref="Height"/>.</param>
    /// <param name="pixelFormat">The pixel format used for the size estimate.</param>
    /// <returns>The request.</returns>
    public static AdjustSizeRequest FromSource(int pixelWidth, int pixelHeight, double dpiX, double dpiY, LengthUnit unit = LengthUnit.Pixels, PixelFormatKind pixelFormat = PixelFormatKind.Bgra8Premultiplied)
    {
        var sx = AdjustSizeCalculator.SanitizeDpi(dpiX);
        var sy = AdjustSizeCalculator.SanitizeDpi(dpiY);
        double w, h;
        switch (unit)
        {
            case LengthUnit.Pixels:
                w = pixelWidth;
                h = pixelHeight;
                break;
            case LengthUnit.Percent:
                w = 100;
                h = 100;
                break;
            default:
                w = UnitConverter.FromPixels(pixelWidth, unit, sx);
                h = UnitConverter.FromPixels(pixelHeight, unit, sy);
                break;
        }

        return new AdjustSizeRequest(pixelWidth, pixelHeight, sx, sy, w, h, unit, sx) { BytesPerPixel = pixelFormat.BytesPerPixel() };
    }
}

/// <summary>The outcome of an Adjust Size calculation.</summary>
/// <param name="PixelWidth">The target width in pixels.</param>
/// <param name="PixelHeight">The target height in pixels.</param>
/// <param name="DpiX">The target horizontal resolution.</param>
/// <param name="DpiY">The target vertical resolution.</param>
/// <param name="PrintWidthInches">The resulting print width in inches.</param>
/// <param name="PrintHeightInches">The resulting print height in inches.</param>
/// <param name="EstimatedBytes">The estimated uncompressed size in bytes ("Resulting Size").</param>
/// <param name="Width">The resulting width expressed in the request's unit (to refresh the derived field).</param>
/// <param name="Height">The resulting height expressed in the request's unit.</param>
/// <param name="Unit">The request's unit.</param>
public sealed record AdjustSizeResult(
    int PixelWidth,
    int PixelHeight,
    double DpiX,
    double DpiY,
    double PrintWidthInches,
    double PrintHeightInches,
    long EstimatedBytes,
    double Width,
    double Height,
    LengthUnit Unit)
{
    /// <summary>Gets a value indicating whether the pixel dimensions differ from the source (resampling needed).</summary>
    public bool ChangesPixels { get; init; }

    /// <summary>Gets a value indicating whether the resolution differs from the source.</summary>
    public bool ChangesResolution { get; init; }

    /// <summary>Gets a value indicating whether applying the result changes anything.</summary>
    public bool IsNoOp => !ChangesPixels && !ChangesResolution;
}
