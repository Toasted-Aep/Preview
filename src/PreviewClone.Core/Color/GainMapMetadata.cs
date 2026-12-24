namespace PreviewClone.Core.Color;

/// <summary>
/// Per-channel gain-map parameters (ISO 21496-1 / Ultra HDR <c>hdrgm:</c>). <see cref="GainMapMin"/> and
/// <see cref="GainMapMax"/> are <b>log2</b> content boosts, exactly as XMP <c>hdrgm:GainMapMin/Max</c> and the ISO
/// <c>gain_map_min/max</c> fields store them.
/// </summary>
/// <param name="GainMapMin">log2 of the boost at map value 0.</param>
/// <param name="GainMapMax">log2 of the boost at map value 1 (≥ <paramref name="GainMapMin"/>).</param>
/// <param name="Gamma">The map encoding gamma (&gt; 0); the recovery is <c>value^(1/Gamma)</c>.</param>
/// <param name="OffsetSdr">The SDR offset added before boosting (Ultra HDR default 1/64).</param>
/// <param name="OffsetHdr">The HDR offset subtracted after boosting (Ultra HDR default 1/64).</param>
public sealed record GainMapChannel(double GainMapMin, double GainMapMax, double Gamma = 1.0, double OffsetSdr = GainMapChannel.DefaultOffset, double OffsetHdr = GainMapChannel.DefaultOffset)
{
    /// <summary>The Ultra HDR default offset (1/64).</summary>
    public const double DefaultOffset = 1.0 / 64.0;

    /// <summary>
    /// The largest magnitude accepted for <see cref="GainMapMin"/> and <see cref="GainMapMax"/> (log2): 16 stops, a boost of
    /// 65536, far beyond any display. Larger values only come from malformed files (and overflow to infinity from 1024 on);
    /// rejecting them makes the parsers fall back to the SDR base.
    /// </summary>
    public const double MaxLog2Boost = 16.0;

    /// <summary>Gets log2 of the minimum content boost.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite or its magnitude exceeds <see cref="MaxLog2Boost"/>.</exception>
    public double GainMapMin { get; init; } = double.IsFinite(GainMapMin) && Math.Abs(GainMapMin) <= MaxLog2Boost
        ? GainMapMin
        : throw new ArgumentOutOfRangeException(nameof(GainMapMin), GainMapMin, "GainMapMin must be finite and within 16 stops.");

    /// <summary>Gets log2 of the maximum content boost.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not finite, is below <see cref="GainMapMin"/> or exceeds <see cref="MaxLog2Boost"/>.</exception>
    public double GainMapMax { get; init; } = double.IsFinite(GainMapMax) && GainMapMax >= GainMapMin && GainMapMax <= MaxLog2Boost
        ? GainMapMax
        : throw new ArgumentOutOfRangeException(nameof(GainMapMax), GainMapMax, "GainMapMax must be finite, at least GainMapMin and at most 16 stops.");

    /// <summary>Gets the map encoding gamma.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive and finite.</exception>
    public double Gamma { get; init; } = Gamma > 0 && double.IsFinite(Gamma)
        ? Gamma
        : throw new ArgumentOutOfRangeException(nameof(Gamma), Gamma, "Gamma must be positive and finite.");

    /// <summary>Gets the SDR offset.</summary>
    public double OffsetSdr { get; init; } = RequireFinite(OffsetSdr, nameof(OffsetSdr));

    /// <summary>Gets the HDR offset.</summary>
    public double OffsetHdr { get; init; } = RequireFinite(OffsetHdr, nameof(OffsetHdr));

    /// <summary>Gets the linear minimum content boost <c>2^GainMapMin</c>.</summary>
    public double MinContentBoost => Math.Pow(2.0, GainMapMin);

    /// <summary>Gets the linear maximum content boost <c>2^GainMapMax</c>.</summary>
    public double MaxContentBoost => Math.Pow(2.0, GainMapMax);

    private static double RequireFinite(double value, string name)
        => double.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(name, value, "The value must be finite.");
}

/// <summary>
/// Gain-map metadata (ISO 21496-1 / Ultra HDR): per-channel parameters plus the display-capacity range over which the map
/// is blended in. <see cref="HdrCapacityMin"/> and <see cref="HdrCapacityMax"/> are <b>log2</b> headrooms (stops above SDR
/// white), as XMP <c>hdrgm:HDRCapacityMin/Max</c> and ISO <c>base/alternate_hdr_headroom</c> store them; the linear values
/// are <see cref="HdrCapacityMinLinear"/> and <see cref="HdrCapacityMaxLinear"/>.
/// </summary>
public sealed record GainMapMetadata
{
    /// <summary>
    /// The largest accepted <see cref="HdrCapacityMax"/> (log2): 16 stops. A malformed file with a larger value is rejected
    /// by the constructor (the parsers then fall back to the SDR base) instead of yielding an infinite peak headroom.
    /// </summary>
    public const double MaxLog2Headroom = 16.0;

    /// <summary>Initializes metadata with separate channel parameters.</summary>
    /// <param name="red">The red channel parameters.</param>
    /// <param name="green">The green channel parameters.</param>
    /// <param name="blue">The blue channel parameters.</param>
    /// <param name="hdrCapacityMin">log2 of the display headroom at which the map starts to apply (≥ 0).</param>
    /// <param name="hdrCapacityMax">log2 of the display headroom at which the map applies fully (≥ <paramref name="hdrCapacityMin"/>).</param>
    /// <param name="baseRenditionIsHdr">Whether the base image is the HDR rendition (the map then tone-maps down to SDR).</param>
    /// <exception cref="ArgumentOutOfRangeException">A capacity is invalid (negative, decreasing, not finite, or above <see cref="MaxLog2Headroom"/>).</exception>
    public GainMapMetadata(GainMapChannel red, GainMapChannel green, GainMapChannel blue, double hdrCapacityMin, double hdrCapacityMax, bool baseRenditionIsHdr = false)
    {
        ArgumentNullException.ThrowIfNull(red);
        ArgumentNullException.ThrowIfNull(green);
        ArgumentNullException.ThrowIfNull(blue);
        if (!double.IsFinite(hdrCapacityMin) || hdrCapacityMin < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(hdrCapacityMin), hdrCapacityMin, "HdrCapacityMin must be finite and non-negative (log2).");
        }

        if (!double.IsFinite(hdrCapacityMax) || hdrCapacityMax < hdrCapacityMin || hdrCapacityMax > MaxLog2Headroom)
        {
            throw new ArgumentOutOfRangeException(nameof(hdrCapacityMax), hdrCapacityMax, "HdrCapacityMax must be finite, at least HdrCapacityMin and at most 16 stops (log2).");
        }

        Red = red;
        Green = green;
        Blue = blue;
        HdrCapacityMin = hdrCapacityMin;
        HdrCapacityMax = hdrCapacityMax;
        BaseRenditionIsHdr = baseRenditionIsHdr;
    }

    /// <summary>Initializes metadata whose three channels share one parameter set (single-channel maps).</summary>
    /// <param name="all">The parameters for every channel.</param>
    /// <param name="hdrCapacityMin">log2 of the display headroom at which the map starts to apply.</param>
    /// <param name="hdrCapacityMax">log2 of the display headroom at which the map applies fully.</param>
    /// <param name="baseRenditionIsHdr">Whether the base image is the HDR rendition.</param>
    public GainMapMetadata(GainMapChannel all, double hdrCapacityMin, double hdrCapacityMax, bool baseRenditionIsHdr = false)
        : this(all, all, all, hdrCapacityMin, hdrCapacityMax, baseRenditionIsHdr)
    {
    }

    /// <summary>Gets the red channel parameters.</summary>
    public GainMapChannel Red { get; }

    /// <summary>Gets the green channel parameters.</summary>
    public GainMapChannel Green { get; }

    /// <summary>Gets the blue channel parameters.</summary>
    public GainMapChannel Blue { get; }

    /// <summary>Gets log2 of the display headroom at which the map starts to apply.</summary>
    public double HdrCapacityMin { get; }

    /// <summary>Gets log2 of the display headroom at which the map applies fully.</summary>
    public double HdrCapacityMax { get; }

    /// <summary>Gets a value indicating whether the base image is the HDR rendition.</summary>
    public bool BaseRenditionIsHdr { get; }

    /// <summary>Gets the linear display headroom at which the map starts to apply (<c>2^HdrCapacityMin</c>).</summary>
    public double HdrCapacityMinLinear => Math.Pow(2.0, HdrCapacityMin);

    /// <summary>Gets the linear display headroom at which the map applies fully (<c>2^HdrCapacityMax</c>).</summary>
    public double HdrCapacityMaxLinear => Math.Pow(2.0, HdrCapacityMax);

    /// <summary>Gets the content peak headroom an SDR-base image reaches with the full map (<c>2^HdrCapacityMax</c>; 1 for an HDR base).</summary>
    public double PeakHeadroom => BaseRenditionIsHdr ? 1.0 : HdrCapacityMaxLinear;

    /// <summary>Gets a value indicating whether all three channels share the same parameters.</summary>
    public bool IsSingleChannel => Red == Green && Green == Blue;

    /// <summary>Returns the parameters of channel 0 (red), 1 (green) or 2 (blue).</summary>
    /// <param name="index">The channel index.</param>
    /// <returns>The channel parameters.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The index is not 0, 1 or 2.</exception>
    public GainMapChannel GetChannel(int index) => index switch
    {
        0 => Red,
        1 => Green,
        2 => Blue,
        _ => throw new ArgumentOutOfRangeException(nameof(index), index, "Channel index must be 0, 1 or 2."),
    };
}
