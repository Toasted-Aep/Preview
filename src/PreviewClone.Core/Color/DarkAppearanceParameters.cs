using PreviewClone.Core.Abstractions.Annotations;

namespace PreviewClone.Core.Color;

/// <summary>
/// Parameters of the PDF Dark Appearance lightness inversion (see <see cref="DarkAppearanceMath"/>). The defaults put
/// white paper on <c>#1E1E1E</c> (the dark canvas backdrop) and black ink on <c>#EDEDED</c>.
/// </summary>
public sealed record DarkAppearanceParameters
{
    /// <summary>Gets the default paper colour (<c>#1E1E1E</c>).</summary>
    public static ColorRgba DefaultPaperColor { get; } = new(0x1E, 0x1E, 0x1E, 255);

    /// <summary>Gets the default ink colour (<c>#EDEDED</c>).</summary>
    public static ColorRgba DefaultInkColor { get; } = new(0xED, 0xED, 0xED, 255);

    /// <summary>Gets the OKLab lightness of <see cref="DefaultPaperColor"/> (≈ 0.235).</summary>
    public static double DefaultPaperL { get; } = ColorSpaces.SrgbToOkLab(DefaultPaperColor).L;

    /// <summary>Gets the OKLab lightness of <see cref="DefaultInkColor"/> (≈ 0.946).</summary>
    public static double DefaultInkL { get; } = ColorSpaces.SrgbToOkLab(DefaultInkColor).L;

    /// <summary>Gets the default parameters.</summary>
    public static DarkAppearanceParameters Default { get; } = new();

    /// <summary>Gets the OKLab lightness white paper maps to, in [0, 1].</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside [0, 1] or not finite.</exception>
    public double PaperL
    {
        get;
        init => field = RequireUnit(value, nameof(PaperL));
    } = DefaultPaperL;

    /// <summary>Gets the OKLab lightness black ink maps to, in [0, 1].</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside [0, 1] or not finite.</exception>
    public double InkL
    {
        get;
        init => field = RequireUnit(value, nameof(InkL));
    } = DefaultInkL;

    /// <summary>Gets the factor applied to OKLCH chroma before gamut fitting (1 preserves chroma; 0 renders gray).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative or not finite.</exception>
    public double ChromaScale
    {
        get;
        init => field = value >= 0 && double.IsFinite(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(ChromaScale), value, "Chroma scale must be finite and non-negative.");
    } = 1.0;

    /// <summary>
    /// Gets a value indicating whether chromatic vector fills (<see cref="ImageContentClass.ChromaticFill"/> regions) keep
    /// their original colours, together with everything painted inside them (M2-DESIGN §3 bucket 3). Default
    /// <see langword="true"/>; <see langword="false"/> keeps only continuous-tone photos.
    /// </summary>
    public bool PreserveChromaticFills { get; init; } = true;

    /// <summary>
    /// Gets the minimum OKLCH chroma of a fill colour for the fill to count as chromatic (default
    /// <see cref="DefaultChromaticFillMinChroma"/>; neutral greys, white and black are below it).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative or not finite.</exception>
    public double ChromaticFillMinChroma
    {
        get;
        init => field = value >= 0 && double.IsFinite(value)
            ? value
            : throw new ArgumentOutOfRangeException(nameof(ChromaticFillMinChroma), value, "Chroma must be finite and non-negative.");
    } = DefaultChromaticFillMinChroma;

    /// <summary>
    /// Gets the smallest share of the page area, in [0, 1], a chromatic fill must cover to keep its colours (default
    /// <see cref="DefaultChromaticFillMinAreaFraction"/>; tiny bullets and rules keep inverting).
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside [0, 1] or not finite.</exception>
    public double ChromaticFillMinAreaFraction
    {
        get;
        init => field = RequireFraction(value, nameof(ChromaticFillMinAreaFraction));
    } = DefaultChromaticFillMinAreaFraction;

    /// <summary>
    /// Gets the largest share of the page area, in [0, 1], a chromatic fill may cover to keep its colours (default
    /// <see cref="DefaultChromaticFillMaxAreaFraction"/>; page-sized backgrounds keep inverting). When it is below
    /// <see cref="ChromaticFillMinAreaFraction"/> no fill qualifies.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside [0, 1] or not finite.</exception>
    public double ChromaticFillMaxAreaFraction
    {
        get;
        init => field = RequireFraction(value, nameof(ChromaticFillMaxAreaFraction));
    } = DefaultChromaticFillMaxAreaFraction;

    /// <summary>The default <see cref="ChromaticFillMinChroma"/> (0.035).</summary>
    public const double DefaultChromaticFillMinChroma = 0.035;

    /// <summary>The default <see cref="ChromaticFillMinAreaFraction"/> (0.0005 of the page).</summary>
    public const double DefaultChromaticFillMinAreaFraction = 0.0005;

    /// <summary>The default <see cref="ChromaticFillMaxAreaFraction"/> (0.6 of the page).</summary>
    public const double DefaultChromaticFillMaxAreaFraction = 0.6;

    /// <summary>Gets the neutral colour white paper maps to.</summary>
    public ColorRgba PaperColor => ColorSpaces.OkLabToSrgb(new OkLab(PaperL, 0, 0));

    /// <summary>Gets the neutral colour black ink maps to.</summary>
    public ColorRgba InkColor => ColorSpaces.OkLabToSrgb(new OkLab(InkL, 0, 0));

    private static double RequireUnit(double value, string name)
        => value is >= 0 and <= 1
            ? value
            : throw new ArgumentOutOfRangeException(name, value, "Lightness must be in [0, 1].");

    private static double RequireFraction(double value, string name)
        => value is >= 0 and <= 1
            ? value
            : throw new ArgumentOutOfRangeException(name, value, "An area fraction must be in [0, 1].");
}
