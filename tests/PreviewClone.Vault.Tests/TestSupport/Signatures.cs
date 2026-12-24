using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Signatures;

namespace PreviewClone.Vault.Tests.TestSupport;

/// <summary>Builds small valid signatures for vault tests.</summary>
internal static class Signatures
{
    public static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    /// <summary>A drawn signature (strokes) whose shape depends on <paramref name="variant"/>.</summary>
    public static VectorSignature Drawn(string name, int variant = 0, Guid? id = null, DateTimeOffset? createdAt = null)
    {
        var points = new List<StrokePoint>();
        for (var i = 0; i <= 40; i++)
        {
            var t = i / 40.0 * Math.PI * 4;
            points.Add(new StrokePoint(i * 3, 20 + (10 * Math.Sin(t + variant)), 0.3 + (0.6 * i / 40.0)));
        }

        return SignatureGeometry.CreateFromStrokes([points], name, 2.0, createdAt ?? T0, 0.5, id ?? Guid.NewGuid());
    }

    /// <summary>A traced signature (outlines with a hole).</summary>
    public static VectorSignature Traced(string name, Guid? id = null, DateTimeOffset? createdAt = null)
    {
        var outer = BezierContour.FromPolygon([new(0, 0), new(40, 0), new(40, 20), new(0, 20)]);
        var hole = BezierContour.FromPolygon([new(10, 5), new(10, 15), new(30, 15), new(30, 5)]);
        return SignatureGeometry.CreateFromOutlines([outer, hole], name, SignatureSource.Image, createdAt ?? T0, 16, id ?? Guid.NewGuid());
    }
}
