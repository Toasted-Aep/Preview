using PreviewClone.Core.Geometry;
using PreviewClone.Core.Signatures;

namespace PreviewClone.Core.Abstractions.Signatures;

/// <summary>How a signature was captured.</summary>
public enum SignatureSource
{
    /// <summary>Drawn with pen, touch or mouse (keeps pressure strokes).</summary>
    Drawn,

    /// <summary>Photographed with the camera (vectorised outlines).</summary>
    Camera,

    /// <summary>Imported from an image file or PDF page (vectorised outlines).</summary>
    Image,
}

/// <summary>A sample of a drawn stroke.</summary>
/// <param name="X">The x coordinate.</param>
/// <param name="Y">The y coordinate (y-down).</param>
/// <param name="Pressure">The pen pressure in [0, 1] (0.5 when the device reports none).</param>
public readonly record struct StrokePoint(double X, double Y, double Pressure = StrokePoint.DefaultPressure)
{
    /// <summary>The pressure assumed for devices without pressure (mouse, touch).</summary>
    public const double DefaultPressure = 0.5;

    /// <summary>Gets the position.</summary>
    public PointD Position => new(X, Y);

    /// <summary>Gets a value indicating whether the coordinates are finite and the pressure is in [0, 1].</summary>
    public bool IsValid => double.IsFinite(X) && double.IsFinite(Y) && Pressure is >= 0 and <= 1;
}

/// <summary>A pressure-carrying polyline of a drawn signature.</summary>
/// <param name="Points">The samples (at least one; a single sample is a dot).</param>
public sealed record SignatureStroke(IReadOnlyList<StrokePoint> Points)
{
    /// <summary>Gets the samples (validated: at least one, all <see cref="StrokePoint.IsValid"/>).</summary>
    public IReadOnlyList<StrokePoint> Points { get; init; } = Points is { Count: > 0 } && Points.All(p => p.IsValid)
        ? Points
        : throw new ArgumentException("A stroke needs at least one valid sample (finite position, pressure in [0, 1]).", nameof(Points));
}

/// <summary>
/// A clean vector signature (M3-DESIGN §1/§7) in a <b>normalised coordinate space</b>: y-down, the ink is scaled uniformly
/// to height 1.0 and placed so that the baseline lies at y = 0.75 (<see cref="NormalizedBaseline"/>) and the ink starts at
/// x = 0. Drawn signatures keep pressure <see cref="Strokes"/> (rendered with <see cref="StrokeWidth"/> modulated by
/// pressure); camera/image signatures carry filled closed <see cref="Outlines"/> (non-zero winding). Immutable.
/// </summary>
/// <param name="Id">The vault id.</param>
/// <param name="Name">The display name.</param>
/// <param name="CreatedAt">When it was captured.</param>
/// <param name="Strokes">The pressure strokes (may be empty when <paramref name="Outlines"/> are given).</param>
/// <param name="Outlines">The filled outlines (may be empty when <paramref name="Strokes"/> are given).</param>
/// <param name="Bounds">The ink bounds in normalised space (height 1 for the stroke centre lines / outlines).</param>
/// <param name="Baseline">The baseline y in normalised space (0.75 for normalised signatures).</param>
/// <param name="Source">How it was captured.</param>
public sealed record VectorSignature(
    Guid Id,
    string Name,
    DateTimeOffset CreatedAt,
    IReadOnlyList<SignatureStroke> Strokes,
    IReadOnlyList<BezierContour> Outlines,
    RectD Bounds,
    double Baseline,
    SignatureSource Source)
{
    /// <summary>The normalised ink height.</summary>
    public const double NormalizedHeight = 1.0;

    /// <summary>The normalised baseline position.</summary>
    public const double NormalizedBaseline = 0.75;

    /// <summary>The default stroke width in normalised units (pressure 1 draws this wide).</summary>
    public const double DefaultStrokeWidth = 0.06;

    /// <summary>Gets the name (validated non-blank, trimmed).</summary>
    public string Name { get; init; } = !string.IsNullOrWhiteSpace(Name) ? Name.Trim() : throw new ArgumentException("A signature needs a name.", nameof(Name));

    /// <summary>Gets the strokes (validated non-null, no null entries).</summary>
    public IReadOnlyList<SignatureStroke> Strokes { get; init; } = Strokes is not null && Strokes.All(s => s is not null)
        ? Strokes
        : throw new ArgumentException("The strokes must not be null.", nameof(Strokes));

    /// <summary>Gets the outlines (validated non-null, no null entries; at least one stroke or outline overall).</summary>
    public IReadOnlyList<BezierContour> Outlines { get; init; } = Outlines is not null && Outlines.All(o => o is not null)
        && (Outlines.Count > 0 || Strokes is { Count: > 0 })
        ? Outlines
        : throw new ArgumentException("A signature needs at least one stroke or outline.", nameof(Outlines));

    /// <summary>Gets the bounds (validated finite and non-empty).</summary>
    public RectD Bounds { get; init; } = double.IsFinite(Bounds.X) && double.IsFinite(Bounds.Y) && double.IsFinite(Bounds.Width) && double.IsFinite(Bounds.Height) && Bounds.Height > 0 && Bounds.Width >= 0
        ? Bounds
        : throw new ArgumentException("The signature bounds must be finite with a positive height.", nameof(Bounds));

    /// <summary>Gets the baseline (validated finite).</summary>
    public double Baseline { get; init; } = double.IsFinite(Baseline) ? Baseline : throw new ArgumentOutOfRangeException(nameof(Baseline), Baseline, "The baseline must be finite.");

    /// <summary>Gets the source (validated defined).</summary>
    public SignatureSource Source { get; init; } = Enum.IsDefined(Source) ? Source : throw new ArgumentOutOfRangeException(nameof(Source), Source, "Unknown signature source.");

    /// <summary>Gets when it was last changed (renamed, re-captured); drives last-writer-wins sync. Defaults to <see cref="CreatedAt"/>.</summary>
    public DateTimeOffset ModifiedAt
    {
        get => field == default ? CreatedAt : field;
        init;
    }

    /// <summary>Gets the stroke width at pressure 1 in normalised units (validated positive).</summary>
    public double StrokeWidth
    {
        get;
        init => field = value > 0 && double.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(StrokeWidth), value, "The stroke width must be positive.");
    } = DefaultStrokeWidth;

    /// <summary>Gets the width-to-height ratio used for aspect-locked placement.</summary>
    public double AspectRatio => Bounds.Width / Bounds.Height;

    /// <summary>
    /// Returns filled closed contours that draw the signature: the <see cref="Outlines"/> plus every stroke expanded with
    /// <see cref="StrokeOutliner"/> (for PDF <c>/Stamp</c> appearance streams and burned-in rendering).
    /// </summary>
    /// <param name="tolerance">The Bézier fitting tolerance in normalised units.</param>
    /// <returns>The contours.</returns>
    public IReadOnlyList<BezierContour> GetFillContours(double tolerance = 0.002)
    {
        var contours = new List<BezierContour>(Outlines);
        foreach (var stroke in Strokes)
        {
            contours.Add(StrokeOutliner.Expand(stroke.Points, StrokeWidth, PressureWidthOptions.Default, tolerance));
        }

        return contours;
    }

    /// <summary>Returns a renamed copy with <see cref="ModifiedAt"/> set to <paramref name="now"/>.</summary>
    /// <param name="name">The new name.</param>
    /// <param name="now">The modification time.</param>
    /// <returns>The renamed signature.</returns>
    public VectorSignature Rename(string name, DateTimeOffset now) => this with { Name = name, ModifiedAt = now };
}
