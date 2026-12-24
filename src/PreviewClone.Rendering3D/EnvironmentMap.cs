using System.Globalization;
using System.Numerics;
using System.Text;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Rendering3D.Internal;
using PreviewClone.Rendering3D.Raytracing;

namespace PreviewClone.Rendering3D;

/// <summary>
/// Writes a lighting preset as a latitude-longitude Radiance (.hdr) picture, so that an external renderer (OpenUSD Storm)
/// can light a scene with the same environment as the built-in renderers.
/// </summary>
public static class EnvironmentMap
{
    /// <summary>The picture's width; its height is half of it.</summary>
    public const int Width = 512;

    /// <summary>
    /// Encodes a preset. The picture follows the convention of UsdLux dome lights: row 0 is the pole (+Y) and the centre
    /// looks along +Z.
    /// </summary>
    /// <param name="preset">The preset.</param>
    /// <returns>The bytes of a Radiance file.</returns>
    public static byte[] ToRadianceHdr(EnvironmentPreset preset)
    {
        const int height = Width / 2;
        var header = Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y {height} +X {Width}\n"));
        var file = new byte[header.Length + (Width * height * 4)];
        header.CopyTo(file, 0);
        for (var y = 0; y < height; y++)
        {
            var (sinTheta, cosTheta) = MathF.SinCos((y + 0.5f) / height * MathF.PI);
            for (var x = 0; x < Width; x++)
            {
                var (sinPhi, cosPhi) = MathF.SinCos((0.5f - ((x + 0.5f) / Width)) * 2f * MathF.PI);
                var radiance = EnvironmentDistribution.PresetRadiance(new Vector3(sinTheta * sinPhi, cosTheta, sinTheta * cosPhi), preset);
                WriteRgbe(file.AsSpan(header.Length + (((y * Width) + x) * 4), 4), radiance);
            }
        }

        return file;
    }

    /// <summary>Gets the key light that a preset has besides its picture.</summary>
    /// <param name="preset">The preset.</param>
    /// <returns>The direction towards the light (Y up) and its irradiance, or <see langword="null"/>.</returns>
    public static (Vector3 Direction, Vector3 Irradiance)? KeyLight(EnvironmentPreset preset) => Lighting.KeyLight(preset);

    private static void WriteRgbe(Span<byte> texel, Vector3 color)
    {
        var largest = MathF.Max(color.X, MathF.Max(color.Y, color.Z));
        if (largest < 1e-32f)
        {
            texel.Clear();
            return;
        }

        var exponent = MathF.ILogB(largest) + 1; // largest = m · 2^exponent with m in [0.5, 1)
        var scale = MathF.ScaleB(256f, -exponent);
        texel[0] = (byte)Math.Clamp(color.X * scale, 0f, 255f);
        texel[1] = (byte)Math.Clamp(color.Y * scale, 0f, 255f);
        texel[2] = (byte)Math.Clamp(color.Z * scale, 0f, 255f);
        texel[3] = (byte)(exponent + 128);
    }
}
