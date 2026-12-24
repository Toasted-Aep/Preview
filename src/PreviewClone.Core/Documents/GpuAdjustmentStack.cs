namespace PreviewClone.Core.Documents;

/// <summary>
/// The non-destructive Adjust Color parameters applied by the GPU pipeline in unbounded linear FP16. Every value is
/// neutral at its default, so <see cref="Identity"/> leaves pixels unchanged.
/// </summary>
public sealed record GpuAdjustmentStack
{
    /// <summary>Gets the neutral stack.</summary>
    public static GpuAdjustmentStack Identity { get; } = new();

    /// <summary>Gets the exposure in EV stops (neutral 0).</summary>
    public float Exposure { get; init; }

    /// <summary>Gets the contrast in [-1, 1] (neutral 0).</summary>
    public float Contrast { get; init; }

    /// <summary>Gets the highlights adjustment in [-1, 1] (neutral 0).</summary>
    public float Highlights { get; init; }

    /// <summary>Gets the shadows adjustment in [-1, 1] (neutral 0).</summary>
    public float Shadows { get; init; }

    /// <summary>Gets the saturation in [-1, 1] (neutral 0; -1 is grayscale).</summary>
    public float Saturation { get; init; }

    /// <summary>Gets the white-balance temperature shift in [-1, 1] (neutral 0).</summary>
    public float Temperature { get; init; }

    /// <summary>Gets the white-balance tint shift in [-1, 1] (neutral 0).</summary>
    public float Tint { get; init; }

    /// <summary>Gets the sepia amount in [0, 1] (neutral 0).</summary>
    public float Sepia { get; init; }

    /// <summary>Gets the sharpness amount in [0, 1] (neutral 0).</summary>
    public float Sharpness { get; init; }

    /// <summary>Gets the Levels black point in [0, 1] (neutral 0).</summary>
    public float LevelsBlack { get; init; }

    /// <summary>Gets the Levels midtone gamma (neutral 1).</summary>
    public float LevelsGamma { get; init; } = 1f;

    /// <summary>Gets the Levels white point in [0, 1] (neutral 1).</summary>
    public float LevelsWhite { get; init; } = 1f;

    /// <summary>Gets a value indicating whether every parameter is neutral.</summary>
    public bool IsIdentity => Equals(Identity);
}
