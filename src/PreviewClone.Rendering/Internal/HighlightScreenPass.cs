using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Geometry;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace PreviewClone.Rendering.Internal;

/// <summary>Everything <see cref="HighlightScreenPass.Record"/> needs for one batch of highlight layers.</summary>
/// <param name="Device">The device.</param>
/// <param name="CommandList">The frame's open command list.</param>
/// <param name="Canvas">The FP16 canvas (in <see cref="ResourceStates.RenderTarget"/> on entry and exit).</param>
/// <param name="CanvasRtv">The canvas render target view.</param>
/// <param name="MaskRtv">The RTV slot the pass writes its coverage mask view into.</param>
/// <param name="ShaderResourceHeap">The renderer's shader-visible heap (bound on exit).</param>
/// <param name="ReservedDescriptorBase">The first of <see cref="HighlightScreenPass.DescriptorCount"/> reserved descriptors.</param>
/// <param name="Uploads">The frame's upload arena.</param>
/// <param name="Width">The canvas width in pixels.</param>
/// <param name="Height">The canvas height in pixels.</param>
/// <param name="ViewToScreen">Maps the layers' view DIPs to canvas pixels.</param>
internal readonly record struct HighlightPassContext(
    ID3D12Device Device,
    ID3D12GraphicsCommandList CommandList,
    ID3D12Resource Canvas,
    CpuDescriptorHandle CanvasRtv,
    CpuDescriptorHandle MaskRtv,
    DescriptorAllocator ShaderResourceHeap,
    int ReservedDescriptorBase,
    UploadArena Uploads,
    int Width,
    int Height,
    Matrix2D ViewToScreen);

/// <summary>
/// Composites <see cref="CanvasHighlightLayer"/>s into the FP16 canvas with the display-referred screen blend (M2 dark-aware
/// highlights; the CPU reference is <see cref="CanvasHighlightMath"/>).
/// </summary>
/// <remarks>
/// <para>The layers of a batch are split into groups whose pixel rectangles do not overlap. Per group: the group's rectangles of
/// an <see cref="HighlightPipeline.MaskFormat"/> mask are cleared, every quad writes its 16-sample coverage with the logic op OR
/// (exact union per highlight), the canvas rectangles are copied into a scratch FP16 texture, and one rectangle per highlight
/// reads mask and copy and writes the screened pixels back. Overlapping highlights land in different groups, so each screens the
/// result of the previous one (the operation is commutative, so the grouping order does not matter).</para>
/// <para>Resting states: the mask stays in <see cref="ResourceStates.RenderTarget"/>, the copy in
/// <see cref="ResourceStates.PixelShaderResource"/>. Both are canvas-sized and created on first use; the renderer releases them
/// with its size-dependent resources (after the GPU went idle) and the pipeline with its device resources.</para>
/// </remarks>
internal sealed unsafe class HighlightScreenPass : IDisposable
{
    /// <summary>The number of shader-visible descriptors the pass needs (mask SRV, copy SRV).</summary>
    public const int DescriptorCount = 2;

    /// <summary>Pixels added around each quad's bounds for an item rectangle (the mask shader adds 1; this keeps a margin).</summary>
    private const int RectMargin = 2;

    private readonly List<Item> _items = [];
    private readonly List<HighlightQuadData> _quads = [];
    private readonly List<List<int>> _groups = [];
    private readonly List<ResourceBarrier> _barriers = [];
    private RawRect[] _clearRects = new RawRect[16];
    private HighlightPipeline? _pipeline;
    private ID3D12Device? _pipelineDevice;
    private ID3D12Resource? _mask;
    private ID3D12Resource? _copy;
    private int _textureWidth;
    private int _textureHeight;
    private bool? _supported;
    private ID3D12Device? _supportDevice;

    /// <summary>Gets the number of highlight items composited by the last <see cref="Record"/> call.</summary>
    public int LastItemCount { get; private set; }

    /// <summary>Gets the number of non-overlapping groups the last <see cref="Record"/> call used.</summary>
    public int LastGroupCount { get; private set; }

    /// <summary>Returns whether highlight layers can be composited on <paramref name="device"/> (cached per device).</summary>
    /// <param name="device">The device.</param>
    /// <returns><see langword="true"/> when the device supports output-merger logic ops.</returns>
    public bool IsSupported(ID3D12Device device)
    {
        if (_supported is null || !ReferenceEquals(_supportDevice, device))
        {
            _supportDevice = device;
            _supported = HighlightPipeline.IsSupported(device);
        }

        return _supported.Value;
    }

    /// <summary>Records one batch of highlight layers (canvas in <see cref="ResourceStates.RenderTarget"/> on entry and exit).</summary>
    /// <param name="context">The batch context.</param>
    /// <param name="layers">The layers, in scene order.</param>
    /// <returns>Whether anything was recorded (the caller must then re-bind its own pipeline state).</returns>
    public bool Record(in HighlightPassContext context, IReadOnlyList<CanvasHighlightLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        LastItemCount = 0;
        LastGroupCount = 0;
        if (layers.Count == 0 || context.Width <= 0 || context.Height <= 0 || !IsSupported(context.Device))
        {
            return false;
        }

        PrepareItems(layers, context.ViewToScreen, context.Width, context.Height);
        if (_items.Count == 0)
        {
            return false;
        }

        BuildGroups();
        EnsurePipeline(context.Device);
        EnsureTextures(in context);
        var pipeline = _pipeline!;
        var commandList = context.CommandList;

        // Upload the quads in group order so each group's quads are contiguous.
        var ordered = new List<HighlightQuadData>(_quads.Count);
        var groupFirst = new int[_groups.Count];
        var groupCount = new int[_groups.Count];
        for (var g = 0; g < _groups.Count; g++)
        {
            groupFirst[g] = ordered.Count;
            foreach (var itemIndex in _groups[g])
            {
                var item = _items[itemIndex];
                for (var q = 0; q < item.QuadCount; q++)
                {
                    ordered.Add(_quads[item.FirstQuad + q]);
                }
            }

            groupCount[g] = ordered.Count - groupFirst[g];
        }

        var bytes = (ulong)(ordered.Count * sizeof(HighlightQuadData));
        var allocation = context.Uploads.Allocate(bytes);
        CollectionsMarshal.AsSpan(ordered).CopyTo(new Span<HighlightQuadData>(allocation.CpuAddress, ordered.Count));
        var quadBuffer = allocation.Resource.GPUVirtualAddress + allocation.Offset;

        var canvasSize = new Vector2(context.Width, context.Height);
        var maskSrv = context.ShaderResourceHeap.GetGpuHandle(context.ReservedDescriptorBase);
        commandList.SetGraphicsRootSignature(pipeline.RootSignature);
        commandList.SetDescriptorHeaps(context.ShaderResourceHeap.Heap);
        commandList.RSSetViewport(0f, 0f, context.Width, context.Height);
        commandList.RSSetScissorRect(context.Width, context.Height);
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        commandList.SetGraphicsRootShaderResourceView(HighlightPipeline.QuadsParameter, quadBuffer);

        for (var g = 0; g < _groups.Count; g++)
        {
            var group = _groups[g];

            // 1. Coverage masks of every quad of the group (cleared to 0 inside the item rectangles first).
            if (_clearRects.Length < group.Count)
            {
                _clearRects = new RawRect[Math.Max(group.Count, _clearRects.Length * 2)];
            }

            for (var i = 0; i < group.Count; i++)
            {
                var r = _items[group[i]].Rect;
                _clearRects[i] = new RawRect(r.X0, r.Y0, r.X1, r.Y1);
            }

            commandList.OMSetRenderTargets(context.MaskRtv);
            commandList.ClearRenderTargetView(context.MaskRtv, new Color4(0f, 0f, 0f, 0f), (uint)group.Count, _clearRects);

            commandList.SetPipelineState(pipeline.MaskPipeline);
            var maskConstants = new HighlightDrawConstants { CanvasSize = canvasSize, FirstQuad = (uint)groupFirst[g] };
            commandList.SetGraphicsRoot32BitConstants(HighlightPipeline.RootConstantsParameter, HighlightPipeline.RootConstantCount, &maskConstants, 0);
            commandList.DrawInstanced(4, (uint)groupCount[g], 0, 0);

            // 2. Copy the page pixels under the group (the screen pass cannot read the canvas it writes).
            _barriers.Clear();
            _barriers.Add(ResourceBarrier.BarrierTransition(_mask!, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource));
            _barriers.Add(ResourceBarrier.BarrierTransition(context.Canvas, ResourceStates.RenderTarget, ResourceStates.CopySource));
            _barriers.Add(ResourceBarrier.BarrierTransition(_copy!, ResourceStates.PixelShaderResource, ResourceStates.CopyDest));
            commandList.ResourceBarrier(CollectionsMarshal.AsSpan(_barriers));
            foreach (var itemIndex in group)
            {
                var r = _items[itemIndex].Rect;
                commandList.CopyTextureRegion(
                    new TextureCopyLocation(_copy!, 0),
                    (uint)r.X0,
                    (uint)r.Y0,
                    0,
                    new TextureCopyLocation(context.Canvas, 0),
                    new Box(r.X0, r.Y0, 0, r.X1, r.Y1, 1));
            }

            _barriers.Clear();
            _barriers.Add(ResourceBarrier.BarrierTransition(context.Canvas, ResourceStates.CopySource, ResourceStates.RenderTarget));
            _barriers.Add(ResourceBarrier.BarrierTransition(_copy!, ResourceStates.CopyDest, ResourceStates.PixelShaderResource));
            commandList.ResourceBarrier(CollectionsMarshal.AsSpan(_barriers));

            // 3. Screen every highlight of the group into the canvas.
            commandList.OMSetRenderTargets(context.CanvasRtv);
            commandList.SetPipelineState(pipeline.ScreenPipeline);
            commandList.SetGraphicsRootDescriptorTable(HighlightPipeline.TexturesParameter, maskSrv);
            foreach (var itemIndex in group)
            {
                var item = _items[itemIndex];
                var constants = new HighlightDrawConstants
                {
                    Rect = new Vector4(item.Rect.X0, item.Rect.Y0, item.Rect.X1, item.Rect.Y1),
                    Source = item.Source,
                    CanvasSize = canvasSize,
                };
                commandList.SetGraphicsRoot32BitConstants(HighlightPipeline.RootConstantsParameter, HighlightPipeline.RootConstantCount, &constants, 0);
                commandList.DrawInstanced(4, 1, 0, 0);
            }

            commandList.ResourceBarrierTransition(_mask!, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
        }

        LastItemCount = _items.Count;
        LastGroupCount = _groups.Count;
        return true;
    }

    /// <summary>Releases the canvas-sized textures (call only when the GPU no longer uses them).</summary>
    /// <param name="heap">The renderer's shader-visible heap whose reserved descriptors are reset, or <see langword="null"/>.</param>
    /// <param name="device">The device owning <paramref name="heap"/>.</param>
    /// <param name="reservedDescriptorBase">The first reserved descriptor.</param>
    public void ReleaseSizeResources(DescriptorAllocator? heap = null, ID3D12Device? device = null, int reservedDescriptorBase = 0)
    {
        _mask?.Dispose();
        _mask = null;
        _copy?.Dispose();
        _copy = null;
        _textureWidth = 0;
        _textureHeight = 0;
        if (heap is not null && device is not null)
        {
            WriteNullDescriptors(device, heap, reservedDescriptorBase);
        }
    }

    /// <summary>Releases every device resource (device loss or renderer disposal).</summary>
    public void ReleaseDeviceResources()
    {
        ReleaseSizeResources();
        _pipeline?.Dispose();
        _pipeline = null;
        _pipelineDevice = null;
        _supported = null;
        _supportDevice = null;
    }

    /// <inheritdoc />
    public void Dispose() => ReleaseDeviceResources();

    private static void WriteNullDescriptors(ID3D12Device device, DescriptorAllocator heap, int reservedDescriptorBase)
    {
        device.CreateShaderResourceView(null, TextureSrv(HighlightPipeline.MaskFormat), heap.GetCpuHandle(reservedDescriptorBase));
        device.CreateShaderResourceView(null, TextureSrv(CanvasPipeline.CanvasFormat), heap.GetCpuHandle(reservedDescriptorBase + 1));
    }

    private static ShaderResourceViewDescription TextureSrv(Format format)
        => new()
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        };

    private void EnsurePipeline(ID3D12Device device)
    {
        if (_pipeline is not null && ReferenceEquals(_pipelineDevice, device))
        {
            return;
        }

        _pipeline?.Dispose();
        _pipeline = new HighlightPipeline(device);
        _pipelineDevice = device;
    }

    private void EnsureTextures(in HighlightPassContext context)
    {
        if (_mask is not null && _copy is not null && _textureWidth == context.Width && _textureHeight == context.Height)
        {
            context.Device.CreateRenderTargetView(_mask, null, context.MaskRtv);
            return;
        }

        // The renderer releases the textures (after the GPU went idle) whenever the canvas is resized, so a size mismatch here
        // only happens on first use.
        ReleaseSizeResources();
        var device = context.Device;
        var width = (uint)context.Width;
        var height = (uint)context.Height;
        _mask = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(HighlightPipeline.MaskFormat, width, height, arraySize: 1, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
            ResourceStates.RenderTarget);
        _mask.Name = $"PreviewClone highlight coverage mask {width}x{height}";
        _copy = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(CanvasPipeline.CanvasFormat, width, height, arraySize: 1, mipLevels: 1),
            ResourceStates.PixelShaderResource);
        _copy.Name = $"PreviewClone highlight canvas copy {width}x{height}";
        _textureWidth = context.Width;
        _textureHeight = context.Height;
        device.CreateRenderTargetView(_mask, null, context.MaskRtv);
        device.CreateShaderResourceView(_mask, TextureSrv(HighlightPipeline.MaskFormat), context.ShaderResourceHeap.GetCpuHandle(context.ReservedDescriptorBase));
        device.CreateShaderResourceView(_copy, TextureSrv(CanvasPipeline.CanvasFormat), context.ShaderResourceHeap.GetCpuHandle(context.ReservedDescriptorBase + 1));
    }

    private void PrepareItems(IReadOnlyList<CanvasHighlightLayer> layers, in Matrix2D viewToScreen, int width, int height)
    {
        _items.Clear();
        _quads.Clear();
        foreach (var layer in layers)
        {
            var alpha = layer.EffectiveAlpha;
            if (!(alpha > 0) || layer.Quads is not { Count: > 0 } quads)
            {
                continue;
            }

            var first = _quads.Count;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var quad in quads)
            {
                var q = quad.Transform(viewToScreen);
                if (!q.IsFinite || IsDegenerate(q))
                {
                    continue;
                }

                var bounds = q.Bounds;
                if (bounds.Right < 0 || bounds.Bottom < 0 || bounds.X > width || bounds.Y > height)
                {
                    continue;
                }

                minX = Math.Min(minX, bounds.X);
                minY = Math.Min(minY, bounds.Y);
                maxX = Math.Max(maxX, bounds.Right);
                maxY = Math.Max(maxY, bounds.Bottom);
                _quads.Add(new HighlightQuadData
                {
                    P0 = new Vector2((float)q.TopLeft.X, (float)q.TopLeft.Y),
                    P1 = new Vector2((float)q.TopRight.X, (float)q.TopRight.Y),
                    P2 = new Vector2((float)q.BottomRight.X, (float)q.BottomRight.Y),
                    P3 = new Vector2((float)q.BottomLeft.X, (float)q.BottomLeft.Y),
                });
            }

            var count = _quads.Count - first;
            if (count == 0)
            {
                continue;
            }

            var rect = new PixelBox(
                Math.Clamp((int)Math.Floor(minX) - RectMargin, 0, width),
                Math.Clamp((int)Math.Floor(minY) - RectMargin, 0, height),
                Math.Clamp((int)Math.Ceiling(maxX) + RectMargin, 0, width),
                Math.Clamp((int)Math.Ceiling(maxY) + RectMargin, 0, height));
            if (rect.X1 <= rect.X0 || rect.Y1 <= rect.Y0)
            {
                _quads.RemoveRange(first, count);
                continue;
            }

            var a = (float)alpha;
            var source = new Vector4(layer.Color.R / 255f * a, layer.Color.G / 255f * a, layer.Color.B / 255f * a, a);
            _items.Add(new Item(first, count, rect, source));
        }
    }

    private void BuildGroups()
    {
        foreach (var group in _groups)
        {
            group.Clear();
        }

        var used = 0;
        for (var i = 0; i < _items.Count; i++)
        {
            var rect = _items[i].Rect;
            var target = -1;
            for (var g = 0; g < used && target < 0; g++)
            {
                var free = true;
                foreach (var other in _groups[g])
                {
                    if (_items[other].Rect.Intersects(rect))
                    {
                        free = false;
                        break;
                    }
                }

                if (free)
                {
                    target = g;
                }
            }

            if (target < 0)
            {
                target = used++;
                if (_groups.Count < used)
                {
                    _groups.Add([]);
                }
            }

            _groups[target].Add(i);
        }

        if (_groups.Count > used)
        {
            _groups.RemoveRange(used, _groups.Count - used);
        }
    }

    private static bool IsDegenerate(in QuadD q)
    {
        var area2 = ((q.TopLeft.X * q.TopRight.Y) - (q.TopRight.X * q.TopLeft.Y))
                    + ((q.TopRight.X * q.BottomRight.Y) - (q.BottomRight.X * q.TopRight.Y))
                    + ((q.BottomRight.X * q.BottomLeft.Y) - (q.BottomLeft.X * q.BottomRight.Y))
                    + ((q.BottomLeft.X * q.TopLeft.Y) - (q.TopLeft.X * q.BottomLeft.Y));
        return Math.Abs(area2) < 1e-9;
    }

    /// <summary>A half-open pixel rectangle [X0, X1) × [Y0, Y1).</summary>
    private readonly record struct PixelBox(int X0, int Y0, int X1, int Y1)
    {
        public bool Intersects(PixelBox other) => X0 < other.X1 && other.X0 < X1 && Y0 < other.Y1 && other.Y0 < Y1;
    }

    /// <summary>One highlight layer in canvas pixels.</summary>
    private readonly record struct Item(int FirstQuad, int QuadCount, PixelBox Rect, Vector4 Source);
}
