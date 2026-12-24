using System.Text.Json.Serialization;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>
/// Pressure-sensitive freehand ink (Draw tool, PDF <c>/Ink</c>). Usually one stroke per item; imported ink annotations
/// may carry several strokes. Strokes with varying pressure render as a variable-width ribbon.
/// </summary>
public sealed record FreehandItem : OverlayItem
{
    private readonly IReadOnlyList<IReadOnlyList<InkPoint>> _strokes = [];

    /// <summary>Gets the strokes (immutable copies), each an ordered list of sampled points.</summary>
    /// <exception cref="ArgumentNullException">The value or one of its strokes is <see langword="null"/>.</exception>
    public IReadOnlyList<IReadOnlyList<InkPoint>> Strokes
    {
        get => _strokes;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            var copy = new IReadOnlyList<InkPoint>[value.Count];
            for (var i = 0; i < copy.Length; i++)
            {
                copy[i] = (value[i] ?? throw new ArgumentNullException(nameof(value), "A stroke must not be null.")).ToArray();
            }

            _strokes = copy;
        }
    }

    /// <summary>Gets the total number of sampled points.</summary>
    [JsonIgnore]
    public int PointCount => Strokes.Sum(s => s.Count);

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.Freehand;

    /// <inheritdoc />
    public override RectD Bounds => RectD.BoundingBox(Strokes.SelectMany(s => s).Select(p => p.Position));

    /// <inheritdoc />
    public override string DisplayName => "Drawing";

    /// <summary>Creates a single-stroke item.</summary>
    /// <param name="points">The stroke.</param>
    /// <returns>The item.</returns>
    public static FreehandItem FromStroke(IEnumerable<InkPoint> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        return new FreehandItem { Strokes = [points.ToArray()] };
    }

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform)
        => this with { Strokes = Strokes.Select(s => MapInk(s, transform)).ToArray() };
}
