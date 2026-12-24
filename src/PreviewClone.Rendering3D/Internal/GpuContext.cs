using Vortice.Direct3D12;
using Vortice.Direct3D12.Debug;
using Vortice.Dxc;
using Vortice.DXGI;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>The pipeline states of the 3D renderer.</summary>
internal enum PipelineId
{
    MeshMain,
    MeshBlend,
    MeshId,
    MeshDepth,
    MeshDepthCutout,
    Shadow,
    ShadowCutout,
    Sky,
    Grid,
    Splat,
    SplatId,
    Volume,
    External,
    OutputBlend,
    OutputOpaque,
    Outline,
    Gizmo,
    EnvGenerate,
    EnvDownsample,
    EnvPrefilter,
    EnvSh,
    BrdfLut,
    SplatProject,
    SortLocal,
    SortScatter,
    ScanBlocks,
    ScanAdd,
}

/// <summary>
/// Everything created from one device generation: the shared root signature, lazily created pipeline states, descriptor
/// heaps, the upload ring, the GPU timeline and a command list for immediate work (offline frames, picking, compute).
/// </summary>
internal sealed class GpuContext : IDisposable
{
    public const Format HdrFormat = Format.R16G16B16A16_Float;
    public const Format DepthFormat = Format.D32_Float;
    public const Format IdFormat = Format.R32_UInt;
    public const Format NormalDepthFormat = Format.R32G32B32A32_Float;
    public const int MsaaSamples = 4;

    private readonly Dictionary<(PipelineId, CullMode), ID3D12PipelineState> _pipelines = [];
    private readonly ID3D12CommandAllocator _allocator;
    private readonly ID3D12GraphicsCommandList _list;
    private bool _disposed;

    public GpuContext(ID3D12Device device, ID3D12CommandQueue queue, long generation, bool isWarp)
    {
        Device = device;
        Queue = queue;
        Generation = generation;
        IsWarp = isWarp;
        Timeline = new GpuTimeline(device, queue);
        Uploads = new UploadRing(device, Timeline);
        Srv = new DescriptorHeap(device, DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 65536, true, "PreviewClone 3D SRV heap");
        Rtv = new DescriptorHeap(device, DescriptorHeapType.RenderTargetView, 256, false, "PreviewClone 3D RTV heap");
        Dsv = new DescriptorHeap(device, DescriptorHeapType.DepthStencilView, 64, false, "PreviewClone 3D DSV heap");
        RootSignature = device.CreateRootSignature(ShaderLibrary.Get("Screen.hlsl", "VSFullscreen", DxcShaderStage.Vertex));
        RootSignature.Name = "PreviewClone 3D root signature";
        _allocator = device.CreateCommandAllocator(CommandListType.Direct);
        _list = device.CreateCommandList<ID3D12GraphicsCommandList>(CommandListType.Direct, _allocator, null);
        _list.Name = "PreviewClone 3D immediate list";
        _list.Close();
    }

    public ID3D12Device Device { get; }

    public ID3D12CommandQueue Queue { get; }

    public long Generation { get; }

    public bool IsWarp { get; }

    public GpuTimeline Timeline { get; }

    public UploadRing Uploads { get; }

    public DescriptorHeap Srv { get; }

    public DescriptorHeap Rtv { get; }

    public DescriptorHeap Dsv { get; }

    public ID3D12RootSignature RootSignature { get; }

    /// <summary>Opens the immediate command list (bound to the root signature and SRV heap).</summary>
    public ID3D12GraphicsCommandList BeginImmediate()
    {
        Timeline.BeginImmediate();
        _allocator.Reset();
        _list.Reset(_allocator, null);
        Bind(_list);
        return _list;
    }

    /// <summary>Submits the immediate command list and waits for it.</summary>
    public void ExecuteImmediate()
    {
        _list.Close();
        Queue.ExecuteCommandList(_list);
        Timeline.Wait(Timeline.SignalImmediate());
        Timeline.Collect();
    }

    /// <summary>Copies the first <paramref name="bytes"/> of a buffer in <paramref name="state"/> to the CPU (waits for the GPU).</summary>
    public byte[] ReadBuffer(ID3D12Resource buffer, int bytes, ResourceStates state)
    {
        using var readback = Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer((ulong)Math.Max(bytes, 4)), ResourceStates.CopyDest);
        var list = BeginImmediate();
        list.ResourceBarrierTransition(buffer, state, ResourceStates.CopySource);
        list.CopyBufferRegion(readback, 0, buffer, 0, (ulong)bytes);
        list.ResourceBarrierTransition(buffer, ResourceStates.CopySource, state);
        ExecuteImmediate();
        var result = new byte[bytes];
        unsafe
        {
            var mapped = readback.Map<byte>(0);
            try
            {
                new ReadOnlySpan<byte>(mapped, bytes).CopyTo(result);
            }
            finally
            {
                readback.Unmap(0);
            }
        }

        return result;
    }

    /// <summary>Copies <paramref name="data"/> to the start of a buffer in <paramref name="state"/> (waits for the GPU).</summary>
    public void WriteBuffer<T>(ID3D12Resource buffer, ReadOnlySpan<T> data, ResourceStates state)
        where T : unmanaged
    {
        var list = BeginImmediate();
        var allocation = Uploads.Upload(data, 16);
        list.ResourceBarrierTransition(buffer, state, ResourceStates.CopyDest);
        list.CopyBufferRegion(buffer, 0, allocation.Resource, allocation.Offset, (ulong)System.Runtime.InteropServices.MemoryMarshal.AsBytes(data).Length);
        list.ResourceBarrierTransition(buffer, ResourceStates.CopyDest, state);
        ExecuteImmediate();
    }

    public void Bind(ID3D12GraphicsCommandList list)
    {
        list.SetDescriptorHeaps(Srv.Heap);
        list.SetGraphicsRootSignature(RootSignature);
        list.SetComputeRootSignature(RootSignature);
    }

    /// <summary>Allocates descriptors that are freed once the work recorded so far has completed.</summary>
    public DescriptorBlock Transient(int count)
    {
        var block = Srv.Allocate(count);
        Timeline.Release(block);
        return block;
    }

    public ID3D12PipelineState Pipeline(PipelineId id, CullMode cull = CullMode.Back)
    {
        if (!_pipelines.TryGetValue((id, cull), out var pipeline))
        {
            pipeline = Create(id, cull);
            pipeline.Name = $"PreviewClone 3D {id} ({cull})";
            _pipelines[(id, cull)] = pipeline;
        }

        return pipeline;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Timeline.Dispose();
        Uploads.Dispose();
        foreach (var pipeline in _pipelines.Values)
        {
            pipeline.Dispose();
        }

        _pipelines.Clear();
        _list.Dispose();
        _allocator.Dispose();
        RootSignature.Dispose();
        Srv.Dispose();
        Rtv.Dispose();
        Dsv.Dispose();
    }

    private static readonly InputElementDescription[] s_meshLayout =
    [
        new("POSITION", 0, Format.R32G32B32_Float, 0, 0),
        new("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
        new("TEXCOORD", 0, Format.R32G32_Float, 24, 0),
        new("TANGENT", 0, Format.R32G32B32A32_Float, 32, 0),
        new("COLOR", 0, Format.R32G32B32A32_Float, 48, 0),
    ];

    private static readonly InputElementDescription[] s_gizmoLayout =
    [
        new("POSITION", 0, Format.R32G32B32_Float, 0, 0),
        new("COLOR", 0, Format.R32G32B32A32_Float, 12, 0),
    ];

    private static readonly BlendDescription s_premultiplied = new(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha);

    // Vortice's BlendDescription.Opaque enables blending (One/Zero), which integer targets (the R32_UINT ID buffer) reject.
    private static readonly BlendDescription s_noBlend = CreateNoBlend();

    private static BlendDescription CreateNoBlend()
    {
        var description = BlendDescription.Opaque;
        for (var i = 0; i < 8; i++)
        {
            description.RenderTarget[i] = new RenderTargetBlendDescription(false, false, Blend.One, Blend.Zero, BlendOperation.Add, Blend.One, Blend.Zero, BlendOperation.Add, LogicOp.Noop, ColorWriteEnable.All);
        }

        return description;
    }

    private ID3D12PipelineState Create(PipelineId id, CullMode cull)
    {
        var reverseZ = new DepthStencilDescription(true, DepthWriteMask.All, ComparisonFunction.GreaterEqual);
        var reverseZRead = new DepthStencilDescription(true, DepthWriteMask.Zero, ComparisonFunction.GreaterEqual);
        return id switch
        {
            PipelineId.MeshMain => Graphics("Mesh.hlsl", "VSMain", "PSMain", s_meshLayout, [HdrFormat], DepthFormat, MsaaSamples, s_noBlend, reverseZ, Raster(cull, true)),
            PipelineId.MeshBlend => Graphics("Mesh.hlsl", "VSMain", "PSMain", s_meshLayout, [HdrFormat], DepthFormat, MsaaSamples, s_premultiplied, reverseZRead, Raster(cull, true)),
            PipelineId.MeshId => Graphics("Mesh.hlsl", "VSMain", "PSId", s_meshLayout, [IdFormat, NormalDepthFormat], DepthFormat, 1, s_noBlend, reverseZ, Raster(cull, false)),
            PipelineId.MeshDepth => Graphics("Mesh.hlsl", "VSMain", null, s_meshLayout, [], DepthFormat, MsaaSamples, s_noBlend, reverseZ, Raster(cull, true)),
            PipelineId.MeshDepthCutout => Graphics("Mesh.hlsl", "VSMain", "PSDepthCutout", s_meshLayout, [], DepthFormat, MsaaSamples, s_noBlend, reverseZ, Raster(cull, true)),
            PipelineId.Shadow => Graphics("Mesh.hlsl", "VSShadow", null, s_meshLayout, [], DepthFormat, 1, BlendDescription.Opaque,
                new DepthStencilDescription(true, DepthWriteMask.All, ComparisonFunction.LessEqual), Raster(CullMode.None, false, slopeBias: 2f)),
            PipelineId.ShadowCutout => Graphics("Mesh.hlsl", "VSShadowCutout", "PSShadowCutout", s_meshLayout, [], DepthFormat, 1, BlendDescription.Opaque,
                new DepthStencilDescription(true, DepthWriteMask.All, ComparisonFunction.LessEqual), Raster(CullMode.None, false, slopeBias: 2f)),
            PipelineId.Sky => Graphics("Screen.hlsl", "VSFullscreen", "PSSky", [], [HdrFormat], DepthFormat, MsaaSamples, s_noBlend, DepthStencilDescription.None, Raster(CullMode.None, true)),
            PipelineId.Grid => Graphics("Screen.hlsl", "VSFullscreen", "PSGrid", [], [HdrFormat], DepthFormat, MsaaSamples, s_premultiplied, reverseZRead, Raster(CullMode.None, true)),
            PipelineId.External => Graphics("Screen.hlsl", "VSFullscreen", "PSExternal", [], [HdrFormat], DepthFormat, MsaaSamples, s_premultiplied, DepthStencilDescription.None, Raster(CullMode.None, true)),
            PipelineId.Splat => Graphics("Splat.hlsl", "VSSplat", "PSSplat", [], [HdrFormat], DepthFormat, MsaaSamples, s_premultiplied, reverseZRead, Raster(CullMode.None, true), "SPLAT_DRAW", PrimitiveTopologyType.Triangle),
            PipelineId.SplatId => Graphics("Splat.hlsl", "VSSplat", "PSSplatId", [], [IdFormat, NormalDepthFormat], DepthFormat, 1, s_noBlend, reverseZ, Raster(CullMode.None, false), "SPLAT_DRAW"),
            PipelineId.Volume => Graphics("Screen.hlsl", "VSFullscreen", "PSVolume", [], [HdrFormat], Format.Unknown, 1, s_premultiplied, DepthStencilDescription.None, Raster(CullMode.None, false)),
            PipelineId.OutputBlend => Graphics("Screen.hlsl", "VSFullscreen", "PSOutput", [], [HdrFormat], Format.Unknown, 1, s_premultiplied, DepthStencilDescription.None, Raster(CullMode.None, false)),
            PipelineId.OutputOpaque => Graphics("Screen.hlsl", "VSFullscreen", "PSOutput", [], [HdrFormat], Format.Unknown, 1, s_noBlend, DepthStencilDescription.None, Raster(CullMode.None, false)),
            PipelineId.Outline => Graphics("Screen.hlsl", "VSFullscreen", "PSOutline", [], [HdrFormat], Format.Unknown, 1, s_premultiplied, DepthStencilDescription.None, Raster(CullMode.None, false)),
            PipelineId.Gizmo => Graphics("Screen.hlsl", "VSGizmo", "PSGizmo", s_gizmoLayout, [HdrFormat], Format.Unknown, 1, s_premultiplied, DepthStencilDescription.None, Raster(CullMode.None, false)),
            PipelineId.EnvGenerate => Compute("Environment.hlsl", "CSGenerate"),
            PipelineId.EnvDownsample => Compute("Environment.hlsl", "CSDownsample"),
            PipelineId.EnvPrefilter => Compute("Environment.hlsl", "CSPrefilter"),
            PipelineId.EnvSh => Compute("Environment.hlsl", "CSProjectSh"),
            PipelineId.BrdfLut => Compute("Environment.hlsl", "CSBrdfLut"),
            PipelineId.SplatProject => Compute("Splat.hlsl", "CSProject", "SPLAT_PROJECT"),
            PipelineId.SortLocal => Compute("RadixSort.hlsl", "CSLocalSort"),
            PipelineId.SortScatter => Compute("RadixSort.hlsl", "CSScatter"),
            PipelineId.ScanBlocks => Compute("RadixSort.hlsl", "CSScanBlocks"),
            PipelineId.ScanAdd => Compute("RadixSort.hlsl", "CSScanAdd"),
            _ => throw new ArgumentOutOfRangeException(nameof(id)),
        };
    }

    // USD meshes are right-handed: counter-clockwise triangles (as seen on the render target) are front faces.
    private static RasterizerDescription Raster(CullMode cull, bool multisample, float slopeBias = 0f)
        => new(cull, FillMode.Solid, true, 0, 0f, slopeBias, true, multisample, false, 0, ConservativeRasterizationMode.Off);

    private ID3D12PipelineState Graphics(
        string file,
        string vs,
        string? ps,
        InputElementDescription[] layout,
        Format[] targets,
        Format depth,
        int samples,
        BlendDescription blend,
        DepthStencilDescription depthState,
        RasterizerDescription raster,
        string? define = null,
        PrimitiveTopologyType topology = PrimitiveTopologyType.Triangle)
    {
        var description = new GraphicsPipelineStateDescription
        {
            RootSignature = RootSignature,
            VertexShader = ShaderLibrary.Get(file, vs, DxcShaderStage.Vertex, define),
            PixelShader = ps is null ? ReadOnlyMemory<byte>.Empty : ShaderLibrary.Get(file, ps, DxcShaderStage.Pixel, define),
            InputLayout = new InputLayoutDescription(layout),
            BlendState = blend,
            SampleMask = uint.MaxValue,
            RasterizerState = raster,
            DepthStencilState = depthState,
            PrimitiveTopologyType = topology,
            RenderTargetFormats = targets,
            DepthStencilFormat = depth,
            SampleDescription = new SampleDescription((uint)samples, 0),
        };
        try
        {
            return Device.CreateGraphicsPipelineState(description);
        }
        catch (SharpGen.Runtime.SharpGenException ex)
        {
            throw new InvalidOperationException($"The {file} {vs}/{ps} pipeline state could not be created.{DebugMessages()}", ex);
        }
    }

    private ID3D12PipelineState Compute(string file, string entry, string? define = null)
    {
        try
        {
            return Device.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = RootSignature,
                ComputeShader = ShaderLibrary.Get(file, entry, DxcShaderStage.Compute, define),
            });
        }
        catch (SharpGen.Runtime.SharpGenException ex)
        {
            throw new InvalidOperationException($"The {file} {entry} pipeline state could not be created.{DebugMessages()}", ex);
        }
    }

    /// <summary>Returns the debug layer's recent error messages (empty when the debug layer is not active).</summary>
    private string DebugMessages()
    {
        using var queue = Device.QueryInterfaceOrNull<ID3D12InfoQueue>();
        if (queue is null)
        {
            return string.Empty;
        }

        lock (queue)
        {
            var text = new System.Text.StringBuilder();
            var count = queue.NumStoredMessages;
            for (var i = count > 8 ? count - 8 : 0; i < count; i++)
            {
                var message = queue.GetMessage(i);
                if (message.Severity is MessageSeverity.Error or MessageSeverity.Corruption)
                {
                    text.Append(' ').Append(message.Description);
                }
            }

            return text.ToString();
        }
    }
}

/// <summary>Root parameter indices of the shared root signature (Common.hlsli).</summary>
internal static class Root
{
    public const uint Constants = 0;
    public const uint Frame = 1;
    public const uint Material = 2;
    public const uint FrameTable = 3;
    public const uint MaterialTable = 4;
    public const uint UavTable = 5;
    public const uint Srv0 = 6;
    public const uint Srv1 = 7;
    public const uint Srv2 = 8;
    public const uint Uav0 = 9;
    public const uint Uav1 = 10;
    public const uint Uav2 = 11;
}
