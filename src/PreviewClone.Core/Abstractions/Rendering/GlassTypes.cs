using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Abstractions.Rendering;

/// <summary>The kind of a Liquid Glass capsule (selects shape tuning in the refraction pass).</summary>
public enum GlassCapsuleKind
{
    /// <summary>A toolbar button group capsule.</summary>
    Toolbar,

    /// <summary>The Markup toolbar pill.</summary>
    MarkupPill,

    /// <summary>A loupe lens.</summary>
    Loupe,

    /// <summary>A popover or menu surface.</summary>
    Popover,
}

/// <summary>One refractive glass capsule drawn by the renderer's glass pass.</summary>
/// <param name="Id">A stable identifier (luminance samples report it).</param>
/// <param name="BoundsDips">The capsule bounds in canvas view DIPs.</param>
/// <param name="CornerRadius">The corner radius in DIPs (≥ 0; see <see cref="EffectiveCornerRadius"/>).</param>
/// <param name="Kind">The capsule kind.</param>
/// <param name="IsAccentFilled">Whether the capsule is solid accent colour with a glass rim (e.g. the active Markup button).</param>
public sealed record GlassCapsule(int Id, RectD BoundsDips, double CornerRadius, GlassCapsuleKind Kind, bool IsAccentFilled = false)
{
    /// <summary>Gets the bounds in DIPs.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The bounds are not finite or have a negative size.</exception>
    public RectD BoundsDips { get; init; } = double.IsFinite(BoundsDips.X) && double.IsFinite(BoundsDips.Y)
        && BoundsDips.Width >= 0 && BoundsDips.Height >= 0 && double.IsFinite(BoundsDips.Width) && double.IsFinite(BoundsDips.Height)
        ? BoundsDips
        : throw new ArgumentOutOfRangeException(nameof(BoundsDips), BoundsDips, "Capsule bounds must be finite with a non-negative size.");

    /// <summary>Gets the requested corner radius in DIPs.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative or not finite.</exception>
    public double CornerRadius { get; init; } = CornerRadius >= 0 && double.IsFinite(CornerRadius)
        ? CornerRadius
        : throw new ArgumentOutOfRangeException(nameof(CornerRadius), CornerRadius, "Corner radius must be finite and non-negative.");

    /// <summary>Gets the corner radius limited to half the shorter side (a full capsule at most).</summary>
    public double EffectiveCornerRadius => Math.Min(CornerRadius, 0.5 * Math.Min(BoundsDips.Width, BoundsDips.Height));
}

/// <summary>The glass description for the next frames (capsules plus global look parameters).</summary>
/// <param name="Capsules">The capsules (unique <see cref="GlassCapsule.Id"/>s).</param>
/// <param name="Intensity">0 = tinted/frosted, 1 = ultraclear (clamped to [0, 1]; NaN becomes 0.5).</param>
/// <param name="ScrollOffsetY">The canvas scroll offset from the top in DIPs (drives the scroll-edge band).</param>
/// <param name="ToolbarBandHeightDips">The height of the toolbar band in DIPs (≥ 0; 52 by default).</param>
/// <param name="DarkTheme">Whether the app is in the dark theme.</param>
/// <param name="Enabled">Whether refraction runs (false = accessibility/power fallback; the pass is skipped).</param>
public sealed record GlassScene(IReadOnlyList<GlassCapsule> Capsules, float Intensity, double ScrollOffsetY, double ToolbarBandHeightDips, bool DarkTheme, bool Enabled)
{
    /// <summary>The toolbar row height in DIPs.</summary>
    public const double DefaultToolbarBandHeightDips = 52.0;

    /// <summary>The scroll distance in DIPs over which the scroll-edge band eases in.</summary>
    public const double ScrollEdgeRampDips = 24.0;

    /// <summary>The distance in DIPs below the toolbar band over which the scroll-edge band fades out.</summary>
    public const double ToolbarBandFadeDips = 12.0;

    /// <summary>Gets a disabled scene with no capsules.</summary>
    public static GlassScene Disabled { get; } = new([], 0.5f, 0, DefaultToolbarBandHeightDips, false, false);

    /// <summary>Gets the capsules.</summary>
    /// <exception cref="ArgumentException">The list is null, holds null or repeats an identifier.</exception>
    public IReadOnlyList<GlassCapsule> Capsules { get; init; } = ValidateCapsules(Capsules);

    /// <summary>
    /// Gets the sRGB colour of accent-filled capsules (<see cref="GlassCapsule.IsAccentFilled"/>), normally the Windows
    /// <c>SystemAccentColor</c>; opaque (alpha is ignored). <see langword="null"/> means the renderer's own default
    /// (<see cref="DefaultAccentColor"/> unless the renderer was configured otherwise).
    /// </summary>
    public ColorRgba? AccentColor { get; init; }

    /// <summary>Gets the Fluent default accent colour (#0078D4).</summary>
    public static ColorRgba DefaultAccentColor { get; } = new(0x00, 0x78, 0xD4, 0xFF);

    /// <summary>Gets the intensity in [0, 1].</summary>
    public float Intensity { get; init; } = float.IsNaN(Intensity) ? 0.5f : Math.Clamp(Intensity, 0f, 1f);

    /// <summary>Gets the toolbar band height in DIPs.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative or not finite.</exception>
    public double ToolbarBandHeightDips { get; init; } = ToolbarBandHeightDips >= 0 && double.IsFinite(ToolbarBandHeightDips)
        ? ToolbarBandHeightDips
        : throw new ArgumentOutOfRangeException(nameof(ToolbarBandHeightDips), ToolbarBandHeightDips, "Band height must be finite and non-negative.");

    /// <summary>
    /// Gets the scroll-edge band opacity factor in [0, 1]: smoothstep of <see cref="ScrollOffsetY"/> over
    /// [0, <see cref="ScrollEdgeRampDips"/>].
    /// </summary>
    public double ScrollEdgeFactor
    {
        get
        {
            var t = double.IsNaN(ScrollOffsetY) ? 0 : Math.Clamp(ScrollOffsetY / ScrollEdgeRampDips, 0.0, 1.0);
            return t * t * (3.0 - (2.0 * t));
        }
    }

    private static IReadOnlyList<GlassCapsule> ValidateCapsules(IReadOnlyList<GlassCapsule> capsules)
    {
        if (capsules is null)
        {
            throw new ArgumentException("Capsules must not be null.", nameof(Capsules));
        }

        var ids = new HashSet<int>();
        foreach (var capsule in capsules)
        {
            if (capsule is null)
            {
                throw new ArgumentException("Capsules must not contain null.", nameof(Capsules));
            }

            if (!ids.Add(capsule.Id))
            {
                throw new ArgumentException($"Capsule id {capsule.Id} is used more than once.", nameof(Capsules));
            }
        }

        return capsules.ToArray();
    }
}

/// <summary>The average luminance under one capsule, read back from the glass pass (1–2 frames late).</summary>
/// <param name="CapsuleId">The capsule identifier.</param>
/// <param name="AverageLuminance">The average linear luminance under the capsule (1.0 = SDR white).</param>
public readonly record struct GlassLuminanceSample(int CapsuleId, double AverageLuminance);
