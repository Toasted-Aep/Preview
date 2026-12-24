using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>The uploaded geometry of one <see cref="SceneMesh"/>.</summary>
internal sealed class MeshGpu(ID3D12Resource vertices, ID3D12Resource indices, ID3D12Resource? instances, int instanceCount) : IDisposable
{
    public ID3D12Resource Vertices { get; } = vertices;

    public ID3D12Resource Indices { get; } = indices;

    /// <summary>Gets the instance matrices, or <see langword="null"/> for the shared identity buffer.</summary>
    public ID3D12Resource? Instances { get; } = instances;

    public int InstanceCount { get; } = instanceCount;

    public VertexBufferView VertexView => new(Vertices.GPUVirtualAddress, (uint)Vertices.Description.Width, 64);

    public IndexBufferView IndexView => new(Indices.GPUVirtualAddress, (uint)Indices.Description.Width, Format.R32_UInt);

    public void Dispose()
    {
        Vertices.Dispose();
        Indices.Dispose();
        Instances?.Dispose();
    }
}

/// <summary>An uploaded dense volume (R16F 3D textures) and its descriptor table (density, emission).</summary>
internal sealed class VolumeGpu(ID3D12Resource density, ID3D12Resource? emission, DescriptorBlock table) : IDisposable
{
    public ID3D12Resource Density { get; } = density;

    public ID3D12Resource? Emission { get; } = emission;

    public DescriptorBlock Table { get; } = table;

    public void Dispose()
    {
        Density.Dispose();
        Emission?.Dispose();
        Table.Dispose();
    }
}

/// <summary>An uploaded material texture and its SRV.</summary>
internal sealed class TextureGpu(ID3D12Resource texture, DecodedTexture source) : IDisposable
{
    public ID3D12Resource Texture { get; } = texture;

    public DecodedTexture Source { get; } = source;

    public void Dispose() => Texture.Dispose();
}

/// <summary>One mesh part drawn with one material. <see cref="Id"/> is its value in the ID buffer.</summary>
internal sealed record DrawItem(uint Id, SceneMesh Mesh, MeshPart Part, string? MaterialPath, ScenePbrMaterial Material, bool VertexColor, int MaterialSlot)
{
    public BlendKind Blend => Material.OpacityThreshold > 0f ? BlendKind.Cutout : Material.IsTransparent ? BlendKind.Transparent : BlendKind.Opaque;
}

/// <summary>How a material is composited.</summary>
internal enum BlendKind : uint
{
    Opaque = 0,
    Cutout = 1,
    Transparent = 2,
}

/// <summary>A texture slot of the material table.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MaterialTextureData
{
    public Vector4 Scale;
    public Vector4 Bias;
    public Vector4 Row0;
    public Vector4 Row1;
    public Vector4 Fallback;
}

/// <summary>Mirror of <c>MaterialConstants</c> (Mesh.hlsl), padded to a 256-byte multiple.</summary>
[StructLayout(LayoutKind.Sequential, Size = 768)]
internal struct MaterialConstantsData
{
    public Vector4 BaseColor;
    public Vector4 Emissive;
    public Vector4 Specular;
    public Vector4 Params;
    public uint Mask;
    public uint Flags;
    public uint Blend;
    public uint Channels;
    public MaterialTextureData Tex0;
    public MaterialTextureData Tex1;
    public MaterialTextureData Tex2;
    public MaterialTextureData Tex3;
    public MaterialTextureData Tex4;
    public MaterialTextureData Tex5;
    public MaterialTextureData Tex6;
}

/// <summary>CPU data prepared off the render thread for the objects of a snapshot that are not uploaded yet.</summary>
internal sealed class PreparedScene
{
    private readonly ConcurrentDictionary<object, object> _data = new(ReferenceEqualityComparer.Instance);

    public static PreparedScene Prepare(SceneSnapshot snapshot, Func<object, bool> alreadyPrepared, CancellationToken ct)
    {
        var prepared = new PreparedScene();
        foreach (var mesh in snapshot.Meshes)
        {
            ct.ThrowIfCancellationRequested();
            if (!alreadyPrepared(mesh) && mesh.Indices.Length > 0)
            {
                prepared._data[mesh] = MeshBuilder.BuildVertices(mesh);
            }
        }

        foreach (var cloud in snapshot.SplatClouds)
        {
            ct.ThrowIfCancellationRequested();
            if (!alreadyPrepared(cloud) && cloud.Count > 0)
            {
                prepared._data[cloud] = MeshBuilder.PackSplats(cloud);
            }
        }

        foreach (var volume in snapshot.Volumes)
        {
            ct.ThrowIfCancellationRequested();
            if (!alreadyPrepared(volume))
            {
                prepared._data[volume] = PrepareVolume(volume);
            }
        }

        return prepared;
    }

    public static (Half[] Density, Half[]? Emission) PrepareVolume(SceneVolume volume)
    {
        static Half[] ToHalf(float[] values)
        {
            var result = new Half[values.Length];
            Parallel.For(0, values.Length, i => result[i] = (Half)values[i]);
            return result;
        }

        var emission = volume.LoadEmission();
        return (ToHalf(volume.LoadDensity()), emission is null ? null : ToHalf(emission));
    }

    public bool TryTake<T>(object key, out T value)
    {
        if (_data.TryRemove(key, out var data) && data is T typed)
        {
            value = typed;
            return true;
        }

        value = default!;
        return false;
    }
}

/// <summary>The render targets of one frame size.</summary>
internal sealed class FrameTargets : IDisposable
{
    private readonly DescriptorBlock _rtv;
    private readonly DescriptorBlock _dsv;

    public FrameTargets(GpuContext ctx, int width, int height)
    {
        Width = width;
        Height = height;
        var device = ctx.Device;
        var clear = new Color4(0, 0, 0, 0);
        MsaaColor = Gpu.CreateTexture2D(device, GpuContext.HdrFormat, width, height, 1, 1, ResourceFlags.AllowRenderTarget, ResourceStates.RenderTarget, "PreviewClone 3D MSAA colour", GpuContext.MsaaSamples, new ClearValue(GpuContext.HdrFormat, clear));
        MsaaDepth = Gpu.CreateTexture2D(device, GpuContext.DepthFormat, width, height, 1, 1, ResourceFlags.AllowDepthStencil | ResourceFlags.DenyShaderResource, ResourceStates.DepthWrite, "PreviewClone 3D MSAA depth", GpuContext.MsaaSamples, new ClearValue(GpuContext.DepthFormat, 0f, 0));
        Hdr = Gpu.CreateTexture2D(device, GpuContext.HdrFormat, width, height, 1, 1, ResourceFlags.AllowRenderTarget, ResourceStates.AllShaderResource, "PreviewClone 3D HDR", 1, new ClearValue(GpuContext.HdrFormat, clear));
        Id = Gpu.CreateTexture2D(device, GpuContext.IdFormat, width, height, 1, 1, ResourceFlags.AllowRenderTarget, ResourceStates.AllShaderResource, "PreviewClone 3D IDs", 1, new ClearValue(GpuContext.IdFormat, clear));
        NormalDepth = Gpu.CreateTexture2D(device, GpuContext.NormalDepthFormat, width, height, 1, 1, ResourceFlags.AllowRenderTarget, ResourceStates.AllShaderResource, "PreviewClone 3D normal+depth", 1, new ClearValue(GpuContext.NormalDepthFormat, clear));
        Depth = Gpu.CreateTexture2D(device, GpuContext.DepthFormat, width, height, 1, 1, ResourceFlags.AllowDepthStencil | ResourceFlags.DenyShaderResource, ResourceStates.DepthWrite, "PreviewClone 3D ID depth", 1, new ClearValue(GpuContext.DepthFormat, 0f, 0));
        Output = Gpu.CreateTexture2D(device, GpuContext.HdrFormat, width, height, 1, 1, ResourceFlags.AllowRenderTarget, ResourceStates.RenderTarget, "PreviewClone 3D offline output", 1, new ClearValue(GpuContext.HdrFormat, clear));
        _rtv = ctx.Rtv.Allocate(5);
        _dsv = ctx.Dsv.Allocate(2);
        device.CreateRenderTargetView(MsaaColor, null, _rtv.Cpu(0));
        device.CreateRenderTargetView(Hdr, null, _rtv.Cpu(1));
        device.CreateRenderTargetView(Id, null, _rtv.Cpu(2));
        device.CreateRenderTargetView(NormalDepth, null, _rtv.Cpu(3));
        device.CreateRenderTargetView(Output, null, _rtv.Cpu(4));
        device.CreateDepthStencilView(MsaaDepth, null, _dsv.Cpu(0));
        device.CreateDepthStencilView(Depth, null, _dsv.Cpu(1));
    }

    public int Width { get; }

    public int Height { get; }

    public ID3D12Resource MsaaColor { get; }

    public ID3D12Resource MsaaDepth { get; }

    public ID3D12Resource Hdr { get; }

    public ID3D12Resource Id { get; }

    public ID3D12Resource NormalDepth { get; }

    public ID3D12Resource Depth { get; }

    public ID3D12Resource Output { get; }

    public CpuDescriptorHandle MsaaRtv => _rtv.Cpu(0);

    public CpuDescriptorHandle HdrRtv => _rtv.Cpu(1);

    public CpuDescriptorHandle IdRtv => _rtv.Cpu(2);

    public CpuDescriptorHandle NormalDepthRtv => _rtv.Cpu(3);

    public CpuDescriptorHandle OutputRtv => _rtv.Cpu(4);

    public CpuDescriptorHandle MsaaDsv => _dsv.Cpu(0);

    public CpuDescriptorHandle DepthDsv => _dsv.Cpu(1);

    public long LastUse { get; set; }

    public void Dispose()
    {
        MsaaColor.Dispose();
        MsaaDepth.Dispose();
        Hdr.Dispose();
        Id.Dispose();
        NormalDepth.Dispose();
        Depth.Dispose();
        Output.Dispose();
        _rtv.Dispose();
        _dsv.Dispose();
    }
}

/// <summary>A CPU-side external (OpenUSD Storm) frame to upload.</summary>
/// <param name="Serial">Increases with every new frame.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Pixels">Premultiplied linear RGBA16F pixels (rows top-down, tightly packed), or <see langword="null"/>.</param>
/// <param name="SharedHandle">An NT handle of a shared D3D12 RGBA16F texture, or 0.</param>
internal sealed record ExternalFrameData(long Serial, int Width, int Height, ReadOnlyMemory<byte>? Pixels, nint SharedHandle);

/// <summary>Everything one frame (or offline tile) needs besides the scene.</summary>
internal sealed record FrameInputs
{
    public required FrameView View { get; init; }

    /// <summary>Gets the full view the shadow cascades are fitted to (the tile's parent view for offline tiles).</summary>
    public required FrameView CascadeView { get; init; }

    public required double TimeCode { get; init; }

    public required Viewport3DSettings Settings { get; init; }

    public required EnvironmentPreset Environment { get; init; }

    public bool TransparentBackground { get; init; }

    public bool ShowGrid { get; init; }

    public IReadOnlyList<string> Selection { get; init; } = [];

    public GizmoOverlay? Gizmo { get; init; }

    /// <summary>Gets the camera the gizmo and grid scale are derived from.</summary>
    public CameraState? Camera { get; init; }

    public SizeD GizmoViewport { get; init; }

    public ExternalFrameData? External { get; init; }

    /// <summary>Gets the part of <see cref="External"/> that the view shows (offset, size): a tile of a large export is a part of it.</summary>
    public Vector4 ExternalRect { get; init; } = new(0f, 0f, 1f, 1f);

    public Vector4 SelectionColor { get; init; } = new(0f, 0.188f, 0.658f, 1f);

    /// <summary>Gets how the frame is path traced (Raytracer backend or Photoreal), or <see langword="null"/> for PBR.</summary>
    public Raytracing.PathTraceOptions? PathTrace { get; init; }
}

/// <summary>A raw ID-buffer sample.</summary>
/// <param name="Id">The ID (0 = background).</param>
/// <param name="Normal">The world normal.</param>
/// <param name="ViewDepth">The view depth along the camera forward axis.</param>
internal readonly record struct IdSample(uint Id, Vector3 Normal, float ViewDepth);
