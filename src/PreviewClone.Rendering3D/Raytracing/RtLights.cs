using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering3D.Internal;

namespace PreviewClone.Rendering3D.Raytracing;

/// <summary>Light kinds of <see cref="RtLight"/> (mirrored in the HLSL tracer).</summary>
internal enum RtLightKind : uint
{
    /// <summary>A distant light: a cone of directions (delta when the cone is empty).</summary>
    Distant = 0,

    /// <summary>A sphere light emitting from its whole surface.</summary>
    Sphere = 1,

    /// <summary>A one-sided rectangle emitting along its normal.</summary>
    Rect = 2,

    /// <summary>A one-sided disk emitting along its normal.</summary>
    Disk = 3,
}

/// <summary>One analytic light of the path tracers (80 bytes, mirrored by <c>LightRecord</c> in the HLSL tracer).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RtLight
{
    /// <summary>xyz = centre (direction towards the light for distant lights), w = <see cref="RtLightKind"/>.</summary>
    public Vector4 PositionType;

    /// <summary>xyz = half-width axis (rect) or radius axis (disk), w = radius (sphere) or cos(half angle) (distant).</summary>
    public Vector4 U;

    /// <summary>xyz = half-height axis (rect) or second radius axis (disk).</summary>
    public Vector4 V;

    /// <summary>xyz = emission normal (rect, disk), w = area.</summary>
    public Vector4 N;

    /// <summary>rgb = radiance (irradiance at normal incidence for distant lights).</summary>
    public Vector4 Radiance;

    /// <summary>Gets the kind.</summary>
    public readonly RtLightKind Kind => (RtLightKind)(uint)PositionType.W;
}

/// <summary>
/// Converts the stage's UsdLux lights (and the preset's analytic key light or headlight, as in the forward renderer) into
/// path-tracer lights. Units follow the forward renderer: area-light <c>intensity · 2^exposure · colour</c> is the emitted
/// radiance; a distant light's value is its irradiance; dome lights add uniform radiance to the environment, textured ones their map
/// (<see cref="DomeEnvironment"/>).
/// Cylinder lights are approximated by spheres of equal emitted power.
/// </summary>
internal static class RtLightBuilder
{
    /// <summary>The angular diameter given to the presets' analytic key lights (degrees).</summary>
    public const float KeyLightAngleDegrees = 2f;

    /// <summary>Builds the lights of one frame and the uniform radiance of the domes that are not in <paramref name="domes"/>.</summary>
    public static (RtLight[] Lights, Vector3 Ambient) Build(SceneSnapshot? snapshot, double timeCode, EnvironmentPreset preset, Matrix4x4 cameraToWorld, DomeEnvironment? domes = null)
    {
        var lights = new List<RtLight>();
        var ambient = Vector3.Zero;
        var up = snapshot?.StageInfo.UpAxis ?? UpAxis.Y;
        var worldFromEnv = Matrix4x4.Transpose(Lighting.EnvFromWorld(up));
        var stageLights = 0;
        if (snapshot is not null)
        {
            foreach (var light in snapshot.Lights)
            {
                if (!snapshot.IsEffectivelyVisible(light.Path))
                {
                    continue;
                }

                stageLights++;
                var world = snapshot.Transforms.GetWorld(light.Path, timeCode);
                var tint = light.Color * Lighting.TemperatureColor(light.ColorTemperature);
                var color = tint * light.EffectiveIntensity;
                var position = world.Translation;
                var normal = SafeNormalize(Vector3.TransformNormal(-Vector3.UnitZ, world), -Vector3.UnitY);
                var axisX = Vector3.TransformNormal(Vector3.UnitX, world);
                var axisY = Vector3.TransformNormal(Vector3.UnitY, world);
                var scale = (axisX.Length() + axisY.Length()) * 0.5f;
                switch (light.Kind)
                {
                    case SceneLightKind.Dome:
                        ambient += domes?.Contains(light.Path) == true ? Vector3.Zero : color;
                        break;
                    case SceneLightKind.Distant:
                        lights.Add(Distant(-normal, tint * light.DistantIrradiance, light.AngleDegrees));
                        break;
                    case SceneLightKind.Sphere:
                        var sphereRadius = light.Radius * scale;
                        lights.Add(Sphere(position, sphereRadius, tint * light.AreaRadiance(MathF.PI * sphereRadius * sphereRadius)));
                        break;
                    case SceneLightKind.Cylinder:
                        var radius = MathF.Max(light.Radius * scale, 1e-4f);
                        var length = light.Length * axisX.Length();
                        lights.Add(Sphere(position, radius, tint * light.AreaRadiance(2f * radius * length) * (length / (2f * radius))));
                        break;
                    case SceneLightKind.Rect:
                        var u = axisX * (light.Width * 0.5f);
                        var v = axisY * (light.Height * 0.5f);
                        lights.Add(new RtLight
                        {
                            PositionType = new Vector4(position, (float)RtLightKind.Rect),
                            U = new Vector4(u, 0f),
                            V = new Vector4(v, 0f),
                            N = new Vector4(normal, 4f * Vector3.Cross(u, v).Length()),
                            Radiance = new Vector4(tint * light.AreaRadiance(4f * Vector3.Cross(u, v).Length()), 0f),
                        });
                        break;
                    case SceneLightKind.Disk:
                        var du = axisX * light.Radius;
                        var dv = axisY * light.Radius;
                        lights.Add(new RtLight
                        {
                            PositionType = new Vector4(position, (float)RtLightKind.Disk),
                            U = new Vector4(du, 0f),
                            V = new Vector4(dv, 0f),
                            N = new Vector4(normal, MathF.PI * Vector3.Cross(du, dv).Length()),
                            Radiance = new Vector4(tint * light.AreaRadiance(MathF.PI * Vector3.Cross(du, dv).Length()), 0f),
                        });
                        break;
                }
            }
        }

        if (Lighting.KeyLight(preset) is { } key)
        {
            var towards = SafeNormalize(Vector3.TransformNormal(key.Towards, worldFromEnv), Vector3.UnitY);
            lights.Add(Distant(towards, key.Irradiance, KeyLightAngleDegrees));
        }
        else if (preset == EnvironmentPreset.StageLights && stageLights == 0)
        {
            // No stage lights at all: the forward renderer's camera headlight keeps the model readable.
            var forward = SafeNormalize(-new Vector3(cameraToWorld.M31, cameraToWorld.M32, cameraToWorld.M33), -Vector3.UnitZ);
            var cameraUp = Vector3.TransformNormal(Vector3.UnitY, cameraToWorld);
            var shine = SafeNormalize(forward - (0.3f * cameraUp), forward);
            lights.Add(Distant(-shine, new Vector3(2.5f), KeyLightAngleDegrees));
        }

        lights.RemoveAll(static l => Ggx.Luminance(new Vector3(l.Radiance.X, l.Radiance.Y, l.Radiance.Z)) <= 0f
                                     || (l.Kind is RtLightKind.Rect or RtLightKind.Disk && !(l.N.W > 1e-12f))
                                     || (l.Kind == RtLightKind.Sphere && !(l.U.W > 0f)));
        return ([.. lights], ambient);
    }

    private static RtLight Distant(Vector3 towards, Vector3 irradiance, float angleDegrees)
    {
        var halfAngle = Math.Clamp(angleDegrees, 0f, 180f) * 0.5f * MathF.PI / 180f;
        return new RtLight
        {
            PositionType = new Vector4(SafeNormalize(towards, Vector3.UnitY), (float)RtLightKind.Distant),
            U = new Vector4(0f, 0f, 0f, MathF.Cos(halfAngle)),
            Radiance = new Vector4(irradiance, 0f),
        };
    }

    private static RtLight Sphere(Vector3 center, float radius, Vector3 radiance) => new()
    {
        PositionType = new Vector4(center, (float)RtLightKind.Sphere),
        U = new Vector4(0f, 0f, 0f, MathF.Max(radius, 1e-4f)),
        N = new Vector4(0f, 0f, 0f, 4f * MathF.PI * radius * radius),
        Radiance = new Vector4(radiance, 0f),
    };

    private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        var length = v.Length();
        return length > 1e-12f && float.IsFinite(length) ? v / length : fallback;
    }
}
