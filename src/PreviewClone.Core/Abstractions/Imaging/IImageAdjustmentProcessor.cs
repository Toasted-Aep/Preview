using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Imaging;

/// <summary>
/// Bakes Adjust Color stacks (and gain maps) into pixels for Save/Export, and computes histograms for the Adjust Color
/// panel. Rendering provides a GPU implementation; <see cref="CpuImageAdjustmentProcessor"/> is the reference/fallback.
/// Every implementation follows <see cref="AdjustmentMath"/> and <see cref="GainMapMath"/>.
/// </summary>
public interface IImageAdjustmentProcessor
{
    /// <summary>Applies a gain map (at <paramref name="headroom"/>) and an adjustment stack to a frame.</summary>
    /// <param name="source">The source frame.</param>
    /// <param name="adjustments">The adjustment stack.</param>
    /// <param name="gainMap">The frame's gain map, or <see langword="null"/>.</param>
    /// <param name="headroom">The linear display headroom the gain map is evaluated for (1 = SDR rendition).</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>A new frame (see the implementation for the output format rule).</returns>
    Task<ImageFrameBuffer> ApplyAsync(ImageFrameBuffer source, GpuAdjustmentStack adjustments, GainMapImage? gainMap, double headroom, CancellationToken ct = default);

    /// <summary>Computes the histogram of a frame (pass the unadjusted source so Levels and Auto Levels line up).</summary>
    /// <param name="source">The frame.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The histogram.</returns>
    Task<ImageHistogram> ComputeHistogramAsync(ImageFrameBuffer source, CancellationToken ct = default);

    /// <summary>Suggests Levels for a histogram (the rule of <see cref="ImageHistogram.SuggestLevels"/>).</summary>
    /// <param name="histogram">The histogram.</param>
    /// <returns>The suggestion.</returns>
    LevelsSuggestion AutoLevels(ImageHistogram histogram);
}

/// <summary>Suggested Levels values in the sRGB-encoded domain.</summary>
/// <param name="Black">The black point in [0, 1).</param>
/// <param name="Gamma">The midtone gamma (&gt; 0; &gt; 1 brightens).</param>
/// <param name="White">The white point in (Black, 1].</param>
public sealed record LevelsSuggestion(float Black, float Gamma, float White)
{
    /// <summary>Gets the neutral suggestion (0, 1, 1).</summary>
    public static LevelsSuggestion Identity { get; } = new(0f, 1f, 1f);

    /// <summary>Gets the black point.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside [0, 1).</exception>
    public float Black { get; init; } = Black is >= 0f and < 1f
        ? Black
        : throw new ArgumentOutOfRangeException(nameof(Black), Black, "Black must be in [0, 1).");

    /// <summary>Gets the midtone gamma.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive and finite.</exception>
    public float Gamma { get; init; } = Gamma > 0f && float.IsFinite(Gamma)
        ? Gamma
        : throw new ArgumentOutOfRangeException(nameof(Gamma), Gamma, "Gamma must be positive and finite.");

    /// <summary>Gets the white point.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not in (Black, 1].</exception>
    public float White { get; init; } = White > Black && White <= 1f
        ? White
        : throw new ArgumentOutOfRangeException(nameof(White), White, "White must be above Black and at most 1.");

    /// <summary>Returns <paramref name="stack"/> with these Levels values.</summary>
    /// <param name="stack">The stack to update.</param>
    /// <returns>The updated stack.</returns>
    public GpuAdjustmentStack ApplyTo(GpuAdjustmentStack stack)
    {
        ArgumentNullException.ThrowIfNull(stack);
        return stack with { LevelsBlack = Black, LevelsGamma = Gamma, LevelsWhite = White };
    }
}
