using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Scene3D;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>
/// The GPU image-based lighting of one procedural environment preset: a 256² radiance cube with mips, a GGX-prefiltered
/// 128² specular cube (roughness = mip / 5) and nine irradiance SH coefficients.
/// </summary>
internal sealed class EnvironmentMaps : IDisposable
{
    public const int SourceSize = 256;
    public const int SourceMips = 9;
    public const int SpecularSize = 128;
    public const int SpecularMips = 6;
    private const Format CubeFormat = Format.R16G16B16A16_Float;

    private EnvironmentMaps(ID3D12Resource source, ID3D12Resource specular, ID3D12Resource sh)
    {
        Source = source;
        Specular = specular;
        Sh = sh;
    }

    public ID3D12Resource Source { get; }

    public ID3D12Resource Specular { get; }

    public ID3D12Resource Sh { get; }

    /// <summary>Records the generation of a preset plus the scene's textured domes (the resources end in a shader-readable state).</summary>
    public static EnvironmentMaps Create(GpuContext ctx, ID3D12GraphicsCommandList list, EnvironmentPreset preset, DomeEnvironment? domes = null)
    {
        var device = ctx.Device;
        var source = Gpu.CreateTexture2D(device, CubeFormat, SourceSize, SourceSize, 6, SourceMips, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess, $"PreviewClone env {preset} radiance");
        var specular = Gpu.CreateTexture2D(device, CubeFormat, SpecularSize, SpecularSize, 6, SpecularMips, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess, $"PreviewClone env {preset} specular");
        var sh = Gpu.CreateBuffer(device, 9 * 16, ResourceStates.UnorderedAccess, $"PreviewClone env {preset} SH", ResourceFlags.AllowUnorderedAccess);

        // Radiance at mip 0, then 2×2 box mips.
        list.SetPipelineState(ctx.Pipeline(PipelineId.EnvGenerate));
        var uav = ctx.Transient(8);
        device.CreateUnorderedAccessView(source, null, Gpu.Texture2DArrayUav(CubeFormat, 0, 6), uav.Cpu(0));
        list.SetComputeRootDescriptorTable(Root.UavTable, uav.Gpu());
        var domeSrv = ctx.Transient(16);
        Gpu.NullTexture2D(device, domeSrv.Cpu(2));
        if (domes is not null)
        {
            var map = CreateDomeTexture(ctx, list, domes);
            device.CreateShaderResourceView(map, Gpu.Texture2DSrv(CubeFormat), domeSrv.Cpu(2));
            ctx.Timeline.Release(map); // freed when the GPU has built the cube
        }

        list.SetComputeRootDescriptorTable(Root.FrameTable, domeSrv.Gpu());
        list.SetComputeRoot32BitConstants(Root.Constants, new EnvConstantsData { Size = SourceSize, Preset = (uint)preset, HasDome = domes is null ? 0u : 1u }, 0);
        list.Dispatch(SourceSize / 8, SourceSize / 8, 6);
        list.SetPipelineState(ctx.Pipeline(PipelineId.EnvDownsample));
        for (var mip = 1; mip < SourceMips; mip++)
        {
            TransitionMip(list, source, mip - 1, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);
            var srv = ctx.Transient(16);
            var target = ctx.Transient(8);
            device.CreateShaderResourceView(source, Gpu.Texture2DArraySrv(CubeFormat, 6, mip - 1, 1), srv.Cpu(0));
            device.CreateUnorderedAccessView(source, null, Gpu.Texture2DArrayUav(CubeFormat, mip, 6), target.Cpu(0));
            var size = SourceSize >> mip;
            list.SetComputeRootDescriptorTable(Root.FrameTable, srv.Gpu());
            list.SetComputeRootDescriptorTable(Root.UavTable, target.Gpu());
            list.SetComputeRoot32BitConstants(Root.Constants, new EnvConstantsData { Size = (uint)size }, 0);
            list.Dispatch((uint)Math.Max(1, (size + 7) / 8), (uint)Math.Max(1, (size + 7) / 8), 6);
        }

        TransitionMip(list, source, SourceMips - 1, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);

        // GGX prefiltered specular mips.
        list.SetPipelineState(ctx.Pipeline(PipelineId.EnvPrefilter));
        for (var mip = 0; mip < SpecularMips; mip++)
        {
            var srv = ctx.Transient(16);
            var target = ctx.Transient(8);
            device.CreateShaderResourceView(source, Gpu.CubeSrv(CubeFormat), srv.Cpu(1));
            device.CreateUnorderedAccessView(specular, null, Gpu.Texture2DArrayUav(CubeFormat, mip, 6), target.Cpu(0));
            var size = SpecularSize >> mip;
            list.SetComputeRootDescriptorTable(Root.FrameTable, srv.Gpu());
            list.SetComputeRootDescriptorTable(Root.UavTable, target.Gpu());
            list.SetComputeRoot32BitConstants(Root.Constants, new EnvConstantsData
            {
                Size = (uint)size,
                SampleCount = mip == 0 ? 1u : 96u,
                Roughness = mip / (float)(SpecularMips - 1),
                SourceSize = SourceSize,
                SourceMips = SourceMips,
            }, 0);
            list.Dispatch((uint)((size + 7) / 8), (uint)((size + 7) / 8), 6);
        }

        // Irradiance SH from the 32² mip.
        list.SetPipelineState(ctx.Pipeline(PipelineId.EnvSh));
        var shSrv = ctx.Transient(16);
        device.CreateShaderResourceView(source, Gpu.Texture2DArraySrv(CubeFormat, 6, 3, 1), shSrv.Cpu(0));
        list.SetComputeRootDescriptorTable(Root.FrameTable, shSrv.Gpu());
        list.SetComputeRootUnorderedAccessView(Root.Uav0, sh.GPUVirtualAddress);
        list.SetComputeRoot32BitConstants(Root.Constants, new EnvConstantsData { Size = SourceSize >> 3 }, 0);
        list.Dispatch(1, 1, 1);

        list.ResourceBarrierTransition(source, ResourceStates.NonPixelShaderResource, ResourceStates.AllShaderResource);
        list.ResourceBarrierTransition(specular, ResourceStates.UnorderedAccess, ResourceStates.AllShaderResource);
        list.ResourceBarrierTransition(sh, ResourceStates.UnorderedAccess, ResourceStates.AllShaderResource);
        return new EnvironmentMaps(source, specular, sh);
    }

    /// <summary>Records the GPU generation of the split-sum BRDF LUT (64², R16G16F).</summary>
    public static ID3D12Resource CreateBrdfLut(GpuContext ctx, ID3D12GraphicsCommandList list)
    {
        const int size = 64;
        var lut = Gpu.CreateTexture2D(ctx.Device, Format.R16G16_Float, size, size, 1, 1, ResourceFlags.AllowUnorderedAccess, ResourceStates.UnorderedAccess, "PreviewClone BRDF LUT");
        var uav = ctx.Transient(8);
        ctx.Device.CreateUnorderedAccessView(lut, null, Gpu.Texture2DUav(Format.R16G16_Float), uav.Cpu(1));
        list.SetPipelineState(ctx.Pipeline(PipelineId.BrdfLut));
        list.SetComputeRootDescriptorTable(Root.UavTable, uav.Gpu());
        list.SetComputeRoot32BitConstants(Root.Constants, new EnvConstantsData { Size = size, SampleCount = 256 }, 0);
        list.Dispatch(size / 8, size / 8, 1);
        list.ResourceBarrierTransition(lut, ResourceStates.UnorderedAccess, ResourceStates.AllShaderResource);
        return lut;
    }

    public void WriteSpecularSrv(ID3D12Device device, CpuDescriptorHandle handle)
        => device.CreateShaderResourceView(Specular, Gpu.CubeSrv(CubeFormat), handle);

    public void Dispose()
    {
        Source.Dispose();
        Specular.Dispose();
        Sh.Dispose();
    }

    private static ID3D12Resource CreateDomeTexture(GpuContext ctx, ID3D12GraphicsCommandList list, DomeEnvironment domes)
    {
        var half = new Half[domes.Radiance.Length * 4];
        for (var i = 0; i < domes.Radiance.Length; i++)
        {
            var r = domes.Radiance[i];
            (half[i * 4], half[(i * 4) + 1], half[(i * 4) + 2]) = ((Half)r.X, (Half)r.Y, (Half)r.Z);
        }

        var texture = Gpu.CreateTexture2D(ctx.Device, CubeFormat, DomeEnvironment.Width, DomeEnvironment.Height, 1, 1, ResourceFlags.None, ResourceStates.CopyDest, "PreviewClone dome lights");
        Gpu.UploadSubresources(ctx.Device, list, ctx.Uploads, texture, [MemoryMarshal.AsBytes(half.AsSpan()).ToArray()]);
        list.ResourceBarrierTransition(texture, ResourceStates.CopyDest, ResourceStates.AllShaderResource);
        return texture;
    }

    private static void TransitionMip(ID3D12GraphicsCommandList list, ID3D12Resource resource, int mip, ResourceStates before, ResourceStates after)
    {
        for (var slice = 0; slice < 6; slice++)
        {
            list.ResourceBarrierTransition(resource, before, after, (uint)(mip + (slice * SourceMips)), ResourceBarrierFlags.None);
        }
    }
}
