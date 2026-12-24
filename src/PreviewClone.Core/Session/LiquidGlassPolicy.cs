namespace PreviewClone.Core.Session;

/// <summary>
/// The effective Liquid Glass policy derived from system settings (transparency effects, high contrast, energy saver)
/// and the user's intensity preference.
/// </summary>
/// <param name="TransparencyEnabled">Whether Windows transparency effects are enabled.</param>
/// <param name="HighContrast">Whether a high-contrast theme is active.</param>
/// <param name="EnergySaver">Whether energy saver (battery saver) is on.</param>
/// <param name="Intensity">The Liquid Glass intensity, 0 (tinted) … 1 (ultraclear); clamped to [0, 1].</param>
public sealed record LiquidGlassPolicy(bool TransparencyEnabled, bool HighContrast, bool EnergySaver, float Intensity)
{
    /// <summary>Gets the policy for a default system (transparency on, no high contrast, no energy saver, 0.5 intensity).</summary>
    public static LiquidGlassPolicy Default { get; } = new(true, false, false, 0.5f);

    /// <summary>The intensity used when the requested value is NaN.</summary>
    public const float DefaultIntensity = 0.5f;

    private readonly float _intensity = SanitizeIntensity(Intensity);

    /// <summary>
    /// Gets the intensity clamped to [0, 1] (NaN becomes <see cref="DefaultIntensity"/>). The clamp also applies to
    /// <c>with { Intensity = … }</c> expressions.
    /// </summary>
    public float Intensity
    {
        get => _intensity;
        init => _intensity = SanitizeIntensity(value);
    }

    /// <summary>
    /// Gets a value indicating whether the D3D12 refraction pass may run (Milestone 2): transparency on, no high
    /// contrast, no energy saver.
    /// </summary>
    public bool UseRefraction => TransparencyEnabled && !HighContrast && !EnergySaver;

    /// <summary>
    /// Gets a value indicating whether chrome must use solid Fluent theme brushes (no Mica/Acrylic, no refraction):
    /// transparency is disabled or high contrast is active. With only energy saver on, non-refractive backdrops remain.
    /// </summary>
    public bool UseSolidFallback => !TransparencyEnabled || HighContrast;

    private static float SanitizeIntensity(float value) => float.IsNaN(value) ? DefaultIntensity : Math.Clamp(value, 0f, 1f);
}
