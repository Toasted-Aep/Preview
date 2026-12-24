using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Scene3D;

/// <summary>The projection of a <see cref="SceneCamera"/> (<c>UsdGeomCamera.projection</c>).</summary>
public enum CameraProjection
{
    /// <summary>Perspective.</summary>
    Perspective,

    /// <summary>Orthographic (the viewport shows it with the film-back field of view; exports honour it where a renderer can).</summary>
    Orthographic,
}

/// <summary>
/// A camera prim (<c>UsdGeomCamera</c>). Film-back values are in millimetres; distances (clipping, focus, convergence) are in
/// stage units, as USD authors them. Immersive data is stored in the custom attributes named by the constants below.
/// </summary>
public sealed record SceneCamera
{
    /// <summary>The custom attribute marking an immersive (stereo) camera (<c>bool</c>).</summary>
    public const string ImmersiveAttribute = "previewClone:immersive";

    /// <summary>The custom attribute holding the inter-pupillary distance in millimetres (<c>double</c>).</summary>
    public const string InterpupillaryDistanceAttribute = "previewClone:interpupillaryDistance";

    /// <summary>The custom attribute holding the convergence distance in stage units (<c>double</c>).</summary>
    public const string ConvergenceDistanceAttribute = "previewClone:convergenceDistance";

    /// <summary>The custom attribute holding the output resolution (<c>int2</c>).</summary>
    public const string ResolutionAttribute = "previewClone:resolution";

    /// <summary>The USD default focal length in millimetres.</summary>
    public const double DefaultFocalLengthMm = 50.0;

    /// <summary>The USD default horizontal aperture in millimetres (35 mm academy).</summary>
    public const double DefaultHorizontalApertureMm = 20.955;

    /// <summary>The USD default vertical aperture in millimetres.</summary>
    public const double DefaultVerticalApertureMm = 15.2908;

    /// <summary>The default inter-pupillary distance in millimetres.</summary>
    public const double DefaultIpdMm = 63.0;

    /// <summary>Initializes a standard perspective camera with the USD defaults.</summary>
    /// <param name="path">The camera prim path.</param>
    public SceneCamera(string path)
    {
        Path = ScenePath.Validate(path, nameof(path));
    }

    /// <summary>Gets the camera prim path.</summary>
    public string Path { get; init => field = ScenePath.Validate(value, nameof(Path)); }

    /// <summary>Gets the projection.</summary>
    public CameraProjection Projection { get; init; }

    /// <summary>Gets the focal length in millimetres (positive).</summary>
    public double FocalLengthMm { get; init => field = Positive(value, nameof(FocalLengthMm)); } = DefaultFocalLengthMm;

    /// <summary>Gets the horizontal aperture in millimetres (positive).</summary>
    public double HorizontalApertureMm { get; init => field = Positive(value, nameof(HorizontalApertureMm)); } = DefaultHorizontalApertureMm;

    /// <summary>Gets the vertical aperture in millimetres (positive).</summary>
    public double VerticalApertureMm { get; init => field = Positive(value, nameof(VerticalApertureMm)); } = DefaultVerticalApertureMm;

    /// <summary>Gets the near clipping distance in stage units (positive, below <see cref="ClippingFar"/>).</summary>
    public double ClippingNear { get; init => field = Positive(value, nameof(ClippingNear)); } = 1.0;

    /// <summary>Gets the far clipping distance in stage units (may be +∞).</summary>
    public double ClippingFar { get; init => field = value > 0 && !double.IsNaN(value) ? value : throw new ArgumentOutOfRangeException(nameof(ClippingFar)); } = 1_000_000.0;

    /// <summary>Gets the focus distance in stage units (0 = unset).</summary>
    public double FocusDistance { get; init => field = value >= 0 && double.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(FocusDistance)); }

    /// <summary>Gets the f-stop (0 = depth of field off).</summary>
    public double FStop { get; init => field = value >= 0 && double.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(FStop)); }

    /// <summary>Gets the camera kind.</summary>
    public CameraKind Kind { get; init; }

    /// <summary>Gets the inter-pupillary distance in millimetres (immersive cameras).</summary>
    public double IpdMm { get; init => field = Positive(value, nameof(IpdMm)); } = DefaultIpdMm;

    /// <summary>Gets the convergence distance in stage units (immersive; 0 = use the focus distance or the target distance).</summary>
    public double ConvergenceDistance { get; init => field = value >= 0 && double.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(ConvergenceDistance)); }

    /// <summary>Gets the output width in pixels (positive).</summary>
    public int ResolutionWidth { get; init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(ResolutionWidth)); } = 1920;

    /// <summary>Gets the output height in pixels (positive).</summary>
    public int ResolutionHeight { get; init => field = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(ResolutionHeight)); } = 1080;

    /// <summary>Gets a value indicating whether the camera is locked against viewport navigation.</summary>
    public bool IsLocked { get; init; }

    /// <summary>Gets the vertical field of view in radians from the film back: <c>2·atan(verticalAperture / (2·focalLength))</c>.</summary>
    public double VerticalFovRadians => 2.0 * Math.Atan(VerticalApertureMm / (2.0 * FocalLengthMm));

    /// <summary>Gets the horizontal field of view in radians from the film back.</summary>
    public double HorizontalFovRadians => 2.0 * Math.Atan(HorizontalApertureMm / (2.0 * FocalLengthMm));

    /// <summary>Gets the film-back aspect ratio (horizontal / vertical aperture).</summary>
    public double FilmAspect => HorizontalApertureMm / VerticalApertureMm;

    /// <summary>Converts to the persistent <see cref="CameraPrimSpec"/> (whose convergence distance is in metres).</summary>
    /// <param name="metersPerUnit">The stage's metres per unit.</param>
    /// <returns>The spec.</returns>
    public CameraPrimSpec ToPrimSpec(double metersPerUnit)
    {
        Positive(metersPerUnit, nameof(metersPerUnit));
        return new CameraPrimSpec(Path, Kind, FocalLengthMm, VerticalApertureMm, ResolutionWidth, ResolutionHeight, IpdMm, ConvergenceDistance * metersPerUnit, IsLocked);
    }

    /// <summary>
    /// Creates a camera from a <see cref="CameraPrimSpec"/>. The horizontal aperture follows the resolution's aspect ratio so the
    /// film back matches the output frame.
    /// </summary>
    /// <param name="spec">The spec.</param>
    /// <param name="metersPerUnit">The stage's metres per unit.</param>
    /// <returns>The camera.</returns>
    public static SceneCamera FromPrimSpec(CameraPrimSpec spec, double metersPerUnit)
    {
        ArgumentNullException.ThrowIfNull(spec);
        Positive(metersPerUnit, nameof(metersPerUnit));
        return new SceneCamera(spec.Path)
        {
            Kind = spec.Kind,
            FocalLengthMm = spec.FocalLengthMm,
            VerticalApertureMm = spec.VerticalAperture,
            HorizontalApertureMm = spec.VerticalAperture * spec.ResolutionWidth / spec.ResolutionHeight,
            ResolutionWidth = spec.ResolutionWidth,
            ResolutionHeight = spec.ResolutionHeight,
            IpdMm = spec.Ipd,
            ConvergenceDistance = spec.ConvergenceDistance / metersPerUnit,
            IsLocked = spec.IsLocked,
        };
    }

    private static double Positive(double value, string name)
        => value > 0 && double.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(name, value, "The value must be positive and finite.");
}
