using System.Numerics;
using Vortice.Direct3D;
using Vortice.Direct3D12;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>The GPU data of one splat cloud.</summary>
internal sealed class SplatCloudGpu(ID3D12Resource records, ID3D12Resource sh, int count, int degree, int stride) : IDisposable
{
    public ID3D12Resource Records { get; } = records;

    public ID3D12Resource Sh { get; } = sh;

    public int Count { get; } = count;

    public int Degree { get; } = degree;

    public int Stride { get; } = stride;

    public void Dispose()
    {
        Records.Dispose();
        Sh.Dispose();
    }
}

/// <summary>One splat cloud to draw this frame.</summary>
/// <param name="Gpu">The uploaded cloud.</param>
/// <param name="World">The prim world transform.</param>
/// <param name="PrimId">The ID-buffer value of the cloud.</param>
internal readonly record struct SplatDraw(SplatCloudGpu Gpu, Matrix4x4 World, uint PrimId);

/// <summary>
/// Gaussian-splat rasteriser (M4-DESIGN §5): a compute pass projects every splat (covariance, conic, radius, SH colour,
/// culling, depth key), <see cref="GpuRadixSort"/> orders them back to front, and instanced quads are alpha-blended with the
/// elliptical Gaussian falloff, depth-tested against the opaque scene.
/// </summary>
internal sealed class SplatRenderer : IDisposable
{
    public const int ProjectedStride = 48;
    private readonly GpuContext _ctx;
    private GpuRadixSort? _sort;
    private ID3D12Resource? _projected;

    public SplatRenderer(GpuContext ctx)
    {
        _ctx = ctx;
    }

    /// <summary>Gets the number of splats prepared for this frame.</summary>
    public int Total { get; private set; }

    public GpuRadixSort? Sort => _sort;

    public ID3D12Resource? Projected => _projected;

    /// <summary>Records projection and sorting of the clouds for the frame constants at <paramref name="frameConstants"/>.</summary>
    public void Prepare(ID3D12GraphicsCommandList list, IReadOnlyList<SplatDraw> clouds, ulong frameConstants)
    {
        Total = clouds.Sum(static c => c.Gpu.Count);
        if (Total == 0)
        {
            return;
        }

        EnsureCapacity(Total);
        list.SetPipelineState(_ctx.Pipeline(PipelineId.SplatProject));
        list.SetComputeRootConstantBufferView(Root.Frame, frameConstants);
        list.SetComputeRootUnorderedAccessView(Root.Uav0, _sort!.Keys.GPUVirtualAddress);
        list.SetComputeRootUnorderedAccessView(Root.Uav1, _sort.Values.GPUVirtualAddress);
        list.SetComputeRootUnorderedAccessView(Root.Uav2, _projected!.GPUVirtualAddress);
        var offset = 0;
        foreach (var cloud in clouds)
        {
            Matrix4x4.Invert(cloud.World, out var inverse);
            list.SetComputeRootShaderResourceView(Root.Srv0, cloud.Gpu.Records.GPUVirtualAddress);
            list.SetComputeRootShaderResourceView(Root.Srv1, cloud.Gpu.Sh.GPUVirtualAddress);
            list.SetComputeRoot32BitConstants(Root.Constants, new SplatProjectConstants
            {
                World = cloud.World,
                LocalFromWorld0 = new Vector4(inverse.M11, inverse.M12, inverse.M13, BitConverter.UInt32BitsToSingle(cloud.PrimId)),
                LocalFromWorld1 = new Vector4(inverse.M21, inverse.M22, inverse.M23, 0),
                LocalFromWorld2 = new Vector4(inverse.M31, inverse.M32, inverse.M33, 0),
                Count = (uint)cloud.Gpu.Count,
                Offset = (uint)offset,
                ShDegree = (uint)cloud.Gpu.Degree,
                ShStride = (uint)cloud.Gpu.Stride,
            }, 0);
            list.Dispatch((uint)((cloud.Gpu.Count + 255) / 256), 1, 1);
            offset += cloud.Gpu.Count;
        }

        list.ResourceBarrierUnorderedAccessView(_sort.Keys);
        list.ResourceBarrierUnorderedAccessView(_sort.Values);
        list.ResourceBarrierUnorderedAccessView(_projected);
        _sort.Sort(list, Total);
    }

    /// <summary>Records the instanced splat draw with <paramref name="pipeline"/> (colour or ID pass).</summary>
    public void Draw(ID3D12GraphicsCommandList list, PipelineId pipeline)
    {
        if (Total == 0)
        {
            return;
        }

        list.ResourceBarrierTransition(_sort!.Values, ResourceStates.UnorderedAccess, ResourceStates.AllShaderResource);
        list.ResourceBarrierTransition(_projected!, ResourceStates.UnorderedAccess, ResourceStates.AllShaderResource);
        list.SetPipelineState(_ctx.Pipeline(pipeline));
        list.SetGraphicsRootShaderResourceView(Root.Srv0, _sort.Values.GPUVirtualAddress);
        list.SetGraphicsRootShaderResourceView(Root.Srv1, _projected!.GPUVirtualAddress);
        list.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        list.DrawInstanced(4, (uint)Total, 0, 0);
        list.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        list.ResourceBarrierTransition(_sort.Values, ResourceStates.AllShaderResource, ResourceStates.UnorderedAccess);
        list.ResourceBarrierTransition(_projected!, ResourceStates.AllShaderResource, ResourceStates.UnorderedAccess);
    }

    public void Dispose()
    {
        _sort?.Dispose();
        _projected?.Dispose();
    }

    private void EnsureCapacity(int count)
    {
        if (_sort is not null && _sort.Capacity >= count)
        {
            return;
        }

        _ctx.Timeline.Release(_sort);
        _ctx.Timeline.Release(_projected);
        var capacity = Math.Max(count, 4096);
        _sort = new GpuRadixSort(_ctx, capacity);
        _projected = Gpu.CreateBuffer(_ctx.Device, (ulong)_sort.Capacity * ProjectedStride, ResourceStates.UnorderedAccess, "PreviewClone splat projections", ResourceFlags.AllowUnorderedAccess);
    }
}
