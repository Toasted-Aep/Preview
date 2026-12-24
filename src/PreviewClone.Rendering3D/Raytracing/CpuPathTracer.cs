using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering3D.Internal;
using Vortice.DXGI;

namespace PreviewClone.Rendering3D.Raytracing;

/// <summary>
/// The managed, multi-threaded fallback path tracer used for offline export when DXR is unavailable (M4-DESIGN §5).
/// It traces world-space triangles through a SAH <see cref="CpuBvh"/> with the same BSDF subset, lights, environment
/// importance sampling, Shadow Distance and delta-tracked volumes as the HLSL kernel (<see cref="PathTracerShaders"/>),
/// and produces linear premultiplied radiance plus the reverse-Z depth of the primary hit for the composite pass.
/// </summary>
internal sealed class CpuPathTracer
{
    private const float MinRoughness = Ggx.MinRoughness;
    private readonly CpuScene _scene;
    private readonly RtLight[] _lights;
    private readonly EnvironmentDistribution _env;
    private readonly Matrix4x4 _envFromWorld;
    private readonly Matrix4x4 _worldFromEnv;
    private readonly Vector3 _backgroundScale;
    private readonly float _envSelect;
    private readonly float _lightSelect;
    private readonly PathTraceOptions _options;
    private readonly bool _transparentBackground;

    private CpuPathTracer(CpuScene scene, FrameInputs f, PathTraceOptions options)
    {
        _scene = scene;
        _options = options;
        (_lights, var ambient) = RtLightBuilder.Build(scene.Snapshot, f.TimeCode, f.Environment, f.View.CameraToWorld, scene.Domes);
        _env = EnvironmentDistribution.Get(f.Environment, ambient, scene.Domes);
        _envFromWorld = Lighting.EnvFromWorld(scene.Snapshot?.StageInfo.UpAxis ?? UpAxis.Y);
        _worldFromEnv = Matrix4x4.Transpose(_envFromWorld);
        _backgroundScale = Lighting.Background(f.Environment).Scale;
        _envSelect = _env.Total > 0f ? (_lights.Length > 0 ? 0.5f : 1f) : 0f;
        _lightSelect = _lights.Length == 0 ? 0f : (1f - _envSelect) / _lights.Length;
        _transparentBackground = f.TransparentBackground;
    }

    /// <summary>Renders one frame (or tile) of <paramref name="f"/>: radiance (premultiplied, averaged) and device depth.</summary>
    public static (Vector4[] Radiance, float[] Depth) Render(PathTraceScene scene, FrameInputs f, PathTraceOptions options, IProgress<double>? progress, CancellationToken ct)
    {
        var tracer = new CpuPathTracer(CpuScene.Build(scene, f.TimeCode), f, options);
        return tracer.Render(f.View, options.TargetSamples, progress, ct);
    }

    private (Vector4[] Radiance, float[] Depth) Render(FrameView view, int samples, IProgress<double>? progress, CancellationToken ct)
    {
        var width = view.Width;
        var height = view.Height;
        var radiance = new Vector4[width * height];
        var depth = new float[width * height];
        var rowsDone = 0;
        samples = Math.Max(1, samples);
        Parallel.For(0, height, new ParallelOptions { CancellationToken = ct }, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var index = (y * width) + x;
                var sum = Vector4.Zero;
                for (var s = 0; s < samples; s++)
                {
                    var rng = new PcgRandom((uint)index, (uint)s);
                    var jitter = new Vector2(rng.Next(), rng.Next());
                    var dir = PixelDirection(view, new Vector2(x, y) + jitter);
                    sum += TracePath(view.CameraPosition, dir, ref rng);
                }

                radiance[index] = sum / samples;
                var center = PixelDirection(view, new Vector2(x + 0.5f, y + 0.5f));
                var hit = _scene.Closest(view.CameraPosition, center, float.MaxValue, skipTransmissive: true);
                if (hit.Found)
                {
                    var clip = Vector4.Transform(new Vector4(view.CameraPosition + (center * hit.T), 1f), view.ViewProjection);
                    depth[index] = Math.Clamp(clip.Z / clip.W, 0f, 1f);
                }
            }

            progress?.Report(Interlocked.Increment(ref rowsDone) / (double)height);
        });
        return (radiance, depth);
    }

    private static Vector3 PixelDirection(FrameView view, Vector2 pixel)
    {
        return view.RayDirection(new Vector2((pixel.X / view.Width * 2f) - 1f, 1f - (pixel.Y / view.Height * 2f)));
    }

    // ------------------------------------------------------------------ path (mirrors TracePath in the HLSL kernel)

    private Vector4 TracePath(Vector3 origin, Vector3 dir, ref PcgRandom rng)
    {
        var radiance = Vector3.Zero;
        var throughput = Vector3.One;
        var alpha = 0f;
        var specularChain = true;
        var lastDelta = true;
        var lastPdf = 0f;
        var depth = 0;
        for (var iteration = 0; iteration < 64; iteration++)
        {
            var hit = _scene.Closest(origin, dir, float.MaxValue, skipTransmissive: false);
            var tSurface = hit.Found ? hit.T : float.MaxValue;
            if (_scene.Volumes.Length > 0 && TrackVolumes(origin, dir, tSurface, ref rng, ref radiance, throughput, out var tVolume, out var volumeIndex))
            {
                alpha = 1f;
                specularChain = false;
                if (depth >= _options.MaxBounces)
                {
                    break;
                }

                throughput *= _scene.Volumes[volumeIndex].Albedo;
                var p = origin + (dir * tVolume);
                radiance += throughput * SampleDirect(p, Vector3.Zero, null, default, -dir, ref rng);
                var z = 1f - (2f * rng.Next());
                var phi = 2f * MathF.PI * rng.Next();
                var r = MathF.Sqrt(MathF.Max(0f, 1f - (z * z)));
                origin = p;
                dir = new Vector3(r * MathF.Cos(phi), r * MathF.Sin(phi), z);
                lastDelta = false;
                lastPdf = 1f / (4f * MathF.PI);
                depth++;
            }
            else
            {
                var lightRadiance = Vector3.Zero;
                var lightPdf = 0f;
                var light = depth > 0 || !specularChain ? IntersectLights(origin, dir, tSurface, out _, out lightRadiance, out lightPdf) : -1;
                if (light >= 0)
                {
                    var w = lastDelta ? 1f : PowerHeuristic(lastPdf, lightPdf * _lightSelect);
                    radiance += throughput * lightRadiance * w;
                    alpha = 1f;
                    break;
                }

                if (!hit.Found)
                {
                    if (specularChain)
                    {
                        if (!_transparentBackground)
                        {
                            radiance += throughput * _env.LookupBilinear(EnvDir(dir)) * _backgroundScale;
                            alpha = 1f;
                        }
                    }
                    else
                    {
                        var le = _env.Lookup(EnvDir(dir)) + DistantRadiance(dir, out var pdfDistant);
                        var envPdf = (_env.Pdf(EnvDir(dir)) * _envSelect) + pdfDistant;
                        var w = lastDelta ? 1f : PowerHeuristic(lastPdf, envPdf);
                        radiance += throughput * le * w;
                        alpha = 1f;
                    }

                    break;
                }

                var s = _scene.LoadSurface(hit, dir);
                if (s.Opacity < 1f && rng.Next() >= s.Opacity)
                {
                    var straight = s.Ior <= 1.0001f;
                    if (!SampleDielectric(s, dir, ref rng, out var l, out var weight))
                    {
                        break;
                    }

                    if (!straight)
                    {
                        specularChain = false;
                        alpha = 1f;
                    }

                    throughput *= weight;
                    origin = Offset(s.P, s.Ng, Vector3.Dot(l, s.Ng) >= 0f);
                    dir = l;
                    if (!straight)
                    {
                        lastDelta = true;
                        depth++;
                        if (depth > _options.MaxBounces)
                        {
                            break;
                        }
                    }

                    continue;
                }

                alpha = 1f;
                specularChain = false;
                radiance += throughput * s.Emissive;
                if (depth >= _options.MaxBounces)
                {
                    break;
                }

                var v = -dir;
                var nov = MathF.Max(Vector3.Dot(s.N, v), 1e-4f);
                var lobes = Lobes.Compute(s, nov);
                radiance += throughput * SampleDirect(s.P, s.Ng, s, lobes, v, ref rng);
                if (!SampleBsdf(s, lobes, v, ref rng, out var next, out var bsdfWeight, out var pdf))
                {
                    break;
                }

                throughput *= bsdfWeight;
                origin = Offset(s.P, s.Ng, true);
                dir = next;
                lastDelta = false;
                lastPdf = pdf;
                depth++;
            }

            if (depth >= 3)
            {
                var q = Math.Clamp(MathF.Max(throughput.X, MathF.Max(throughput.Y, throughput.Z)), 0.05f, 0.95f);
                if (rng.Next() >= q)
                {
                    break;
                }

                throughput /= q;
            }

            if (!float.IsFinite(throughput.X + throughput.Y + throughput.Z))
            {
                break;
            }
        }

        if (!float.IsFinite(radiance.X + radiance.Y + radiance.Z))
        {
            radiance = Vector3.Zero;
        }

        return new Vector4(radiance, alpha);
    }

    private static Vector3 Offset(Vector3 p, Vector3 n, bool positive)
        => p + (n * ((positive ? 1f : -1f) * 1e-3f * (1f + (p.Length() * 1e-3f))));

    private Vector3 EnvDir(Vector3 world) => Vector3.Normalize(Vector3.TransformNormal(world, _envFromWorld));

    private static float PowerHeuristic(float a, float b)
    {
        var a2 = a * a;
        return a2 / MathF.Max(a2 + (b * b), 1e-30f);
    }

    // ------------------------------------------------------------------ BSDF

    private readonly struct Lobes
    {
        public float BaseScale { get; init; }

        public Vector3 WDiffuse { get; init; }

        public float PCc { get; init; }

        public float PSpec { get; init; }

        public float PDiff { get; init; }

        public static Lobes Compute(in CpuSurface s, float nov)
        {
            var ecc = s.Clearcoat > 0f ? s.Clearcoat * SpecularAlbedoLut.Albedo(new Vector3(0.04f), nov, s.CcRoughness).X : 0f;
            var baseScale = 1f - ecc;
            var espec = SpecularAlbedoLut.Albedo(s.F0, nov, s.Roughness);
            var wDiffuse = (Vector3.One - espec) * s.Diffuse * baseScale;
            var pc = ecc;
            var ps = Ggx.Luminance(espec) * baseScale;
            var pd = Ggx.Luminance(wDiffuse);
            var sum = pc + ps + pd;
            var inv = sum > 0f ? 1f / sum : 0f;
            return new Lobes { BaseScale = baseScale, WDiffuse = wDiffuse, PCc = pc * inv, PSpec = ps * inv, PDiff = pd * inv };
        }
    }

    private static Vector3 EvalBsdf(in CpuSurface s, in Lobes lobes, Vector3 v, Vector3 l, out float pdf)
    {
        pdf = 0f;
        var nol = Vector3.Dot(s.N, l);
        var nov = MathF.Max(Vector3.Dot(s.N, v), 1e-4f);
        if (nol <= 0f || Vector3.Dot(s.Ng, l) <= 0f)
        {
            return Vector3.Zero;
        }

        var h = Vector3.Normalize(v + l);
        var noh = Math.Clamp(Vector3.Dot(s.N, h), 0f, 1f);
        var voh = Math.Clamp(Vector3.Dot(v, h), 0f, 1f);
        var a = s.Roughness * s.Roughness;
        var spec = Ggx.D(noh, a) * Ggx.G2(nov, nol, a) / (4f * nov * nol) * Ggx.Schlick(s.F0, voh);
        var f = (lobes.BaseScale * spec) + (lobes.WDiffuse / MathF.PI);
        pdf = (lobes.PSpec * Ggx.ReflectionPdf(noh, nov, a)) + (lobes.PDiff * nol / MathF.PI);
        if (lobes.PCc > 0f)
        {
            var ac = s.CcRoughness * s.CcRoughness;
            f += s.Clearcoat * Ggx.D(noh, ac) * Ggx.G2(nov, nol, ac) / (4f * nov * nol) * Ggx.Schlick(new Vector3(0.04f), voh);
            pdf += lobes.PCc * Ggx.ReflectionPdf(noh, nov, ac);
        }

        return f * nol;
    }

    private static bool SampleBsdf(in CpuSurface s, in Lobes lobes, Vector3 v, ref PcgRandom rng, out Vector3 l, out Vector3 weight, out float pdf)
    {
        var (t, b) = Ggx.Basis(s.N);
        var vl = new Vector3(Vector3.Dot(v, t), Vector3.Dot(v, b), Vector3.Dot(v, s.N));
        var u = rng.Next();
        var u1 = rng.Next();
        var u2 = rng.Next();
        if (u < lobes.PDiff)
        {
            var r = MathF.Sqrt(u1);
            var phi = 2f * MathF.PI * u2;
            l = (t * (r * MathF.Cos(phi))) + (b * (r * MathF.Sin(phi))) + (s.N * MathF.Sqrt(MathF.Max(0f, 1f - u1)));
        }
        else
        {
            var a = u < lobes.PDiff + lobes.PSpec ? s.Roughness * s.Roughness : s.CcRoughness * s.CcRoughness;
            var hl = Ggx.SampleVndf(vl, a, u1, u2);
            var ll = Ggx.Reflect(-vl, hl);
            l = (t * ll.X) + (b * ll.Y) + (s.N * ll.Z);
        }

        var value = EvalBsdf(s, lobes, v, l, out pdf);
        weight = pdf > 0f ? value / pdf : Vector3.Zero;
        return pdf > 0f;
    }

    private static bool SampleDielectric(in CpuSurface s, Vector3 rayDir, ref PcgRandom rng, out Vector3 l, out Vector3 weight)
    {
        var v = -rayDir;
        var entering = Vector3.Dot(s.NgOut, v) > 0f;
        var eta = entering ? 1f / s.Ior : s.Ior;
        var n = s.N;
        var a = s.Roughness * s.Roughness;
        var (t, b) = Ggx.Basis(n);
        var vl = new Vector3(Vector3.Dot(v, t), Vector3.Dot(v, b), Vector3.Dot(v, n));
        var u1 = rng.Next();
        var u2 = rng.Next();
        Vector3 m;
        if (vl.Z > 0f)
        {
            var ml = Ggx.SampleVndf(vl, a, u1, u2);
            m = (t * ml.X) + (b * ml.Y) + (n * ml.Z);
        }
        else
        {
            m = n;
        }

        var cosI = Vector3.Dot(v, m);
        var fresnel = Ggx.FresnelDielectric(cosI, eta);
        weight = Vector3.One;
        if (rng.Next() < fresnel)
        {
            l = Ggx.Reflect(-v, m);
            if (Vector3.Dot(l, s.Ng) <= 0f)
            {
                return false;
            }
        }
        else
        {
            var k = 1f - (eta * eta * (1f - (cosI * cosI)));
            if (k < 0f)
            {
                l = default;
                return false;
            }

            l = Vector3.Normalize((eta * -v) + (((eta * cosI) - MathF.Sqrt(k)) * m));
            if (Vector3.Dot(l, s.Ng) >= 0f)
            {
                return false;
            }
        }

        var nov = MathF.Max(Vector3.Dot(n, v), 1e-4f);
        var nol = MathF.Abs(Vector3.Dot(n, l));
        weight *= Ggx.G2(nov, nol, a) / Ggx.G1(nov, a);
        return true;
    }

    // ------------------------------------------------------------------ lights and environment

    private bool SampleLight(int k, Vector3 p, float u1, float u2, out Vector3 dir, out float dist, out Vector3 radiance, out float pdf)
    {
        var light = _lights[k];
        radiance = new Vector3(light.Radiance.X, light.Radiance.Y, light.Radiance.Z);
        dist = float.MaxValue;
        dir = default;
        pdf = 0f;
        switch (light.Kind)
        {
            case RtLightKind.Distant:
            {
                var cosMax = light.U.W;
                var axis = new Vector3(light.PositionType.X, light.PositionType.Y, light.PositionType.Z);
                if (cosMax >= 0.9999999f)
                {
                    dir = axis;
                    pdf = -1f;
                    return true;
                }

                var solid = 2f * MathF.PI * (1f - cosMax);
                var c = 1f - (u1 * (1f - cosMax));
                var sn = MathF.Sqrt(MathF.Max(0f, 1f - (c * c)));
                var phi = 2f * MathF.PI * u2;
                var (t, b) = Ggx.Basis(axis);
                dir = Vector3.Normalize((t * (sn * MathF.Cos(phi))) + (b * (sn * MathF.Sin(phi))) + (axis * c));
                radiance /= solid;
                pdf = 1f / solid;
                return true;
            }

            case RtLightKind.Sphere:
            {
                var c = new Vector3(light.PositionType.X, light.PositionType.Y, light.PositionType.Z);
                var r = light.U.W;
                var toC = c - p;
                var d2 = toC.LengthSquared();
                if (d2 <= r * r * 1.0001f)
                {
                    return false;
                }

                var d = MathF.Sqrt(d2);
                var axis = toC / d;
                var sin2 = r * r / d2;
                var oneMinusCos = sin2 / (1f + MathF.Sqrt(MathF.Max(1f - sin2, 0f)));
                var cosT = 1f - (u1 * oneMinusCos);
                var sinT = MathF.Sqrt(MathF.Max(0f, 1f - (cosT * cosT)));
                var phi = 2f * MathF.PI * u2;
                var (t, b) = Ggx.Basis(axis);
                dir = Vector3.Normalize((t * (sinT * MathF.Cos(phi))) + (b * (sinT * MathF.Sin(phi))) + (axis * cosT));
                var proj = Vector3.Dot(toC, dir);
                var disc = (r * r) - (d2 - (proj * proj));
                dist = proj - MathF.Sqrt(MathF.Max(disc, 0f));
                pdf = 1f / (2f * MathF.PI * oneMinusCos);
                return true;
            }

            default:
            {
                var center = new Vector3(light.PositionType.X, light.PositionType.Y, light.PositionType.Z);
                var u = new Vector3(light.U.X, light.U.Y, light.U.Z);
                var v = new Vector3(light.V.X, light.V.Y, light.V.Z);
                Vector3 q;
                if (light.Kind == RtLightKind.Rect)
                {
                    q = center + (u * ((2f * u1) - 1f)) + (v * ((2f * u2) - 1f));
                }
                else
                {
                    var r = MathF.Sqrt(u1);
                    var phi = 2f * MathF.PI * u2;
                    q = center + (u * (r * MathF.Cos(phi))) + (v * (r * MathF.Sin(phi)));
                }

                var toQ = q - p;
                var dd = toQ.LengthSquared();
                dist = MathF.Sqrt(dd);
                dir = toQ / MathF.Max(dist, 1e-12f);
                var cosL = -Vector3.Dot(dir, new Vector3(light.N.X, light.N.Y, light.N.Z));
                if (cosL <= 1e-6f || dist <= 1e-6f)
                {
                    return false;
                }

                pdf = dd / (light.N.W * cosL);
                return true;
            }
        }
    }

    private int IntersectLights(Vector3 o, Vector3 d, float tMax, out float tHit, out Vector3 radiance, out float pdf)
    {
        var best = -1;
        tHit = tMax;
        radiance = Vector3.Zero;
        pdf = 0f;
        for (var k = 0; k < _lights.Length; k++)
        {
            var light = _lights[k];
            var c = new Vector3(light.PositionType.X, light.PositionType.Y, light.PositionType.Z);
            switch (light.Kind)
            {
                case RtLightKind.Distant:
                    continue;
                case RtLightKind.Sphere:
                {
                    var r = light.U.W;
                    var oc = o - c;
                    var bq = Vector3.Dot(oc, d);
                    var cq = oc.LengthSquared() - (r * r);
                    if (cq <= 0f)
                    {
                        continue;
                    }

                    var disc = (bq * bq) - cq;
                    if (disc < 0f)
                    {
                        continue;
                    }

                    var t = -bq - MathF.Sqrt(disc);
                    if (t > 1e-4f && t < tHit)
                    {
                        var sin2 = r * r / oc.LengthSquared();
                        var oneMinusCos = sin2 / (1f + MathF.Sqrt(MathF.Max(1f - sin2, 0f)));
                        tHit = t;
                        best = k;
                        radiance = new Vector3(light.Radiance.X, light.Radiance.Y, light.Radiance.Z);
                        pdf = 1f / (2f * MathF.PI * oneMinusCos);
                    }

                    continue;
                }

                default:
                {
                    var n = new Vector3(light.N.X, light.N.Y, light.N.Z);
                    var denom = Vector3.Dot(d, n);
                    if (denom >= -1e-8f)
                    {
                        continue;
                    }

                    var t = Vector3.Dot(c - o, n) / denom;
                    if (t <= 1e-4f || t >= tHit)
                    {
                        continue;
                    }

                    var q = o + (d * t) - c;
                    var u = new Vector3(light.U.X, light.U.Y, light.U.Z);
                    var v = new Vector3(light.V.X, light.V.Y, light.V.Z);
                    var su = Vector3.Dot(q, u) / u.LengthSquared();
                    var sv = Vector3.Dot(q, v) / v.LengthSquared();
                    var inside = light.Kind == RtLightKind.Rect ? MathF.Abs(su) <= 1f && MathF.Abs(sv) <= 1f : (su * su) + (sv * sv) <= 1f;
                    if (!inside)
                    {
                        continue;
                    }

                    tHit = t;
                    best = k;
                    radiance = new Vector3(light.Radiance.X, light.Radiance.Y, light.Radiance.Z);
                    pdf = t * t / (light.N.W * -denom);
                    continue;
                }
            }
        }

        return best;
    }

    private Vector3 DistantRadiance(Vector3 d, out float pdfSum)
    {
        var sum = Vector3.Zero;
        pdfSum = 0f;
        foreach (var light in _lights)
        {
            if (light.Kind != RtLightKind.Distant || light.U.W >= 0.9999999f)
            {
                continue;
            }

            if (Vector3.Dot(d, new Vector3(light.PositionType.X, light.PositionType.Y, light.PositionType.Z)) >= light.U.W)
            {
                var solid = 2f * MathF.PI * (1f - light.U.W);
                sum += new Vector3(light.Radiance.X, light.Radiance.Y, light.Radiance.Z) / solid;
                pdfSum += _lightSelect / solid;
            }
        }

        return sum;
    }

    private Vector3 SampleDirect(Vector3 p, Vector3 offsetNormal, CpuSurface? surface, in Lobes lobes, Vector3 v, ref PcgRandom rng)
    {
        if (_envSelect <= 0f && _lights.Length == 0)
        {
            return Vector3.Zero;
        }

        var u = rng.Next();
        var u1 = rng.Next();
        var u2 = rng.Next();
        Vector3 dir;
        Vector3 radiance;
        var dist = float.MaxValue;
        var lightPdf = 0f;
        var delta = false;
        var sky = false;
        if (u < _envSelect)
        {
            var sample = _env.Sample(u1, u2);
            if (sample.Pdf <= 0f)
            {
                return Vector3.Zero;
            }

            dir = Vector3.Normalize(Vector3.TransformNormal(sample.Direction, _worldFromEnv));
            radiance = sample.Radiance;
            sky = true;
        }
        else
        {
            var k = Math.Min((int)((u - _envSelect) / (1f - _envSelect) * _lights.Length), _lights.Length - 1);
            if (!SampleLight(k, p, u1, u2, out dir, out dist, out radiance, out var pdf))
            {
                return Vector3.Zero;
            }

            if (pdf < 0f)
            {
                delta = true;
            }
            else if (_lights[k].Kind == RtLightKind.Distant)
            {
                sky = true;
            }
            else
            {
                lightPdf = pdf * _lightSelect;
            }
        }

        if (sky)
        {
            radiance = _env.Lookup(EnvDir(dir)) + DistantRadiance(dir, out var pdfDistant);
            lightPdf = (_env.Pdf(EnvDir(dir)) * _envSelect) + pdfDistant;
            if (lightPdf <= 0f)
            {
                return Vector3.Zero;
            }
        }

        Vector3 f;
        float bsdfPdf;
        if (surface is { } s)
        {
            f = EvalBsdf(s, lobes, v, dir, out bsdfPdf);
        }
        else
        {
            f = new Vector3(1f / (4f * MathF.PI));
            bsdfPdf = 1f / (4f * MathF.PI);
        }

        if (f.X <= 0f && f.Y <= 0f && f.Z <= 0f)
        {
            return Vector3.Zero;
        }

        var origin = surface is null ? p : Offset(p, offsetNormal, Vector3.Dot(dir, offsetNormal) >= 0f);
        var visibility = Visibility(origin, dir, dist * 0.9999f, ref rng);
        if (visibility <= 0f)
        {
            return Vector3.Zero;
        }

        if (delta)
        {
            return f * radiance * visibility / _lightSelect;
        }

        return f * radiance * visibility * PowerHeuristic(lightPdf, bsdfPdf) / lightPdf;
    }

    private float Visibility(Vector3 o, Vector3 d, float tMax, ref PcgRandom rng)
    {
        if (_options.ShadowDistance >= 0f)
        {
            tMax = MathF.Min(tMax, _options.ShadowDistance * (0.75f + (0.25f * rng.Next())));
        }

        if (tMax <= 0f)
        {
            return 1f;
        }

        var transmit = _scene.Transmittance(o, d, tMax);
        return transmit <= 0f ? 0f : transmit * VolumeTransmittance(o, d, tMax, ref rng);
    }

    // ------------------------------------------------------------------ volumes

    private bool TrackVolumes(Vector3 o, Vector3 d, float tMax, ref PcgRandom rng, ref Vector3 radiance, Vector3 throughput, out float tCollision, out int volumeIndex)
    {
        tCollision = tMax;
        volumeIndex = 0;
        var collided = false;
        for (var k = 0; k < _scene.Volumes.Length; k++)
        {
            var volume = _scene.Volumes[k];
            if (volume.Majorant <= 0f || !volume.Interval(o, d, tCollision, out var io, out var id, out var t0, out var t1))
            {
                continue;
            }

            var t = t0;
            for (var step = 0; step < 1024; step++)
            {
                t -= MathF.Log(1f - rng.Next()) / volume.Majorant;
                if (t >= t1)
                {
                    break;
                }

                var p = io + (id * t);
                var sigma = volume.Density(p);
                radiance += throughput * volume.EmissionAt(p, sigma) / volume.Majorant;
                if (rng.Next() * volume.Majorant < sigma)
                {
                    tCollision = t;
                    volumeIndex = k;
                    collided = true;
                    break;
                }
            }
        }

        return collided;
    }

    private float VolumeTransmittance(Vector3 o, Vector3 d, float tMax, ref PcgRandom rng)
    {
        var tr = 1f;
        foreach (var volume in _scene.Volumes)
        {
            if (tr <= 0f)
            {
                break;
            }

            if (volume.Majorant <= 0f || !volume.Interval(o, d, tMax, out var io, out var id, out var t0, out var t1))
            {
                continue;
            }

            var t = t0;
            for (var step = 0; step < 256; step++)
            {
                t -= MathF.Log(1f - rng.Next()) / volume.Majorant;
                if (t >= t1)
                {
                    break;
                }

                tr *= 1f - Math.Clamp(volume.Density(io + (id * t)) / volume.Majorant, 0f, 1f);
                if (tr < 1e-3f)
                {
                    tr = 0f;
                    break;
                }
            }
        }

        return tr;
    }
}

/// <summary>A shading point of the managed tracer (mirrors <c>Surface</c> in the HLSL kernel).</summary>
internal readonly struct CpuSurface
{
    public Vector3 P { get; init; }

    public Vector3 N { get; init; }

    public Vector3 Ng { get; init; }

    public Vector3 NgOut { get; init; }

    public Vector3 Diffuse { get; init; }

    public Vector3 F0 { get; init; }

    public Vector3 Emissive { get; init; }

    public float Roughness { get; init; }

    public float Clearcoat { get; init; }

    public float CcRoughness { get; init; }

    public float Opacity { get; init; }

    public float Ior { get; init; }
}

/// <summary>A ray hit of <see cref="CpuScene"/>.</summary>
internal readonly record struct CpuHit(bool Found, float T, int Triangle, float U, float V);

/// <summary>The world-space triangles, materials, textures and volumes of one frame for the managed tracer.</summary>
internal sealed class CpuScene
{
    private Vector3[] _p0 = [];
    private Vector3[] _e1 = [];
    private Vector3[] _e2 = [];
    private int[] _vertexIndex = [];      // 3 per triangle into the vertex arrays
    private int[] _triangleMaterial = [];
    private bool[] _triangleVertexColor = [];
    private Vector3[] _positions = [];
    private Vector3[] _normals = [];
    private Vector2[] _uvs = [];
    private Vector4[] _tangents = [];
    private Vector4[] _colors = [];
    private CpuMaterial[] _materials = [];
    private CpuBvh _bvh = null!;

    public SceneSnapshot? Snapshot { get; private init; }

    public DomeEnvironment? Domes { get; private init; }

    public CpuVolume[] Volumes { get; private set; } = [];

    /// <summary>Flattens the traced draws (with their instance transforms) into world space and builds the BVH.</summary>
    public static CpuScene Build(PathTraceScene scene, double timeCode)
    {
        var result = new CpuScene { Snapshot = scene.Snapshot, Domes = scene.Domes };
        result._materials = [.. scene.Materials.Select(m => new CpuMaterial(m, scene.Decoder))];
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        var tangents = new List<Vector4>();
        var colors = new List<Vector4>();
        var indices = new List<int>();
        var materials = new List<int>();
        var vertexColors = new List<bool>();
        foreach (var group in scene.Draws.GroupBy(d => d.Draw.Mesh, ReferenceEqualityComparer.Instance))
        {
            var mesh = (SceneMesh)group.Key!;
            var vertices = MeshBuilder.BuildVertices(mesh);
            var world = group.First().World;
            var transforms = mesh.InstanceTransforms is { Count: > 0 } list ? list : [Matrix4x4.Identity];
            foreach (var instance in transforms)
            {
                var m = instance * world;
                Matrix4x4.Invert(m, out var inverse);
                var normalMatrix = Matrix4x4.Transpose(inverse);
                var baseVertex = positions.Count;
                foreach (var v in vertices)
                {
                    positions.Add(Vector3.Transform(v.Position, m));
                    var n = Vector3.TransformNormal(v.Normal, normalMatrix);
                    normals.Add(n.LengthSquared() > 1e-20f ? Vector3.Normalize(n) : Vector3.Zero);
                    uvs.Add(v.Uv);
                    tangents.Add(new Vector4(Vector3.TransformNormal(new Vector3(v.Tangent.X, v.Tangent.Y, v.Tangent.Z), m), v.Tangent.W));
                    colors.Add(v.Color);
                }

                foreach (var path in group)
                {
                    var part = path.Draw.Part;
                    var end = part.StartIndex + (part.IndexCount / 3 * 3);
                    for (var i = part.StartIndex; i + 2 < end + 0 && i + 2 < mesh.Indices.Length; i += 3)
                    {
                        indices.Add(baseVertex + (int)mesh.Indices[i]);
                        indices.Add(baseVertex + (int)mesh.Indices[i + 1]);
                        indices.Add(baseVertex + (int)mesh.Indices[i + 2]);
                        materials.Add(path.Draw.MaterialSlot);
                        vertexColors.Add(path.Draw.VertexColor);
                    }
                }
            }
        }

        result._positions = [.. positions];
        result._normals = [.. normals];
        result._uvs = [.. uvs];
        result._tangents = [.. tangents];
        result._colors = [.. colors];
        result._vertexIndex = [.. indices];
        result._triangleMaterial = [.. materials];
        result._triangleVertexColor = [.. vertexColors];
        var count = materials.Count;
        var p0 = new Vector3[count];
        var p1 = new Vector3[count];
        var p2 = new Vector3[count];
        result._e1 = new Vector3[count];
        result._e2 = new Vector3[count];
        for (var t = 0; t < count; t++)
        {
            p0[t] = result._positions[indices[t * 3]];
            p1[t] = result._positions[indices[(t * 3) + 1]];
            p2[t] = result._positions[indices[(t * 3) + 2]];
            result._e1[t] = p1[t] - p0[t];
            result._e2[t] = p2[t] - p0[t];
        }

        result._p0 = p0;
        result._bvh = new CpuBvh(p0, p1, p2);
        result.Volumes = [.. scene.Volumes.Select(v => new CpuVolume(v)).Where(v => v.Majorant > 0f)];
        _ = timeCode;
        return result;
    }

    /// <summary>The closest hit; cutout holes are skipped (and surfaces with opacity &lt; 1 when <paramref name="skipTransmissive"/>).</summary>
    public CpuHit Closest(Vector3 origin, Vector3 direction, float tMax, bool skipTransmissive)
    {
        var visitor = new ClosestVisitor(this, origin, direction, skipTransmissive);
        _bvh.Traverse(origin, direction, tMax, ref visitor);
        return visitor.Best;
    }

    /// <summary>Visibility along a segment: 0 when blocked, otherwise the product of straight (ior 1) transmissions.</summary>
    public float Transmittance(Vector3 origin, Vector3 direction, float tMax)
    {
        var visitor = new ShadowVisitor(this, origin, direction);
        _bvh.Traverse(origin, direction, tMax, ref visitor);
        return visitor.Blocked ? 0f : visitor.Transmit;
    }

    /// <summary>Evaluates the shading point of a hit (two-sided: normals on the incoming ray's side).</summary>
    public CpuSurface LoadSurface(CpuHit hit, Vector3 rayDir)
    {
        var t = hit.Triangle;
        int a = _vertexIndex[t * 3], b = _vertexIndex[(t * 3) + 1], c = _vertexIndex[(t * 3) + 2];
        var w = 1f - hit.U - hit.V;
        var p = (_positions[a] * w) + (_positions[b] * hit.U) + (_positions[c] * hit.V);
        var n = (_normals[a] * w) + (_normals[b] * hit.U) + (_normals[c] * hit.V);
        var uv = (_uvs[a] * w) + (_uvs[b] * hit.U) + (_uvs[c] * hit.V);
        var tangent = (_tangents[a] * w) + (_tangents[b] * hit.U) + (_tangents[c] * hit.V);
        var color = (_colors[a] * w) + (_colors[b] * hit.U) + (_colors[c] * hit.V);
        var ng = Vector3.Normalize(Vector3.Cross(_e1[t], _e2[t]));
        n = n.LengthSquared() > 1e-20f ? Vector3.Normalize(n) : ng;
        if (Vector3.Dot(ng, n) < 0f)
        {
            ng = -ng;
        }

        var ngOut = ng;
        var material = _materials[_triangleMaterial[t]];
        var vertexColor = _triangleVertexColor[t];
        var shading = material.Evaluate(uv, color, vertexColor, n, tangent);
        n = shading.Normal;
        var v = -rayDir;
        if (Vector3.Dot(ng, v) < 0f)
        {
            ng = -ng;
            n = -n;
        }

        if (Vector3.Dot(n, v) < 1e-4f)
        {
            n = ng;
        }

        return new CpuSurface
        {
            P = p,
            N = n,
            Ng = ng,
            NgOut = ngOut,
            Diffuse = shading.Diffuse,
            F0 = shading.F0,
            Emissive = shading.Emissive,
            Roughness = shading.Roughness,
            Clearcoat = shading.Clearcoat,
            CcRoughness = shading.CcRoughness,
            Opacity = shading.Opacity,
            Ior = shading.Ior,
        };
    }

    private bool Intersect(int t, Vector3 o, Vector3 d, float tMax, out float hitT, out float u, out float v)
    {
        // Möller–Trumbore; u, v weight vertices 1 and 2 (the DXR barycentrics).
        hitT = 0f;
        u = 0f;
        v = 0f;
        var e1 = _e1[t];
        var e2 = _e2[t];
        var pv = Vector3.Cross(d, e2);
        var det = Vector3.Dot(e1, pv);
        if (MathF.Abs(det) < 1e-20f)
        {
            return false;
        }

        var inv = 1f / det;
        var tv = o - _p0[t];
        u = Vector3.Dot(tv, pv) * inv;
        if (u < 0f || u > 1f)
        {
            return false;
        }

        var qv = Vector3.Cross(tv, e1);
        v = Vector3.Dot(d, qv) * inv;
        if (v < 0f || u + v > 1f)
        {
            return false;
        }

        hitT = Vector3.Dot(e2, qv) * inv;
        return hitT > 1e-6f && hitT < tMax;
    }

    // 0 = solid, 1 = cutout hole, 2 = transmissive (opacity < 1) with the transmitted fraction.
    private int CandidateKind(int t, float u, float v, out float transmit, out float ior)
    {
        transmit = 0f;
        var material = _materials[_triangleMaterial[t]];
        ior = material.Ior;
        if (!material.NeedsAlpha && !_triangleVertexColor[t])
        {
            return 0;
        }

        int a = _vertexIndex[t * 3], b = _vertexIndex[(t * 3) + 1], c = _vertexIndex[(t * 3) + 2];
        var w = 1f - u - v;
        var uv = (_uvs[a] * w) + (_uvs[b] * u) + (_uvs[c] * v);
        var color = (_colors[a] * w) + (_colors[b] * u) + (_colors[c] * v);
        var opacity = material.OpacityAt(uv, color, _triangleVertexColor[t]);
        if (material.IsCutout)
        {
            return opacity < material.OpacityThreshold ? 1 : 0;
        }

        if (opacity < 1f)
        {
            transmit = 1f - opacity;
            return 2;
        }

        return 0;
    }

    private struct ClosestVisitor(CpuScene scene, Vector3 origin, Vector3 direction, bool skipTransmissive) : ITriangleVisitor
    {
        public CpuHit Best;

        public float Visit(int triangle, float tMax)
        {
            if (!scene.Intersect(triangle, origin, direction, tMax, out var t, out var u, out var v))
            {
                return tMax;
            }

            var kind = scene.CandidateKind(triangle, u, v, out _, out _);
            if (kind == 1 || (kind == 2 && skipTransmissive))
            {
                return tMax;
            }

            Best = new CpuHit(true, t, triangle, u, v);
            return t;
        }
    }

    private struct ShadowVisitor(CpuScene scene, Vector3 origin, Vector3 direction) : ITriangleVisitor
    {
        public bool Blocked;
        public float Transmit = 1f;

        public float Visit(int triangle, float tMax)
        {
            if (!scene.Intersect(triangle, origin, direction, tMax, out _, out var u, out var v))
            {
                return tMax;
            }

            var kind = scene.CandidateKind(triangle, u, v, out var transmit, out var ior);
            if (kind == 1)
            {
                return tMax;
            }

            if (kind == 2 && ior <= 1.0001f)
            {
                Transmit *= transmit;
                return tMax;
            }

            Blocked = true;
            return -1f;
        }
    }
}

/// <summary>A material of the managed tracer: <see cref="ScenePbrMaterial"/> with CPU copies of its decoded textures.</summary>
internal sealed class CpuMaterial
{
    private readonly ScenePbrMaterial _m;
    private readonly CpuTexture?[] _textures = new CpuTexture?[MaterialSlots.Count];
    private readonly TextureChannel _opacityChannel;
    private readonly bool _expandNormal;

    public CpuMaterial(ScenePbrMaterial material, TextureDecoder decoder)
    {
        _m = material;
        foreach (var (slot, texture, srgb) in MaterialSlots.Bound(material))
        {
            if (decoder.TryGet(texture, srgb) is { } decoded && CpuTexture.TryCreate(decoded, texture) is { } cpu)
            {
                _textures[slot] = cpu;
                if (slot == MaterialSlots.Opacity)
                {
                    _opacityChannel = MaterialSlots.OpacityChannel(material, decoded.HasAlpha);
                }

                if (slot == MaterialSlots.Normal && texture.Scale == Vector4.One && texture.Bias == Vector4.Zero)
                {
                    _expandNormal = true;
                }
            }
        }

        IsCutout = material.OpacityThreshold > 0f;
        NeedsAlpha = IsCutout || material.IsTransparent;
    }

    public bool IsCutout { get; }

    public bool NeedsAlpha { get; }

    public float OpacityThreshold => _m.OpacityThreshold;

    public float Ior => MathF.Max(_m.Ior, 1f);

    public float OpacityAt(Vector2 uv, Vector4 color, bool vertexColor)
    {
        var o = _m.Opacity;
        if (vertexColor)
        {
            o *= color.W;
        }

        if (_textures[MaterialSlots.Opacity] is { } t)
        {
            o = t.Sample(uv)[(int)_opacityChannel];
        }

        return Math.Clamp(o, 0f, 1f);
    }

    public (Vector3 Diffuse, Vector3 F0, Vector3 Emissive, float Roughness, float Clearcoat, float CcRoughness, float Opacity, float Ior, Vector3 Normal) Evaluate(
        Vector2 uv, Vector4 color, bool vertexColor, Vector3 n, Vector4 tangent)
    {
        var baseColor = vertexColor ? new Vector3(color.X, color.Y, color.Z) : _m.BaseColor;
        if (_textures[0] is { } bt)
        {
            var s = bt.Sample(uv);
            baseColor = new Vector3(s.X, s.Y, s.Z);
        }

        baseColor = Vector3.Max(baseColor, Vector3.Zero);
        var opacity = IsCutout ? 1f : OpacityAt(uv, color, vertexColor);
        var metallic = _m.Metallic;
        var roughness = _m.Roughness;
        if (_textures[MaterialSlots.Roughness] is { } rt)
        {
            roughness = rt.Sample(uv)[(int)_m.EffectiveRoughnessChannel];
        }

        var ior = Ior;
        var f0d = MathF.Pow((1f - ior) / (1f + ior), 2f);
        Vector3 f0, diffuse;
        if (_m.UseSpecularWorkflow)
        {
            var spec = _m.SpecularColor;
            if (_textures[MaterialSlots.MetallicOrSpecular] is { } st)
            {
                var s = st.Sample(uv);
                spec = new Vector3(s.X, s.Y, s.Z);
            }

            f0 = Vector3.Clamp(spec, Vector3.Zero, Vector3.One);
            diffuse = baseColor;
        }
        else
        {
            if (_textures[MaterialSlots.MetallicOrSpecular] is { } mt)
            {
                metallic = mt.Sample(uv)[(int)_m.EffectiveMetallicChannel];
            }

            metallic = Math.Clamp(metallic, 0f, 1f);
            f0 = Vector3.Lerp(new Vector3(f0d), baseColor, metallic);
            diffuse = baseColor * (1f - metallic);
        }

        var emissive = _m.Emissive;
        if (_textures[1] is { } et)
        {
            var s = et.Sample(uv);
            emissive = new Vector3(s.X, s.Y, s.Z);
        }

        if (_textures[5] is { } nt && new Vector3(tangent.X, tangent.Y, tangent.Z).LengthSquared() > 1e-12f)
        {
            var s = nt.Sample(uv);
            var tn = new Vector3(s.X, s.Y, s.Z);
            if (_expandNormal)
            {
                tn = (tn * 2f) - Vector3.One;
            }

            var t = new Vector3(tangent.X, tangent.Y, tangent.Z);
            t = Vector3.Normalize(t - (n * Vector3.Dot(n, t)));
            var b = Vector3.Cross(n, t) * (tangent.W < 0f ? -1f : 1f);
            var mapped = Vector3.Normalize((tn.X * t) + (tn.Y * b) + (MathF.Max(tn.Z, 1e-3f) * n));
            if (float.IsFinite(mapped.X + mapped.Y + mapped.Z))
            {
                n = mapped;
            }
        }

        return (diffuse, f0, emissive, Math.Clamp(roughness, Ggx.MinRoughness, 1f), Math.Clamp(_m.Clearcoat, 0f, 1f),
            Math.Clamp(_m.ClearcoatRoughness, Ggx.MinRoughness, 1f), opacity, ior, n);
    }
}

/// <summary>A decoded texture's top mip, read as linear RGBA with the UsdUVTexture sampling rules of the GPU path.</summary>
internal sealed class CpuTexture
{
    private readonly DecodedTexture _decoded;
    private readonly int _width;
    private readonly int _height;
    private readonly SceneTexture _texture;
    private readonly Matrix3x2 _transform;

    private CpuTexture(DecodedTexture decoded, SceneTexture texture)
    {
        _decoded = decoded;
        _width = decoded.Width;
        _height = decoded.Height;
        _texture = texture;
        _transform = texture.UvTransform.ToMatrix();
    }

    /// <summary>Wraps a decoded texture (RGBA8 UNorm/sRGB or RGBA16F), or returns <see langword="null"/> for other formats.</summary>
    public static CpuTexture? TryCreate(DecodedTexture decoded, SceneTexture texture)
    {
        var bytesPerTexel = decoded.Format switch
        {
            Format.R8G8B8A8_UNorm or Format.R8G8B8A8_UNorm_SRgb => 4,
            Format.R16G16B16A16_Float => 8,
            _ => 0,
        };
        return bytesPerTexel == 0 || decoded.Mips.Count == 0 || decoded.Mips[0].LongLength < (long)decoded.Width * decoded.Height * bytesPerTexel
            ? null
            : new CpuTexture(decoded, texture);
    }

    /// <summary>st → UsdTransform2d → wrap → bilinear (clamp) → scale/bias, as SampleMaterial in the kernels.</summary>
    public Vector4 Sample(Vector2 st)
    {
        var uv = Vector2.Transform(st, _transform);
        var tc = new Vector2(uv.X, 1f - uv.Y);
        var ws = _texture.WrapS;
        var wt = _texture.WrapT;
        var outside = (ws == TextureWrap.Black && (tc.X < 0f || tc.X > 1f)) || (wt == TextureWrap.Black && (tc.Y < 0f || tc.Y > 1f));
        if (outside)
        {
            return (_texture.Fallback * _texture.Scale) + _texture.Bias;
        }

        var x = (Wrap(tc.X, ws) * _width) - 0.5f;
        var y = (Wrap(tc.Y, wt) * _height) - 0.5f;
        var x0 = (int)MathF.Floor(x);
        var y0 = (int)MathF.Floor(y);
        var fx = x - x0;
        var fy = y - y0;
        var top = Vector4.Lerp(Texel(x0, y0), Texel(x0 + 1, y0), fx);
        var bottom = Vector4.Lerp(Texel(x0, y0 + 1), Texel(x0 + 1, y0 + 1), fx);
        return (Vector4.Lerp(top, bottom, fy) * _texture.Scale) + _texture.Bias;
    }

    private Vector4 Texel(int x, int y) => _decoded.ReadLinear(_decoded.Mips[0], (Math.Clamp(y, 0, _height - 1) * _width) + Math.Clamp(x, 0, _width - 1));

    private static float Wrap(float x, TextureWrap mode) => mode switch
    {
        TextureWrap.Clamp => Math.Clamp(x, 0f, 1f),
        TextureWrap.Mirror => MirrorWrap(x),
        TextureWrap.Black => x,
        _ => x - MathF.Floor(x),
    };

    private static float MirrorWrap(float x)
    {
        var m = ((x * 0.5f) - MathF.Floor(x * 0.5f)) * 2f;
        return m > 1f ? 2f - m : m;
    }
}

/// <summary>A dense volume of the managed tracer (trilinear density as the GPU's linear-clamp 3D sampler).</summary>
internal sealed class CpuVolume
{
    private readonly float[] _density;
    private readonly float[]? _emission;
    private readonly int _x;
    private readonly int _y;
    private readonly int _z;
    private readonly float _scale;
    private readonly Matrix4x4 _indexFromWorld;
    private readonly Vector3 _emissionColor;

    public CpuVolume(PathTraceVolume volume)
    {
        var v = volume.Volume;
        _density = v.LoadDensity();
        _emission = v.LoadEmission();
        (_x, _y, _z) = (v.Dimensions.X, v.Dimensions.Y, v.Dimensions.Z);
        _scale = v.Material.DensityScale;
        _indexFromWorld = volume.IndexFromWorld;
        _emissionColor = v.Material.Emission;
        Albedo = v.Material.Albedo;
        Majorant = MathF.Max(VolumeMajorants.Get(v), 1e-4f);
    }

    public Vector3 Albedo { get; }

    public float Majorant { get; }

    public bool Interval(Vector3 o, Vector3 d, float tMax, out Vector3 io, out Vector3 id, out float t0, out float t1)
    {
        io = Vector3.Transform(o, _indexFromWorld);
        id = Vector3.TransformNormal(d, _indexFromWorld);
        var inv = new Vector3(1f / id.X, 1f / id.Y, 1f / id.Z);
        var a = -io * inv;
        var b = (new Vector3(_x, _y, _z) - io) * inv;
        var lo = Vector3.Min(a, b);
        var hi = Vector3.Max(a, b);
        t0 = MathF.Max(MathF.Max(lo.X, lo.Y), MathF.Max(lo.Z, 0f));
        t1 = MathF.Min(MathF.Min(hi.X, hi.Y), MathF.Min(hi.Z, tMax));
        return t1 > t0;
    }

    public float Density(Vector3 p) => Trilinear(_density, p) * _scale;

    public Vector3 EmissionAt(Vector3 p, float sigma) => _emission is null ? sigma * _emissionColor : Trilinear(_emission, p) * _emissionColor;

    private float Trilinear(float[] grid, Vector3 p)
    {
        var x = Math.Clamp(p.X - 0.5f, 0f, _x - 1f);
        var y = Math.Clamp(p.Y - 0.5f, 0f, _y - 1f);
        var z = Math.Clamp(p.Z - 0.5f, 0f, _z - 1f);
        int x0 = (int)x, y0 = (int)y, z0 = (int)z;
        int x1 = Math.Min(x0 + 1, _x - 1), y1 = Math.Min(y0 + 1, _y - 1), z1 = Math.Min(z0 + 1, _z - 1);
        float fx = x - x0, fy = y - y0, fz = z - z0;
        float At(int xi, int yi, int zi) => grid[xi + (_x * (yi + (_y * zi)))];
        var c00 = (At(x0, y0, z0) * (1 - fx)) + (At(x1, y0, z0) * fx);
        var c10 = (At(x0, y1, z0) * (1 - fx)) + (At(x1, y1, z0) * fx);
        var c01 = (At(x0, y0, z1) * (1 - fx)) + (At(x1, y0, z1) * fx);
        var c11 = (At(x0, y1, z1) * (1 - fx)) + (At(x1, y1, z1) * fx);
        return (((c00 * (1 - fy)) + (c10 * fy)) * (1 - fz)) + (((c01 * (1 - fy)) + (c11 * fy)) * fz);
    }
}
