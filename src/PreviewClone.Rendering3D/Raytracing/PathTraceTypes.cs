using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering3D.Internal;
using Vortice.Direct3D12;

namespace PreviewClone.Rendering3D.Raytracing;

/// <summary>How one frame (or offline tile) is path traced.</summary>
/// <param name="MaxBounces">The maximum number of scattering events per path.</param>
/// <param name="TargetSamples">The samples per pixel to accumulate (interactive: the progressive cap).</param>
/// <param name="ShadowDistance">The Shadow Distance in scene units, or a negative value for unlimited shadow rays.</param>
/// <param name="Progressive">Whether interactive frames accumulate (otherwise every frame is one fresh sample).</param>
/// <param name="Offline">Whether the samples are accumulated before the frame is recorded (export).</param>
/// <param name="UseCpu">Whether the managed CPU tracer produces the image (offline only).</param>
internal sealed record PathTraceOptions(int MaxBounces, int TargetSamples, float ShadowDistance, bool Progressive, bool Offline, bool UseCpu)
{
    /// <summary>Gets the start value of the random numbers, or <see langword="null"/> for the one of the target (tests).</summary>
    public uint? Seed { get; init; }

    /// <summary>The interactive progressive cap of the Raytracer backend.</summary>
    public const int InteractiveSamples = 256;

    /// <summary>The interactive progressive cap of Photoreal mode (the Best preset).</summary>
    public const int PhotorealSamples = 1024;

    /// <summary>Returns the effective Shadow Distance of a request (negative = unlimited).</summary>
    public static float ShadowRange(Core.Documents.Viewport3DSettings settings)
    {
        if (!settings.IsShadowDistanceEnabled(Core.Documents.RendererBackend3D.Raytracer))
        {
            return -1f;
        }

        var d = settings.ShadowDistance;
        return double.IsNaN(d) || double.IsPositiveInfinity(d) || d > float.MaxValue ? -1f : (float)Math.Max(d, 0.0);
    }

    /// <summary>Interactive options: the Good preset's bounces for the Raytracer, Best for Photoreal.</summary>
    public static PathTraceOptions Interactive(Core.Documents.Viewport3DSettings settings, bool progressive)
    {
        var photoreal = settings.PhotorealRendering;
        var quality = RaytraceQualitySettings.For(photoreal ? RaytraceQuality.Best : RaytraceQuality.Good);
        return new PathTraceOptions(quality.MaxBounces, photoreal ? PhotorealSamples : InteractiveSamples, ShadowRange(settings), progressive, Offline: false, UseCpu: false);
    }

    /// <summary>Offline options for a quality preset.</summary>
    public static PathTraceOptions Export(Core.Documents.Viewport3DSettings settings, RaytraceQuality quality, bool useCpu)
    {
        var q = RaytraceQualitySettings.For(quality);
        return new PathTraceOptions(q.MaxBounces, q.SamplesPerPixel, ShadowRange(settings), Progressive: true, Offline: true, useCpu);
    }
}

/// <summary>One mesh part to trace with its world matrix.</summary>
internal sealed record PathTraceDraw(DrawItem Draw, MeshGpu Gpu, Matrix4x4 World);

/// <summary>One volume to trace (world → index-space matrix).</summary>
internal sealed record PathTraceVolume(SceneVolume Volume, VolumeGpu Gpu, Matrix4x4 IndexFromWorld);

/// <summary>The scene of one traced frame, taken from the forward renderer's caches.</summary>
internal sealed class PathTraceScene
{
    public required SceneSnapshot? Snapshot { get; init; }

    /// <summary>Gets the scene version, material stamp and dome map (any change resets accumulation).</summary>
    public required (long Version, int Materials, DomeEnvironment? Domes) Stamp { get; init; }

    public required IReadOnlyList<PathTraceDraw> Draws { get; init; }

    public required IReadOnlyList<PathTraceVolume> Volumes { get; init; }

    /// <summary>Gets the forward renderer's material constants (stride 768; slot = <see cref="DrawItem.MaterialSlot"/>).</summary>
    public required ID3D12Resource MaterialBuffer { get; init; }

    /// <summary>Gets the first SRV-heap index of each material slot's texture table (7 textures + 1 null).</summary>
    public required IReadOnlyList<int> MaterialTables { get; init; }

    public required IReadOnlyList<ScenePbrMaterial> Materials { get; init; }

    public required TextureDecoder Decoder { get; init; }

    /// <summary>Gets the textured dome lights, or <see langword="null"/> without any.</summary>
    public required DomeEnvironment? Domes { get; init; }
}

/// <summary>Per-dispatch constants (mirrors <c>RtConstants</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RtConstantsData
{
    public Matrix4x4 RayFromNdc;
    public Matrix4x4 ViewProj;
    public Matrix4x4 EnvFromWorld;
    public Vector4 CameraPos;
    public Vector4 Background;
    public uint Width;
    public uint Height;
    public uint SampleBase;
    public uint SamplesPerDispatch;
    public uint MaxBounces;
    public uint LightCount;
    public uint VolumeCount;
    public uint Flags;
    public float EnvSelect;
    public float EnvTotal;
    public float Seed;
    public float Pad0;
}

/// <summary>Per TLAS instance: the first part record of its mesh.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RtInstanceRecord
{
    public uint PartBase;
    public uint Flags;
    public uint Pad0;
    public uint Pad1;
}

/// <summary>Per BLAS geometry (mesh part): material slot, texture table and raw buffer descriptors.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RtPartRecord
{
    public uint Material;
    public uint TextureBase;
    public uint VertexBuffer;
    public uint IndexBuffer;
    public uint StartIndex;
    public uint Flags;
    public uint Pad0;
    public uint Pad1;
}

/// <summary>Per traced volume (mirrors <c>VolumeRecord</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RtVolumeRecord
{
    public Matrix4x4 IndexFromWorld;
    public Vector4 Dims;
    public Vector4 Albedo;
    public Vector4 Emission;
    public uint DensityGrid;
    public uint EmissionGrid;
    public uint Pad0;
    public uint Pad1;
}

/// <summary>A D3D12_RAYTRACING_INSTANCE_DESC (64 bytes) without Vortice's 24-bit field wrappers.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RtInstanceDesc
{
    public fixed float Transform[12];
    public uint InstanceIdAndMask;
    public uint ContributionAndFlags;
    public ulong AccelerationStructure;

    /// <summary>Creates a descriptor from a row-vector world matrix.</summary>
    public static RtInstanceDesc Create(Matrix4x4 world, uint instanceId, RaytracingInstanceFlags flags, ulong blas)
    {
        var desc = new RtInstanceDesc
        {
            InstanceIdAndMask = (instanceId & 0xFFFFFFu) | (0xFFu << 24),
            ContributionAndFlags = (uint)flags << 24,
            AccelerationStructure = blas,
        };

        // D3D12 wants the 3×4 column-vector matrix (rows of the transposed row-vector matrix).
        desc.Transform[0] = world.M11; desc.Transform[1] = world.M21; desc.Transform[2] = world.M31; desc.Transform[3] = world.M41;
        desc.Transform[4] = world.M12; desc.Transform[5] = world.M22; desc.Transform[6] = world.M32; desc.Transform[7] = world.M42;
        desc.Transform[8] = world.M13; desc.Transform[9] = world.M23; desc.Transform[10] = world.M33; desc.Transform[11] = world.M43;
        return desc;
    }
}

/// <summary>Volume majorants (maximum extinction), computed once per volume instance and shared by both tracers.</summary>
internal static class VolumeMajorants
{
    private static readonly ConditionalWeakTable<SceneVolume, StrongBox<float>> s_max = new();

    /// <summary>Returns the maximum density × density scale of a volume (per world unit).</summary>
    public static float Get(SceneVolume volume)
        => s_max.GetValue(volume, static v =>
        {
            var max = 0f;
            foreach (var d in v.LoadDensity())
            {
                if (d > max && float.IsFinite(d))
                {
                    max = d;
                }
            }

            return new StrongBox<float>(max * MathF.Max(v.Material.DensityScale, 0f));
        }).Value;
}
