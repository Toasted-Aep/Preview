using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>
/// A closed polygon. Each vertex has a green handle; green "insert" handles on the edge midpoints add vertices and an
/// Alt-click on a vertex removes it (never below <see cref="MinVertexCount"/>).
/// </summary>
public sealed record PolygonItem : OverlayItem
{
    /// <summary>The fewest vertices a polygon keeps when vertices are removed.</summary>
    public const int MinVertexCount = 3;

    private readonly IReadOnlyList<PointD> _vertices = [];

    /// <summary>Gets the vertices in order (an immutable copy).</summary>
    /// <exception cref="ArgumentNullException">The value is <see langword="null"/>.</exception>
    public IReadOnlyList<PointD> Vertices
    {
        get => _vertices;
        init => _vertices = (value ?? throw new ArgumentNullException(nameof(value))).ToArray();
    }

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.Polygon;

    /// <inheritdoc />
    public override RectD Bounds => RectD.BoundingBox(Vertices);

    /// <summary>Creates a regular polygon inscribed in the ellipse of <paramref name="rect"/>.</summary>
    /// <param name="rect">The bounding rectangle.</param>
    /// <param name="vertexCount">The number of vertices (at least 3).</param>
    /// <param name="firstVertexAngleDegrees">The angle of the first vertex (document space, +X towards +Y).</param>
    /// <returns>The vertices.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="vertexCount"/> is less than 3.</exception>
    public static IReadOnlyList<PointD> CreateRegularVertices(RectD rect, int vertexCount, double firstVertexAngleDegrees)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(vertexCount, MinVertexCount);
        var r = rect.Normalize();
        var c = r.Center;
        var result = new PointD[vertexCount];
        for (var i = 0; i < vertexCount; i++)
        {
            var angle = (firstVertexAngleDegrees * Math.PI / 180) + (i * 2 * Math.PI / vertexCount);
            result[i] = new PointD(c.X + (r.Width / 2 * Math.Cos(angle)), c.Y + (r.Height / 2 * Math.Sin(angle)));
        }

        return result;
    }

    /// <summary>Returns a copy with a vertex inserted on edge <paramref name="edgeIndex"/> (between vertex i and i+1).</summary>
    /// <param name="edgeIndex">The edge index in [0, <c>Vertices.Count</c>).</param>
    /// <param name="point">The new vertex.</param>
    /// <returns>The new polygon; the new vertex has index <c>edgeIndex + 1</c>.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="edgeIndex"/> is out of range.</exception>
    public PolygonItem InsertVertex(int edgeIndex, PointD point)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(edgeIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(edgeIndex, Math.Max(1, Vertices.Count));
        var list = Vertices.ToList();
        list.Insert(edgeIndex + 1, point);
        return this with { Vertices = list };
    }

    /// <summary>Returns a copy without vertex <paramref name="index"/>, or this instance when only three vertices remain.</summary>
    /// <param name="index">The vertex index.</param>
    /// <returns>The new polygon (or this one when the minimum is reached).</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is out of range.</exception>
    public PolygonItem RemoveVertex(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Vertices.Count);
        if (Vertices.Count <= MinVertexCount)
        {
            return this;
        }

        var list = Vertices.ToList();
        list.RemoveAt(index);
        return this with { Vertices = list };
    }

    /// <summary>Returns a copy with vertex <paramref name="index"/> moved to <paramref name="point"/>.</summary>
    /// <param name="index">The vertex index.</param>
    /// <param name="point">The new position.</param>
    /// <returns>The new polygon.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is out of range.</exception>
    public PolygonItem MoveVertex(int index, PointD point)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Vertices.Count);
        var array = Vertices.ToArray();
        array[index] = point;
        return this with { Vertices = array };
    }

    /// <inheritdoc />
    public override OverlayItem Transform(Matrix2D transform) => this with { Vertices = MapPoints(Vertices, transform) };
}
