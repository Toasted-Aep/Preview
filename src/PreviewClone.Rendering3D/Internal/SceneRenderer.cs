using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering3D.Raytracing;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>
/// The D3D12 forward renderer of one viewport on one device generation: GPU scene caches (reused per object instance, so a
/// <see cref="SceneChange"/> only uploads what changed), image-based lighting, cascaded shadows, the MSAA colour pass, the
/// ID pass, splats, volumes, external (Storm) frames, output, selection outline and gizmo overlay.
/// </summary>
internal sealed class SceneRenderer : IDisposable
{
    private const int TextureSlots = 7;
    private readonly GpuContext _ctx;
    private readonly TextureDecoder _decoder;
    private readonly ILogger _logger;
    private readonly Dictionary<SceneMesh, MeshGpu> _meshes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SceneSplatCloud, SplatCloudGpu> _splats = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SceneVolume, VolumeGpu> _volumes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(string Key, bool Srgb), TextureGpu> _textures = [];
    private readonly Dictionary<EnvironmentPreset, EnvironmentMaps> _environments = [];
    private readonly DomeEnvironmentCache _domes;
    private (EnvironmentPreset Preset, DomeEnvironment Domes, EnvironmentMaps Maps)? _domeEnvironment;
    private readonly List<FrameTargets> _targets = [];
    private readonly List<DrawItem> _draws = [];
    private readonly List<SceneSplatCloud> _visibleClouds = [];
    private readonly List<SceneVolume> _visibleVolumes = [];
    private readonly List<ScenePbrMaterial> _materials = [];
    private readonly SplatRenderer _splatRenderer;
    private readonly ID3D12Resource _identityInstance;
    private readonly ID3D12Resource _dummyBuffer;
    private ID3D12Resource? _materialBuffer;
    private readonly List<DescriptorBlock> _materialTables = [];
    private int _materialStamp = -1;
    private bool _materialsDirty = true;
    private ID3D12Resource? _brdfLut;
    private ID3D12Resource? _shadowMap;
    private DescriptorBlock? _shadowDsv;
    private ID3D12Resource? _external;
    private long _externalSerial = -1;
    private SceneSnapshot? _snapshot;
    private PreparedScene? _prepared;
    private long _version = -1;
    private long _useCounter;
    private PathTracer? _tracer;

    public SceneRenderer(GpuContext ctx, TextureDecoder decoder, ILogger logger)
    {
        _ctx = ctx;
        _decoder = decoder;
        _domes = new DomeEnvironmentCache(decoder);
        _logger = logger;
        _splatRenderer = new SplatRenderer(ctx);
        var list = ctx.BeginImmediate();
        _identityInstance = Gpu.CreateBuffer<Matrix4x4>(ctx.Device, list, ctx.Uploads, [Matrix4x4.Identity], Gpu.ReadState, "PreviewClone identity instance");
        _dummyBuffer = Gpu.CreateBuffer<Vector4>(ctx.Device, list, ctx.Uploads, [Vector4.Zero, Vector4.Zero, Vector4.Zero, Vector4.Zero], Gpu.ReadState, "PreviewClone dummy buffer");
        ctx.ExecuteImmediate();
    }

    public GpuContext Context => _ctx;

    public SplatRenderer Splats => _splatRenderer;

    /// <summary>Returns the uploaded GPU geometry of a mesh instance, if any (tests and diagnostics).</summary>
    public bool TryGetMeshGpu(SceneMesh mesh, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out MeshGpu? gpu) => _meshes.TryGetValue(mesh, out gpu);

    public SceneSnapshot? Snapshot => _snapshot;

    public IReadOnlyList<DrawItem> Draws => _draws;

    public IReadOnlyList<SceneSplatCloud> VisibleClouds => _visibleClouds;

    public IReadOnlyList<SceneVolume> VisibleVolumes => _visibleVolumes;

    public int ShadowMapSize => _ctx.IsWarp ? 1024 : 2048;

    /// <summary>Gets whether the last path-traced frame reached its sample target (no further redraws are needed).</summary>
    public bool PathTraceConverged { get; private set; } = true;

    /// <summary>Gets the path tracer of this device generation (created on first use).</summary>
    public PathTracer Tracer => _tracer ??= new PathTracer(_ctx);

    /// <summary>Switches to a scene version (draw lists are rebuilt; GPU objects are reused per object instance).</summary>
    public void UseScene(SceneSnapshot? snapshot, long version, PreparedScene? prepared)
    {
        if (version == _version)
        {
            _prepared ??= prepared;
            return;
        }

        _version = version;
        _snapshot = snapshot;
        _prepared = prepared;
        _materialsDirty = true;
        _draws.Clear();
        _visibleClouds.Clear();
        _visibleVolumes.Clear();
        _materials.Clear();
        if (snapshot is null)
        {
            _materials.Add(ScenePbrMaterial.Default);
            return;
        }

        var slots = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var mesh in snapshot.Meshes)
        {
            if (mesh.Indices.Length == 0 || !snapshot.IsEffectivelyVisible(mesh.PrimPath))
            {
                continue;
            }

            var prim = snapshot.FindPrim(mesh.PrimPath);
            foreach (var part in mesh.Parts)
            {
                if (part.IndexCount == 0)
                {
                    continue;
                }

                var path = part.MaterialPath ?? prim?.MaterialBindingPath;
                var material = path is null ? null : snapshot.FindMaterial(path);
                var resolved = material ?? ScenePbrMaterial.Default;
                if (!slots.TryGetValue(resolved.Path, out var slot))
                {
                    slot = _materials.Count;
                    slots[resolved.Path] = slot;
                    _materials.Add(resolved);
                }

                _draws.Add(new DrawItem((uint)_draws.Count + 1, mesh, part, path, resolved, material is null && mesh.Colors is not null, slot));
            }
        }

        _visibleClouds.AddRange(snapshot.SplatClouds.Where(c => c.Count > 0 && snapshot.IsEffectivelyVisible(c.PrimPath)));
        _visibleVolumes.AddRange(snapshot.Volumes.Where(v => v.Dimensions.IsValid && snapshot.IsEffectivelyVisible(v.PrimPath)));
        if (_materials.Count == 0)
        {
            _materials.Add(ScenePbrMaterial.Default);
        }

        Trim(_meshes, snapshot.Meshes);
        Trim(_splats, snapshot.SplatClouds);
        Trim(_volumes, snapshot.Volumes);
    }

    /// <summary>Maps an ID-buffer value to its draw or splat cloud.</summary>
    public (DrawItem? Draw, SceneSplatCloud? Cloud) ResolveId(uint id)
    {
        if (id == 0)
        {
            return (null, null);
        }

        if (id <= _draws.Count)
        {
            return (_draws[(int)id - 1], null);
        }

        var cloud = (int)(id - _draws.Count - 1);
        return cloud < _visibleClouds.Count ? (null, _visibleClouds[cloud]) : (null, null);
    }

    /// <summary>Returns whether every texture of the scene has been decoded (or failed).</summary>
    public IEnumerable<Task> PendingTextureTasks()
    {
        foreach (var (_, texture, srgb) in _materials.SelectMany(MaterialSlots.Bound))
        {
            yield return _decoder.Start(texture, srgb);
        }

        foreach (var light in _snapshot is null ? [] : DomeEnvironment.TexturedDomes(_snapshot))
        {
            yield return _decoder.Start(light.DomeTexture!, DomeEnvironment.IsSrgb(light.DomeTexture!));
        }
    }

    /// <summary>Gets the targets for a size (a small LRU cache).</summary>
    public FrameTargets Targets(int width, int height)
    {
        var targets = _targets.FirstOrDefault(t => t.Width == width && t.Height == height);
        if (targets is null)
        {
            if (_targets.Count >= 3)
            {
                var oldest = _targets.MinBy(static t => t.LastUse)!;
                _targets.Remove(oldest);
                _ctx.Timeline.Release(oldest);
            }

            targets = new FrameTargets(_ctx, width, height);
            _targets.Add(targets);
        }

        targets.LastUse = ++_useCounter;
        return targets;
    }

    /// <summary>Records one frame into <paramref name="output"/> (a render target in <see cref="ResourceStates.RenderTarget"/>).</summary>
    public void Record(ID3D12GraphicsCommandList list, FrameInputs f, FrameTargets targets, CpuDescriptorHandle output, bool blendOutput, bool overlays)
    {
        var plan = Prepare(list, f, targets);
        var traced = f.PathTrace is { } trace ? TracePass(list, f, trace, plan, targets) : null;
        if (traced is null)
        {
            RecordShadows(list, plan);
        }

        _splatRenderer.Prepare(list, plan.Splats, plan.FrameConstants);

        // Main MSAA colour pass.
        BindFrame(list, plan, targets.Width, targets.Height);
        list.OMSetRenderTargets(targets.MsaaRtv, targets.MsaaDsv);
        list.ClearRenderTargetView(targets.MsaaRtv, new Color4(0, 0, 0, 0));
        list.ClearDepthStencilView(targets.MsaaDsv, ClearFlags.Depth, 0f, 0);
        if (!f.TransparentBackground)
        {
            DrawFullscreen(list, PipelineId.Sky);
        }

        var external = traced is null && f.External is not null && _external is not null;
        if (traced is not null)
        {
            // Path-traced radiance and primary-hit depth replace the sky and the meshes; grid and splats composite on top.
            Tracer.Composite(list, traced);
            list.SetGraphicsRootShaderResourceView(Root.Srv0, _identityInstance.GPUVirtualAddress);
            list.SetGraphicsRootShaderResourceView(Root.Srv1, plan.Lights);
        }
        else if (external)
        {
            DrawFullscreen(list, PipelineId.External);
            DrawMeshes(list, plan.Opaque, plan, static (blend, cull) => blend == BlendKind.Cutout ? (PipelineId.MeshDepthCutout, cull) : (PipelineId.MeshDepth, cull));
        }
        else
        {
            DrawMeshes(list, plan.Opaque, plan, static (_, cull) => (PipelineId.MeshMain, cull));
        }

        if (f.ShowGrid)
        {
            DrawFullscreen(list, PipelineId.Grid);
        }

        _splatRenderer.Draw(list, PipelineId.Splat);
        list.SetGraphicsRootShaderResourceView(Root.Srv1, plan.Lights);
        if (!external && traced is null)
        {
            DrawMeshes(list, plan.Transparent, plan, static (_, cull) => (PipelineId.MeshBlend, cull));
        }

        // Resolve into the single-sample HDR target.
        list.ResourceBarrierTransition(targets.MsaaColor, ResourceStates.RenderTarget, ResourceStates.ResolveSource);
        list.ResourceBarrierTransition(targets.Hdr, ResourceStates.AllShaderResource, ResourceStates.ResolveDest);
        list.ResolveSubresource(targets.Hdr, 0, targets.MsaaColor, 0, GpuContext.HdrFormat);
        list.ResourceBarrierTransition(targets.MsaaColor, ResourceStates.ResolveSource, ResourceStates.RenderTarget);
        list.ResourceBarrierTransition(targets.Hdr, ResourceStates.ResolveDest, ResourceStates.RenderTarget);

        RecordIdPass(list, plan, targets, null);

        // Volumes are ray-marched over the resolved image, stopping at the ID pass depth.
        list.OMSetRenderTargets(targets.HdrRtv, null);
        if (!external && traced is null)
        {
            foreach (var volume in plan.Volumes)
            {
                list.SetPipelineState(_ctx.Pipeline(PipelineId.Volume));
                list.SetGraphicsRoot32BitConstants(Root.Constants, volume.Constants, 0);
                list.SetGraphicsRootDescriptorTable(Root.MaterialTable, volume.Gpu.Table.Gpu());
                list.DrawInstanced(3, 1, 0, 0);
            }
        }

        list.ResourceBarrierTransition(targets.Hdr, ResourceStates.RenderTarget, ResourceStates.AllShaderResource);

        // Output (exposure, gamma) and overlays.
        list.OMSetRenderTargets(output, null);
        DrawFullscreen(list, blendOutput ? PipelineId.OutputBlend : PipelineId.OutputOpaque);
        if (overlays && plan.HasSelection)
        {
            list.SetGraphicsRootShaderResourceView(Root.Srv1, plan.SelectionMask);
            DrawFullscreen(list, PipelineId.Outline);
        }

        if (overlays && f.Gizmo is { } gizmo && f.Camera is { } camera)
        {
            var vertices = GizmoMesh.Build(gizmo, camera, f.GizmoViewport.Width > 0 ? f.GizmoViewport : new(targets.Width, targets.Height));
            if (vertices.Length > 0)
            {
                var allocation = _ctx.Uploads.Upload<GizmoVertex>(vertices, 16);
                list.SetPipelineState(_ctx.Pipeline(PipelineId.Gizmo));
                list.IASetVertexBuffers(0, new VertexBufferView(allocation.Gpu, (uint)(vertices.Length * 28), 28));
                list.DrawInstanced((uint)vertices.Length, 1, 0, 0);
            }
        }
    }

    /// <summary>Renders the ID pass with a one-pixel scissor and reads back that pixel.</summary>
    public IdSample PickPixel(FrameInputs f, int x, int y)
    {
        var list = _ctx.BeginImmediate();
        var targets = Targets(f.View.Width, f.View.Height);
        var plan = Prepare(list, f, targets);
        _splatRenderer.Prepare(list, plan.Splats, plan.FrameConstants);
        BindFrame(list, plan, targets.Width, targets.Height);
        RecordIdPass(list, plan, targets, new RectI(x, y, 1, 1));
        using var readback = _ctx.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(1024), ResourceStates.CopyDest);
        var box = new Box(x, y, 0, x + 1, y + 1, 1);
        list.ResourceBarrierTransition(targets.Id, ResourceStates.AllShaderResource, ResourceStates.CopySource);
        list.ResourceBarrierTransition(targets.NormalDepth, ResourceStates.AllShaderResource, ResourceStates.CopySource);
        var idFootprint = new PlacedSubresourceFootPrint { Offset = 0, Footprint = new SubresourceFootPrint(GpuContext.IdFormat, 1, 1, 1, 256) };
        var ndFootprint = new PlacedSubresourceFootPrint { Offset = 512, Footprint = new SubresourceFootPrint(GpuContext.NormalDepthFormat, 1, 1, 1, 256) };
        list.CopyTextureRegion(new TextureCopyLocation(readback, idFootprint), 0, 0, 0, new TextureCopyLocation(targets.Id, 0), box);
        list.CopyTextureRegion(new TextureCopyLocation(readback, ndFootprint), 0, 0, 0, new TextureCopyLocation(targets.NormalDepth, 0), box);
        list.ResourceBarrierTransition(targets.Id, ResourceStates.CopySource, ResourceStates.AllShaderResource);
        list.ResourceBarrierTransition(targets.NormalDepth, ResourceStates.CopySource, ResourceStates.AllShaderResource);
        _ctx.ExecuteImmediate();
        unsafe
        {
            var mapped = readback.Map<byte>(0);
            try
            {
                var id = *(uint*)mapped;
                var nd = *(Vector4*)(mapped + 512);
                return new IdSample(id, new Vector3(nd.X, nd.Y, nd.Z), nd.W);
            }
            finally
            {
                readback.Unmap(0);
            }
        }
    }

    /// <summary>Renders an image offline in tiles of at most 2048² (linear premultiplied RGBA16F).</summary>
    public ImageFrameBuffer RenderOffline(FrameInputs f, int width, int height, IProgress<double>? progress, CancellationToken ct)
    {
        const int tile = 2048;
        var result = ImageFrameBuffer.Create(width, height, PixelFormatKind.Rgba16Float);
        var tilesX = (width + tile - 1) / tile;
        var tilesY = (height + tile - 1) / tile;
        var done = 0;
        for (var ty = 0; ty < tilesY; ty++)
        {
            for (var tx = 0; tx < tilesX; tx++)
            {
                ct.ThrowIfCancellationRequested();
                var x0 = tx * tile;
                var y0 = ty * tile;
                var tw = Math.Min(tile, width - x0);
                var th = Math.Min(tile, height - y0);
                var projection = f.View.Projection * TileMatrix(width, height, x0, y0, tw, th);
                var tileInputs = f with
                {
                    View = new FrameView(f.View.View, projection, tw, th),
                    ExternalRect = new Vector4(x0 / (float)width, y0 / (float)height, tw / (float)width, th / (float)height),
                };
                var targets = Targets(tw, th);
                if (tileInputs.PathTrace is { } trace)
                {
                    var tileIndex = done;
                    var tileProgress = progress is null ? null : new Progress<double>(p => progress.Report((tileIndex + (0.98 * p)) / (tilesX * tilesY)));
                    AccumulateOffline(tileInputs, trace, targets, tileProgress, ct);
                }

                var list = _ctx.BeginImmediate();
                Record(list, tileInputs, targets, targets.OutputRtv, blendOutput: false, overlays: false);
                var description = targets.Output.Description;
                PlacedSubresourceFootPrint footprint;
                uint rows;
                ulong rowSize;
                ulong total;
                unsafe
                {
                    _ctx.Device.GetCopyableFootprints(description, 0, 1, 0, &footprint, &rows, &rowSize, out total);
                }

                using var readback = _ctx.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer(total), ResourceStates.CopyDest);
                list.ResourceBarrierTransition(targets.Output, ResourceStates.RenderTarget, ResourceStates.CopySource);
                list.CopyTextureRegion(new TextureCopyLocation(readback, footprint), 0, 0, 0, new TextureCopyLocation(targets.Output, 0), null);
                list.ResourceBarrierTransition(targets.Output, ResourceStates.CopySource, ResourceStates.RenderTarget);
                _ctx.ExecuteImmediate();
                unsafe
                {
                    var mapped = readback.Map<byte>(0);
                    try
                    {
                        for (var y = 0; y < th; y++)
                        {
                            new ReadOnlySpan<byte>(mapped + ((long)y * footprint.Footprint.RowPitch), tw * 8).CopyTo(result.GetRow(y0 + y).Slice(x0 * 8, tw * 8));
                        }
                    }
                    finally
                    {
                        readback.Unmap(0);
                    }
                }

                progress?.Report(++done / (double)(tilesX * tilesY));
            }
        }

        return result;
    }

    public void Dispose()
    {
        // The owner releases this object through the timeline (or after the device is idle), so disposal is immediate here.
        foreach (var mesh in _meshes.Values)
        {
            mesh.Dispose();
        }

        foreach (var splat in _splats.Values)
        {
            splat.Dispose();
        }

        foreach (var volume in _volumes.Values)
        {
            volume.Dispose();
        }

        foreach (var texture in _textures.Values)
        {
            texture.Dispose();
        }

        foreach (var environment in _environments.Values)
        {
            environment.Dispose();
        }

        _domeEnvironment?.Maps.Dispose();

        foreach (var targets in _targets)
        {
            targets.Dispose();
        }

        foreach (var table in _materialTables)
        {
            table.Dispose();
        }

        _tracer?.Dispose();
        _splatRenderer.Dispose();
        _identityInstance.Dispose();
        _dummyBuffer.Dispose();
        _materialBuffer?.Dispose();
        _brdfLut?.Dispose();
        _shadowMap?.Dispose();
        _shadowDsv?.Dispose();
        _external?.Dispose();
    }

    /// <summary>The row-vector matrix mapping full-image clip space to a tile's clip space.</summary>
    public static Matrix4x4 TileMatrix(int width, int height, int x0, int y0, int tileWidth, int tileHeight)
    {
        var left = (2f * x0 / width) - 1f;
        var right = (2f * (x0 + tileWidth) / width) - 1f;
        var top = 1f - (2f * y0 / height);
        var bottom = 1f - (2f * (y0 + tileHeight) / height);
        var sx = 2f / (right - left);
        var sy = 2f / (top - bottom);
        var cx = (left + right) * 0.5f;
        var cy = (top + bottom) * 0.5f;
        return new Matrix4x4(sx, 0, 0, 0, 0, sy, 0, 0, 0, 0, 1, 0, -cx * sx, -cy * sy, 0, 1);
    }

    // ------------------------------------------------------------------ path tracing (Raytracing/)

    private PathTracer.Accumulation TracePass(ID3D12GraphicsCommandList list, FrameInputs f, PathTraceOptions trace, FramePlan plan, FrameTargets targets)
    {
        var tracer = Tracer;
        var target = tracer.Target(targets.Width, targets.Height, trace.Offline);
        if (!trace.Offline)
        {
            if (target.Samples < trace.TargetSamples || !trace.Progressive || tracer.HasChanged(target, f, trace, Stamp))
            {
                tracer.Trace(list, target, f, trace, BuildPathTraceScene(plan, f.TimeCode), 1);
            }

            PathTraceConverged = trace.Progressive && target.Samples >= trace.TargetSamples;
            _ctx.Bind(list);
        }

        return target;
    }

    /// <summary>Accumulates an offline tile with DXR in bounded batches, or with the managed tracer, before it is recorded.</summary>
    private void AccumulateOffline(FrameInputs f, PathTraceOptions trace, FrameTargets targets, IProgress<double>? progress, CancellationToken ct)
    {
        var tracer = Tracer;
        var target = tracer.Target(targets.Width, targets.Height, offline: true);
        if (trace.UseCpu)
        {
            var list = _ctx.BeginImmediate();
            var scene = BuildPathTraceScene(Prepare(list, f, targets), f.TimeCode);
            _ctx.ExecuteImmediate();
            var (radiance, depth) = CpuPathTracer.Render(scene, f, trace, progress, ct);
            list = _ctx.BeginImmediate();
            tracer.Upload(list, target, radiance, depth);
            _ctx.ExecuteImmediate();
            return;
        }

        var pixels = (long)targets.Width * targets.Height;
        var budget = _ctx.IsWarp ? 1L << 16 : 1L << 22;
        var batch = (int)Math.Clamp(budget / Math.Max(1L, pixels), 1L, 64L);
        var done = 0;
        while (done < trace.TargetSamples)
        {
            ct.ThrowIfCancellationRequested();
            var list = _ctx.BeginImmediate();
            var plan = Prepare(list, f, targets);
            var samples = Math.Min(batch, trace.TargetSamples - done);
            tracer.Trace(list, target, f, trace, BuildPathTraceScene(plan, f.TimeCode), samples, reset: done == 0);
            _ctx.ExecuteImmediate();
            done += samples;
            progress?.Report(done / (double)trace.TargetSamples);
        }
    }

    private (long Version, int Materials, DomeEnvironment? Domes) Stamp => (_version, _materialStamp, _domes.Current);

    private PathTraceScene BuildPathTraceScene(FramePlan plan, double time)
    {
        var draws = new List<PathTraceDraw>(plan.Opaque.Count + plan.Transparent.Count);
        foreach (var (draw, gpu, world, _, _) in plan.Opaque.Concat(plan.Transparent))
        {
            draws.Add(new PathTraceDraw(draw, gpu, world));
        }

        var volumes = new List<PathTraceVolume>();
        foreach (var volume in _visibleVolumes)
        {
            if (_volumes.TryGetValue(volume, out var gpu) && _snapshot is { } snapshot
                && Matrix4x4.Invert(volume.WorldFromIndex * snapshot.Transforms.GetWorld(volume.PrimPath, time), out var indexFromWorld))
            {
                volumes.Add(new PathTraceVolume(volume, gpu, indexFromWorld));
            }
        }

        return new PathTraceScene
        {
            Snapshot = _snapshot,
            Stamp = Stamp,
            Draws = draws,
            Volumes = volumes,
            MaterialBuffer = _materialBuffer!,
            MaterialTables = [.. _materialTables.Select(static t => t.Start)],
            Materials = [.. _materials],
            Decoder = _decoder,
            Domes = _domes.Get(_snapshot, time),
        };
    }

    // ------------------------------------------------------------------ frame preparation

    private sealed class FramePlan
    {
        public ulong FrameConstants;
        public ulong Lights;
        public ulong Sh;
        public ulong SelectionMask;
        public bool HasSelection;
        public DescriptorBlock FrameTable = null!;
        public List<(DrawItem Draw, MeshGpu Gpu, Matrix4x4 World, uint Flags, CullMode Cull)> Opaque = [];
        public List<(DrawItem Draw, MeshGpu Gpu, Matrix4x4 World, uint Flags, CullMode Cull)> Transparent = [];
        public List<SplatDraw> Splats = [];
        public List<(VolumeGpu Gpu, VolumeConstantsData Constants)> Volumes = [];
        public Matrix4x4[]? Cascades;
    }

    private FramePlan Prepare(ID3D12GraphicsCommandList list, FrameInputs f, FrameTargets targets)
    {
        _ctx.Bind(list);
        list.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        var domes = _domes.Get(_snapshot, f.TimeCode);
        var environment = EnsureEnvironment(list, f.Environment, domes);
        EnsureSceneGpu(list);
        if (f.External is { } external)
        {
            UpdateExternal(list, external);
        }

        var plan = new FramePlan();
        var snapshot = _snapshot;
        var time = f.TimeCode;
        var worlds = new Dictionary<SceneMesh, Matrix4x4>(ReferenceEqualityComparer.Instance);
        var transparentDepth = new List<float>();
        foreach (var draw in _draws)
        {
            if (!_meshes.TryGetValue(draw.Mesh, out var gpu))
            {
                continue;
            }

            if (!worlds.TryGetValue(draw.Mesh, out var world))
            {
                world = snapshot!.Transforms.GetWorld(draw.Mesh.PrimPath, time);
                worlds[draw.Mesh] = world;
            }

            var mirrored = world.GetDeterminant() < 0f;
            var flags = (draw.Mesh.DoubleSided ? 1u : 0u) | (mirrored ? 2u : 0u) | (draw.VertexColor ? 4u : 0u);
            var cull = draw.Mesh.DoubleSided ? CullMode.None : mirrored ? CullMode.Front : CullMode.Back;
            var entry = (draw, gpu, world, flags, cull);
            if (draw.Blend == BlendKind.Transparent)
            {
                plan.Transparent.Add(entry);
                transparentDepth.Add(Vector3.Dot(draw.Mesh.Bounds.Transform(world).Center - f.View.CameraPosition, f.View.Forward));
            }
            else
            {
                plan.Opaque.Add(entry);
            }
        }

        // Back to front, per draw.
        var order = Enumerable.Range(0, plan.Transparent.Count).OrderByDescending(i => transparentDepth[i]).ToArray();
        plan.Transparent = [.. order.Select(i => plan.Transparent[i])];

        for (var i = 0; i < _visibleClouds.Count; i++)
        {
            if (_splats.TryGetValue(_visibleClouds[i], out var cloud))
            {
                plan.Splats.Add(new SplatDraw(cloud, snapshot!.Transforms.GetWorld(_visibleClouds[i].PrimPath, time), (uint)(_draws.Count + 1 + i)));
            }
        }

        foreach (var volume in _visibleVolumes)
        {
            if (_volumes.TryGetValue(volume, out var gpu))
            {
                var world = volume.WorldFromIndex * snapshot!.Transforms.GetWorld(volume.PrimPath, time);
                if (Matrix4x4.Invert(world, out var indexFromWorld))
                {
                    var d = volume.Dimensions;
                    var m = volume.Material;
                    plan.Volumes.Add((gpu, new VolumeConstantsData
                    {
                        IndexFromWorld = indexFromWorld,
                        Dims = new Vector4(d.X, d.Y, d.Z, m.DensityScale),
                        Albedo = new Vector4(m.Albedo, gpu.Emission is not null ? 1f : 0f),
                        Emission = new Vector4(m.Emission, double.IsFinite(time) ? (float)(time % 97.0) : 0f), // static stages use NaN (Default): a NaN jitter seed made every sample miss
                    }));
                }
            }
        }

        var lights = Lighting.Build(snapshot, time, f.Environment, f.CascadeView, domes);
        if (lights.ShadowDirection is { } shine && plan.Opaque.Count > 0)
        {
            var bounds = snapshot?.ComputeWorldBounds(time) ?? BoundingBox3D.Empty;
            if (ShadowCascades.Compute(f.CascadeView, shine, bounds, ShadowMapSize) is { } cascades)
            {
                plan.Cascades = cascades.ViewProjections;
                EnsureShadowMap();
                FillConstants(f, environment, lights, plan, cascades.Splits, targets);
            }
        }

        if (plan.Cascades is null)
        {
            FillConstants(f, environment, lights, plan, Vector3.Zero, targets);
        }

        plan.Lights = lights.Lights.Count > 0 ? _ctx.Uploads.Upload<LightData>(CollectionsMarshal.AsSpan(lights.Lights), 16).Gpu : _dummyBuffer.GPUVirtualAddress;
        plan.Sh = environment.Sh.GPUVirtualAddress;

        // Frame table: t0 specular cube, t1 BRDF LUT, t2 shadow map, t4 normal+depth, t5 IDs, t6 HDR, t7 external frame.
        var device = _ctx.Device;
        var table = _ctx.Transient(16);
        environment.WriteSpecularSrv(device, table.Cpu(0));
        device.CreateShaderResourceView(_brdfLut, Gpu.Texture2DSrv(Format.R16G16_Float, 1), table.Cpu(1));
        if (_shadowMap is not null)
        {
            device.CreateShaderResourceView(_shadowMap, Gpu.Texture2DArraySrv(Format.R32_Float, ShadowCascades.Count, 0, 1), table.Cpu(2));
        }
        else
        {
            device.CreateShaderResourceView(null, Gpu.Texture2DArraySrv(Format.R32_Float, ShadowCascades.Count, 0, 1), table.Cpu(2));
        }

        device.CreateShaderResourceView(targets.NormalDepth, Gpu.Texture2DSrv(GpuContext.NormalDepthFormat, 1), table.Cpu(4));
        device.CreateShaderResourceView(targets.Id, Gpu.Texture2DSrv(GpuContext.IdFormat, 1), table.Cpu(5));
        device.CreateShaderResourceView(targets.Hdr, Gpu.Texture2DSrv(GpuContext.HdrFormat, 1), table.Cpu(6));
        device.CreateShaderResourceView(_external, Gpu.Texture2DSrv(GpuContext.HdrFormat, 1), table.Cpu(7));
        plan.FrameTable = table;
        return plan;
    }

    private void FillConstants(FrameInputs f, EnvironmentMaps environment, LightPlan lights, FramePlan plan, Vector3 splits, FrameTargets targets)
    {
        var view = f.View;
        var up = _snapshot?.StageInfo.UpAxis ?? UpAxis.Y;
        var distance = f.Camera?.Distance ?? view.CameraPosition.Length();
        var spacing = MathF.Pow(10f, MathF.Floor(MathF.Log10(MathF.Max(distance, 1e-4f) / 3f)));
        var (backgroundScale, backgroundMip) = Lighting.Background(f.Environment);
        var cascades = plan.Cascades;
        var gamma = Math.Clamp(f.Settings.Gamma, 0.1, 10.0);
        var selectionLength = _draws.Count + _visibleClouds.Count + 1;
        var constants = new FrameConstantsData
        {
            View = view.View,
            Proj = view.Projection,
            ViewProj = view.ViewProjection,
            RayFromNdc = view.RayFromNdc,
            EnvFromWorld = Lighting.EnvFromWorld(up),
            Shadow0 = cascades?[0] ?? Matrix4x4.Identity,
            Shadow1 = cascades?[1] ?? Matrix4x4.Identity,
            Shadow2 = cascades?[2] ?? Matrix4x4.Identity,
            CameraPos = new Vector4(view.CameraPosition, view.Near),
            CameraForward = new Vector4(view.Forward, float.IsFinite(view.Far) ? view.Far : 1e30f),
            Viewport = new Vector4(targets.Width, targets.Height, 1f / targets.Width, 1f / targets.Height),
            ExternalRect = f.ExternalRect,
            ShadowSplits = new Vector4(splits, 1f / ShadowMapSize),
            Ambient = new Vector4(lights.Ambient, EnvironmentMaps.SpecularMips),
            Background = new Vector4(backgroundScale, backgroundMip),
            Exposure = new Vector4(MathF.Pow(2f, (float)f.Settings.Exposure), (float)(2.2 / gamma), f.TransparentBackground ? 1f : 0f, double.IsFinite(f.TimeCode) ? (float)f.TimeCode : 0f),
            Up = new Vector4(up == UpAxis.Z ? Vector3.UnitZ : Vector3.UnitY, spacing),
            Grid = new Vector4(MathF.Max(distance * 8f, spacing * 60f), 1f, distance, 0f),
            Selection = f.SelectionColor,
            KeyLight = lights.KeyTowards,
            KeyRadiance = new Vector4(lights.KeyIrradiance, 0f),
            LightCount = (uint)lights.Lights.Count,
            Flags = (cascades is not null ? 1u : 0u) | (f.TransparentBackground ? 2u : 0u),
            Preset = (uint)f.Environment,
            SelectionLength = (uint)selectionLength,
            Focal = new Vector4(view.Focal, 0f, 0f),
            TanBounds = view.TanBounds,
        };
        plan.FrameConstants = _ctx.Uploads.UploadValue(constants).Gpu;

        var mask = new uint[selectionLength];
        foreach (var selected in f.Selection)
        {
            foreach (var draw in _draws)
            {
                if (ScenePath.IsDescendantOf(draw.Mesh.PrimPath, selected, includeSelf: true)
                    || string.Equals(draw.Part.SubsetPath, selected, StringComparison.Ordinal)
                    || string.Equals(draw.MaterialPath, selected, StringComparison.Ordinal))
                {
                    mask[draw.Id] = 1;
                    plan.HasSelection = true;
                }
            }

            for (var i = 0; i < _visibleClouds.Count; i++)
            {
                if (ScenePath.IsDescendantOf(_visibleClouds[i].PrimPath, selected, includeSelf: true))
                {
                    mask[_draws.Count + 1 + i] = 1;
                    plan.HasSelection = true;
                }
            }
        }

        plan.SelectionMask = _ctx.Uploads.Upload<uint>(mask, 16).Gpu;
    }

    private void BindFrame(ID3D12GraphicsCommandList list, FramePlan plan, int width, int height)
    {
        _ctx.Bind(list);
        list.SetGraphicsRootConstantBufferView(Root.Frame, plan.FrameConstants);
        list.SetComputeRootConstantBufferView(Root.Frame, plan.FrameConstants);
        list.SetGraphicsRootDescriptorTable(Root.FrameTable, plan.FrameTable.Gpu());
        list.SetGraphicsRootShaderResourceView(Root.Srv0, _identityInstance.GPUVirtualAddress);
        list.SetGraphicsRootShaderResourceView(Root.Srv1, plan.Lights);
        list.SetGraphicsRootShaderResourceView(Root.Srv2, plan.Sh);
        list.SetGraphicsRootConstantBufferView(Root.Material, _materialBuffer!.GPUVirtualAddress);
        list.SetGraphicsRootDescriptorTable(Root.MaterialTable, _materialTables[0].Gpu());
        list.RSSetViewport(0, 0, width, height, 0, 1);
        list.RSSetScissorRect(width, height);
        list.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
    }

    private void DrawFullscreen(ID3D12GraphicsCommandList list, PipelineId pipeline)
    {
        list.SetPipelineState(_ctx.Pipeline(pipeline));
        list.DrawInstanced(3, 1, 0, 0);
    }

    private void DrawMeshes(
        ID3D12GraphicsCommandList list,
        List<(DrawItem Draw, MeshGpu Gpu, Matrix4x4 World, uint Flags, CullMode Cull)> draws,
        FramePlan plan,
        Func<BlendKind, CullMode, (PipelineId, CullMode)> pipeline,
        uint cascade = 0)
    {
        ID3D12PipelineState? current = null;
        foreach (var (draw, gpu, world, flags, cull) in draws)
        {
            var (id, mode) = pipeline(draw.Blend, cull);
            var state = _ctx.Pipeline(id, mode);
            if (!ReferenceEquals(state, current))
            {
                list.SetPipelineState(state);
                current = state;
            }

            list.SetGraphicsRoot32BitConstants(Root.Constants, new MeshDrawConstants { World = world, DrawId = draw.Id, Flags = flags, Cascade = cascade }, 0);
            list.SetGraphicsRootConstantBufferView(Root.Material, _materialBuffer!.GPUVirtualAddress + ((ulong)draw.MaterialSlot * 768));
            list.SetGraphicsRootDescriptorTable(Root.MaterialTable, _materialTables[draw.MaterialSlot].Gpu());
            list.SetGraphicsRootShaderResourceView(Root.Srv0, gpu.Instances?.GPUVirtualAddress ?? _identityInstance.GPUVirtualAddress);
            list.IASetVertexBuffers(0, gpu.VertexView);
            list.IASetIndexBuffer(gpu.IndexView);
            list.DrawIndexedInstanced((uint)draw.Part.IndexCount, (uint)gpu.InstanceCount, (uint)draw.Part.StartIndex, 0, 0);
        }
    }

    private void RecordShadows(ID3D12GraphicsCommandList list, FramePlan plan)
    {
        if (plan.Cascades is null || _shadowMap is null)
        {
            return;
        }

        BindFrame(list, plan, ShadowMapSize, ShadowMapSize);
        list.ResourceBarrierTransition(_shadowMap, ResourceStates.AllShaderResource, ResourceStates.DepthWrite);
        for (var cascade = 0; cascade < ShadowCascades.Count; cascade++)
        {
            var dsv = _shadowDsv!.Cpu(cascade);
            list.OMSetRenderTargets(0, default(CpuDescriptorHandle), dsv);
            list.ClearDepthStencilView(dsv, ClearFlags.Depth, 1f, 0);
            DrawMeshes(list, plan.Opaque, plan, static (blend, _) => (blend == BlendKind.Cutout ? PipelineId.ShadowCutout : PipelineId.Shadow, CullMode.None), (uint)cascade);
        }

        list.ResourceBarrierTransition(_shadowMap, ResourceStates.DepthWrite, ResourceStates.AllShaderResource);
    }

    private void RecordIdPass(ID3D12GraphicsCommandList list, FramePlan plan, FrameTargets targets, RectI? scissor)
    {
        BindFrame(list, plan, targets.Width, targets.Height);
        if (scissor is { } rect)
        {
            list.RSSetScissorRect(rect);
        }

        list.ResourceBarrierTransition(targets.Id, ResourceStates.AllShaderResource, ResourceStates.RenderTarget);
        list.ResourceBarrierTransition(targets.NormalDepth, ResourceStates.AllShaderResource, ResourceStates.RenderTarget);
        list.OMSetRenderTargets([targets.IdRtv, targets.NormalDepthRtv], targets.DepthDsv);
        list.ClearRenderTargetView(targets.IdRtv, new Color4(0, 0, 0, 0));
        list.ClearRenderTargetView(targets.NormalDepthRtv, new Color4(0, 0, 0, 0));
        list.ClearDepthStencilView(targets.DepthDsv, ClearFlags.Depth, 0f, 0);
        DrawMeshes(list, plan.Opaque, plan, static (_, cull) => (PipelineId.MeshId, cull));
        DrawMeshes(list, plan.Transparent, plan, static (_, cull) => (PipelineId.MeshId, cull));
        _splatRenderer.Draw(list, PipelineId.SplatId);
        list.ResourceBarrierTransition(targets.Id, ResourceStates.RenderTarget, ResourceStates.AllShaderResource);
        list.ResourceBarrierTransition(targets.NormalDepth, ResourceStates.RenderTarget, ResourceStates.AllShaderResource);
        list.RSSetScissorRect(targets.Width, targets.Height);
    }

    // ------------------------------------------------------------------ GPU resources

    private EnvironmentMaps EnsureEnvironment(ID3D12GraphicsCommandList list, EnvironmentPreset preset, DomeEnvironment? domes)
    {
        _brdfLut ??= EnvironmentMaps.CreateBrdfLut(_ctx, list);
        if (_domeEnvironment is { } current && (current.Domes != domes || current.Preset != preset))
        {
            _ctx.Timeline.Release(current.Maps);
            _domeEnvironment = null;
        }

        if (domes is not null)
        {
            _domeEnvironment ??= (preset, domes, EnvironmentMaps.Create(_ctx, list, preset, domes));
            return _domeEnvironment.Value.Maps;
        }

        if (!_environments.TryGetValue(preset, out var environment))
        {
            environment = EnvironmentMaps.Create(_ctx, list, preset);
            _environments[preset] = environment;
        }

        return environment;
    }

    private void EnsureShadowMap()
    {
        if (_shadowMap is not null)
        {
            return;
        }

        var size = ShadowMapSize;
        _shadowMap = Gpu.CreateTexture2D(_ctx.Device, Format.R32_Typeless, size, size, ShadowCascades.Count, 1, ResourceFlags.AllowDepthStencil, ResourceStates.AllShaderResource, "PreviewClone shadow cascades", 1, new ClearValue(Format.D32_Float, 1f, 0));
        _shadowDsv = _ctx.Dsv.Allocate(ShadowCascades.Count);
        for (var i = 0; i < ShadowCascades.Count; i++)
        {
            _ctx.Device.CreateDepthStencilView(_shadowMap, new DepthStencilViewDescription
            {
                Format = Format.D32_Float,
                ViewDimension = DepthStencilViewDimension.Texture2DArray,
                Texture2DArray = new Texture2DArrayDepthStencilView { MipSlice = 0, FirstArraySlice = (uint)i, ArraySize = 1 },
            }, _shadowDsv.Cpu(i));
        }
    }

    private void EnsureSceneGpu(ID3D12GraphicsCommandList list)
    {
        var device = _ctx.Device;
        var uploads = _ctx.Uploads;
        foreach (var draw in _draws)
        {
            var mesh = draw.Mesh;
            if (_meshes.ContainsKey(mesh))
            {
                continue;
            }

            var vertices = _prepared is not null && _prepared.TryTake<MeshVertex[]>(mesh, out var prepared) ? prepared : MeshBuilder.BuildVertices(mesh);
            var vb = Gpu.CreateBuffer<MeshVertex>(device, list, uploads, vertices, Gpu.ReadState, $"PreviewClone mesh {mesh.PrimPath}");
            var ib = Gpu.CreateBuffer<uint>(device, list, uploads, mesh.Indices, Gpu.ReadState, $"PreviewClone indices {mesh.PrimPath}");
            ID3D12Resource? instances = null;
            if (mesh.InstanceTransforms is { Count: > 0 } transforms)
            {
                instances = Gpu.CreateBuffer<Matrix4x4>(device, list, uploads, transforms.ToArray(), Gpu.ReadState, $"PreviewClone instances {mesh.PrimPath}");
            }

            _meshes[mesh] = new MeshGpu(vb, ib, instances, mesh.InstanceCount);
        }

        foreach (var cloud in _visibleClouds)
        {
            if (_splats.ContainsKey(cloud))
            {
                continue;
            }

            var (records, sh, stride) = _prepared is not null && _prepared.TryTake<(SplatRecord[], Half[], int)>(cloud, out var packed) ? packed : MeshBuilder.PackSplats(cloud);
            var recordBuffer = Gpu.CreateBuffer<SplatRecord>(device, list, uploads, records, Gpu.ReadState, $"PreviewClone splats {cloud.PrimPath}");
            var shBuffer = Gpu.CreateBuffer<Half>(device, list, uploads, sh.Length > 0 ? sh : new Half[2], Gpu.ReadState, $"PreviewClone splat SH {cloud.PrimPath}");
            _splats[cloud] = new SplatCloudGpu(recordBuffer, shBuffer, cloud.Count, cloud.ShDegree, stride);
        }

        foreach (var volume in _visibleVolumes)
        {
            if (_volumes.ContainsKey(volume))
            {
                continue;
            }

            var (density, emission) = _prepared is not null && _prepared.TryTake<(Half[], Half[]?)>(volume, out var data) ? data : PreparedScene.PrepareVolume(volume);
            var d = volume.Dimensions;
            var densityTexture = CreateVolumeTexture(list, d, density, $"PreviewClone volume {volume.PrimPath}");
            var emissionTexture = emission is null ? null : CreateVolumeTexture(list, d, emission, $"PreviewClone emission {volume.PrimPath}");
            var table = _ctx.Srv.Allocate(8);
            device.CreateShaderResourceView(densityTexture, Gpu.Texture3DSrv(Format.R16_Float), table.Cpu(0));
            device.CreateShaderResourceView(emissionTexture ?? densityTexture, Gpu.Texture3DSrv(Format.R16_Float), table.Cpu(1));
            _volumes[volume] = new VolumeGpu(densityTexture, emissionTexture, table);
        }

        EnsureMaterials(list);
    }

    private ID3D12Resource CreateVolumeTexture(ID3D12GraphicsCommandList list, VolumeDimensions d, Half[] voxels, string name)
    {
        var description = ResourceDescription.Texture3D(Format.R16_Float, (uint)d.X, (uint)d.Y, (ushort)d.Z, 1);
        var texture = _ctx.Device.CreateCommittedResource(HeapType.Default, description, ResourceStates.CopyDest);
        texture.Name = name;
        Gpu.UploadSubresources(_ctx.Device, list, _ctx.Uploads, texture, [MemoryMarshal.AsBytes(voxels.AsSpan()).ToArray()]);
        list.ResourceBarrierTransition(texture, ResourceStates.CopyDest, ResourceStates.AllShaderResource);
        return texture;
    }

    private void EnsureMaterials(ID3D12GraphicsCommandList list)
    {
        // Upload every decoded texture the materials reference; count them to know when constants must be rebuilt.
        var ready = 0;
        foreach (var (_, texture, srgb) in _materials.SelectMany(MaterialSlots.Bound))
        {
            if (Texture(list, texture, srgb) is not null)
            {
                ready++;
            }
        }

        if (!_materialsDirty && ready == _materialStamp && _materialBuffer is not null)
        {
            return;
        }

        if (_materials.Count == 0)
        {
            _materials.Add(ScenePbrMaterial.Default);
        }

        _materialsDirty = false;
        _materialStamp = ready;
        var device = _ctx.Device;
        var constants = new MaterialConstantsData[_materials.Count];
        _ctx.Timeline.Release(_materialBuffer);
        foreach (var table in _materialTables)
        {
            _ctx.Timeline.Release(table);
        }

        _materialTables.Clear();
        Span<MaterialTextureData> slots = stackalloc MaterialTextureData[TextureSlots];
        for (var m = 0; m < _materials.Count; m++)
        {
            var material = _materials[m];
            var table = _ctx.Srv.Allocate(8);
            _materialTables.Add(table);
            var mask = 0u;
            var flags = material.UseSpecularWorkflow ? 1u : 0u;
            var opacityHasAlpha = false;
            slots.Clear();
            for (var slot = 0; slot < TextureSlots; slot++)
            {
                var texture = MaterialSlots.Texture(material, slot);
                var gpu = texture is null ? null : Texture(list, texture, MaterialSlots.IsSrgb(material, texture, slot));
                if (texture is not null && gpu is not null)
                {
                    mask |= 1u << slot;
                    device.CreateShaderResourceView(gpu.Texture, Gpu.Texture2DSrv(gpu.Source.Format), table.Cpu(slot));
                    var t = texture.UvTransform.ToMatrix();
                    slots[slot] = new MaterialTextureData
                    {
                        Scale = texture.Scale,
                        Bias = texture.Bias,
                        Row0 = new Vector4(t.M11, t.M12, t.M21, t.M22),
                        Row1 = new Vector4(t.M31, t.M32, (float)texture.WrapS, (float)texture.WrapT),
                        Fallback = texture.Fallback,
                    };
                    if (slot == MaterialSlots.Opacity)
                    {
                        opacityHasAlpha = gpu.Source.HasAlpha;
                    }

                    if (slot == MaterialSlots.Normal && texture.Scale == Vector4.One && texture.Bias == Vector4.Zero)
                    {
                        flags |= 4u;
                    }
                }
                else
                {
                    Gpu.NullTexture2D(device, table.Cpu(slot));
                }
            }

            Gpu.NullTexture2D(device, table.Cpu(7));
            constants[m] = new MaterialConstantsData
            {
                BaseColor = new Vector4(material.BaseColor, material.Opacity),
                Emissive = new Vector4(material.Emissive, material.OpacityThreshold),
                Specular = new Vector4(material.SpecularColor, material.Ior),
                Params = new Vector4(material.Metallic, material.Roughness, material.Clearcoat, material.ClearcoatRoughness),
                Mask = mask,
                Flags = flags,
                Channels = MaterialSlots.PackChannels(material, opacityHasAlpha),
                Blend = (uint)(material.OpacityThreshold > 0f ? BlendKind.Cutout : material.IsTransparent ? BlendKind.Transparent : BlendKind.Opaque),
                Tex0 = slots[0],
                Tex1 = slots[1],
                Tex2 = slots[2],
                Tex3 = slots[3],
                Tex4 = slots[4],
                Tex5 = slots[5],
                Tex6 = slots[6],
            };
        }

        _materialBuffer = Gpu.CreateBuffer<MaterialConstantsData>(device, list, _ctx.Uploads, constants, Gpu.ReadState, "PreviewClone materials");
        var alive = new HashSet<(string, bool)>();
        foreach (var (_, texture, srgb) in _materials.SelectMany(MaterialSlots.Bound))
        {
            alive.Add((texture.Key, srgb));
        }

        foreach (var light in _snapshot is null ? [] : DomeEnvironment.TexturedDomes(_snapshot))
        {
            alive.Add((light.DomeTexture!.Key, DomeEnvironment.IsSrgb(light.DomeTexture)));
        }

        foreach (var key in _textures.Keys.Where(k => !alive.Contains(k)).ToArray())
        {
            _ctx.Timeline.Release(_textures[key]);
            _textures.Remove(key);
        }

        _decoder.Retain(alive);
    }

    private TextureGpu? Texture(ID3D12GraphicsCommandList list, SceneTexture texture, bool srgb)
    {
        if (_textures.TryGetValue((texture.Key, srgb), out var existing))
        {
            return existing;
        }

        if (_decoder.TryGet(texture, srgb) is not { } decoded)
        {
            return null;
        }

        var resource = Gpu.CreateTexture2D(_ctx.Device, decoded.Format, decoded.Width, decoded.Height, 1, decoded.Mips.Count, ResourceFlags.None, ResourceStates.CopyDest, $"PreviewClone texture {texture.DisplayName}");
        Gpu.UploadSubresources(_ctx.Device, list, _ctx.Uploads, resource, decoded.Mips);
        list.ResourceBarrierTransition(resource, ResourceStates.CopyDest, ResourceStates.AllShaderResource);
        var gpu = new TextureGpu(resource, decoded);
        _textures[(texture.Key, srgb)] = gpu;
        return gpu;
    }

    private void UpdateExternal(ID3D12GraphicsCommandList list, ExternalFrameData frame)
    {
        if (frame.Serial == _externalSerial)
        {
            return;
        }

        var description = _external?.Description;
        if (_external is null || description!.Value.Width != (ulong)frame.Width || description.Value.Height != (uint)frame.Height)
        {
            _ctx.Timeline.Release(_external);
            _external = Gpu.CreateTexture2D(_ctx.Device, GpuContext.HdrFormat, frame.Width, frame.Height, 1, 1, ResourceFlags.None, ResourceStates.AllShaderResource, "PreviewClone external frame");
        }

        list.ResourceBarrierTransition(_external, ResourceStates.AllShaderResource, ResourceStates.CopyDest);
        if (frame.SharedHandle != 0)
        {
            using var shared = _ctx.Device.OpenSharedHandle<ID3D12Resource>(frame.SharedHandle);
            list.CopyTextureRegion(new TextureCopyLocation(_external, 0), 0, 0, 0, new TextureCopyLocation(shared, 0), new Box(0, 0, 0, frame.Width, frame.Height, 1));
            _ctx.Timeline.Release(shared.QueryInterface<ID3D12Resource>());
        }
        else if (frame.Pixels is { } pixels)
        {
            Gpu.UploadSubresources(_ctx.Device, list, _ctx.Uploads, _external, [pixels.ToArray()]);
        }

        list.ResourceBarrierTransition(_external, ResourceStates.CopyDest, ResourceStates.AllShaderResource);
        _externalSerial = frame.Serial;
    }

    private void Trim<TKey, TValue>(Dictionary<TKey, TValue> cache, IEnumerable<TKey> alive)
        where TKey : class
        where TValue : IDisposable
    {
        var keep = new HashSet<TKey>(alive, ReferenceEqualityComparer.Instance);
        foreach (var key in cache.Keys.Where(k => !keep.Contains(k)).ToArray())
        {
            _ctx.Timeline.Release(cache[key]);
            cache.Remove(key);
        }
    }
}
