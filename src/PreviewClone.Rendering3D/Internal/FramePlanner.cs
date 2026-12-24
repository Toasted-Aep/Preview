using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>Mirror of <c>FrameConstants</c> (Common.hlsli), 752 bytes.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct FrameConstantsData
{
    public Matrix4x4 View;
    public Matrix4x4 Proj;
    public Matrix4x4 ViewProj;
    public Matrix4x4 RayFromNdc;
    public Matrix4x4 EnvFromWorld;
    public Matrix4x4 Shadow0;
    public Matrix4x4 Shadow1;
    public Matrix4x4 Shadow2;
    public Vector4 CameraPos;
    public Vector4 CameraForward;
    public Vector4 Viewport;
    public Vector4 ShadowSplits;
    public Vector4 Ambient;
    public Vector4 Background;
    public Vector4 Exposure;
    public Vector4 Up;
    public Vector4 Grid;
    public Vector4 Selection;
    public Vector4 KeyLight;
    public Vector4 KeyRadiance;
    public uint LightCount;
    public uint Flags;
    public uint Preset;
    public uint SelectionLength;
    public Vector4 Focal;
    public Vector4 TanBounds;
    public Vector4 ExternalRect;
}

/// <summary>Mirror of <c>LightData</c> (Mesh.hlsl).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct LightData
{
    public Vector4 PositionType;
    public Vector4 Direction;
    public Vector4 Color;
    public Vector4 Params;
}

/// <summary>Mirror of <c>DrawConstants</c> (Mesh.hlsl), 20 root constants.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MeshDrawConstants
{
    public Matrix4x4 World;
    public uint DrawId;
    public uint Flags;
    public uint Cascade;
    public uint Pad;
}

/// <summary>Mirror of <c>VolumeConstants</c> (Screen.hlsl), 28 root constants.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct VolumeConstantsData
{
    public Matrix4x4 IndexFromWorld;
    public Vector4 Dims;
    public Vector4 Albedo;
    public Vector4 Emission;
}

/// <summary>Mirror of <c>ProjectConstants</c> (Splat.hlsl), 32 root constants.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SplatProjectConstants
{
    public Matrix4x4 World;
    public Vector4 LocalFromWorld0;
    public Vector4 LocalFromWorld1;
    public Vector4 LocalFromWorld2;
    public uint Count;
    public uint Offset;
    public uint ShDegree;
    public uint ShStride;
}

/// <summary>Mirror of <c>EnvConstants</c> (Environment.hlsl).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct EnvConstantsData
{
    public uint Size;
    public uint Preset;
    public uint SampleCount;
    public uint HasDome;
    public float Roughness;
    public float SourceSize;
    public float SourceMips;
    public float Pad1;
}

/// <summary>Mirror of <c>SortConstants</c> (RadixSort.hlsl).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SortConstantsData
{
    public uint Count;
    public uint Shift;
    public uint TileCount;
    public uint ScanCount;
}

/// <summary>The view of one rendered frame (or tile): matrices and the quantities derived from them.</summary>
internal sealed class FrameView
{
    public FrameView(Matrix4x4 view, Matrix4x4 projection, int width, int height)
    {
        View = view;
        Projection = projection;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        ViewProjection = view * projection;
        Matrix4x4.Invert(view, out var cameraToWorld);
        CameraToWorld = cameraToWorld;
        CameraPosition = cameraToWorld.Translation;
        Forward = Vector3.Normalize(-new Vector3(cameraToWorld.M31, cameraToWorld.M32, cameraToWorld.M33));
        Near = projection.M43 / (projection.M33 + 1f);
        Far = projection.M33 > 0f ? projection.M43 / projection.M33 : float.PositiveInfinity;
        var right = new Vector3(cameraToWorld.M11, cameraToWorld.M12, cameraToWorld.M13);
        var up = new Vector3(cameraToWorld.M21, cameraToWorld.M22, cameraToWorld.M23);
        var x = right / projection.M11;
        var y = up / projection.M22;
        var center = Forward + (x * projection.M31) + (y * projection.M32);
        RayFromNdc = new Matrix4x4(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            center.X, center.Y, center.Z, 0f,
            0f, 0f, 0f, 1f);
    }

    public Matrix4x4 View { get; }

    public Matrix4x4 Projection { get; }

    public Matrix4x4 ViewProjection { get; }

    /// <summary>
    /// Gets the matrix that turns (ndc.x, ndc.y, 1) into the world direction of that pixel (not normalized). It holds no
    /// position: un-projecting a point of the near plane and subtracting the camera position loses all precision when the
    /// near distance is tiny, which it is whenever the camera is inside the scene.
    /// </summary>
    public Matrix4x4 RayFromNdc { get; }

    public Matrix4x4 CameraToWorld { get; }

    public Vector3 CameraPosition { get; }

    public Vector3 Forward { get; }

    public float Near { get; }

    public float Far { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Gets the focal lengths in pixels.</summary>
    public Vector2 Focal => new(Projection.M11 * Width * 0.5f, Projection.M22 * Height * 0.5f);

    /// <summary>Gets the frustum bounds in tangent space (x/d, y/d at NDC ±1).</summary>
    public Vector4 TanBounds => new(
        (-1f + Projection.M31) / Projection.M11,
        (1f + Projection.M31) / Projection.M11,
        (-1f + Projection.M32) / Projection.M22,
        (1f + Projection.M32) / Projection.M22);

    /// <summary>Returns the world direction through an NDC position.</summary>
    public Vector3 RayDirection(Vector2 ndc) => Vector3.Normalize(Vector3.TransformNormal(new Vector3(ndc, 1f), RayFromNdc));

    /// <summary>Returns the world point at a view depth through an NDC position.</summary>
    public Vector3 PointAtDepth(Vector2 ndc, float depth)
    {
        var dir = RayDirection(ndc);
        return CameraPosition + (dir * (depth / MathF.Max(Vector3.Dot(dir, Forward), 1e-6f)));
    }
}

/// <summary>The lights of one frame.</summary>
internal sealed class LightPlan
{
    public List<LightData> Lights { get; } = [];

    /// <summary>Gets or sets the direction the shadowed light shines along, or <see langword="null"/>.</summary>
    public Vector3? ShadowDirection { get; set; }

    public Vector3 Ambient { get; set; }

    public Vector4 KeyTowards { get; set; }

    public Vector3 KeyIrradiance { get; set; }
}

/// <summary>Per-preset environment constants and stage-light conversion (UsdLux → the forward renderer's light list).</summary>
internal static class Lighting
{
    /// <summary>The Y-up (environment space) world rotation for a Z-up stage.</summary>
    public static Matrix4x4 EnvFromWorld(UpAxis up) => up == UpAxis.Z
        ? new Matrix4x4(1, 0, 0, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 0, 0, 1)
        : Matrix4x4.Identity;

    /// <summary>Returns the analytic key light of a preset (towards the light, in environment space) or <see langword="null"/>.</summary>
    public static (Vector3 Towards, Vector3 Irradiance)? KeyLight(EnvironmentPreset preset) => preset switch
    {
        EnvironmentPreset.Studio => (Vector3.Normalize(new Vector3(-0.55f, 0.62f, 0.56f)), new Vector3(1.0f, 0.97f, 0.92f) * 2.6f),
        EnvironmentPreset.Outdoor => (Vector3.Normalize(new Vector3(0.45f, 0.70f, 0.55f)), new Vector3(1.0f, 0.95f, 0.88f) * 3.2f),
        _ => null,
    };

    /// <summary>Returns the background scale and mip of a preset.</summary>
    public static (Vector3 Scale, float Mip) Background(EnvironmentPreset preset) => preset switch
    {
        EnvironmentPreset.Studio => (Vector3.One, 1.5f),
        EnvironmentPreset.Neutral => (new Vector3(0.42f), 0f),
        EnvironmentPreset.Outdoor => (Vector3.One, 0.5f),
        _ => (Vector3.One, 0f),
    };

    public static LightPlan Build(SceneSnapshot? snapshot, double timeCode, EnvironmentPreset preset, FrameView view, DomeEnvironment? domes = null)
    {
        var plan = new LightPlan();
        var worldFromEnv = Matrix4x4.Transpose(EnvFromWorld(snapshot?.StageInfo.UpAxis ?? UpAxis.Y));
        var shadowIndex = -1;
        var shadowStrength = 0f;
        var stageLightCount = 0;
        if (snapshot is not null)
        {
            foreach (var light in snapshot.Lights)
            {
                if (!snapshot.IsEffectivelyVisible(light.Path))
                {
                    continue;
                }

                var world = snapshot.Transforms.GetWorld(light.Path, timeCode);
                var tint = light.Color * TemperatureColor(light.ColorTemperature);
                var color = tint * light.EffectiveIntensity;
                var scale = (new Vector3(world.M11, world.M12, world.M13).Length() + new Vector3(world.M21, world.M22, world.M23).Length()) * 0.5f;
                var direction = SafeNormalize(Vector3.TransformNormal(-Vector3.UnitZ, world), -Vector3.UnitY);
                var position = world.Translation;
                stageLightCount++;
                switch (light.Kind)
                {
                    case SceneLightKind.Dome:
                        plan.Ambient += domes?.Contains(light.Path) == true ? Vector3.Zero : color;
                        break;
                    case SceneLightKind.Distant:
                        color = tint * light.DistantIrradiance;
                        var strength = Luminance(color);
                        if (strength > shadowStrength)
                        {
                            shadowStrength = strength;
                            shadowIndex = plan.Lights.Count;
                        }

                        plan.Lights.Add(new LightData { PositionType = new Vector4(0, 0, 0, 0), Direction = new Vector4(direction, 0), Color = new Vector4(color, 0) });
                        break;
                    default:
                        var radius = light.Radius * scale;
                        var (area, type) = light.Kind switch
                        {
                            SceneLightKind.Sphere => (MathF.PI * radius * radius, 1f),
                            SceneLightKind.Cylinder => (2f * radius * light.Length * scale, 1f),
                            SceneLightKind.Disk => (MathF.PI * radius * radius, 2f),
                            _ => (light.Width * light.Height * scale * scale, 2f),
                        };
                        plan.Lights.Add(new LightData { PositionType = new Vector4(position, type), Direction = new Vector4(direction, radius), Color = new Vector4(tint * (light.AreaRadiance(area) * area), 0) });
                        break;
                }
            }
        }

        if (KeyLight(preset) is { } key)
        {
            var towards = SafeNormalize(Vector3.TransformNormal(key.Towards, worldFromEnv), Vector3.UnitY);
            if (shadowIndex < 0)
            {
                shadowIndex = plan.Lights.Count;
            }

            plan.Lights.Add(new LightData { Direction = new Vector4(-towards, 0), Color = new Vector4(key.Irradiance, 0) });
        }
        else if (preset == EnvironmentPreset.StageLights && stageLightCount == 0)
        {
            // No stage lights at all: a camera headlight keeps the model readable.
            plan.Lights.Add(new LightData { Direction = new Vector4(SafeNormalize(view.Forward - (0.3f * Vector3.TransformNormal(Vector3.UnitY, view.CameraToWorld)), view.Forward), 0), Color = new Vector4(new Vector3(2.5f), 0) });
        }

        if (shadowIndex >= 0)
        {
            var shadowed = plan.Lights[shadowIndex];
            shadowed.Color.W = 1f;
            plan.Lights[shadowIndex] = shadowed;
            var shine = new Vector3(shadowed.Direction.X, shadowed.Direction.Y, shadowed.Direction.Z);
            plan.ShadowDirection = shine;
            plan.KeyTowards = new Vector4(-shine, 1f);
            plan.KeyIrradiance = new Vector3(shadowed.Color.X, shadowed.Color.Y, shadowed.Color.Z);
        }

        return plan;
    }

    /// <summary>Returns the linear RGB of a black-body colour temperature normalised to unit luminance (white without one).</summary>
    public static Vector3 TemperatureColor(float? kelvin)
    {
        if (kelvin is not { } k)
        {
            return Vector3.One;
        }

        // Planckian locus approximation (Kim et al.) to CIE xy, then XYZ -> linear Rec.709.
        var t = Math.Clamp(k, 1000f, 25000f);
        var x = t <= 4000f
            ? (-0.2661239e9f / (t * t * t)) - (0.2343589e6f / (t * t)) + (0.8776956e3f / t) + 0.179910f
            : (-3.0258469e9f / (t * t * t)) + (2.1070379e6f / (t * t)) + (0.2226347e3f / t) + 0.240390f;
        var y = t <= 2222f
            ? (-1.1063814f * x * x * x) - (1.34811020f * x * x) + (2.18555832f * x) - 0.20219683f
            : t <= 4000f
                ? (-0.9549476f * x * x * x) - (1.37418593f * x * x) + (2.09137015f * x) - 0.16748867f
                : (3.0817580f * x * x * x) - (5.87338670f * x * x) + (3.75112997f * x) - 0.37001483f;
        var bigX = x / y;
        var bigZ = (1f - x - y) / y;
        var rgb = new Vector3(
            (3.2404542f * bigX) - 1.5371385f - (0.4985314f * bigZ),
            (-0.9692660f * bigX) + 1.8760108f + (0.0415560f * bigZ),
            (0.0556434f * bigX) - 0.2040259f + (1.0572252f * bigZ));
        rgb = Vector3.Max(rgb, Vector3.Zero);
        var luminance = Luminance(rgb);
        return luminance > 0f ? rgb / luminance : Vector3.One;
    }

    public static float Luminance(Vector3 c) => (0.2126f * c.X) + (0.7152f * c.Y) + (0.0722f * c.Z);

    private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        var length = v.Length();
        return length > 1e-12f && float.IsFinite(length) ? v / length : fallback;
    }
}

/// <summary>Cascaded shadow maps for the dominant directional light.</summary>
internal static class ShadowCascades
{
    public const int Count = 3;

    /// <summary>Computes the light view-projections (standard depth) and the view-depth end of each cascade.</summary>
    public static (Matrix4x4[] ViewProjections, Vector3 Splits)? Compute(FrameView view, Vector3 shine, BoundingBox3D sceneBounds, int mapSize)
    {
        if (sceneBounds.IsEmpty || !sceneBounds.IsFinite)
        {
            return null;
        }

        var sceneCenter = sceneBounds.Center;
        var sceneRadius = MathF.Max(sceneBounds.Radius, 1e-3f);
        var near = MathF.Max(view.Near, 1e-4f);
        var farthest = Vector3.Dot(sceneCenter - view.CameraPosition, view.Forward) + sceneRadius;
        var far = MathF.Min(view.Far, farthest);
        if (!(far > near))
        {
            return null;
        }

        Span<float> ends = stackalloc float[Count];
        for (var i = 0; i < Count; i++)
        {
            var f = (i + 1) / (float)Count;
            var log = near * MathF.Pow(far / near, f);
            var linear = near + ((far - near) * f);
            ends[i] = (0.75f * log) + (0.25f * linear);
        }

        var up = MathF.Abs(shine.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX;
        var matrices = new Matrix4x4[Count];
        var start = near;
        Span<Vector3> corners = stackalloc Vector3[8];
        for (var i = 0; i < Count; i++)
        {
            var c = 0;
            foreach (var depth in (ReadOnlySpan<float>)[start, ends[i]])
            {
                corners[c++] = view.PointAtDepth(new Vector2(-1, -1), depth);
                corners[c++] = view.PointAtDepth(new Vector2(1, -1), depth);
                corners[c++] = view.PointAtDepth(new Vector2(-1, 1), depth);
                corners[c++] = view.PointAtDepth(new Vector2(1, 1), depth);
            }

            var center = Vector3.Zero;
            foreach (var p in corners)
            {
                center += p;
            }

            center /= 8f;
            var radius = 0f;
            foreach (var p in corners)
            {
                radius = MathF.Max(radius, Vector3.Distance(p, center));
            }

            radius = MathF.Ceiling(radius * 16f) / 16f;
            var back = radius + (2f * sceneRadius) + Vector3.Distance(center, sceneCenter);
            var lightView = Matrix4x4.CreateLookAt(center - (shine * back), center, up);
            var texel = 2f * radius / mapSize;
            var origin = Vector3.Transform(center, lightView);
            var snapped = new Vector3(MathF.Round(origin.X / texel) * texel, MathF.Round(origin.Y / texel) * texel, origin.Z);
            var projection = Matrix4x4.CreateOrthographicOffCenter(-radius, radius, -radius, radius, 0f, back + radius + (2f * sceneRadius));
            matrices[i] = lightView * Matrix4x4.CreateTranslation(origin.X - snapped.X, origin.Y - snapped.Y, 0) * projection;
            start = ends[i];
        }

        return (matrices, new Vector3(ends[0], ends[1], ends[2]));
    }
}
