using System.Numerics;
using System.Text;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Rendering3D.Raytracing;

namespace PreviewClone.Rendering3D.Tests;

/// <summary>The lighting presets as Radiance pictures for external renderers.</summary>
public sealed class EnvironmentMapTests
{
    [Theory]
    [InlineData(EnvironmentPreset.Studio)]
    [InlineData(EnvironmentPreset.Neutral)]
    [InlineData(EnvironmentPreset.Outdoor)]
    [InlineData(EnvironmentPreset.StageLights)]
    public void ToRadianceHdr_HoldsThePresetInTheUsdLuxOrientation(EnvironmentPreset preset)
    {
        var file = EnvironmentMap.ToRadianceHdr(preset);

        var header = Encoding.ASCII.GetString(file, 0, 64);
        Assert.StartsWith("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 256 +X 512\n", header, StringComparison.Ordinal);
        var texels = header.IndexOf("+X 512\n", StringComparison.Ordinal) + 7;
        Assert.Equal(texels + (512 * 256 * 4), file.Length);

        // Centre = +Z, a quarter to the left = +X, a quarter to the right = -X, first row = +Y.
        Check(256, 128, Vector3.UnitZ);
        Check(128, 128, Vector3.UnitX);
        Check(384, 128, -Vector3.UnitX);
        Check(0, 128, -Vector3.UnitZ);
        Check(100, 0, Vector3.UnitY);
        Check(100, 255, -Vector3.UnitY);

        void Check(int x, int y, Vector3 direction)
        {
            var t = file.AsSpan(texels + (((y * 512) + x) * 4), 4);
            var scale = MathF.ScaleB(1f, t[3] - 136);
            var actual = new Vector3(t[0] + 0.5f, t[1] + 0.5f, t[2] + 0.5f) * scale;
            var expected = EnvironmentDistribution.PresetRadiance(direction, preset);
            Assert.True(Vector3.Distance(actual, expected) < 0.03f + (0.03f * expected.Length()), $"{preset} {direction}: {actual} instead of {expected}");
        }
    }
}
