namespace PreviewClone.Imaging.Pixels;

/// <summary>
/// The sRGB transfer function (IEC 61966-2.1) used whenever 8-bit gamma-encoded pixels meet linear floating-point
/// pixels. Both directions are sign-preserving and extend beyond 1.0 so extended-range (scRGB) values survive.
/// </summary>
internal static class ColorTransfer
{
    private const int EncodeLutSize = 65536;

    /// <summary>Linear value of every 8-bit sRGB code.</summary>
    private static readonly float[] DecodeLut8 = BuildDecodeLut();

    /// <summary>8-bit sRGB code of linear values in [0, 1] quantised to 1/65535.</summary>
    private static readonly byte[] EncodeLut8 = BuildEncodeLut();

    /// <summary>Converts an 8-bit sRGB code to linear light.</summary>
    /// <param name="code">The 8-bit code.</param>
    /// <returns>The linear value in [0, 1].</returns>
    public static float SrgbToLinear(byte code) => DecodeLut8[code];

    /// <summary>Converts a normalised sRGB value to linear light (sign-preserving, unbounded).</summary>
    /// <param name="v">The encoded value.</param>
    /// <returns>The linear value.</returns>
    public static float SrgbToLinear(float v)
    {
        var a = MathF.Abs(v);
        var linear = a <= 0.04045f ? a / 12.92f : MathF.Pow((a + 0.055f) / 1.055f, 2.4f);
        return v < 0 ? -linear : linear;
    }

    /// <summary>Converts a linear value to normalised sRGB (sign-preserving, unbounded).</summary>
    /// <param name="v">The linear value.</param>
    /// <returns>The encoded value.</returns>
    public static float LinearToSrgb(float v)
    {
        var a = MathF.Abs(v);
        var encoded = a <= 0.0031308f ? a * 12.92f : (1.055f * MathF.Pow(a, 1f / 2.4f)) - 0.055f;
        return v < 0 ? -encoded : encoded;
    }

    /// <summary>Converts a linear value to an 8-bit sRGB code, clamping to [0, 1] first (8 bits cannot hold HDR).</summary>
    /// <param name="v">The linear value.</param>
    /// <returns>The 8-bit code.</returns>
    public static byte LinearToSrgb8(float v)
    {
        if (!(v > 0f))
        {
            return 0;
        }

        if (v >= 1f)
        {
            return 255;
        }

        return EncodeLut8[(int)((v * (EncodeLutSize - 1)) + 0.5f)];
    }

    /// <summary>Converts a normalised value to an 8-bit code with rounding and clamping.</summary>
    /// <param name="v">The value in [0, 1] (clamped).</param>
    /// <returns>The code.</returns>
    public static byte ToByte(float v)
    {
        if (!(v > 0f))
        {
            return 0;
        }

        return v >= 1f ? (byte)255 : (byte)((v * 255f) + 0.5f);
    }

    private static float[] BuildDecodeLut()
    {
        var lut = new float[256];
        for (var i = 0; i < lut.Length; i++)
        {
            lut[i] = (float)SrgbToLinearExact(i / 255.0);
        }

        return lut;
    }

    private static byte[] BuildEncodeLut()
    {
        var lut = new byte[EncodeLutSize];
        for (var i = 0; i < lut.Length; i++)
        {
            var encoded = LinearToSrgbExact(i / (double)(EncodeLutSize - 1));
            lut[i] = (byte)Math.Clamp((int)Math.Round(encoded * 255.0, MidpointRounding.AwayFromZero), 0, 255);
        }

        return lut;
    }

    private static double SrgbToLinearExact(double v)
        => v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);

    private static double LinearToSrgbExact(double v)
        => v <= 0.0031308 ? v * 12.92 : (1.055 * Math.Pow(v, 1.0 / 2.4)) - 0.055;
}
