using System.Numerics;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Scene3D;

/// <summary>The UsdLux light kinds the renderers support.</summary>
public enum SceneLightKind
{
    /// <summary><c>DistantLight</c> (sun; shines down its local −Z axis).</summary>
    Distant,

    /// <summary><c>SphereLight</c> (point light when the radius is 0).</summary>
    Sphere,

    /// <summary><c>RectLight</c> (emits towards local −Z).</summary>
    Rect,

    /// <summary><c>DiskLight</c> (emits towards local −Z).</summary>
    Disk,

    /// <summary><c>CylinderLight</c> (along local X).</summary>
    Cylinder,

    /// <summary><c>DomeLight</c> (environment, optionally textured with a lat-long map).</summary>
    Dome,
}

/// <summary>A UsdLux light in its prim's local space (position and orientation come from <see cref="ISceneTransforms"/>).</summary>
public sealed record SceneLight
{
    /// <summary>Initializes a light with the UsdLux defaults (white, intensity 1, exposure 0).</summary>
    /// <param name="path">The light prim path.</param>
    /// <param name="kind">The light kind.</param>
    public SceneLight(string path, SceneLightKind kind)
    {
        Path = ScenePath.Validate(path, nameof(path));
        Kind = Enum.IsDefined(kind) ? kind : throw new ArgumentOutOfRangeException(nameof(kind));
    }

    /// <summary>Gets the light prim path.</summary>
    public string Path { get; init => field = ScenePath.Validate(value, nameof(Path)); }

    /// <summary>Gets the light kind.</summary>
    public SceneLightKind Kind { get; init; }

    /// <summary>Gets the linear colour (<c>inputs:color</c>).</summary>
    public Vector3 Color { get; init => field = value.X >= 0 && value.Y >= 0 && value.Z >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(Color)); } = Vector3.One;

    /// <summary>Gets the intensity (<c>inputs:intensity</c>, non-negative).</summary>
    public float Intensity { get; init => field = value >= 0 && float.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(Intensity)); } = 1f;

    /// <summary>Gets the exposure in stops (<c>inputs:exposure</c>).</summary>
    public float Exposure { get; init => field = float.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(Exposure)); }

    /// <summary>Gets the colour temperature in kelvin when <c>enableColorTemperature</c> is on, otherwise <see langword="null"/>.</summary>
    public float? ColorTemperature { get; init => field = value is null || value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(ColorTemperature)); }

    /// <summary>Gets the radius (sphere, disk, cylinder) in stage units.</summary>
    public float Radius { get; init => field = value >= 0 && float.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(Radius)); } = 0.5f;

    /// <summary>Gets the width (rect) in stage units.</summary>
    public float Width { get; init => field = value >= 0 && float.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(Width)); } = 1f;

    /// <summary>Gets the height (rect) in stage units.</summary>
    public float Height { get; init => field = value >= 0 && float.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(Height)); } = 1f;

    /// <summary>Gets the length (cylinder) in stage units.</summary>
    public float Length { get; init => field = value >= 0 && float.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(Length)); } = 1f;

    /// <summary>Gets the angular diameter in degrees (distant; default 0.53, the sun).</summary>
    public float AngleDegrees { get; init => field = value is >= 0 and <= 180 ? value : throw new ArgumentOutOfRangeException(nameof(AngleDegrees)); } = 0.53f;

    /// <summary>Gets the dome texture (lat-long), or <see langword="null"/>.</summary>
    public SceneTexture? DomeTexture { get; init; }

    /// <summary>
    /// Gets the local axis the dome's zenith points to: <see cref="UpAxis.Y"/> (the default, and always for
    /// <c>DomeLight</c>), or <see cref="UpAxis.Z"/> for a <c>DomeLight_1</c> whose <c>poleAxis</c> is, or follows, Z.
    /// </summary>
    public UpAxis DomePole { get; init; } = UpAxis.Y;

    /// <summary>
    /// Gets whether the light's power is normalised by its size (<c>inputs:normalize</c>; the UsdLux default is
    /// <see langword="false"/>).
    /// </summary>
    public bool Normalize { get; init; }

    /// <summary>Gets the radiometric scale <c>intensity · 2^exposure</c>.</summary>
    public float EffectiveIntensity => Intensity * MathF.Pow(2f, Exposure);

    /// <summary>
    /// Gets the solid angle in steradians of a distant light's disc, <c>2π(1 − cos(angle / 2))</c>, evaluated as
    /// <c>4π sin²(angle / 4)</c> so that small suns keep their precision in single precision.
    /// </summary>
    public float SolidAngle
    {
        get
        {
            var s = MathF.Sin(AngleDegrees * (MathF.PI / 720f));
            return 4f * MathF.PI * s * s;
        }
    }

    /// <summary>
    /// Gets the irradiance a distant light delivers to a surface facing it, with the UsdLux semantics that OpenUSD Storm
    /// uses: the intensity is the radiance of the angular disc, so an un-normalised light delivers
    /// <see cref="EffectiveIntensity"/> × <see cref="SolidAngle"/> (a 0.53° sun needs an intensity of about 50 000 for an
    /// irradiance of about 3), and a normalised light delivers <see cref="EffectiveIntensity"/>.
    /// </summary>
    public float DistantIrradiance => Normalize ? EffectiveIntensity : EffectiveIntensity * SolidAngle;

    /// <summary>
    /// Gets the radiance an area light emits for a world-space emitting area (UsdLux: the intensity is the radiance; a
    /// normalised light divides it by the area so that its power does not depend on its size).
    /// </summary>
    /// <param name="area">The emitting area in square stage units (the facing profile, as Storm uses).</param>
    /// <returns>The radiance scale.</returns>
    public float AreaRadiance(float area) => Normalize && area > 0f && float.IsFinite(area) ? EffectiveIntensity / area : EffectiveIntensity;
}
