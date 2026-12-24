using System.Text.Json.Serialization;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>
/// A placed visual signature (M3 Signature Vault): the filled outline contours of a <see cref="VectorSignature"/> mapped
/// into document space, painted in one ink colour. Resizing always keeps the aspect ratio. On PDF save the item becomes a
/// <c>/Stamp</c> annotation with a generated vector appearance and the <see cref="AnnotationPrivateMarkers.Signature"/>
/// marker (so it re-imports as a signature); in images it is burned into the pixels. This is a visual signature, not a
/// cryptographic digital signature.
/// </summary>
/// <remarks>
/// The contours are stored in document space (PDF page points, y-up, or image pixels, y-down) so that drawing, hit testing,
/// page/pixel transforms and the PDF appearance all use the same geometry without knowing the axis direction. Use
/// <see cref="Create(VectorSignature, RectD, bool, ColorRgba?)"/> to map a vault signature (normalised, y-down) into a page.
/// </remarks>
public sealed record SignatureItem : OverlayItem
{
    /// <summary>The flattening tolerance of stroke outlines, in normalised signature units (height 1).</summary>
    public const double NormalizedOutlineTolerance = 0.002;

    /// <summary>The default ink colour (black).</summary>
    public static readonly ColorRgba BlackInk = ColorRgba.Black;

    /// <summary>The blue ink preset (a dark ballpoint blue).</summary>
    public static readonly ColorRgba BlueInk = new(0x1F, 0x3F, 0x9E, 255);

    private readonly RectD _rect;
    private readonly IReadOnlyList<BezierContour> _contours = [];

    /// <summary>Gets the vault identifier of the signature this item was placed from, or <see langword="null"/> when unknown.</summary>
    public Guid? SignatureId { get; init; }

    /// <summary>Gets the signature's name at placement time (accessibility text and undo descriptions), or <see langword="null"/>.</summary>
    public string? SignatureName { get; init; }

    /// <summary>
    /// Gets the vault snapshot the item was created from, or <see langword="null"/> after a PDF re-import or a clipboard
    /// paste (the contours are authoritative; the snapshot is informational and not serialised).
    /// </summary>
    [JsonIgnore]
    public VectorSignature? Signature { get; init; }

    /// <summary>Gets the placement rectangle in document units (the mapped signature ink bounds).</summary>
    public RectD Rect
    {
        get => _rect;
        init => _rect = double.IsFinite(value.X) && double.IsFinite(value.Y) && double.IsFinite(value.Width) && double.IsFinite(value.Height)
            ? value.Normalize()
            : throw new ArgumentException("The signature rectangle must be finite.", nameof(value));
    }

    /// <summary>Gets the closed fill contours (non-zero winding) in document space.</summary>
    /// <exception cref="ArgumentException">The list is null, empty or contains null entries.</exception>
    public IReadOnlyList<BezierContour> Contours
    {
        get => _contours;
        init => _contours = value is { Count: > 0 } && value.All(c => c is not null)
            ? value
            : throw new ArgumentException("A signature item needs at least one contour.", nameof(value));
    }

    /// <summary>Gets the ink colour (opaque; <see cref="OverlayStyle.Opacity"/> still applies).</summary>
    public ColorRgba InkColor { get; init; } = BlackInk;

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.Signature;

    /// <inheritdoc />
    public override RectD Bounds => Rect;

    /// <inheritdoc />
    public override bool KeepsAspectRatio => true;

    /// <inheritdoc />
    public override string DisplayName => "Signature";

    /// <summary>Gets the bounds of every contour control point (contains the painted area, which may exceed <see cref="Rect"/> by the pen width).</summary>
    [JsonIgnore]
    public RectD PaintedBounds => Contours.Skip(1).Aggregate(Contours[0].ControlBounds, (r, c) => r.Union(c.ControlBounds));

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform)
    {
        if (transform.IsIdentity)
        {
            return this;
        }

        var contours = new BezierContour[Contours.Count];
        for (var i = 0; i < contours.Length; i++)
        {
            contours[i] = Contours[i].Transform(transform);
        }

        return this with { Rect = MapRect(Rect, transform), Contours = contours };
    }

    /// <summary>
    /// Returns the largest rectangle with the signature's aspect ratio that fits <paramref name="target"/>, centred in it.
    /// </summary>
    /// <param name="signature">The signature.</param>
    /// <param name="target">The available rectangle (document units).</param>
    /// <returns>The fitted rectangle.</returns>
    public static RectD FitRect(VectorSignature signature, RectD target)
    {
        ArgumentNullException.ThrowIfNull(signature);
        target = target.Normalize();
        var source = signature.Bounds;
        var scale = GetScale(source, target);
        var width = source.Width * scale;
        var height = source.Height * scale;
        return new RectD(target.X + ((target.Width - width) / 2), target.Y + ((target.Height - height) / 2), width, height);
    }

    /// <summary>Returns the rectangle of a signature placed with its centre at <paramref name="center"/> and the given ink height.</summary>
    /// <param name="signature">The signature.</param>
    /// <param name="center">The centre in document units.</param>
    /// <param name="height">The ink height in document units (positive).</param>
    /// <returns>The rectangle.</returns>
    public static RectD RectAt(VectorSignature signature, PointD center, double height)
    {
        ArgumentNullException.ThrowIfNull(signature);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var width = signature.Bounds.Width / signature.Bounds.Height * height;
        return new RectD(center.X - (width / 2), center.Y - (height / 2), width, height);
    }

    /// <summary>Returns the transform from normalised signature space (y-down) into <paramref name="target"/> (aspect kept, centred).</summary>
    /// <param name="signature">The signature.</param>
    /// <param name="target">The target rectangle in document units.</param>
    /// <param name="isYAxisUp">Whether document space is y-up (PDF pages): the signature's visual top then maps to the larger y.</param>
    /// <returns>The transform.</returns>
    public static Matrix2D GetPlacementTransform(VectorSignature signature, RectD target, bool isYAxisUp)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var fitted = FitRect(signature, target);
        var source = signature.Bounds;
        var scale = GetScale(source, target);

        // Matrix2D is row-vector: a * b applies a first.
        var toOrigin = Matrix2D.CreateTranslation(-source.X, -source.Y);
        return isYAxisUp
            ? toOrigin * new Matrix2D(scale, 0, 0, -scale, fitted.X, fitted.Y + fitted.Height)
            : toOrigin * new Matrix2D(scale, 0, 0, scale, fitted.X, fitted.Y);
    }

    /// <summary>Creates an item from a vault signature, fitted (aspect kept, centred) into <paramref name="target"/>.</summary>
    /// <param name="signature">The vault signature (normalised, y-down).</param>
    /// <param name="target">The target rectangle in document units.</param>
    /// <param name="isYAxisUp">Whether document space is y-up (PDF pages).</param>
    /// <param name="inkColor">The ink colour, or <see langword="null"/> for <see cref="BlackInk"/>.</param>
    /// <returns>The item (page 0; set <see cref="OverlayItem.PageIndex"/> and <see cref="OverlayItem.PageId"/> with <c>with</c>).</returns>
    /// <exception cref="ArgumentException">The target rectangle is empty or not finite.</exception>
    public static SignatureItem Create(VectorSignature signature, RectD target, bool isYAxisUp, ColorRgba? inkColor = null)
    {
        ArgumentNullException.ThrowIfNull(signature);
        target = target.Normalize();
        if (!(target.Width > 0 && target.Height > 0 && double.IsFinite(target.Width) && double.IsFinite(target.Height)))
        {
            throw new ArgumentException("The target rectangle must have a positive, finite size.", nameof(target));
        }

        var transform = GetPlacementTransform(signature, target, isYAxisUp);
        var contours = signature.GetFillContours(NormalizedOutlineTolerance).Select(c => c.Transform(transform)).ToArray();
        return new SignatureItem
        {
            SignatureId = signature.Id,
            SignatureName = signature.Name,
            Signature = signature,
            Rect = FitRect(signature, target),
            Contours = contours,
            InkColor = (inkColor ?? BlackInk).WithAlpha(255),
        };
    }

    private static double GetScale(RectD source, RectD target)
    {
        var sx = source.Width > 1e-9 ? target.Width / source.Width : double.PositiveInfinity;
        var sy = target.Height / source.Height;
        var scale = Math.Min(sx, sy);
        return double.IsFinite(scale) && scale > 0 ? scale : 1;
    }
}
