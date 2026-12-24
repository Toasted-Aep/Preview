using System.Text.RegularExpressions;
using PreviewClone.Rendering.Internal;

namespace PreviewClone.Rendering.Tests;

[Collection(GpuCollection.Name)]
public sealed class D3D12DeviceProviderTests(WarpDeviceFixture fixture)
{
    [Fact]
    public void ForcedWarp_CreatesDeviceAndReportsAdapterInfo()
    {
        var provider = fixture.RequireProvider();

        Assert.True(provider.IsWarp);
        Assert.True(provider.Adapter.IsSoftware);
        Assert.False(string.IsNullOrWhiteSpace(provider.Adapter.Description));
        Assert.Matches(new Regex(@"^\d+_\d+$"), provider.Adapter.FeatureLevel);
        Assert.True(string.CompareOrdinal(provider.Adapter.FeatureLevel, "11_0") >= 0 || provider.Adapter.FeatureLevel.StartsWith("12", StringComparison.Ordinal));
        Assert.True(provider.Generation >= 1);
        Assert.True(provider.CheckDeviceStatus());
        Assert.Null(provider.LastDeviceRemovedReason);
    }

    [Fact]
    public void EmbeddedShaders_CompileToSignedSm60Dxil()
    {
        // Proves Vortice.Dxc.Native's dxcompiler.dll and dxil.dll load from the output folder.
        var shaders = ShaderCompiler.GetCanvasShaders();

        Assert.All(
            new[] { shaders.CompositeVertexShader, shaders.CompositePixelShader, shaders.PresentVertexShader, shaders.PresentPixelShader },
            static bytecode => Assert.True(ShaderCompiler.IsSignedDxilContainer(bytecode)));
    }
}
