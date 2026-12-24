using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering;
using PreviewClone.Rendering3D.Internal;
using Vortice.Direct3D12;
using Vortice.Dxc;
using Vortice.DXGI;

namespace PreviewClone.Rendering3D.Raytracing;

/// <summary>
/// Whether the DXR path tracer can run on a device, with a precise reason when it cannot (M4-DESIGN §5).
/// The shaders are compiled once per process in the background; a compilation failure becomes the reason.
/// </summary>
internal static class RaytracingSupport
{
    private static readonly ConcurrentDictionary<nint, string?> s_devices = new();
    private static readonly ConcurrentDictionary<nint, byte> s_warmedUp = new();
    private static readonly Lazy<Task<(byte[] Trace, byte[] CompositeVs, byte[] CompositePs)>> s_shaders = new(() => Task.Run(Compile));

    /// <summary>Gets the compiled shaders (waits for the background compilation; throws its error).</summary>
    public static (byte[] Trace, byte[] CompositeVs, byte[] CompositePs) Shaders => s_shaders.Value.GetAwaiter().GetResult();

    /// <summary>Returns why the provider's shared device cannot run the DXR path tracer, or <see langword="null"/>.</summary>
    public static string? UnavailableReason(D3D12DeviceProvider provider)
    {
        D3D12SharedDevice shared;
        try
        {
            shared = provider.SharedDevice;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return $"Direct3D 12 is not available: {ex.Message}";
        }

        var reason = UnavailableReason(shared.Device, shared.AdapterInfo.Description);
        if (reason is null && !shared.IsWarp)
        {
            WarmUpDriver(shared.Device);
        }

        return reason;
    }

    /// <summary>Returns why a device cannot run the DXR path tracer, or <see langword="null"/>.</summary>
    public static string? UnavailableReason(ID3D12Device device, string? adapterName = null)
    {
        var reason = s_devices.GetOrAdd(device.NativePointer, _ =>
        {
            RaytracingTier tier;
            try
            {
                tier = device.Options5.RaytracingTier;
            }
            catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or InvalidOperationException)
            {
                tier = RaytracingTier.NotSupported;
            }

            var adapter = string.IsNullOrWhiteSpace(adapterName) ? "The graphics adapter" : $"The graphics adapter ({adapterName})";
            const string Fallback = " Raytraced export still works with the CPU path tracer.";
            if (tier < RaytracingTier.Tier1_1)
            {
                return $"{adapter} does not support DirectX Raytracing tier 1.1 (it reports {(tier == RaytracingTier.NotSupported ? "no raytracing support" : "tier 1.0")}).{Fallback}";
            }

            // Inline raytracing (RayQuery) needs Shader Model 6.5; the bindless material tables need resource binding tier 2.
            ShaderModel shaderModel;
            ResourceBindingTier bindingTier;
            try
            {
                shaderModel = device.CheckHighestShaderModel(ShaderModel.Model6_5);
                bindingTier = device.Options.ResourceBindingTier;
            }
            catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or InvalidOperationException)
            {
                return $"{adapter} could not report its shader model ({ex.Message}).{Fallback}";
            }

            if (shaderModel < ShaderModel.Model6_5)
            {
                return $"{adapter} supports Shader Model {(int)shaderModel >> 4}.{(int)shaderModel & 0xF}; the path tracer needs 6.5.{Fallback}";
            }

            return bindingTier < ResourceBindingTier.Tier2
                ? $"{adapter} only supports resource binding tier 1; the path tracer needs tier 2.{Fallback}"
                : null;
        });
        if (reason is not null)
        {
            return reason;
        }

        // Start compiling in the background on the first probe; only a known failure makes the tracer unavailable.
        var shaders = s_shaders.Value;
        return shaders.IsFaulted ? $"The path tracer shaders could not be compiled: {shaders.Exception?.GetBaseException().Message}" : null;
    }

    /// <summary>
    /// Creates (and drops) the tracing pipeline once per hardware device in the background. The first creation makes the
    /// driver compile the large RayQuery kernel to ISA, which took about 30 s on an Intel Arc 140T before its shader cache
    /// was warm; doing it when availability is first probed (document open) keeps that stall off the first traced frame.
    /// </summary>
    private static void WarmUpDriver(ID3D12Device device)
    {
        if (!s_warmedUp.TryAdd(device.NativePointer, 0))
        {
            return;
        }

        // Our own reference keeps the device alive while the background creation runs.
        var keep = device.QueryInterface<ID3D12Device>();
        _ = Task.Run(() =>
        {
            try
            {
                var shaders = Shaders;
                using var rootSignature = keep.CreateRootSignature(shaders.Trace);
                using var pipeline = keep.CreateComputePipelineState(new ComputePipelineStateDescription { RootSignature = rootSignature, ComputeShader = shaders.Trace });
            }
            catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or InvalidOperationException or ShaderCompilationException)
            {
                // Best effort: the renderer creates the pipeline itself and reports any failure there.
            }
            finally
            {
                keep.Dispose();
            }
        });
    }

    private static (byte[], byte[], byte[]) Compile()
        => (HlslCompiler.Compile(PathTracerShaders.PathTrace, DxcShaderStage.Compute, "CSPathTrace", DxcShaderModel.Model6_5, null, "PathTracer.hlsl"),
            HlslCompiler.Compile(PathTracerShaders.Composite, DxcShaderStage.Vertex, "VSComposite", DxcShaderModel.Model6_0, null, "PathTraceComposite.hlsl"),
            HlslCompiler.Compile(PathTracerShaders.Composite, DxcShaderStage.Pixel, "PSComposite", DxcShaderModel.Model6_0, null, "PathTraceComposite.hlsl"));
}

/// <summary>
/// The path tracer of one <see cref="GpuContext"/>: accumulation buffers, the composite pass and, when DXR 1.1 is
/// available, the inline-raytracing kernel with a BLAS per mesh (cached per GPU mesh) and a TLAS rebuilt every dispatch
/// from the instance transforms. CPU-traced images are uploaded into the same accumulation buffers.
/// </summary>
internal sealed class PathTracer : IDisposable
{
    private const uint ParamConstants = 0;
    private const uint ParamScene = 1;
    private const uint ParamInstances = 2;
    private const uint ParamParts = 3;
    private const uint ParamLights = 4;
    private const uint ParamMaterials = 5;
    private const uint ParamVolumes = 6;
    private const uint ParamEnv = 7;
    private const uint ParamEnvCdf = 8;
    private const uint ParamLut = 9;
    private const uint ParamAccum = 10;
    private const uint ParamDepth = 11;
    private const uint ParamTextures = 12;
    private const uint ParamBuffers = 13;
    private const uint ParamGrids = 14;

    private readonly GpuContext _ctx;
    private readonly Dictionary<MeshGpu, BlasEntry> _blas = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<EnvironmentDistribution, (ID3D12Resource Radiance, ID3D12Resource Cdf)> _environments = new(ReferenceEqualityComparer.Instance);
    private readonly List<Accumulation> _targets = [];
    private ID3D12RootSignature? _rootSignature;
    private ID3D12PipelineState? _tracePipeline;
    private ID3D12PipelineState? _compositePipeline;
    private ID3D12Device5? _device5;
    private ID3D12Resource? _lut;
    private ID3D12Resource? _dummy;
    private ID3D12Resource? _tlas;
    private ID3D12Resource? _tlasScratch;
    private bool _disposed;

    public PathTracer(GpuContext ctx)
    {
        _ctx = ctx;
        DxrUnavailableReason = RaytracingSupport.UnavailableReason(ctx.Device);
    }

    /// <summary>Gets why DXR tracing is unavailable on this device, or <see langword="null"/>.</summary>
    public string? DxrUnavailableReason { get; }

    /// <summary>Gets the accumulation target of a size and purpose (a small LRU cache).</summary>
    public Accumulation Target(int width, int height, bool offline)
    {
        var target = _targets.FirstOrDefault(t => t.Width == width && t.Height == height && t.Offline == offline);
        if (target is null)
        {
            if (_targets.Count >= 4)
            {
                var oldest = _targets.MinBy(static t => t.LastUse)!;
                _targets.Remove(oldest);
                _ctx.Timeline.Release(oldest);
            }

            target = new Accumulation(_ctx.Device, width, height, offline);
            _targets.Add(target);
        }

        target.LastUse = Environment.TickCount64;
        return target;
    }

    /// <summary>
    /// Records <paramref name="samples"/> samples per pixel into <paramref name="target"/> with DXR. Accumulation restarts
    /// when the view, scene, lighting or options changed since the last dispatch (or when <paramref name="reset"/>).
    /// The caller re-binds the forward renderer's root signature afterwards.
    /// </summary>
    public void Trace(ID3D12GraphicsCommandList list, Accumulation target, FrameInputs f, PathTraceOptions options, PathTraceScene scene, int samples, bool reset = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (DxrUnavailableReason is { } reason)
        {
            throw new NotSupportedException(reason);
        }

        var key = MakeKey(f, options, scene.Stamp);
        if (reset || !options.Progressive || !Equals(target.Key, key))
        {
            target.Key = key;
            target.Samples = 0;
        }

        samples = Math.Max(1, samples);
        EnsurePipelines();
        var device = _ctx.Device;
        using var list4 = list.QueryInterface<ID3D12GraphicsCommandList4>();

        // Geometry: one BLAS per GPU mesh, one TLAS instance per mesh instance.
        var meshes = GroupByMesh(scene.Draws);
        var alive = new HashSet<MeshGpu>(ReferenceEqualityComparer.Instance);
        var built = new List<ID3D12Resource>();
        foreach (var mesh in meshes)
        {
            alive.Add(mesh.Gpu);
            if (!_blas.ContainsKey(mesh.Gpu))
            {
                var entry = BuildBlas(list4, mesh.Mesh, mesh.Gpu);
                _blas[mesh.Gpu] = entry;
                built.Add(entry.Blas);
            }
        }

        foreach (var stale in _blas.Keys.Where(k => !alive.Contains(k)).ToArray())
        {
            _ctx.Timeline.Release(_blas[stale]);
            _blas.Remove(stale);
        }

        foreach (var blas in built)
        {
            list.ResourceBarrierUnorderedAccessView(blas);
        }

        var instances = new List<RtInstanceDesc>();
        var records = new List<RtInstanceRecord>();
        var parts = new List<RtPartRecord>();
        foreach (var mesh in meshes)
        {
            var entry = _blas[mesh.Gpu];
            var partBase = (uint)parts.Count;
            var alpha = false;
            for (var g = 0; g < entry.Parts.Length; g++)
            {
                var draw = mesh.Draws.FirstOrDefault(d => ReferenceEquals(d.Part, entry.Parts[g]));
                var slot = draw?.MaterialSlot ?? 0;
                var material = draw?.Material ?? ScenePbrMaterial.Default;
                alpha |= material.OpacityThreshold > 0f || material.IsTransparent || draw?.VertexColor == true;
                parts.Add(new RtPartRecord
                {
                    Material = (uint)slot,
                    TextureBase = (uint)scene.MaterialTables[Math.Min(slot, scene.MaterialTables.Count - 1)],
                    VertexBuffer = (uint)entry.Descriptors.Start,
                    IndexBuffer = (uint)entry.Descriptors.Start + 1,
                    StartIndex = (uint)entry.Parts[g].StartIndex,
                    Flags = draw?.VertexColor == true ? 1u : 0u,
                });
            }

            var flags = alpha ? RaytracingInstanceFlags.None : RaytracingInstanceFlags.ForceOpaque;
            var transforms = mesh.Mesh.InstanceTransforms is { Count: > 0 } list2 ? list2 : [Matrix4x4.Identity];
            foreach (var instance in transforms)
            {
                instances.Add(RtInstanceDesc.Create(instance * mesh.World, (uint)records.Count, flags, entry.Blas.GPUVirtualAddress));
                records.Add(new RtInstanceRecord { PartBase = partBase, Flags = alpha ? 1u : 0u });
            }
        }

        BuildTlas(list4, instances);

        // Lighting, volumes and constants.
        var (lights, ambient) = RtLightBuilder.Build(scene.Snapshot, f.TimeCode, f.Environment, f.View.CameraToWorld, scene.Domes);
        var environment = EnvironmentDistribution.Get(f.Environment, ambient, scene.Domes);
        var (envRadiance, envCdf) = EnvironmentBuffers(list, environment);
        var volumes = new List<RtVolumeRecord>();
        foreach (var volume in scene.Volumes)
        {
            var majorant = VolumeMajorants.Get(volume.Volume);
            if (!(majorant > 0f) && !volume.Volume.HasEmission)
            {
                continue;
            }

            var d = volume.Volume.Dimensions;
            var m = volume.Volume.Material;
            volumes.Add(new RtVolumeRecord
            {
                IndexFromWorld = volume.IndexFromWorld,
                Dims = new Vector4(d.X, d.Y, d.Z, m.DensityScale),
                Albedo = new Vector4(m.Albedo, volume.Gpu.Emission is not null ? 1f : 0f),
                Emission = new Vector4(m.Emission, MathF.Max(majorant, 1e-4f)),
                DensityGrid = (uint)volume.Gpu.Table.Start,
                EmissionGrid = (uint)volume.Gpu.Table.Start + 1,
            });
        }

        var envSelect = environment.Total > 0f ? (lights.Length > 0 ? 0.5f : 1f) : 0f;
        var background = Lighting.Background(f.Environment);
        EnsureLut(list);
        var flags2 = (f.TransparentBackground ? 1u : 0u) | (target.Samples == 0 ? 2u | 4u : 0u);
        var constants = new RtConstantsData
        {
            RayFromNdc = f.View.RayFromNdc,
            ViewProj = f.View.ViewProjection,
            EnvFromWorld = Lighting.EnvFromWorld(scene.Snapshot?.StageInfo.UpAxis ?? UpAxis.Y),
            CameraPos = new Vector4(f.View.CameraPosition, 0f),
            Background = new Vector4(background.Scale, options.ShadowDistance),
            Width = (uint)target.Width,
            Height = (uint)target.Height,
            SampleBase = (uint)target.Samples,
            SamplesPerDispatch = (uint)samples,
            MaxBounces = (uint)Math.Clamp(options.MaxBounces, 1, 64),
            LightCount = (uint)lights.Length,
            VolumeCount = (uint)volumes.Count,
            Flags = flags2,
            EnvSelect = envSelect,
            EnvTotal = environment.Total,
            Seed = BitConverter.UInt32BitsToSingle(options.Seed ?? target.Seed),
        };

        list.ResourceBarrierUnorderedAccessView(target.Accum);
        list.SetComputeRootSignature(_rootSignature);
        list.SetPipelineState(_tracePipeline);
        list.SetComputeRootConstantBufferView(ParamConstants, _ctx.Uploads.UploadValue(constants).Gpu);
        list.SetComputeRootShaderResourceView(ParamScene, _tlas!.GPUVirtualAddress);
        list.SetComputeRootShaderResourceView(ParamInstances, Upload(CollectionsMarshal.AsSpan(records)));
        list.SetComputeRootShaderResourceView(ParamParts, Upload(CollectionsMarshal.AsSpan(parts)));
        list.SetComputeRootShaderResourceView(ParamLights, Upload<RtLight>(lights));
        list.SetComputeRootShaderResourceView(ParamMaterials, scene.MaterialBuffer.GPUVirtualAddress);
        list.SetComputeRootShaderResourceView(ParamVolumes, Upload(CollectionsMarshal.AsSpan(volumes)));
        list.SetComputeRootShaderResourceView(ParamEnv, envRadiance.GPUVirtualAddress);
        list.SetComputeRootShaderResourceView(ParamEnvCdf, envCdf.GPUVirtualAddress);
        list.SetComputeRootShaderResourceView(ParamLut, _lut!.GPUVirtualAddress);
        list.SetComputeRootUnorderedAccessView(ParamAccum, target.Accum.GPUVirtualAddress);
        list.SetComputeRootUnorderedAccessView(ParamDepth, target.Depth.GPUVirtualAddress);
        list.SetComputeRootDescriptorTable(ParamTextures, _ctx.Srv.GpuStart);
        list.SetComputeRootDescriptorTable(ParamBuffers, _ctx.Srv.GpuStart);
        list.SetComputeRootDescriptorTable(ParamGrids, _ctx.Srv.GpuStart);
        list.Dispatch((uint)((target.Width + 7) / 8), (uint)((target.Height + 7) / 8), 1);
        list.ResourceBarrierUnorderedAccessView(target.Accum);
        target.Samples += samples;
    }

    /// <summary>Returns whether accumulating <paramref name="f"/> into <paramref name="target"/> would restart it.</summary>
    public bool HasChanged(Accumulation target, FrameInputs f, PathTraceOptions options, (long Version, int Materials, DomeEnvironment? Domes) stamp)
        => !Equals(target.Key, MakeKey(f, options, stamp));

    private static AccumulationKey MakeKey(FrameInputs f, PathTraceOptions options, (long Version, int Materials, DomeEnvironment? Domes) stamp)
        => new(f.View.ViewProjection, f.TimeCode, f.Environment, f.TransparentBackground, stamp.Version, stamp.Materials, options.MaxBounces, options.ShadowDistance, stamp.Domes);

    /// <summary>Records the upload of a CPU-traced image (linear premultiplied radiance + device depth) as one sample.</summary>
    public void Upload(ID3D12GraphicsCommandList list, Accumulation target, ReadOnlySpan<Vector4> radiance, ReadOnlySpan<float> depth)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var accum = _ctx.Uploads.Upload(radiance, 16);
        var depths = _ctx.Uploads.Upload(depth, 16);
        list.ResourceBarrierTransition(target.Accum, ResourceStates.UnorderedAccess, ResourceStates.CopyDest);
        list.ResourceBarrierTransition(target.Depth, ResourceStates.UnorderedAccess, ResourceStates.CopyDest);
        list.CopyBufferRegion(target.Accum, 0, accum.Resource, accum.Offset, (ulong)radiance.Length * 16);
        list.CopyBufferRegion(target.Depth, 0, depths.Resource, depths.Offset, (ulong)depth.Length * 4);
        list.ResourceBarrierTransition(target.Accum, ResourceStates.CopyDest, ResourceStates.UnorderedAccess);
        list.ResourceBarrierTransition(target.Depth, ResourceStates.CopyDest, ResourceStates.UnorderedAccess);
        target.Samples = 1;
        target.Key = null;
    }

    /// <summary>
    /// Draws the accumulated image (colour and SV_Depth) as a full-screen triangle into the bound MSAA colour and depth
    /// targets. Expects the forward renderer's root signature; overwrites root constants and the space-2 root SRVs 0 and 1.
    /// </summary>
    public void Composite(ID3D12GraphicsCommandList list, Accumulation target)
    {
        EnsureComposite();
        list.ResourceBarrierTransition(target.Accum, ResourceStates.UnorderedAccess, ResourceStates.AllShaderResource);
        list.ResourceBarrierTransition(target.Depth, ResourceStates.UnorderedAccess, ResourceStates.AllShaderResource);
        list.SetPipelineState(_compositePipeline);
        list.SetGraphicsRoot32BitConstants(Root.Constants, new CompositeConstants { Width = (uint)target.Width, InvSamples = 1f / Math.Max(1, target.Samples) }, 0);
        list.SetGraphicsRootShaderResourceView(Root.Srv0, target.Accum.GPUVirtualAddress);
        list.SetGraphicsRootShaderResourceView(Root.Srv1, target.Depth.GPUVirtualAddress);
        list.DrawInstanced(3, 1, 0, 0);
        list.ResourceBarrierTransition(target.Accum, ResourceStates.AllShaderResource, ResourceStates.UnorderedAccess);
        list.ResourceBarrierTransition(target.Depth, ResourceStates.AllShaderResource, ResourceStates.UnorderedAccess);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var entry in _blas.Values)
        {
            entry.Dispose();
        }

        foreach (var (radiance, cdf) in _environments.Values)
        {
            radiance.Dispose();
            cdf.Dispose();
        }

        foreach (var target in _targets)
        {
            target.Dispose();
        }

        _blas.Clear();
        _environments.Clear();
        _targets.Clear();
        _tracePipeline?.Dispose();
        _compositePipeline?.Dispose();
        _rootSignature?.Dispose();
        _device5?.Dispose();
        _lut?.Dispose();
        _dummy?.Dispose();
        _tlas?.Dispose();
        _tlasScratch?.Dispose();
    }

    private static List<(SceneMesh Mesh, MeshGpu Gpu, Matrix4x4 World, List<DrawItem> Draws)> GroupByMesh(IReadOnlyList<PathTraceDraw> draws)
    {
        var result = new List<(SceneMesh, MeshGpu, Matrix4x4, List<DrawItem>)>();
        var index = new Dictionary<SceneMesh, int>(ReferenceEqualityComparer.Instance);
        foreach (var draw in draws)
        {
            if (!index.TryGetValue(draw.Draw.Mesh, out var i))
            {
                i = result.Count;
                index[draw.Draw.Mesh] = i;
                result.Add((draw.Draw.Mesh, draw.Gpu, draw.World, []));
            }

            result[i].Item4.Add(draw.Draw);
        }

        return result;
    }

    private ulong Upload<T>(ReadOnlySpan<T> data)
        where T : unmanaged
        => data.Length == 0 ? _dummy!.GPUVirtualAddress : _ctx.Uploads.Upload(data, 256).Gpu;

    private BlasEntry BuildBlas(ID3D12GraphicsCommandList4 list, SceneMesh mesh, MeshGpu gpu)
    {
        var parts = mesh.Parts.Where(static p => p.IndexCount > 0).ToArray();
        var vertexCount = (uint)mesh.Positions.Length;
        var geometries = parts.Select(p => new RaytracingGeometryDescription(
            new RaytracingGeometryTrianglesDescription(
                new GpuVirtualAddressAndStride(gpu.Vertices.GPUVirtualAddress, 64),
                Format.R32G32B32_Float,
                vertexCount,
                0,
                gpu.Indices.GPUVirtualAddress + ((ulong)p.StartIndex * 4),
                Format.R32_UInt,
                (uint)(p.IndexCount / 3 * 3)),
            RaytracingGeometryFlags.NoDuplicateAnyHitInvocation)).ToArray();
        var inputs = new BuildRaytracingAccelerationStructureInputs
        {
            Type = RaytracingAccelerationStructureType.BottomLevel,
            Flags = RaytracingAccelerationStructureBuildFlags.PreferFastTrace,
            Layout = ElementsLayout.Array,
            DescriptorsCount = (uint)geometries.Length,
            GeometryDescriptions = geometries,
        };
        _device5 ??= _ctx.Device.QueryInterface<ID3D12Device5>();
        var info = _device5.GetRaytracingAccelerationStructurePrebuildInfo(inputs);
        var blas = CreateAccelerationStructure(info.ResultDataMaxSizeInBytes, $"PreviewClone BLAS {mesh.PrimPath}");
        var scratch = Gpu.CreateBuffer(_ctx.Device, Math.Max(info.ScratchDataSizeInBytes, 256), ResourceStates.UnorderedAccess, "PreviewClone BLAS scratch", ResourceFlags.AllowUnorderedAccess);
        list.BuildRaytracingAccelerationStructure(new BuildRaytracingAccelerationStructureDescription(blas.GPUVirtualAddress, inputs, 0, scratch.GPUVirtualAddress));
        _ctx.Timeline.Release(scratch);

        // Raw SRVs of the vertex and index buffers for attribute fetches in the kernel.
        var descriptors = _ctx.Srv.Allocate(2);
        _ctx.Device.CreateShaderResourceView(gpu.Vertices, RawSrv(gpu.Vertices.Description.Width), descriptors.Cpu(0));
        _ctx.Device.CreateShaderResourceView(gpu.Indices, RawSrv(gpu.Indices.Description.Width), descriptors.Cpu(1));
        return new BlasEntry(blas, descriptors, parts);
    }

    private void BuildTlas(ID3D12GraphicsCommandList4 list, List<RtInstanceDesc> instances)
    {
        var count = (uint)instances.Count;
        var address = count == 0 ? 0ul : _ctx.Uploads.Upload<RtInstanceDesc>(CollectionsMarshal.AsSpan(instances), 256).Gpu;
        var inputs = new BuildRaytracingAccelerationStructureInputs
        {
            Type = RaytracingAccelerationStructureType.TopLevel,
            Flags = RaytracingAccelerationStructureBuildFlags.PreferFastBuild,
            Layout = ElementsLayout.Array,
            DescriptorsCount = count,
            InstanceDescriptions = address,
        };
        _device5 ??= _ctx.Device.QueryInterface<ID3D12Device5>();
        var info = _device5.GetRaytracingAccelerationStructurePrebuildInfo(inputs);
        if (_tlas is null || _tlas.Description.Width < info.ResultDataMaxSizeInBytes)
        {
            _ctx.Timeline.Release(_tlas);
            _tlas = CreateAccelerationStructure(Math.Max(info.ResultDataMaxSizeInBytes * 2, 4096), "PreviewClone TLAS");
        }

        if (_tlasScratch is null || _tlasScratch.Description.Width < info.ScratchDataSizeInBytes)
        {
            _ctx.Timeline.Release(_tlasScratch);
            _tlasScratch = Gpu.CreateBuffer(_ctx.Device, Math.Max(info.ScratchDataSizeInBytes * 2, 4096), ResourceStates.UnorderedAccess, "PreviewClone TLAS scratch", ResourceFlags.AllowUnorderedAccess);
        }

        list.ResourceBarrierUnorderedAccessView(_tlas);
        list.BuildRaytracingAccelerationStructure(new BuildRaytracingAccelerationStructureDescription(_tlas.GPUVirtualAddress, inputs, 0, _tlasScratch.GPUVirtualAddress));
        list.ResourceBarrierUnorderedAccessView(_tlas);
    }

    private ID3D12Resource CreateAccelerationStructure(ulong size, string name)
    {
        var resource = _ctx.Device.CreateCommittedResource(HeapType.Default, ResourceDescription.Buffer(Math.Max(size, 256), ResourceFlags.AllowUnorderedAccess), ResourceStates.RaytracingAccelerationStructure);
        resource.Name = name;
        return resource;
    }

    private static ShaderResourceViewDescription RawSrv(ulong bytes) => new()
    {
        Format = Format.R32_Typeless,
        ViewDimension = ShaderResourceViewDimension.Buffer,
        Shader4ComponentMapping = ShaderComponentMapping.Default,
        Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = (uint)(bytes / 4), Flags = BufferShaderResourceViewFlags.Raw },
    };

    private (ID3D12Resource Radiance, ID3D12Resource Cdf) EnvironmentBuffers(ID3D12GraphicsCommandList list, EnvironmentDistribution environment)
    {
        if (_environments.TryGetValue(environment, out var buffers))
        {
            return buffers;
        }

        if (_environments.Count >= 4)
        {
            foreach (var (radiance, cdf) in _environments.Values)
            {
                _ctx.Timeline.Release(radiance);
                _ctx.Timeline.Release(cdf);
            }

            _environments.Clear();
        }

        buffers = (Gpu.CreateBuffer<Vector4>(_ctx.Device, list, _ctx.Uploads, environment.Radiance, Gpu.ReadState, "PreviewClone path tracer environment"),
                   Gpu.CreateBuffer<float>(_ctx.Device, list, _ctx.Uploads, environment.Cdf, Gpu.ReadState, "PreviewClone path tracer environment CDF"));
        _environments[environment] = buffers;
        return buffers;
    }

    private void EnsurePipelines()
    {
        if (_tracePipeline is not null)
        {
            return;
        }

        var shaders = RaytracingSupport.Shaders;
        _rootSignature = _ctx.Device.CreateRootSignature(shaders.Trace);
        _rootSignature.Name = "PreviewClone path tracer root signature";
        _tracePipeline = _ctx.Device.CreateComputePipelineState(new ComputePipelineStateDescription { RootSignature = _rootSignature, ComputeShader = shaders.Trace });
        _tracePipeline.Name = "PreviewClone path tracer";
        _dummy = Gpu.CreateBuffer(_ctx.Device, 4096, ResourceStates.Common, "PreviewClone path tracer dummy");
    }

    private void EnsureLut(ID3D12GraphicsCommandList list)
        => _lut ??= Gpu.CreateBuffer<Vector2>(_ctx.Device, list, _ctx.Uploads, SpecularAlbedoLut.Table, Gpu.ReadState, "PreviewClone specular albedo LUT");

    private void EnsureComposite()
    {
        if (_compositePipeline is not null)
        {
            return;
        }

        var shaders = RaytracingSupport.Shaders;
        var noBlend = BlendDescription.Opaque;
        for (var i = 0; i < 8; i++)
        {
            noBlend.RenderTarget[i] = new RenderTargetBlendDescription(false, false, Blend.One, Blend.Zero, BlendOperation.Add, Blend.One, Blend.Zero, BlendOperation.Add, LogicOp.Noop, ColorWriteEnable.All);
        }

        _compositePipeline = _ctx.Device.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
        {
            RootSignature = _ctx.RootSignature,
            VertexShader = shaders.CompositeVs,
            PixelShader = shaders.CompositePs,
            InputLayout = new InputLayoutDescription([]),
            BlendState = noBlend,
            SampleMask = uint.MaxValue,
            RasterizerState = new RasterizerDescription(CullMode.None, FillMode.Solid, true, 0, 0f, 0f, true, true, false, 0, ConservativeRasterizationMode.Off),
            DepthStencilState = new DepthStencilDescription(true, DepthWriteMask.All, ComparisonFunction.Always),
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [GpuContext.HdrFormat],
            DepthStencilFormat = GpuContext.DepthFormat,
            SampleDescription = new SampleDescription(GpuContext.MsaaSamples, 0),
        });
        _compositePipeline.Name = "PreviewClone path trace composite";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CompositeConstants
    {
        public uint Width;
        public float InvSamples;
        public uint Pad0;
        public uint Pad1;
    }

    private readonly record struct AccumulationKey(Matrix4x4 ViewProjection, double TimeCode, Core.Abstractions.Scene3D.EnvironmentPreset Environment, bool Transparent, long Version, int Materials, int MaxBounces, float ShadowDistance, DomeEnvironment? Domes);

    /// <summary>The accumulation buffers of one size: radiance sums (RGBA32F) and primary-hit device depth (R32F).</summary>
    internal sealed class Accumulation : IDisposable
    {
        public Accumulation(ID3D12Device device, int width, int height, bool offline)
        {
            Width = width;
            Height = height;
            Offline = offline;
            var pixels = (ulong)width * (ulong)height;
            Accum = Gpu.CreateBuffer(device, pixels * 16, ResourceStates.UnorderedAccess, "PreviewClone path tracer accumulation", ResourceFlags.AllowUnorderedAccess);
            Depth = Gpu.CreateBuffer(device, pixels * 4, ResourceStates.UnorderedAccess, "PreviewClone path tracer depth", ResourceFlags.AllowUnorderedAccess);
            Seed = PcgRandom.Hash((uint)Environment.TickCount ^ (uint)width);
        }

        public int Width { get; }

        public int Height { get; }

        public bool Offline { get; }

        public ID3D12Resource Accum { get; }

        public ID3D12Resource Depth { get; }

        /// <summary>Gets or sets the samples per pixel accumulated so far.</summary>
        public int Samples { get; set; }

        public uint Seed { get; }

        public long LastUse { get; set; }

        internal object? Key { get; set; }

        public void Dispose()
        {
            Accum.Dispose();
            Depth.Dispose();
        }
    }

    private sealed class BlasEntry(ID3D12Resource blas, DescriptorBlock descriptors, MeshPart[] parts) : IDisposable
    {
        public ID3D12Resource Blas { get; } = blas;

        public DescriptorBlock Descriptors { get; } = descriptors;

        public MeshPart[] Parts { get; } = parts;

        public void Dispose()
        {
            Blas.Dispose();
            Descriptors.Dispose();
        }
    }
}
