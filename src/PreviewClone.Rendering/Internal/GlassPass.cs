using System.Numerics;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Abstractions.Annotations;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace PreviewClone.Rendering.Internal;

/// <summary>
/// The Liquid Glass refraction pass (M2-DESIGN §2), recorded by <see cref="D3D12CanvasRenderer"/> between the canvas composite
/// and the present pass of every frame, so glass and content can never be out of sync and the present pass tone-maps both
/// (FP16 scRGB and BGRA8 outputs alike).
/// </summary>
/// <remarks>
/// <para>Per frame: copy the canvas region under the toolbar band and around the capsules to level 0; build a dual-Kawase
/// downsample/upsample pyramid of it (the blur depth follows <see cref="GlassScene.Intensity"/> continuously); compute each
/// capsule's average luminance from a low level into a 64 × 1 texture; draw the scroll-edge band; draw every capsule
/// (rounded-box SDF, SDF-gradient rim normal, Snell refraction across the bevel with per-channel dispersion, blur/tint mix,
/// adaptive tint, Fresnel rim and inner highlight, accent fills) back into the canvas; copy the luminance texture into a
/// readback ring that is harvested once the GPU passed that frame (never waiting), raising
/// <see cref="ICanvasRenderer.GlassLuminanceSampled"/> through the delivery callback.</para>
/// <para>A disabled scene (or one with nothing to draw) returns before touching the device: no shader compilation, no
/// resources, no commands. Not thread-safe: the renderer calls it under its lock.</para>
/// </remarks>
internal sealed unsafe class GlassPass : ICanvasPostCompositePass
{
    /// <summary>The number of shader-visible descriptors the pass needs in the renderer's reserved block.</summary>
    public const int DescriptorCount = 12;

    /// <summary>The number of readback slots (more than the frames that can be in flight).</summary>
    public const int ReadbackRingSize = 4;

    /// <summary>Luminance changes at or below this are not re-raised.</summary>
    public const double LuminanceChangeThreshold = 0.002;

    private const int NullSrvSlot = 0;
    private const int DownSrvSlot = 1;      // D0..D5 -> 1..6
    private const int UpSrvSlot = 7;        // U1..U4 -> 7..10
    private const int LuminanceSrvSlot = 11;
    private const int DownRtvSlot = 0;      // D1..D5 -> 0..4 (index - 1)
    private const int UpRtvSlot = 5;        // U1..U4 -> 5..8 (index - 1)
    private const int LuminanceRtvSlot = 9;
    private const int RtvCount = 10;
    private const int CapacityGranularity = 64;
    private const ulong ReadbackSlotStride = UploadArena.PlacementAlignment;
    private const uint LuminanceRowPitch = 256;   // 64 x R32 = one D3D12_TEXTURE_DATA_PITCH_ALIGNMENT row
    private const int FrameConstantVectors = 6 + (GlassLayout.MaxLevel + 1) + (2 * GlassLayout.MaxCapsules);
    private const ulong FrameConstantBytes = ((FrameConstantVectors * 16) + 255) & ~255UL;

    private const ResourceStates LuminanceResting = ResourceStates.PixelShaderResource | ResourceStates.CopySource;

    private readonly Action<IReadOnlyList<GlassLuminanceSample>> _deliver;
    private readonly GlassFramePlan _plan = new();
    private readonly ID3D12Resource?[] _down = new ID3D12Resource?[GlassLayout.MaxLevel + 1];
    private readonly ID3D12Resource?[] _up = new ID3D12Resource?[GlassLayout.MaxLevel];
    private readonly ReadbackSlot[] _slots = new ReadbackSlot[ReadbackRingSize];
    private readonly List<ResourceBarrier> _barriers = new(8);
    private GlassLuminanceSample[] _lastDelivered = [];

    // Device-generation resources.
    private long _generation = -1;
    private ID3D12Device? _device;
    private GlassPipeline? _pipeline;
    private DescriptorAllocator? _rtvHeap;
    private DescriptorAllocator? _srvHeap;
    private int _srvBase;
    private ID3D12Resource? _luminance;
    private ID3D12Resource? _readback;

    // Size-dependent resources (grow-only capacity, recreated when the canvas shrinks below it).
    private int _capacityWidth;
    private int _capacityHeight;
    private bool _disposed;

    /// <summary>Creates the pass.</summary>
    /// <param name="deliver">Receives each new set of per-capsule luminance samples (on the render thread).</param>
    public GlassPass(Action<IReadOnlyList<GlassLuminanceSample>> deliver)
    {
        ArgumentNullException.ThrowIfNull(deliver);
        _deliver = deliver;
        for (var i = 0; i < _slots.Length; i++)
        {
            _slots[i] = new ReadbackSlot();
        }
    }

    /// <summary>Gets the number of frames in which the pass recorded GPU work.</summary>
    public long RecordedFrames { get; private set; }

    /// <summary>Gets the number of frames skipped at zero cost (disabled scene or nothing to draw).</summary>
    public long SkippedFrames { get; private set; }

    /// <summary>Gets whether device resources currently exist (false until the first frame with glass to draw).</summary>
    public bool HasDeviceResources => _pipeline is not null;

    /// <summary>Gets the plan of the last recorded frame (tests and diagnostics).</summary>
    internal GlassFramePlan LastPlan => _plan;

    /// <summary>Gets whether luminance readbacks are waiting for the GPU.</summary>
    public bool HasPendingReadbacks
    {
        get
        {
            foreach (var slot in _slots)
            {
                if (slot.Pending)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <inheritdoc />
    public void Record(in CanvasPassContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pipeline is not null && _generation != context.DeviceGeneration)
        {
            ReleaseDeviceResources();
        }

        DeliverCompletedReadbacks(context.CompletedFrameSerial);
        if (!GlassLayout.TryPlan(
                context.Scene,
                context.Width,
                context.Height,
                context.CompositionScaleX,
                context.CompositionScaleY,
                context.ToolbarBandPixels.Height,
                _plan))
        {
            SkippedFrames++;
            return;
        }

        EnsureDeviceResources(context);
        EnsureTextures(context);
        var frameConstants = WriteFrameConstants(context);
        RecordCommands(context, frameConstants);
        RecordedFrames++;
    }

    /// <inheritdoc />
    public bool DeliverCompletedReadbacks(long completedFrameSerial)
    {
        if (_readback is null)
        {
            return false;
        }

        ReadbackSlot? newest = null;
        var newestIndex = -1;
        for (var i = 0; i < _slots.Length; i++)
        {
            var slot = _slots[i];
            if (slot.Pending && slot.Serial <= completedFrameSerial && (newest is null || slot.Serial > newest.Serial))
            {
                newest = slot;
                newestIndex = i;
            }
        }

        if (newest is not null)
        {
            var samples = new GlassLuminanceSample[newest.Count];
            var offset = (ulong)newestIndex * ReadbackSlotStride;
            var mapped = _readback.Map<byte>(0);
            try
            {
                var values = (float*)(mapped + offset);
                for (var i = 0; i < newest.Count; i++)
                {
                    var value = values[i];
                    samples[i] = new GlassLuminanceSample(newest.Ids[i], float.IsFinite(value) ? Math.Max(0.0, value) : 0.0);
                }
            }
            finally
            {
                _readback.Unmap(0, new Vortice.Direct3D12.Range(0, 0));
            }

            // Older completed slots are superseded by the newest one.
            foreach (var slot in _slots)
            {
                if (slot.Pending && slot.Serial <= newest.Serial)
                {
                    slot.Pending = false;
                }
            }

            if (HasChanged(samples))
            {
                _lastDelivered = samples;
                _deliver(samples);
            }
        }

        return HasPendingReadbacks;
    }

    /// <inheritdoc />
    public void ReleaseDeviceResources()
    {
        ReleaseTextures();
        _luminance?.Dispose();
        _luminance = null;
        _readback?.Dispose();
        _readback = null;
        _rtvHeap?.Dispose();
        _rtvHeap = null;
        _pipeline?.Dispose();
        _pipeline = null;
        _srvHeap = null;
        _device = null;
        _generation = -1;
        foreach (var slot in _slots)
        {
            slot.Pending = false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseDeviceResources();
    }

    // ---------------------------------------------------------------- resources

    private void EnsureDeviceResources(in CanvasPassContext context)
    {
        if (context.ReservedDescriptorCount < DescriptorCount)
        {
            throw new InvalidOperationException(
                $"The glass pass needs {DescriptorCount} reserved shader-visible descriptors; the renderer reserved {context.ReservedDescriptorCount}.");
        }

        if (_pipeline is not null && ReferenceEquals(_srvHeap, context.ShaderResourceHeap) && _srvBase == context.ReservedDescriptorBase)
        {
            return;
        }

        ReleaseDeviceResources();
        var device = context.Device;
        try
        {
            _device = device;
            _srvHeap = context.ShaderResourceHeap;
            _srvBase = context.ReservedDescriptorBase;
            _pipeline = new GlassPipeline(device, ShaderCompiler.GetGlassShaders());
            _rtvHeap = new DescriptorAllocator(device, DescriptorHeapType.RenderTargetView, RtvCount, shaderVisible: false, RtvCount, "PreviewClone glass RTV heap");
            device.CreateShaderResourceView(null, SrvDescription(GlassPipeline.PyramidFormat), SrvCpu(NullSrvSlot));

            _luminance = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(GlassPipeline.LuminanceFormat, GlassLayout.MaxCapsules, 1, arraySize: 1, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
                LuminanceResting);
            _luminance.Name = "PreviewClone glass capsule luminance";
            device.CreateShaderResourceView(_luminance, SrvDescription(GlassPipeline.LuminanceFormat), SrvCpu(LuminanceSrvSlot));
            device.CreateRenderTargetView(_luminance, null, _rtvHeap.GetCpuHandle(LuminanceRtvSlot));

            _readback = device.CreateCommittedResource(
                HeapType.Readback,
                ResourceDescription.Buffer(ReadbackRingSize * ReadbackSlotStride),
                ResourceStates.CopyDest);
            _readback.Name = "PreviewClone glass luminance readback ring";
            _generation = context.DeviceGeneration;
        }
        catch
        {
            ReleaseDeviceResources();
            throw;
        }
    }

    private void EnsureTextures(in CanvasPassContext context)
    {
        var region = _plan.Region;
        var maxWidth = AlignUp(context.Width, CapacityGranularity);
        var maxHeight = AlignUp(context.Height, CapacityGranularity);
        var fits = _down[0] is not null && region.Width <= _capacityWidth && region.Height <= _capacityHeight;
        var oversized = _capacityWidth > maxWidth || _capacityHeight > maxHeight;
        if (fits && !oversized)
        {
            return;
        }

        // Rare (grow-only, or the canvas shrank): let in-flight frames finish before the descriptors are rewritten.
        if (_down[0] is not null)
        {
            context.WaitForGpuIdle();
        }

        var width = Math.Min(maxWidth, Math.Max(AlignUp(region.Width, CapacityGranularity), oversized ? 0 : _capacityWidth));
        var height = Math.Min(maxHeight, Math.Max(AlignUp(region.Height, CapacityGranularity), oversized ? 0 : _capacityHeight));
        ReleaseTextures();
        var device = _device!;
        for (var level = 0; level <= GlassLayout.MaxLevel; level++)
        {
            var w = (uint)GlassLayout.LevelExtent(width, level);
            var h = (uint)GlassLayout.LevelExtent(height, level);
            var flags = level == 0 ? ResourceFlags.None : ResourceFlags.AllowRenderTarget;
            var down = device.CreateCommittedResource(
                HeapType.Default,
                ResourceDescription.Texture2D(GlassPipeline.PyramidFormat, w, h, arraySize: 1, mipLevels: 1, flags: flags),
                ResourceStates.PixelShaderResource);
            down.Name = $"PreviewClone glass pyramid D{level} {w}x{h}";
            _down[level] = down;
            device.CreateShaderResourceView(down, SrvDescription(GlassPipeline.PyramidFormat), SrvCpu(DownSrvSlot + level));
            if (level > 0)
            {
                device.CreateRenderTargetView(down, null, _rtvHeap!.GetCpuHandle(DownRtvSlot + level - 1));
            }

            if (level is > 0 and < GlassLayout.MaxLevel)
            {
                var up = device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Texture2D(GlassPipeline.PyramidFormat, w, h, arraySize: 1, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
                    ResourceStates.PixelShaderResource);
                up.Name = $"PreviewClone glass pyramid U{level} {w}x{h}";
                _up[level] = up;
                device.CreateShaderResourceView(up, SrvDescription(GlassPipeline.PyramidFormat), SrvCpu(UpSrvSlot + level - 1));
                device.CreateRenderTargetView(up, null, _rtvHeap!.GetCpuHandle(UpRtvSlot + level - 1));
            }
        }

        _capacityWidth = width;
        _capacityHeight = height;
    }

    private void ReleaseTextures()
    {
        for (var i = 0; i < _down.Length; i++)
        {
            _down[i]?.Dispose();
            _down[i] = null;
        }

        for (var i = 0; i < _up.Length; i++)
        {
            _up[i]?.Dispose();
            _up[i] = null;
        }

        _capacityWidth = 0;
        _capacityHeight = 0;
    }

    // ---------------------------------------------------------------- frame constants

    private ulong WriteFrameConstants(in CanvasPassContext context)
    {
        var plan = _plan;
        var scene = context.Scene;
        var intensity = scene.Intensity;
        var allocation = context.Uploads.Allocate(FrameConstantBytes, 256);
        var cb = (Vector4*)allocation.CpuAddress;
        new Span<byte>(allocation.CpuAddress, (int)FrameConstantBytes).Clear();
        var region = plan.Region;
        var accent = ColorSpaces.ToLinear(context.AccentColor);
        cb[0] = new Vector4(region.X0, region.Y0, region.Width, region.Height);
        cb[1] = new Vector4(context.Width, context.Height, 1f / context.Width, 1f / context.Height);
        cb[2] = new Vector4(intensity, GlassLayout.Clarity(intensity), GlassLayout.TintAmount(intensity), GlassLayout.RefractionDepth(intensity));
        cb[3] = new Vector4(plan.PixelsPerDip, scene.DarkTheme ? 1f : 0f, plan.ScrollFactor, plan.BandHeightPixels);
        cb[4] = new Vector4(plan.BandFadePixels, GlassLayout.Dispersion(intensity), plan.LuminanceLevel, 0f);
        cb[5] = new Vector4((float)accent.R, (float)accent.G, (float)accent.B, scene.DarkTheme ? GlassLayout.DarkShadowOpacity : GlassLayout.LightShadowOpacity);
        for (var level = 0; level <= GlassLayout.MaxLevel; level++)
        {
            cb[6 + level] = new Vector4(
                GlassLayout.LevelExtent(region.Width, level),
                GlassLayout.LevelExtent(region.Height, level),
                1f / GlassLayout.LevelExtent(_capacityWidth, level),
                1f / GlassLayout.LevelExtent(_capacityHeight, level));
        }

        var rects = cb + 6 + GlassLayout.MaxLevel + 1;
        var shapes = rects + GlassLayout.MaxCapsules;
        for (var i = 0; i < plan.Capsules.Count; i++)
        {
            var c = plan.Capsules[i];
            rects[i] = new Vector4(c.X0, c.Y0, c.X1, c.Y1);
            shapes[i] = new Vector4(c.Radius, c.IsAccentFilled ? 1f : 0f, c.Bevel, c.RefractionScale);
        }

        return allocation.Resource.GPUVirtualAddress + allocation.Offset;
    }

    // ---------------------------------------------------------------- commands

    private void RecordCommands(in CanvasPassContext context, ulong frameConstants)
    {
        var plan = _plan;
        var list = context.CommandList;
        var pipeline = _pipeline!;
        var region = plan.Region;
        var capsules = plan.Capsules.Count;

        // 1. Copy the region of the canvas to level 0; the canvas then becomes the render target of the band and capsules.
        Transition(context.Canvas, ResourceStates.PixelShaderResource, ResourceStates.CopySource);
        Transition(_down[0]!, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
        FlushBarriers(list);
        list.CopyTextureRegion(
            new TextureCopyLocation(_down[0]!, 0),
            0,
            0,
            0,
            new TextureCopyLocation(context.Canvas, 0),
            new Box(region.X0, region.Y0, 0, region.X1, region.Y1, 1));
        Transition(context.Canvas, ResourceStates.CopySource, ResourceStates.RenderTarget);
        Transition(_down[0]!, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
        FlushBarriers(list);

        list.SetGraphicsRootSignature(pipeline.RootSignature);
        list.SetDescriptorHeaps(context.ShaderResourceHeap.Heap);
        list.SetGraphicsRootConstantBufferView(GlassPipeline.FrameConstantsParameter, frameConstants);
        list.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleList);

        // 2. Dual-Kawase downsample chain.
        list.SetPipelineState(pipeline.DownsamplePipeline);
        for (var level = 1; level <= plan.DownLevels; level++)
        {
            var target = _down[level]!;
            Transition(target, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
            FlushBarriers(list);
            BindTarget(list, _rtvHeap!.GetCpuHandle(DownRtvSlot + level - 1), region, level);
            BindTables(list, DownSrvSlot + level - 1, NullSrvSlot, NullSrvSlot);
            Draw(list, default, (uint)(level - 1), 0, 1f, 3);
            Transition(target, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        }

        // 3. Upsample chain: the deepest step blends two depths (continuous blur), the rest are pure dual-Kawase upsamples.
        var current = DownSrvSlot + plan.BlurLevel;
        var startLevel = plan.BlurLevel;
        if (plan.BlurFraction > 0f)
        {
            startLevel = plan.BlurLevel + 1;
        }

        if (startLevel > 1 || plan.BlurFraction > 0f)
        {
            list.SetPipelineState(pipeline.UpsamplePipeline);
        }

        for (var level = startLevel - 1; level >= 1; level--)
        {
            var blend = level == plan.BlurLevel && plan.BlurFraction > 0f ? plan.BlurFraction : 1f;
            var source = level == startLevel - 1 ? DownSrvSlot + startLevel : current;
            var target = _up[level]!;
            Transition(target, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
            FlushBarriers(list);
            BindTarget(list, _rtvHeap!.GetCpuHandle(UpRtvSlot + level - 1), region, level);
            BindTables(list, source, DownSrvSlot + level, NullSrvSlot);
            Draw(list, default, (uint)(level + 1), 0, blend, 3);
            Transition(target, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
            current = UpSrvSlot + level - 1;
        }

        var blurred = current; // level 1: U1, or D1 when the blur depth is exactly 1

        // 4. Per-capsule average luminance (one texel per capsule) from a low level.
        if (capsules > 0)
        {
            Transition(_luminance!, LuminanceResting, ResourceStates.RenderTarget);
            FlushBarriers(list);
            list.SetPipelineState(pipeline.LuminancePipeline);
            list.OMSetRenderTargets(_rtvHeap!.GetCpuHandle(LuminanceRtvSlot));
            list.RSSetViewport(0f, 0f, capsules, 1f);
            list.RSSetScissorRect(capsules, 1);
            BindTables(list, DownSrvSlot + plan.LuminanceLevel, NullSrvSlot, NullSrvSlot);
            Draw(list, default, (uint)plan.LuminanceLevel, 0, 1f, 3);
            Transition(_luminance!, ResourceStates.RenderTarget, LuminanceResting);
        }

        FlushBarriers(list);

        // 5. Band and capsules, premultiplied over the canvas.
        list.OMSetRenderTargets(context.CanvasRtv);
        list.RSSetViewport(0f, 0f, context.Width, context.Height);
        list.RSSetScissorRect(context.Width, context.Height);
        list.IASetPrimitiveTopology(Vortice.Direct3D.PrimitiveTopology.TriangleStrip);
        if (plan.DrawBand)
        {
            var band = plan.BandRect;
            list.SetPipelineState(pipeline.BandPipeline);
            BindTables(list, blurred, NullSrvSlot, NullSrvSlot);
            Draw(list, new Vector4(band.X0, band.Y0, band.X1, band.Y1), 1, 0, 1f, 4);
        }

        if (capsules > 0)
        {
            list.SetPipelineState(pipeline.CapsulePipeline);
            BindTables(list, blurred, DownSrvSlot, LuminanceSrvSlot);
            var pad = plan.CapsulePadding;
            for (var i = 0; i < capsules; i++)
            {
                var c = plan.Capsules[i];
                Draw(list, new Vector4(c.X0 - pad, c.Y0 - pad, c.X1 + pad, c.Y1 + pad), 1, (uint)i, 1f, 4);
            }
        }

        Transition(context.Canvas, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        FlushBarriers(list);

        // 6. Luminance -> readback ring (harvested in a later frame once the GPU passed this one; never waited on).
        if (capsules > 0)
        {
            QueueReadback(context, list, capsules);
        }
    }

    private void QueueReadback(in CanvasPassContext context, ID3D12GraphicsCommandList list, int count)
    {
        ReadbackSlot? free = null;
        var index = -1;
        for (var i = 0; i < _slots.Length; i++)
        {
            if (!_slots[i].Pending)
            {
                free = _slots[i];
                index = i;
                break;
            }
        }

        if (free is null)
        {
            return; // the GPU is more than a ring behind: skip this sample rather than stall
        }

        var footprint = new PlacedSubresourceFootPrint
        {
            Offset = (ulong)index * ReadbackSlotStride,
            Footprint = new SubresourceFootPrint(GlassPipeline.LuminanceFormat, GlassLayout.MaxCapsules, 1, 1, LuminanceRowPitch),
        };
        list.CopyTextureRegion(
            new TextureCopyLocation(_readback!, footprint),
            0,
            0,
            0,
            new TextureCopyLocation(_luminance!, 0),
            new Box(0, 0, 0, count, 1, 1));
        free.Pending = true;
        free.Serial = context.FrameSerial;
        free.Count = count;
        for (var i = 0; i < count; i++)
        {
            free.Ids[i] = _plan.Capsules[i].Id;
        }
    }

    private void BindTarget(ID3D12GraphicsCommandList list, CpuDescriptorHandle rtv, GlassRect region, int level)
    {
        var w = GlassLayout.LevelExtent(region.Width, level);
        var h = GlassLayout.LevelExtent(region.Height, level);
        list.OMSetRenderTargets(rtv);
        list.RSSetViewport(0f, 0f, w, h);
        list.RSSetScissorRect(w, h);
    }

    private void BindTables(ID3D12GraphicsCommandList list, int primary, int secondary, int luminance)
    {
        list.SetGraphicsRootDescriptorTable(GlassPipeline.PrimaryTableParameter, SrvGpu(primary));
        list.SetGraphicsRootDescriptorTable(GlassPipeline.SecondaryTableParameter, SrvGpu(secondary));
        list.SetGraphicsRootDescriptorTable(GlassPipeline.LuminanceTableParameter, SrvGpu(luminance));
    }

    private static void Draw(ID3D12GraphicsCommandList list, Vector4 quad, uint sourceLevel, uint capsuleIndex, float blend, uint vertices)
    {
        var constants = new GlassDrawConstants
        {
            QuadRect = quad,
            SourceLevel = sourceLevel,
            CapsuleIndex = capsuleIndex,
            BlendBits = BitConverter.SingleToUInt32Bits(blend),
        };
        list.SetGraphicsRoot32BitConstants(GlassPipeline.RootConstantsParameter, GlassPipeline.RootConstantCount, &constants, 0);
        list.DrawInstanced(vertices, 1, 0, 0);
    }

    private void Transition(ID3D12Resource resource, ResourceStates before, ResourceStates after)
        => _barriers.Add(ResourceBarrier.BarrierTransition(resource, before, after));

    private void FlushBarriers(ID3D12GraphicsCommandList list)
    {
        if (_barriers.Count > 0)
        {
            list.ResourceBarrier(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_barriers));
            _barriers.Clear();
        }
    }

    private CpuDescriptorHandle SrvCpu(int slot) => _srvHeap!.GetCpuHandle(_srvBase + slot);

    private GpuDescriptorHandle SrvGpu(int slot) => _srvHeap!.GetGpuHandle(_srvBase + slot);

    private static ShaderResourceViewDescription SrvDescription(Format format)
        => new()
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        };

    private static int AlignUp(int value, int unit) => (value + unit - 1) / unit * unit;

    private bool HasChanged(GlassLuminanceSample[] samples)
    {
        if (samples.Length != _lastDelivered.Length)
        {
            return true;
        }

        for (var i = 0; i < samples.Length; i++)
        {
            if (samples[i].CapsuleId != _lastDelivered[i].CapsuleId
                || Math.Abs(samples[i].AverageLuminance - _lastDelivered[i].AverageLuminance) > LuminanceChangeThreshold)
            {
                return true;
            }
        }

        return false;
    }

    private sealed class ReadbackSlot
    {
        public bool Pending { get; set; }

        public long Serial { get; set; }

        public int Count { get; set; }

        public int[] Ids { get; } = new int[GlassLayout.MaxCapsules];
    }
}
