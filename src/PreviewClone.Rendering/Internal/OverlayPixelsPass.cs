using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Documents;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.Dxc;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace PreviewClone.Rendering.Internal;

/// <summary>Everything <see cref="OverlayPixelsPass.Record"/> needs for one frame.</summary>
/// <param name="Device">The device.</param>
/// <param name="CommandList">The frame's open command list.</param>
/// <param name="Canvas">The FP16 canvas (in <see cref="ResourceStates.RenderTarget"/> on entry and exit).</param>
/// <param name="CanvasRtv">The canvas render target view.</param>
/// <param name="ShaderResourceHeap">The renderer's shader-visible heap.</param>
/// <param name="ReservedDescriptorBase">The first of <see cref="OverlayPixelsPass.DescriptorCount"/> reserved descriptors.</param>
/// <param name="Uploads">The frame's upload arena.</param>
/// <param name="Width">The canvas width in pixels.</param>
/// <param name="Height">The canvas height in pixels.</param>
/// <param name="BlendLinear">Whether to blend in linear light (HDR display) instead of sRGB-encoded space.</param>
/// <param name="WaitForGpuIdle">Waits until the GPU finished every submitted frame (before a texture is replaced).</param>
internal readonly record struct OverlayPassContext(
    ID3D12Device Device,
    ID3D12GraphicsCommandList CommandList,
    ID3D12Resource Canvas,
    CpuDescriptorHandle CanvasRtv,
    DescriptorAllocator ShaderResourceHeap,
    int ReservedDescriptorBase,
    UploadArena Uploads,
    int Width,
    int Height,
    bool BlendLinear,
    Action WaitForGpuIdle);

/// <summary>The 12 root constants of one overlay draw (<c>DrawConstants</c> in <c>Overlay.hlsl</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct OverlayDrawConstants
{
    /// <summary>The drawn rectangle in canvas pixels (x0, y0, x1, y1).</summary>
    public Vector4 Rect;

    /// <summary>The canvas size in pixels.</summary>
    public Vector2 CanvasSize;

    /// <summary>The canvas column of the overlay's first texel.</summary>
    public int OriginX;

    /// <summary>The canvas row of the overlay's first texel.</summary>
    public int OriginY;

    /// <summary>The layer opacity.</summary>
    public float Opacity;

    /// <summary>1 to blend in linear light.</summary>
    public uint BlendLinear;

    /// <summary>Unused padding.</summary>
    public uint Reserved0;

    /// <summary>Unused padding.</summary>
    public uint Reserved1;
}

/// <summary>
/// Composites <see cref="CanvasOverlayLayer"/>s (rasterised markup under the toolbar) into the FP16 canvas after every other
/// layer and before the Liquid Glass pass. Per layer the pixels are uploaded into one reusable texture (skipped when the same
/// buffer instance is already there), the canvas under them is copied, and one rectangle writes the blended pixels back. Without
/// overlay layers the pass costs nothing.
/// </summary>
/// <remarks>
/// Both textures rest in <see cref="ResourceStates.PixelShaderResource"/>, grow in steps when a larger layer arrives and are
/// released with the renderer's size-dependent resources.
/// </remarks>
internal sealed unsafe class OverlayPixelsPass : IDisposable
{
    /// <summary>The number of shader-visible descriptors the pass needs (overlay SRV, canvas copy SRV).</summary>
    public const int DescriptorCount = 2;

    /// <summary>The manifest name of the embedded shader source.</summary>
    public const string ShaderResourceName = "PreviewClone.Rendering.Shaders.Overlay.hlsl";

    private const Format OverlayFormat = Format.B8G8R8A8_UNorm;
    private const uint RootConstantCount = 12;
    private const int GrowthStep = 64;

    private static readonly Lock s_lock = new();
    private static (byte[] Vertex, byte[] Pixel)? s_shaders;

    private readonly List<ResourceBarrier> _barriers = [];
    private ID3D12RootSignature? _rootSignature;
    private ID3D12PipelineState? _pipeline;
    private ID3D12Device? _pipelineDevice;
    private ID3D12Resource? _overlay;
    private ID3D12Resource? _copy;
    private int _textureWidth;
    private int _textureHeight;
    private ImageFrameBuffer? _uploaded;

    /// <summary>Gets the number of overlay uploads since the pass was created (tests, diagnostics).</summary>
    public int UploadCount { get; private set; }

    /// <summary>Records the overlay layers (canvas in <see cref="ResourceStates.RenderTarget"/> on entry and exit).</summary>
    /// <param name="context">The frame context.</param>
    /// <param name="layers">The layers in drawing order.</param>
    public void Record(in OverlayPassContext context, IReadOnlyList<CanvasOverlayLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        var (width, height) = (0, 0);
        foreach (var layer in layers)
        {
            if (Clip(layer, context.Width, context.Height) is not { IsEmpty: true })
            {
                width = Math.Max(width, layer.Pixels.Width);
                height = Math.Max(height, layer.Pixels.Height);
            }
        }

        if (width == 0 || height == 0)
        {
            return;
        }

        EnsurePipeline(context.Device);
        EnsureTextures(in context, width, height);
        var commandList = context.CommandList;
        foreach (var layer in layers)
        {
            var rect = Clip(layer, context.Width, context.Height);
            if (rect.IsEmpty)
            {
                continue;
            }

            Upload(in context, layer.Pixels);

            // The pixel shader cannot read the canvas it writes: copy the part under the overlay.
            _barriers.Clear();
            _barriers.Add(ResourceBarrier.BarrierTransition(context.Canvas, ResourceStates.RenderTarget, ResourceStates.CopySource));
            _barriers.Add(ResourceBarrier.BarrierTransition(_copy!, ResourceStates.PixelShaderResource, ResourceStates.CopyDest));
            commandList.ResourceBarrier(CollectionsMarshal.AsSpan(_barriers));
            commandList.CopyTextureRegion(
                new TextureCopyLocation(_copy!, 0),
                0,
                0,
                0,
                new TextureCopyLocation(context.Canvas, 0),
                new Box(rect.X0, rect.Y0, 0, rect.X1, rect.Y1, 1));
            _barriers.Clear();
            _barriers.Add(ResourceBarrier.BarrierTransition(context.Canvas, ResourceStates.CopySource, ResourceStates.RenderTarget));
            _barriers.Add(ResourceBarrier.BarrierTransition(_copy!, ResourceStates.CopyDest, ResourceStates.PixelShaderResource));
            commandList.ResourceBarrier(CollectionsMarshal.AsSpan(_barriers));

            var constants = new OverlayDrawConstants
            {
                Rect = new Vector4(rect.X0, rect.Y0, rect.X1, rect.Y1),
                CanvasSize = new Vector2(context.Width, context.Height),
                OriginX = layer.X,
                OriginY = layer.Y,
                Opacity = Math.Min(layer.Opacity, 1f),
                BlendLinear = context.BlendLinear ? 1u : 0u,
            };
            commandList.OMSetRenderTargets(context.CanvasRtv);
            commandList.RSSetViewport(0f, 0f, context.Width, context.Height);
            commandList.RSSetScissorRect(context.Width, context.Height);
            commandList.SetGraphicsRootSignature(_rootSignature);
            commandList.SetPipelineState(_pipeline);
            commandList.SetDescriptorHeaps(context.ShaderResourceHeap.Heap);
            commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
            commandList.SetGraphicsRoot32BitConstants(0, RootConstantCount, &constants, 0);
            commandList.SetGraphicsRootDescriptorTable(1, context.ShaderResourceHeap.GetGpuHandle(context.ReservedDescriptorBase));
            commandList.DrawInstanced(4, 1, 0, 0);
        }
    }

    /// <summary>Releases the textures (call only when the GPU no longer uses them).</summary>
    /// <param name="heap">The renderer's shader-visible heap whose reserved descriptors are reset, or <see langword="null"/>.</param>
    /// <param name="device">The device owning <paramref name="heap"/>.</param>
    /// <param name="reservedDescriptorBase">The first reserved descriptor.</param>
    public void ReleaseSizeResources(DescriptorAllocator? heap = null, ID3D12Device? device = null, int reservedDescriptorBase = 0)
    {
        _overlay?.Dispose();
        _overlay = null;
        _copy?.Dispose();
        _copy = null;
        _uploaded = null;
        _textureWidth = 0;
        _textureHeight = 0;
        if (heap is not null && device is not null)
        {
            device.CreateShaderResourceView(null, TextureSrv(OverlayFormat), heap.GetCpuHandle(reservedDescriptorBase));
            device.CreateShaderResourceView(null, TextureSrv(CanvasPipeline.CanvasFormat), heap.GetCpuHandle(reservedDescriptorBase + 1));
        }
    }

    /// <summary>Releases every device resource (device loss or renderer disposal).</summary>
    public void ReleaseDeviceResources()
    {
        ReleaseSizeResources();
        _pipeline?.Dispose();
        _pipeline = null;
        _rootSignature?.Dispose();
        _rootSignature = null;
        _pipelineDevice = null;
    }

    /// <inheritdoc />
    public void Dispose() => ReleaseDeviceResources();

    /// <summary>Returns the visible canvas rectangle of a layer (empty when nothing of it can be seen).</summary>
    private static GlassRect Clip(CanvasOverlayLayer layer, int width, int height)
        => layer.Opacity > 0f
            ? new GlassRect(
                Math.Clamp(layer.X, 0, width),
                Math.Clamp(layer.Y, 0, height),
                (int)Math.Clamp((long)layer.X + layer.Pixels.Width, 0, width),
                (int)Math.Clamp((long)layer.Y + layer.Pixels.Height, 0, height))
            : default;

    private static ShaderResourceViewDescription TextureSrv(Format format)
        => new()
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
        };

    private static (byte[] Vertex, byte[] Pixel) GetShaders()
    {
        lock (s_lock)
        {
            if (s_shaders is null)
            {
                const string file = "Overlay.hlsl";
                var source = ShaderCompiler.LoadEmbeddedSource(ShaderResourceName);
                s_shaders = (ShaderCompiler.Compile(source, DxcShaderStage.Vertex, "VSRect", file), ShaderCompiler.Compile(source, DxcShaderStage.Pixel, "PSOverlay", file));
            }

            return s_shaders.Value;
        }
    }

    private void Upload(in OverlayPassContext context, ImageFrameBuffer pixels)
    {
        if (ReferenceEquals(_uploaded, pixels))
        {
            return;
        }

        const int bytesPerPixel = 4;
        var pitch = (uint)UploadArena.AlignUp((ulong)(pixels.Width * bytesPerPixel), 256);
        var allocation = context.Uploads.Allocate((ulong)pitch * (ulong)pixels.Height);
        for (var y = 0; y < pixels.Height; y++)
        {
            pixels.GetRowReadOnly(y).CopyTo(new Span<byte>(allocation.CpuAddress + ((long)y * pitch), pixels.Width * bytesPerPixel));
        }

        var footprint = new PlacedSubresourceFootPrint
        {
            Offset = allocation.Offset,
            Footprint = new SubresourceFootPrint(OverlayFormat, (uint)pixels.Width, (uint)pixels.Height, 1, pitch),
        };
        var commandList = context.CommandList;
        commandList.ResourceBarrierTransition(_overlay!, ResourceStates.PixelShaderResource, ResourceStates.CopyDest);
        commandList.CopyTextureRegion(new TextureCopyLocation(_overlay!, 0), 0, 0, 0, new TextureCopyLocation(allocation.Resource, footprint), null);
        commandList.ResourceBarrierTransition(_overlay!, ResourceStates.CopyDest, ResourceStates.PixelShaderResource);
        _uploaded = pixels;
        UploadCount++;
    }

    private void EnsurePipeline(ID3D12Device device)
    {
        if (_pipeline is not null && ReferenceEquals(_pipelineDevice, device))
        {
            return;
        }

        _pipeline?.Dispose();
        _pipeline = null;
        _rootSignature?.Dispose();
        var (vertex, pixel) = GetShaders();
        var parameters = new[]
        {
            new RootParameter1(new RootConstants(0, 0, RootConstantCount), ShaderVisibility.All),
            new RootParameter1(
                new RootDescriptorTable1([new DescriptorRange1(DescriptorRangeType.ShaderResourceView, DescriptorCount, 0, 0, 0, DescriptorRangeFlags.DataVolatile)]),
                ShaderVisibility.Pixel),
        };
        var flags = RootSignatureFlags.DenyHullShaderRootAccess
                    | RootSignatureFlags.DenyDomainShaderRootAccess
                    | RootSignatureFlags.DenyGeometryShaderRootAccess;
        var rootDescription = new VersionedRootSignatureDescription(new RootSignatureDescription1(flags, parameters, []));
        _rootSignature = device.CreateRootSignature(in rootDescription);
        _rootSignature.Name = "PreviewClone overlay pixels root signature";
        _pipeline = device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
        {
            RootSignature = _rootSignature,
            VertexShader = vertex,
            PixelShader = pixel,
            InputLayout = new InputLayoutDescription(),
            BlendState = BlendDescription.Opaque,
            SampleMask = uint.MaxValue,
            RasterizerState = RasterizerDescription.CullNone,
            DepthStencilState = DepthStencilDescription.None,
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [CanvasPipeline.CanvasFormat],
            DepthStencilFormat = Format.Unknown,
            SampleDescription = new SampleDescription(1, 0),
        });
        _pipeline.Name = "PreviewClone overlay pixels PSO";
        _pipelineDevice = device;
    }

    private void EnsureTextures(in OverlayPassContext context, int width, int height)
    {
        if (_overlay is not null && _copy is not null && width <= _textureWidth && height <= _textureHeight)
        {
            return;
        }

        var newWidth = Math.Max(_textureWidth, RoundUp(width));
        var newHeight = Math.Max(_textureHeight, RoundUp(height));
        if (_overlay is not null)
        {
            context.WaitForGpuIdle(); // frames in flight may still read the textures that are replaced
        }

        ReleaseSizeResources();
        var device = context.Device;
        _overlay = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(OverlayFormat, (uint)newWidth, (uint)newHeight, arraySize: 1, mipLevels: 1),
            ResourceStates.PixelShaderResource);
        _overlay.Name = $"PreviewClone overlay pixels {newWidth}x{newHeight}";
        _copy = device.CreateCommittedResource(
            HeapType.Default,
            ResourceDescription.Texture2D(CanvasPipeline.CanvasFormat, (uint)newWidth, (uint)newHeight, arraySize: 1, mipLevels: 1),
            ResourceStates.PixelShaderResource);
        _copy.Name = $"PreviewClone overlay canvas copy {newWidth}x{newHeight}";
        _textureWidth = newWidth;
        _textureHeight = newHeight;
        device.CreateShaderResourceView(_overlay, TextureSrv(OverlayFormat), context.ShaderResourceHeap.GetCpuHandle(context.ReservedDescriptorBase));
        device.CreateShaderResourceView(_copy, TextureSrv(CanvasPipeline.CanvasFormat), context.ShaderResourceHeap.GetCpuHandle(context.ReservedDescriptorBase + 1));
    }

    private static int RoundUp(int value) => (value + GrowthStep - 1) / GrowthStep * GrowthStep;
}
