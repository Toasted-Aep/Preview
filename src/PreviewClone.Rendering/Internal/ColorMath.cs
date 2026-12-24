using System.Numerics;
using PreviewClone.Core.Abstractions.Annotations;

namespace PreviewClone.Rendering.Internal;

/// <summary>sRGB transfer functions (IEC 61966-2-1) matching the canvas shaders.</summary>
internal static class ColorMath
{
    /// <summary>Decodes one sRGB-encoded channel in [0, 1] to linear light.</summary>
    /// <param name="encoded">The encoded value.</param>
    /// <returns>The linear value.</returns>
    public static double SrgbToLinear(double encoded)
        => encoded <= 0.04045 ? encoded / 12.92 : Math.Pow((encoded + 0.055) / 1.055, 2.4);

    /// <summary>Encodes one linear channel to sRGB (input clamped to [0, 1]).</summary>
    /// <param name="linear">The linear value.</param>
    /// <returns>The encoded value in [0, 1].</returns>
    public static double LinearToSrgb(double linear)
    {
        var c = Math.Clamp(linear, 0.0, 1.0);
        return c <= 0.0031308 ? c * 12.92 : (1.055 * Math.Pow(c, 1.0 / 2.4)) - 0.055;
    }

    /// <summary>Converts a straight-alpha 8-bit sRGB colour to linear scRGB with premultiplied alpha.</summary>
    /// <param name="color">The colour.</param>
    /// <returns>The linear premultiplied colour (R, G, B, A).</returns>
    public static Vector4 ToLinearPremultiplied(ColorRgba color)
    {
        var a = color.A / 255.0;
        return new Vector4(
            (float)(SrgbToLinear(color.R / 255.0) * a),
            (float)(SrgbToLinear(color.G / 255.0) * a),
            (float)(SrgbToLinear(color.B / 255.0) * a),
            (float)a);
    }
}
