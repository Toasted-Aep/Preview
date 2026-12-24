using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>A sampled ink point in document units with its normalised pen pressure.</summary>
/// <param name="X">The horizontal coordinate.</param>
/// <param name="Y">The vertical coordinate.</param>
/// <param name="Pressure">The pen pressure in [0, 1] (<see cref="DefaultPressure"/> for devices without pressure).</param>
public readonly record struct InkPoint(double X, double Y, double Pressure = InkPoint.DefaultPressure)
{
    /// <summary>The pressure reported for mouse and touch input (no pressure sensor).</summary>
    public const double DefaultPressure = 0.5;

    /// <summary>Initializes a point from a <see cref="PointD"/>.</summary>
    /// <param name="point">The position.</param>
    /// <param name="pressure">The pressure in [0, 1].</param>
    public InkPoint(PointD point, double pressure = DefaultPressure)
        : this(point.X, point.Y, pressure)
    {
    }

    /// <summary>Gets the position.</summary>
    public PointD Position => new(X, Y);

    /// <summary>Returns the pressure clamped to [0, 1] (NaN becomes <see cref="DefaultPressure"/>).</summary>
    /// <returns>The sanitised pressure.</returns>
    public double ClampedPressure() => double.IsNaN(Pressure) ? DefaultPressure : Math.Clamp(Pressure, 0, 1);

    /// <summary>Returns the point moved through an affine transform (pressure is kept).</summary>
    /// <param name="transform">The transform.</param>
    /// <returns>The transformed point.</returns>
    public InkPoint Transform(Matrix2D transform) => new(transform.Transform(Position), Pressure);
}
