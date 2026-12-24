using PreviewClone.Core.Abstractions.Signatures;

namespace PreviewClone.App.Signatures;

/// <summary>
/// A fictitious, handwriting-like signature drawn by code (screenshot switches): a capital stroke, a run of cursive loops
/// (a prolate cycloid) and an underline flourish, with pen pressure that swells and fades along each stroke.
/// </summary>
internal static class SyntheticSignature
{
    /// <summary>Creates the strokes inside a pad of the given size (DIPs, y down).</summary>
    /// <param name="width">The pad width.</param>
    /// <param name="height">The pad height.</param>
    /// <returns>The strokes.</returns>
    public static IReadOnlyList<IReadOnlyList<StrokePoint>> Create(double width, double height)
    {
        var sx = width / 500;
        var sy = height / 210;
        StrokePoint P(double x, double y, double t) => new(x * sx, y * sy, 0.35 + (0.55 * Math.Pow(Math.Sin(Math.PI * Math.Clamp(t, 0, 1)), 0.7)));

        var capital = new List<StrokePoint>();
        for (var i = 0; i <= 60; i++)
        {
            var t = i / 60.0;
            var a = t * Math.PI * 1.15;
            capital.Add(P(95 + (18 * Math.Sin(a * 0.5)) - (40 * t * t), 38 + (112 * Math.Sin(a * 0.75)), t));
        }

        var loops = new List<StrokePoint>();
        const double r = 8.5;
        const double d = 15;
        const double turns = 9.5;
        for (var i = 0; i <= 400; i++)
        {
            var t = i / 400.0;
            var u = t * turns * 2 * Math.PI;
            var x = 112 + (r * u) - (d * Math.Sin(u));
            var y = 118 - (r - (d * Math.Cos(u))) - (10 * Math.Sin(t * Math.PI));
            loops.Add(P(x, y, t));
        }

        var flourish = new List<StrokePoint>();
        for (var i = 0; i <= 80; i++)
        {
            var t = i / 80.0;
            flourish.Add(P(70 + (360 * t), 168 - (14 * Math.Sin(t * Math.PI * 1.4)) + (6 * t), t));
        }

        return [capital, loops, flourish];
    }
}
