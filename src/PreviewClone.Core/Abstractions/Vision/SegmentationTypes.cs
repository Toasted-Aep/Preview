using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Vision;

/// <summary>
/// A per-pixel subject mask (Gray8, row-major, <c>Width × Height</c> bytes; 255 = subject, 0 = background) produced by
/// foreground/object extraction, the same size as the analysed image.
/// </summary>
/// <param name="Width">The width in pixels (&gt; 0).</param>
/// <param name="Height">The height in pixels (&gt; 0).</param>
/// <param name="Alpha">The coverage bytes.</param>
/// <param name="Tier">The tier that produced the mask.</param>
public sealed record AlphaMask(int Width, int Height, byte[] Alpha, VisionTier Tier)
{
    /// <summary>Gets the coverage bytes (validated to hold exactly <c>Width × Height</c> entries with positive dimensions).</summary>
    public byte[] Alpha { get; init; } = Alpha is not null && Width > 0 && Height > 0 && Alpha.LongLength == (long)Width * Height
        ? Alpha
        : throw new ArgumentException("The alpha mask must contain exactly Width × Height bytes and both dimensions must be positive.", nameof(Alpha));

    /// <summary>Gets the coverage of a pixel, or 0 outside the mask.</summary>
    /// <param name="x">The column.</param>
    /// <param name="y">The row.</param>
    /// <returns>The coverage (0..255).</returns>
    public byte this[int x, int y] => x >= 0 && y >= 0 && x < Width && y < Height ? Alpha[(y * Width) + x] : (byte)0;

    /// <summary>Gets the fraction of pixels whose coverage is at least 128.</summary>
    public double Coverage
    {
        get
        {
            long count = 0;
            foreach (var a in Alpha)
            {
                if (a >= 128)
                {
                    count++;
                }
            }

            return (double)count / Alpha.LongLength;
        }
    }

    /// <summary>Creates a mask filled with one value.</summary>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="value">The coverage.</param>
    /// <param name="tier">The tier.</param>
    /// <returns>The mask.</returns>
    public static AlphaMask Filled(int width, int height, byte value, VisionTier tier = VisionTier.CpuFallback)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var alpha = new byte[(long)width * height];
        Array.Fill(alpha, value);
        return new AlphaMask(width, height, alpha, tier);
    }

    /// <summary>Returns the smallest pixel rectangle containing every pixel with coverage ≥ <paramref name="threshold"/>, or <see langword="null"/> when none.</summary>
    /// <param name="threshold">The minimum coverage (1..255).</param>
    /// <returns>The bounds.</returns>
    public PixelRect? GetBounds(byte threshold = 128)
    {
        threshold = Math.Max((byte)1, threshold);
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = 0; y < Height; y++)
        {
            var row = Alpha.AsSpan(y * Width, Width);
            for (var x = 0; x < Width; x++)
            {
                if (row[x] >= threshold)
                {
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                    minY = Math.Min(minY, y);
                    maxY = y;
                }
            }
        }

        return maxX < 0 ? null : new PixelRect(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    /// <summary>Returns the intersection-over-union of the binarised (≥ 128) masks; 1 when both are empty.</summary>
    /// <param name="other">A mask of the same size.</param>
    /// <returns>The IoU in [0, 1].</returns>
    /// <exception cref="ArgumentException">The sizes differ.</exception>
    public double IntersectionOverUnion(AlphaMask other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (other.Width != Width || other.Height != Height)
        {
            throw new ArgumentException("The masks must have the same size.", nameof(other));
        }

        long intersection = 0, union = 0;
        for (long i = 0; i < Alpha.LongLength; i++)
        {
            var a = Alpha[i] >= 128;
            var b = other.Alpha[i] >= 128;
            if (a && b)
            {
                intersection++;
            }

            if (a || b)
            {
                union++;
            }
        }

        return union == 0 ? 1 : (double)intersection / union;
    }

    /// <summary>Returns the mask as a Subject <see cref="BitmapSelection"/> (shares no memory with this mask).</summary>
    /// <returns>The selection.</returns>
    public BitmapSelection ToSelection() => new(Width, Height, (byte[])Alpha.Clone(), SelectionKind.Subject);
}

/// <summary>Options for <see cref="IVisionService.ExtractForegroundAsync"/>.</summary>
/// <param name="Refine">Whether to refine edges at full resolution (guided filter; slower, cleaner hair/edges).</param>
public sealed record ForegroundOptions(bool Refine = true)
{
    /// <summary>Gets the default options.</summary>
    public static ForegroundOptions Default { get; } = new();
}

/// <summary>A point/box prompt for <see cref="IVisionService.ExtractObjectAsync"/>, in source-pixel coordinates.</summary>
/// <param name="Points">Foreground points (may be empty when <paramref name="Box"/> is given).</param>
/// <param name="Box">An optional box around the object.</param>
public sealed record ObjectPrompt(IReadOnlyList<PointD> Points, RectD? Box = null)
{
    /// <summary>Gets the points (validated finite; at least one point or a non-empty box is required).</summary>
    public IReadOnlyList<PointD> Points { get; init; } = Points is not null && Points.All(p => p.IsFinite)
        && (Points.Count > 0 || Box is { IsEmpty: false })
        ? Points
        : throw new ArgumentException("An object prompt needs at least one finite point or a non-empty box.", nameof(Points));

    /// <summary>Creates a single-point prompt.</summary>
    /// <param name="point">The point.</param>
    /// <returns>The prompt.</returns>
    public static ObjectPrompt FromPoint(PointD point) => new([point]);
}

/// <summary>Options for <see cref="IVisionService.DetectFormFieldsAsync"/>: the resolution the page was rendered at.</summary>
/// <param name="DpiX">Horizontal pixels per inch (&gt; 0).</param>
/// <param name="DpiY">Vertical pixels per inch (&gt; 0).</param>
public sealed record FormDetectOptions(double DpiX, double DpiY)
{
    /// <summary>The recommended render resolution for detection (M3-DESIGN §2: 150–200 DPI).</summary>
    public const double RecommendedDpi = 150;

    /// <summary>Gets the horizontal resolution (validated positive and finite).</summary>
    public double DpiX { get; init; } = DpiX > 0 && double.IsFinite(DpiX) ? DpiX : throw new ArgumentOutOfRangeException(nameof(DpiX), DpiX, "DPI must be positive.");

    /// <summary>Gets the vertical resolution (validated positive and finite).</summary>
    public double DpiY { get; init; } = DpiY > 0 && double.IsFinite(DpiY) ? DpiY : throw new ArgumentOutOfRangeException(nameof(DpiY), DpiY, "DPI must be positive.");

    /// <summary>
    /// Gets the page's known text lines in page pixels (e.g. the native PDF text layer mapped to the raster), or
    /// <see langword="null"/> when unknown. They give the field labels and suppress underlines under existing text; when
    /// <see langword="null"/>, implementations may recognise the page with OCR instead.
    /// </summary>
    public IReadOnlyList<OcrLine>? TextLines { get; init; }

    /// <summary>
    /// Gets the rectangles of existing AcroForm widgets in page pixels, or <see langword="null"/> for none. Detected fields
    /// overlapping them are discarded.
    /// </summary>
    public IReadOnlyList<RectD>? ExistingWidgets { get; init; }
}

/// <summary>The kind of a flat-form field.</summary>
public enum DetectedFormFieldKind
{
    /// <summary>A free text field (underline or wide box).</summary>
    Text,

    /// <summary>A comb field (box evenly divided into character cells).</summary>
    Comb,

    /// <summary>A checkbox (small square).</summary>
    Checkbox,

    /// <summary>A signature line/box.</summary>
    Signature,
}

/// <summary>A form field detected on a rendered flat page.</summary>
/// <param name="Kind">The field kind.</param>
/// <param name="Bounds">The field rectangle in pixels of the analysed page image (y-down).</param>
/// <param name="CombCells">The number of character cells for <see cref="DetectedFormFieldKind.Comb"/> (≥ 2), otherwise 0.</param>
/// <param name="NearbyLabel">The nearest label text (left/above), or <see langword="null"/>.</param>
/// <param name="Confidence">The detection confidence in [0, 1].</param>
public sealed record DetectedFormField(DetectedFormFieldKind Kind, RectD Bounds, int CombCells, string? NearbyLabel, double Confidence)
{
    /// <summary>Gets the kind (validated defined).</summary>
    public DetectedFormFieldKind Kind { get; init; } = Enum.IsDefined(Kind) ? Kind : throw new ArgumentOutOfRangeException(nameof(Kind), Kind, "Unknown field kind.");

    /// <summary>Gets the bounds (validated non-empty).</summary>
    public RectD Bounds { get; init; } = !Bounds.Normalize().IsEmpty ? Bounds.Normalize() : throw new ArgumentException("The field bounds must not be empty.", nameof(Bounds));

    /// <summary>Gets the comb cell count (validated: ≥ 2 for combs, 0 otherwise).</summary>
    public int CombCells { get; init; } = (Kind == DetectedFormFieldKind.Comb ? CombCells >= 2 : CombCells == 0)
        ? CombCells
        : throw new ArgumentOutOfRangeException(nameof(CombCells), CombCells, "Comb fields need at least two cells; other kinds none.");

    /// <summary>Gets the confidence (validated to [0, 1]).</summary>
    public double Confidence { get; init; } = Confidence is >= 0 and <= 1
        ? Confidence
        : throw new ArgumentOutOfRangeException(nameof(Confidence), Confidence, "The confidence must be in [0, 1].");
}
